// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2988: an instance that cannot reach its datastore pulls nothing from the transport. The transport guard puts every
/// subscription it hands out behind the datastore's connection, so no consumer has to remember it, and a consumer's own
/// pause and a lost datastore never undo each other.
/// </summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/DatastoreGatedSubscription.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected#pulling-stops-first</docs>
[Category("OperatingMode")]
public class DatastoreGatedSubscriptionTests {
  private static readonly TransportDestination _destination = new("orders");

  private static (OperatingModeTransportGuard Guard, Broker Broker, DatastoreConnection Datastore, OperatingStateEngine Engine, FakeLogger Logger) _build(
      string mode = OperatingModes.NORMAL) {
    var broker = new Broker();
    var datastore = new DatastoreConnection();
    var engine = Engines.Build(TestOptionsMonitor.Of(mode));
    var logger = new FakeLogger();
    return (new OperatingModeTransportGuard(broker, engine) { Datastore = datastore, Logger = logger }, broker, datastore, engine, logger);
  }

  private static void _set(DatastoreConnection datastore, bool reachable) {
    _ = datastore.Mark(reachable);
    datastore.Notify();
  }

  [Test]
  [Arguments("orders")]
  [Arguments(OperatingModeControlTopic.NAME)]
  public async Task EverySubscription_ThePlatformsOwnTopicsIncluded_ReceivesOnlyWhileTheDatastoreIsReachableAsync(string topic) {
    var (guard, broker, datastore, _, _) = _build();
    using var subscription = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, new TransportDestination(topic), new TransportBatchOptions());

    _set(datastore, reachable: false);
    var whileLost = (subscription.IsActive, broker.Subscription.IsActive);
    _set(datastore, reachable: true);

