// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Signals;

/// <summary>
/// Work found by a poll with no doorbell before it is a suspicion, not an outage (#3495). Plenty of work rings nothing (a
/// row that came due, a lease that ran out), and a poll a second may simply be quicker than a doorbell on its way. So a run
/// of such finds makes the bus test its own wire at once, and that test decides.
/// </summary>
/// <docs>fundamentals/signal-bus/signal-bus#missed-doorbells-are-a-suspicion</docs>
/// <code-under-test>src/Whizbang.Core/Signals/SignalBusHostedService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Signals/SignalBusLivenessState.cs</code-under-test>
public class SignalBusMissedDoorbellProbeTests {
  private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

  [Test]
  public async Task FindsWithNoDoorbell_OnARouteThatWorks_AreNeverReportedAsAnOutageAsync() {
    await using var host = await Host.StartAsync(new InMemorySignalTransport());

    for (var run = 0; run < 4; run++) {
      var verdict = host.NextVerdictAsync();
      for (var i = 0; i < 3; i++) {
        host.State.RecordMissedDoorbell();
        await Assert.That(host.State.Report().State).IsEqualTo(ComponentState.Operational).Because("nothing has shown the route broken");
      }
      await Assert.That(await verdict).IsTrue().Because("the third find makes the bus test its wire, without waiting five minutes");
    }

    await Assert.That(host.State.ConsecutiveMissedDoorbells).IsEqualTo(0).Because("a route that just delivered ends the suspicion");
    await Assert.That(host.State.Report().State).IsEqualTo(ComponentState.Operational);
  }

  [Test]
  public async Task FindsWithNoDoorbell_OnARouteThatDied_AreReportedAtOnceAsync() {
    var transport = new DyingTransport();
    await using var host = await Host.StartAsync(transport);
    transport.Dead = true;
    var verdict = host.NextVerdictAsync();

    for (var i = 0; i < 3; i++) {
      host.State.RecordMissedDoorbell();
    }
    await transport.PublishedWhileDead.Task.WaitAsync(_patience);
    await host.Clock.ArmedAsync(TimeSpan.FromSeconds(5));
    host.Clock.Advance(TimeSpan.FromSeconds(5)); // the probe's own timeout; the next re-probe is five minutes away

    await Assert.That(await verdict).IsFalse();
    await Assert.That(host.State.Report().State).IsEqualTo(ComponentState.Degraded);
  }

  [Test]
  public async Task FewerFindsThanTheThreshold_TestNothingAsync() {
    var transport = new DyingTransport();
    await using var host = await Host.StartAsync(transport);
    var requests = 0;
    host.State.ProbeRequested += () => requests++;

    host.State.RecordMissedDoorbell();
    host.State.RecordMissedDoorbell();
    host.State.RecordDoorbellWake();
    host.State.RecordMissedDoorbell();
    var below = requests;
    host.State.RecordMissedDoorbell();
    host.State.RecordMissedDoorbell();

    await Assert.That(below).IsEqualTo(0).Because("a doorbell in between ends the run");
    await Assert.That(requests).IsEqualTo(1);
  }

  /// <summary>With nobody to test the wire the count is all there is, and it reports as it did before.</summary>
  [Test]
  public async Task WithNothingToTestTheWire_TheCountStillDegradesAsync() {
    await using var host = await Host.StartAsync(new InMemorySignalTransport());
    await host.Service.StopAsync(CancellationToken.None);

    for (var i = 0; i < 3; i++) {
      host.State.RecordMissedDoorbell();
    }

    await Assert.That(host.State.Report().State).IsEqualTo(ComponentState.Degraded);
  }

  // ===== Helpers =====

  private sealed class Host : IAsyncDisposable {
    private Host(ISignalTransport transport) {
      var bus = new SignalBus([transport], []);
      Service = new SignalBusHostedService(bus, State, [transport], NullLogger<SignalBusHostedService>.Instance,
        new StubInstanceProvider(), Options.Create(new SignalBusOptions()), Clock);
    }

    public ArmedClock Clock { get; } = new();
    public SignalBusLivenessState State { get; } = new();
    public SignalBusHostedService Service { get; }

    public static async Task<Host> StartAsync(ISignalTransport transport) {
      var host = new Host(transport);
      await host.Service.StartAsync(CancellationToken.None);
      _ = await host.State.FirstProbe.WaitAsync(_patience);
      await host.Clock.ArmedAsync(TimeSpan.FromMinutes(5)); // waiting for its next re-probe
      return host;
    }

    public Task<bool> NextVerdictAsync() {
      var verdict = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      void On(bool passed) {
        State.ProbeCompleted -= On;
        verdict.TrySetResult(passed);
      }
      State.ProbeCompleted += On;
      return verdict.Task.WaitAsync(_patience);
    }

    public async ValueTask DisposeAsync() {
      await Service.StopAsync(CancellationToken.None);
      Service.Dispose();
    }
  }

  /// <summary>A fake clock that says when a timer of a given length has been armed.</summary>
  private sealed class ArmedClock : FakeTimeProvider {
    private readonly System.Threading.Channels.Channel<TimeSpan> _armed = System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(dueTime);
      return timer;
    }

    public async Task ArmedAsync(TimeSpan due) {
      while (await _armed.Reader.ReadAsync().AsTask().WaitAsync(_patience) != due) { /* an earlier timer */ }
    }
  }

  /// <summary>Delivers what is published to this process, until it dies.</summary>
  private sealed class DyingTransport : ISignalTransport {
    private ISignalSink? _sink;
    public bool Dead { get; set; }
    public TaskCompletionSource PublishedWhileDead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StartAsync(ISignalSink sink, CancellationToken cancellationToken = default) {
      _sink = sink;
      return Task.CompletedTask;
    }

    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target, CancellationToken cancellationToken = default) where TSignal : ISignal {
      if (Dead) {
        PublishedWhileDead.TrySetResult();
        return ValueTask.CompletedTask;
      }
      return _sink!.ReceiveAsync(signal, cancellationToken);
    }
  }

  private sealed class StubInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }
}
