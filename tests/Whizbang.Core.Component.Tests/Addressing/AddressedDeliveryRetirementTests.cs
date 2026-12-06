// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847, C20: a retire call waits for every service's confirmation, but only until the handshake timeout, and a
/// confirmation another instance of the service took reaches the waiting call on the signal bus. Component tests: the
/// call waits on a signal while the test drives the clock or the confirmation.
/// </summary>
[Category("Addressing")]
public class AddressedDeliveryRetirementTests {
  private const string PLACED = "Whizbang.Core.Tests.Addressing.RetirementProbePlaced, Whizbang.Core.Component.Tests";
  private const string SHIPPED = "Whizbang.Core.Tests.Addressing.RetirementProbeShipped, Whizbang.Core.Component.Tests";

  /// <summary>Records what a service sends; delivers nothing.</summary>
  private sealed class Recorder : IAddressedDeliverySender {
    public List<IAddressedDeliveryMessage> Sent { get; } = [];

    public Task SendAsync(IAddressedDeliveryMessage message, CancellationToken cancellationToken) {
      lock (Sent) {
        Sent.Add(message);
      }
      return Task.CompletedTask;
    }

    public IReadOnlyList<T> Of<T>() {
      lock (Sent) {
        return [.. Sent.OfType<T>()];
      }
    }
  }

  private sealed class Svc {
    public required AddressedDeliveryHandshake Handshake { get; init; }
    public required ConsumerDirectory Directory { get; init; }
    public required Recorder Wire { get; init; }
  }

  private static Svc _service(string name, FakeTimeProvider time, InMemoryConsumerDirectoryStore store, ISignalBus signals) {
    var options = Options.Create(new AddressedDeliveryOptions());
    var metrics = new AddressedDeliveryMetrics(new MeterFactory());
    var directory = new ConsumerDirectory(store, options, time, NullMessageTypeCatalog.Instance, metrics, NullLogger<ConsumerDirectory>.Instance);
    var wire = new Recorder();
    var handshake = new AddressedDeliveryHandshake(directory, store, wire, new ServiceInstanceProvider(Guid.NewGuid(), name, "host", 1),
      () => KeepSet.Create([PLACED], []), signals, options, time, metrics, NullLogger<AddressedDeliveryHandshake>.Instance);
    return new Svc { Handshake = handshake, Directory = directory, Wire = wire };
  }

  private static ConsumerDirectoryEntry _entry(string service, string hash, params string[] types) =>
    new(service, ConsumerDirectoryKinds.CONSUMED, 1, hash, AddressedDeliveryProtocol.MAX, types, [], true, TimeSpan.Zero);

  [Test]
  public async Task Retire_ConfirmationsThatDoNotCome_AreWaitedForOnlyUntilTheTimeoutAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var store = new InMemoryConsumerDirectoryStore(time);
    var orders = _service("orders", time, store, NullSignalBus.Instance);
    _ = await store.RecordEntryAsync(_entry("billing", "hb", SHIPPED), CancellationToken.None);
    await orders.Directory.ReloadAsync(CancellationToken.None);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    orders.Handshake.RetirementWaiting += () => waiting.TrySetResult();

    var retiring = orders.Handshake.RetireAsync("unknown", CancellationToken.None);
    await waiting.Task;
    time.Advance(new AddressedDeliveryOptions().HandshakeTimeout);
    var result = await retiring;

    await Assert.That(result.RetiredHere).IsFalse();
    await Assert.That(result.Notified).IsEqualTo(1);
    await Assert.That(result.Confirmed).IsEmpty();
  }

  [Test]
  public async Task Retire_AConfirmationTakenByAnotherInstance_ReachesTheWaitingOneOnTheSignalBusAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var signals = new LoopbackSignalBus();
    var store = new InMemoryConsumerDirectoryStore(time);
    var waitingInstance = _service("orders", time, store, signals);
    var otherInstance = _service("orders", time, store, signals);
    _ = await store.RecordEntryAsync(_entry("billing", "hb", SHIPPED), CancellationToken.None);
    await waitingInstance.Directory.ReloadAsync(CancellationToken.None);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    waitingInstance.Handshake.RetirementWaiting += () => waiting.TrySetResult();

    var retiring = waitingInstance.Handshake.RetireAsync("gone", CancellationToken.None);
    await waiting.Task;
    var notice = waitingInstance.Wire.Of<AddressedDeliveryRetired>().Single();
    await otherInstance.Handshake.HandleAsync(new AddressedDeliveryRetirementApplied {
      StreamId = AddressedDeliveryControlTopic.StreamFor("billing"),
      Sender = "billing",
      Recipient = "orders",
      RetirementId = notice.RetirementId,
      ServiceName = "gone",
      ProtocolMin = 1,
      ProtocolMax = 1,
    }, CancellationToken.None);
    var result = await retiring;

    await Assert.That(result.Confirmed).IsEquivalentTo(["billing"]);
  }

  [Test]
  public async Task Retire_CanceledWhileWaiting_ThrowsAsync() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var store = new InMemoryConsumerDirectoryStore(time);
    var orders = _service("orders", time, store, NullSignalBus.Instance);
    _ = await store.RecordEntryAsync(_entry("billing", "hb", SHIPPED), CancellationToken.None);
    await orders.Directory.ReloadAsync(CancellationToken.None);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    orders.Handshake.RetirementWaiting += () => waiting.TrySetResult();
    using var cancel = new CancellationTokenSource();

    var retiring = orders.Handshake.RetireAsync("gone", cancel.Token);
    await waiting.Task;
    await cancel.CancelAsync();

    await Assert.That(async () => await retiring).Throws<OperationCanceledException>();
  }

  /// <summary>A signal bus that delivers each signal to this process's subscribers of its type.</summary>
  private sealed class LoopbackSignalBus : ISignalBus {
    private readonly List<(Type Type, Delegate Handler)> _handlers = [];

    public async ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
        where TSignal : ISignal {
      List<Func<TSignal, ValueTask>> handlers;
      lock (_handlers) {
        handlers = [.. _handlers.Where(h => h.Type == typeof(TSignal)).Select(h => (Func<TSignal, ValueTask>)h.Handler)];
      }
      foreach (var handler in handlers) {
        await handler(signal);
      }
    }

    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
      var entry = (typeof(TSignal), (Delegate)handler);
      lock (_handlers) {
        _handlers.Add(entry);
      }
      return new Subscription(() => {
        lock (_handlers) {
          _handlers.Remove(entry);
        }
      });
    }

    private sealed class Subscription(Action dispose) : ISignalSubscription {
      public void Dispose() => dispose();
    }
  }

  private sealed class MeterFactory : System.Diagnostics.Metrics.IMeterFactory {
    public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);
    public void Dispose() { /* meters live as long as the test */ }
  }
}