    await Assert.That(whileLost).IsEqualTo((false, false));
    await Assert.That(subscription.IsActive).IsTrue();
  }

  [Test]
  public async Task ADeadLetterSubscription_FollowsTheDatastoreTooAsync() {
    var (guard, broker, datastore, _, _) = _build();
    using var subscription = await guard.SubscribeToDeadLetterAsync((_, _) => Task.CompletedTask, _destination);

    _set(datastore, reachable: false);

    await Assert.That(broker.Subscription.IsActive).IsFalse();
  }

  [Test]
  public async Task AConsumersOwnPause_AndALostDatastore_DoNotUndoEachOtherAsync() {
    var (guard, broker, datastore, _, _) = _build();
    using var subscription = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());

    await subscription.PauseAsync();
    _set(datastore, reachable: false);
    _set(datastore, reachable: true);
    var pausedByItsConsumer = broker.Subscription.IsActive;
    _set(datastore, reachable: false);
    await subscription.ResumeAsync();
    var resumedWhileLost = broker.Subscription.IsActive;
    _set(datastore, reachable: true);

    await Assert.That(pausedByItsConsumer).IsFalse();
    await Assert.That(resumedWhileLost).IsFalse();
    await Assert.That(broker.Subscription.IsActive).IsTrue();
  }

  [Test]
  public async Task ASubscribe_WaitsForTheDatastore_RatherThanFailingItsWorkerAsync() {
    var (guard, broker, datastore, _, _) = _build();
    _set(datastore, reachable: false);

    var subscribing = guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());
    var subscribedWhileLost = broker.Subscribes;
    _set(datastore, reachable: true);
    using var subscription = await subscribing;

    await Assert.That(subscribedWhileLost).IsEqualTo(0);
    await Assert.That(subscription.IsActive).IsTrue();
  }

  [Test]
  public async Task ASubscribeWaitingForTheDatastore_EndsWithItsTokenAsync() {
    var (guard, _, datastore, _, _) = _build();
    _set(datastore, reachable: false);
    using var stopping = new CancellationTokenSource();

    var subscribing = guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions(), stopping.Token);
    await stopping.CancelAsync();

    await Assert.That(async () => await subscribing).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task ADatastoreLostWhileTheBrokerSubscribes_PausesTheNewSubscriptionAtOnceAsync() {
    var (guard, broker, datastore, _, _) = _build();
    broker.OnSubscribe = () => _set(datastore, reachable: false);

    using var subscription = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());

    await Assert.That(broker.Subscription.IsActive).IsFalse();
  }

  [Test]
  public async Task ASubscribeHeldByTheMode_IsStillRefusedAsync() {
    var (guard, broker, _, _, _) = _build(OperatingModes.ISOLATED);

    await Assert.That(async () => await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions()))
      .Throws<CapabilityHeldException>();

    await Assert.That(broker.Subscribes).IsEqualTo(0);
  }

  /// <summary>
  /// The datastore is lost between the wait for it and the check of the capability: the hold found there is the lost
  /// datastore's, so the subscribe waits again instead of failing its worker.
  /// </summary>
  [Test]
  public async Task ADatastoreLostRightAfterTheWait_IsWaitedForAgainAsync() {
    var broker = new Broker();
    var datastore = new DatastoreConnection();
    var state = new LostOnFirstCheckState(datastore);
    var guard = new OperatingModeTransportGuard(broker, state) { Datastore = datastore };

    var subscribing = guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());
    var subscribedWhileLost = broker.Subscribes;
    _set(datastore, reachable: true);
    using var subscription = await subscribing;

    await Assert.That(subscribedWhileLost).IsEqualTo(0);
    await Assert.That(broker.Subscribes).IsEqualTo(1);
  }

  [Test]
  public async Task AHandlerThatMeetsADatabaseFailure_AsksForAnEarlyProbe_AndItsFailureStillReachesTheBrokerAsync() {
    var (guard, broker, datastore, _, _) = _build();
    var suspicions = 0;
    datastore.Suspected += () => suspicions++;
    Exception? failure = FakeDbException.WithSqlState("08006");
    using var subscription = await guard.SubscribeBatchAsync(
      (_, _) => failure is null ? Task.CompletedTask : Task.FromException(failure), _destination, new TransportBatchOptions());

    await Assert.That(async () => await broker.Handler!([], CancellationToken.None)).Throws<FakeDbException>();
    await Assert.That(suspicions).IsEqualTo(1);

    failure = new InvalidOperationException("a defect in a handler");
    await Assert.That(async () => await broker.Handler!([], CancellationToken.None)).Throws<InvalidOperationException>();
    failure = null;
    await broker.Handler!([], CancellationToken.None);
    await Assert.That(suspicions).IsEqualTo(1).Because("only a database failure says anything about the datastore");
  }

  [Test]
  public async Task APauseThatFails_IsLogged_AndTriedAgainByTheNextFailedProbeAsync() {
    var (guard, broker, datastore, _, logger) = _build();
    using var subscription = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());
    broker.Subscription.FailNextPause = new InvalidOperationException("the broker refused");

    _set(datastore, reachable: false);
    var stillActive = broker.Subscription.IsActive;
    _set(datastore, reachable: false);

    await Assert.That(stillActive).IsTrue();
    await Assert.That(logger.Collector.LatestRecord.Message).Contains("orders");
    await Assert.That(broker.Subscription.IsActive).IsFalse();
  }

  [Test]
  public async Task ADisposedSubscription_IsLeftAlone_AndItsDisconnectsAreItsOwnAsync() {
    var (guard, broker, datastore, _, _) = _build();
    var subscription = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());
    var heard = 0;
    void onDisconnected(object? sender, SubscriptionDisconnectedEventArgs args) {
      heard++;
    }
    subscription.OnDisconnected += onDisconnected;
    broker.Subscription.Disconnect();
    subscription.OnDisconnected -= onDisconnected;
    broker.Subscription.Disconnect();
    await Assert.That(heard).IsEqualTo(1);
    await Assert.That(subscription.Disconnection).IsSameReferenceAs(broker.Subscription.Disconnection);

    subscription.Dispose();
    _set(datastore, reachable: false);
    await subscription.PauseAsync();

    await Assert.That(broker.Subscription.Disposed).IsTrue();
    await Assert.That(broker.Subscription.Pauses).IsEqualTo(0);
  }

  [Test]
  public async Task TheRegisteredTransport_IsBehindTheSameConnectionTheMonitorWatchesAsync() {
    var broker = new Broker();
    var services = new ServiceCollection();
    services.AddWhizbangTransport(_ => broker);
    await using var provider = services.BuildServiceProvider();
    var transport = provider.GetRequiredService<ITransport>();
    using var subscription = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());

    _set(provider.GetRequiredService<DatastoreConnection>(), reachable: false);

    await Assert.That(broker.Subscription.IsActive).IsFalse();
  }

  /// <summary>A state that holds consuming the first time it is read, having just lost the datastore.</summary>
  private sealed class LostOnFirstCheckState(DatastoreConnection datastore) : IOperatingState {
    private int _reads;

    public OperatingStateSnapshot Current {
      get {
        var lost = ++_reads == 1;
        if (lost) {
          _ = datastore.Mark(reachable: false);
        }
        return new OperatingStateSnapshot(OperatingModeMatrix.Default, [], isResolved: true, needsResolution: false, fence: null,
          brokerProtected: false, sequence: 0, since: DateTimeOffset.UnixEpoch) { DatastoreReachable = !lost };
      }
    }

    public Whizbang.Core.RunControl.RunState RunState => Whizbang.Core.RunControl.RunState.Running;
    public event Action<OperatingStateSnapshot>? Changed { add { /* never transitions */ } remove { /* nothing was attached */ } }
    public IAsyncEnumerable<OperatingStateSnapshot> WatchAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<OperatingStateSnapshot> EnsureResolvedAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    public Task<OperatingStateSnapshot> WhenAllowedAsync(string capability, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private sealed class BrokerSubscription : ISubscription {
    private EventHandler<SubscriptionDisconnectedEventArgs>? _disconnected;
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected {
      add => _disconnected += value;
      remove => _disconnected -= value;
    }
    public SubscriptionDisconnectedEventArgs? Disconnection { get; private set; }
    public bool IsActive { get; private set; } = true;
    public bool Disposed { get; private set; }
    public int Pauses { get; private set; }
    public Exception? FailNextPause { get; set; }

    public void Disconnect() {
      Disconnection = new SubscriptionDisconnectedEventArgs { Reason = "gone" };
      _disconnected?.Invoke(this, Disconnection);
    }

    public Task PauseAsync() {
      if (FailNextPause is { } failure) {
        FailNextPause = null;
        return Task.FromException(failure);
      }
      Pauses++;
      IsActive = false;
      return Task.CompletedTask;
    }

    public Task ResumeAsync() {
      IsActive = true;
      return Task.CompletedTask;
    }

    public void Dispose() => Disposed = true;
  }

  private sealed class Broker : ITransport {
    public BrokerSubscription Subscription { get; } = new();
    public int Subscribes { get; private set; }
    public Action OnSubscribe { get; set; } = static () => { };
    public Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? Handler { get; private set; }
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
      ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      Subscribes++;
      Handler = batchHandler;
      OnSubscribe();
      return Task.FromResult<ISubscription>(Subscription);
    }

    public Task<ISubscription> SubscribeToDeadLetterAsync(Func<TransportMessage, CancellationToken, Task> handler,
      TransportDestination destination, CancellationToken cancellationToken = default) => Task.FromResult<ISubscription>(Subscription);

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
      CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }
}
