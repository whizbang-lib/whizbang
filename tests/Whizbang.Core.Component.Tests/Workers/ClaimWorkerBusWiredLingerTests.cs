// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// On a host with the signal bus wired, the drain linger really polls (#2958, restoring #665): after a claim finds fresh
/// work, the loop waits for a wake no longer than the linger cadence, so a doorbell the SQL debounce suppressed toward
/// this instance is found inside the margin the debounce relies on (linger 8 s against its 7 s window).
/// </summary>
/// <remarks>
/// The linger shortened only the spacing nap. With the bus wired the loop then waited on the wake for the backstop
/// interval (<see cref="ClaimWorkerOptions.PollingMaxIntervalMilliseconds"/>, 10 s) whatever the linger said, so a
/// suppressed doorbell was found by the next wake from any source or by the 10 s timeout, and #665's guarantee did not
/// hold. Each case reads the timeout of the wait the loop starts (<c>WakeWaitStarted</c>), so nothing here waits on a
/// clock.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/ClaimWorker.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/claim-loop#the-drain-linger</docs>
[NotInParallel(Order = 105)]
public class ClaimWorkerBusWiredLingerTests {
  private const int BACKSTOP_MS = 10_000;
  private const int LINGER_POLL_MS = 500;

  [Test]
  public async Task AfterFreshWork_TheWakeWaitIsTheLingerCadenceAsync() {
    var waits = await _firstWaitsAsync(workOnCalls: [1], waitsToRead: 1);

    await Assert.That(waits[0]).IsEqualTo(LINGER_POLL_MS)
      .Because("inside the linger the loop polls at its cadence; a 10 s wake wait outlasts the 7 s debounce window "
        + "and strands a suppressed doorbell's work until some other wake");
  }

  [Test]
  public async Task WithNoFreshWork_TheWakeWaitIsTheBackstopAsync() {
    var waits = await _firstWaitsAsync(workOnCalls: [], waitsToRead: 1);

    await Assert.That(waits[0]).IsEqualTo(BACKSTOP_MS)
      .Because("an idle instance waits for a wake, with the backstop poll under it (F1); the linger is a tail after work");
  }

  [Test]
  public async Task AfterARepeatClaim_TheWakeWaitIsTheBackstopAsync() {
    // The same work set twice: the second claim is a re-offer, which never holds the tight cadence open (#635).
    var waits = await _firstWaitsAsync(workOnCalls: [1, 2], waitsToRead: 2, sameWork: true);

    await Assert.That(waits[1]).IsEqualTo(BACKSTOP_MS)
      .Because("a repeat claim re-offered only what the instance holds; the linger must not revive the re-offer spin");
  }

  [Test]
  public async Task WithTheLingerOff_AfterFreshWork_TheWakeWaitIsTheBackstopAsync() {
    var waits = await _firstWaitsAsync(workOnCalls: [1], waitsToRead: 1, lingerSeconds: 0);

    await Assert.That(waits[0]).IsEqualTo(BACKSTOP_MS)
      .Because("NotifyDrainLingerSeconds = 0 turns the linger off");
  }

  [Test]
  public async Task ABackstopShorterThanTheLingerCadence_IsKeptAsync() {
    var waits = await _firstWaitsAsync(workOnCalls: [1], waitsToRead: 1, backstopMs: 200);

    await Assert.That(waits[0]).IsEqualTo(200).Because("the linger tightens the wait, never widens it");
  }

  // ===== Helpers =====

  /// <summary>Runs a bus-wired worker until it has started <paramref name="waitsToRead"/> wake waits; returns their timeouts.</summary>
  private static async Task<List<int>> _firstWaitsAsync(
      int[] workOnCalls, int waitsToRead, bool sameWork = false, int lingerSeconds = 8, int backstopMs = BACKSTOP_MS) {
    var coord = new ScriptedCoordinator(workOnCalls, sameWork);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    await using var sp = services.BuildServiceProvider();
    var bus = new SignalBus(transports: [new InMemorySignalTransport()], pullSources: []);
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 50,
        PollingMaxIntervalMilliseconds = backstopMs,
        // A short spacing nap, so a case that naps before its wait (an empty or a repeat claim) is not slowed by one.
        NotifyHealthyPollingIntervalMilliseconds = null,
        NotifyDrainLingerSeconds = lingerSeconds,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: bus,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    var waits = new List<int>();
    var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.WakeWaitStarted += ms => {
      lock (waits) {
        waits.Add(ms);
        if (waits.Count == waitsToRead) {
          enough.TrySetResult();
        } else if (waits.Count < waitsToRead) {
          // Cut the wait short so the next claim runs without a clock.
          worker.RequestImmediatePoll();
        }
      }
    };
    using var cts = new CancellationTokenSource();
    await bus.StartAsync(cts.Token);
    await worker.StartAsync(cts.Token);
    try {
      await enough.Task.WaitAsync(TimeSpan.FromSeconds(30));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
    lock (waits) {
      return [.. waits];
    }
  }

  private sealed class StubInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class AvailableGate : INotifySignalingGate {
    public bool IsAvailable => true;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged { add { /* never raised */ } remove { /* never raised */ } }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
  }

  /// <summary>Returns outbox work on the listed calls (the same stream each time when <c>sameWork</c>), empty otherwise.</summary>
  private sealed class ScriptedCoordinator(int[] workOnCalls, bool sameWork) : IWorkCoordinator {
    private readonly Guid _stream = TrackedGuid.New();
    private int _calls;

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _calls);
      Guid stream = sameWork ? _stream : TrackedGuid.New();
      return Task.FromResult(new WorkBatch {
        InboxWork = [],
        PerspectiveWork = [],
        OutboxStreamIds = workOnCalls.Contains(call) ? [stream] : [],
      });
    }

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }
}
