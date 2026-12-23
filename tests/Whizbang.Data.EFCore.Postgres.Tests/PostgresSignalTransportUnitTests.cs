// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Unit tests for <see cref="PostgresSignalTransport"/> that do NOT require Postgres — they stub
/// <see cref="ISharedNotifyConnection"/> and exercise error branches (unregistered signal, no
/// connection string, unknown wire-name, dispatch-throws) that the integration round-trip doesn't
/// cover.
/// </summary>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
[Category("Shard2")]
public class PostgresSignalTransportUnitTests {
  private readonly record struct UnitBroadcastSignal(int V) : ISignal {
    public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;
    public static SignalTargeting Targeting => SignalTargeting.Broadcast;
  }

  private readonly record struct UnitTargetedSignal(int V) : ISignal {
    public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;
    public static SignalTargeting Targeting => SignalTargeting.Targeted;
  }

  private readonly record struct UnitUnregisteredSignal(int V) : ISignal {
    public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;
    public static SignalTargeting Targeting => SignalTargeting.Broadcast;
  }

  private sealed class StubSharedNotifyConnection : ISharedNotifyConnection {
    public List<INotifySubscription> All { get; } = [];
    public int SubscribeCount => All.Count;

    public IDisposable Subscribe(INotifySubscription subscription) {
      All.Add(subscription);
      return new NoopDisposable();
    }

    private sealed class NoopDisposable : IDisposable {
      public void Dispose() { }
    }
  }

  private sealed class CountingSink : ISignalSink {
    public int Received { get; private set; }
    public bool ThrowOnReceive { get; set; }
    public bool ThrowAsyncOnReceive { get; set; }

    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Received++;
      if (ThrowOnReceive) {
        throw new InvalidOperationException("boom-sync");
      }
      if (ThrowAsyncOnReceive) {
        return _throwAsync();
      }
      return ValueTask.CompletedTask;
    }

    private static async ValueTask _throwAsync() {
      await Task.Yield();
      throw new InvalidOperationException("boom-async");
    }
  }

  private static (PostgresSignalTransport Transport, StubSharedNotifyConnection Shared, Guid InstanceId) _createTransport(
    string? connectionString = null,
    string? configConnectionKey = null,
    string? configConnectionValue = null,
    Guid? instanceId = null,
    ILogger<PostgresSignalTransport>? logger = null) {
    var opts = new WhizbangNotificationOptions {
      DirectConnectionString = connectionString,
    };
    var cfgBuilder = new ConfigurationBuilder();
    if (configConnectionKey is not null && configConnectionValue is not null) {
      cfgBuilder.AddInMemoryCollection([
        new KeyValuePair<string, string?>($"ConnectionStrings:{configConnectionKey}", configConnectionValue),
      ]);
    }
    var cfg = cfgBuilder.Build();
    var shared = new StubSharedNotifyConnection();
    var effectiveInstanceId = instanceId ?? Guid.NewGuid();
    var instanceProvider = new ServiceInstanceProvider(effectiveInstanceId, "utest-service", "utest-host", processId: 1);
    var transport = new PostgresSignalTransport(
      Options.Create(opts), cfg, shared, instanceProvider,
      logger ?? NullLogger<PostgresSignalTransport>.Instance);
    return (transport, shared, effectiveInstanceId);
  }

  [Test]
  public async Task StartAsync_NullSink_ThrowsAsync() {
    var (transport, _, _) = _createTransport();
    await Assert.That(() => transport.StartAsync(null!)).ThrowsExactly<ArgumentNullException>();
  }

  [Test]
  public async Task StartAsync_SubscribesToBroadcastChannelOnSharedConnectionAsync() {
    var (transport, shared, _) = _createTransport();
    var sink = new CountingSink();

    await transport.StartAsync(sink);

    // At minimum the broadcast subscription is registered — instance-owned channel is asserted
    // by StartAsync_SubscribesToBothBroadcastAndInstanceOwnedChannelsAsync.
    await Assert.That(shared.All.Any(s => s.ChannelName == "wh_signal_broadcast")).IsTrue();
  }

  [Test]
  public async Task Broadcast_UnknownWireName_IsSilentlyIgnoredAsync() {
    var (transport, shared, _) = _createTransport();
    var sink = new CountingSink();
    await transport.StartAsync(sink);

    // Simulate a notify with a wire-name that isn't in the SignalTypeRegistry — must NOT throw
    // and must NOT deliver anything to the sink.
    shared.All.Single(s => s.ChannelName == "wh_signal_broadcast").OnNotification("utest-nonexistent-wire-name-xyz-9871");

    await Assert.That(sink.Received).IsEqualTo(0);
  }

  [Test]
  public async Task Broadcast_KnownWireName_DispatchesToSinkAsync() {
    const string wireName = "utest-broadcast-known-42871";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitBroadcastSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Broadcast,
        static (sink, ct) => sink.ReceiveAsync<UnitBroadcastSignal>(default, ct)),
    ]));

    var (transport, shared, _) = _createTransport();
    var sink = new CountingSink();
    await transport.StartAsync(sink);

    shared.All.Single(s => s.ChannelName == "wh_signal_broadcast").OnNotification(wireName);

    await Assert.That(sink.Received).IsEqualTo(1);
  }

  [Test]
  public async Task Broadcast_DispatchThrowsSync_IsSwallowedAsync() {
    const string wireName = "utest-broadcast-sync-throw-13521";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitBroadcastSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Broadcast,
        static (sink, ct) => sink.ReceiveAsync<UnitBroadcastSignal>(default, ct)),
    ]));

    var (transport, shared, _) = _createTransport();
    var sink = new CountingSink { ThrowOnReceive = true };
    await transport.StartAsync(sink);

    // The dispatch throws synchronously — the receive-loop callback must swallow the exception
    // and continue, because one bad signal must not poison the shared connection's WaitAsync loop.
    shared.All.Single(s => s.ChannelName == "wh_signal_broadcast").OnNotification(wireName);

    await Assert.That(sink.Received).IsEqualTo(1);
  }

  [Test]
  public async Task Broadcast_DispatchThrowsAsync_IsObservedOffLoopAsync() {
    const string wireName = "utest-broadcast-async-throw-98221";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitBroadcastSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Broadcast,
        static (sink, ct) => sink.ReceiveAsync<UnitBroadcastSignal>(default, ct)),
    ]));

    var (transport, shared, _) = _createTransport();
    var sink = new CountingSink { ThrowAsyncOnReceive = true };
    await transport.StartAsync(sink);

    shared.All.Single(s => s.ChannelName == "wh_signal_broadcast").OnNotification(wireName);

    // Give the observe continuation a chance to complete; the assertion is that Received
    // incremented and the enclosing test process did not crash.
    await Task.Yield();
    await Assert.That(sink.Received).IsEqualTo(1);
  }

  [Test]
  public async Task StartAsync_SubscribesToBothBroadcastAndInstanceOwnedChannelsAsync() {
    // Targeted receive: the transport must LISTEN on wh_signal_broadcast AND its instance's
    // per-owner channel so it picks up both broadcast signals and targeted signals routed to it
    // by notify_instance_owners on the producer side.
    var (transport, shared, instanceId) = _createTransport();

    await transport.StartAsync(new CountingSink());

    await Assert.That(shared.SubscribeCount).IsEqualTo(2 + PgSignalWire.Bindings.Count);
    await Assert.That(shared.All.Any(s => s.ChannelName == "wh_signal_broadcast")).IsTrue();
    await Assert.That(shared.All.Any(s => s.ChannelName == $"wh_work_i_{instanceId:D}")).IsTrue();
  }

  [Test]
  public async Task InstanceChannel_KnownWireName_DispatchesToSinkAsync() {
    const string wireName = "utest-targeted-known-77213";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitTargetedSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Targeted,
        static (sink, ct) => sink.ReceiveAsync<UnitTargetedSignal>(default, ct)),
    ]));

    var (transport, shared, instanceId) = _createTransport();
    var sink = new CountingSink();
    await transport.StartAsync(sink);

    var instanceSub = shared.All.Single(s => s.ChannelName == $"wh_work_i_{instanceId:D}");
    instanceSub.OnNotification(wireName);

    await Assert.That(sink.Received).IsEqualTo(1);
  }

  [Test]
  public async Task InstanceChannel_UnknownWireName_IsSilentlyIgnoredAsync() {
    var (transport, shared, instanceId) = _createTransport();
    var sink = new CountingSink();
    await transport.StartAsync(sink);

    var instanceSub = shared.All.Single(s => s.ChannelName == $"wh_work_i_{instanceId:D}");
    // Unknown wire-name on the instance channel must NOT throw and must NOT deliver.
    instanceSub.OnNotification("utest-targeted-unknown-11223");

    await Assert.That(sink.Received).IsEqualTo(0)
      .Because("a wire-name this host cannot map is not a signal — dispatching it would hand the "
             + "sink a payload no receptor asked for");
  }

  [Test]
  public async Task PublishAsync_TargetedSignal_InstanceTarget_NoConnectionString_NoThrowAsync() {
    // Register the targeted signal so PublishAsync exercises the Instance-target routing branch
    // rather than falling back to the unregistered-signal short-circuit.
    const string wireName = "utest-targeted-instance-no-conn-91101";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitTargetedSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Targeted,
        static (sink, ct) => sink.ReceiveAsync<UnitTargetedSignal>(default, ct)),
    ]));

    // No connection string configured -> transport must return silently, same as broadcast path.
    var logger = new CapturingSignalLogger();
    var (transport, _, _) = _createTransport(logger: logger);
    await transport.StartAsync(new CountingSink());

    await transport.PublishAsync(new UnitTargetedSignal(1), SignalTarget.Instance(Guid.NewGuid()));

    // Which branch swallowed the publish is the whole point of the registration above: an
    // unregistered-signal exit would exercise nothing about Instance-target routing, and nothing
    // in the call itself distinguishes the two.
    await Assert.That(logger.Messages.Any(m =>
      m.Contains("no connection string resolved", StringComparison.Ordinal))).IsTrue()
      .Because("the publish must stop at connection resolution, not at the registry gate that "
             + "fires before any target-kind branching");
  }

  [Test]
  public async Task PublishAsync_TargetedSignal_StreamsTarget_NoConnectionString_NoThrowAsync() {
    const string wireName = "utest-targeted-streams-no-conn-10032";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitTargetedSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Targeted,
        static (sink, ct) => sink.ReceiveAsync<UnitTargetedSignal>(default, ct)),
    ]));

    var logger = new CapturingSignalLogger();
    var (transport, _, _) = _createTransport(logger: logger);
    await transport.StartAsync(new CountingSink());

    await transport.PublishAsync(new UnitTargetedSignal(1), SignalTarget.Streams([Guid.NewGuid()]));

    await Assert.That(logger.Messages.Any(m =>
      m.Contains("no connection string resolved", StringComparison.Ordinal))).IsTrue()
      .Because("the publish must stop at connection resolution, not at the registry gate that "
             + "fires before any target-kind branching");
  }

  // Note: the unregistered-type gate is covered by PublishAsync_UnregisteredSignal_ReturnsWithoutThrowAsync
  // above. That gate fires before any target-kind branching, so no targeted-signal variant is needed.

  [Test]
  public async Task PublishAsync_NoConnectionString_ReturnsWithoutThrowAsync() {
    // Register the signal so this test exercises the *no-connection-string* branch specifically —
    // not the unregistered-signal-type branch that fires earlier.
    const string wireName = "utest-no-conn-string-33711";
    SignalTypeRegistry.Register(new FakeSource([
      new SignalTypeEntry(typeof(UnitBroadcastSignal), wireName,
        SignalDeliveryClass.BestEffort, SignalTargeting.Broadcast,
        static (sink, ct) => sink.ReceiveAsync<UnitBroadcastSignal>(default, ct)),
    ]));

    // Options has no direct string, config has no ConnectionStrings entry -> Resolution returns
    // null and PublishAsync must return silently (logs a Debug and moves on).
    var logger = new CapturingSignalLogger();
    var (transport, _, _) = _createTransport(logger: logger);
    await transport.StartAsync(new CountingSink());

    await transport.PublishAsync(new UnitBroadcastSignal(1), SignalTarget.Broadcast);

    // Returning quietly is only correct if it happened at connection resolution. Nothing in the
    // call itself separates that from the registry gate or the not-started gate, and an operator
    // chasing a dead doorbell needs the log to say which one swallowed the publish.
    await Assert.That(logger.Messages.Any(m =>
      m.Contains("no connection string resolved", StringComparison.Ordinal))).IsTrue()
      .Because("a publish that stops for want of a connection must say so, not report the signal "
             + "type as unregistered or the bus as unstarted");
  }

  [Test]
  public async Task PublishAsync_UnregisteredSignal_ReturnsWithoutThrowAsync() {
    // The unregistered signal type has no wire-name mapping -> PublishAsync must warn+return
    // instead of throwing. The connection string is deliberately unreachable: reaching OpenAsync
    // at all would fault the publish, so surviving the call is itself evidence the gate fired
    // before any connection was attempted.
    var logger = new CapturingSignalLogger();
    var (transport, _, _) = _createTransport(
      connectionString: "Host=fake;Database=fake;Username=fake;Password=fake", logger: logger);
    await transport.StartAsync(new CountingSink());

    await transport.PublishAsync(new UnitUnregisteredSignal(1), SignalTarget.Broadcast);

    await Assert.That(logger.Messages.Any(m =>
      m.Contains("not in the SignalTypeRegistry", StringComparison.Ordinal))).IsTrue()
      .Because("a signal that cannot be routed must name the missing registration — silence here "
             + "reads as a delivered publish and hides the discovery gap that caused it");
  }

  private sealed class FakeSource(IReadOnlyList<SignalTypeEntry> entries) : ISignalTypeSource {
    public IReadOnlyList<SignalTypeEntry> GetSignalTypes() => entries;
  }

  // ============================================================
  // #2046: the coordination channels are the bus's wire
  // ============================================================

  /// <summary>Records each signal the transport delivers, typed.</summary>
  private sealed class RecordingSink : ISignalSink {
    public List<object> Received { get; } = [];
    public bool Throw { get; set; }

    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Received.Add(signal!);
      return Throw ? ValueTask.FromException(new InvalidOperationException("boom-bound")) : ValueTask.CompletedTask;
    }
  }

  [Test]
  public async Task StartAsync_ListensOnEachCoordinationChannel_ByTheNameAnOlderReleaseUsesAsync() {
    // Rolling-deploy lock: an older instance LISTENs and its SQL NOTIFYs on these exact names. The bus owns them now,
    // but renaming one would split a mixed fleet in two.
    var (transport, shared, _) = _createTransport();

    await transport.StartAsync(new CountingSink());

    string[] legacy = ["wh_committed", "wh_role_released", "wh_partition_assignment", "wh_multi_stream_work"];
    // #2712: the operating state's channel is new (no older release listens on it), carried by the same wire; so are
    // #2714's lock channels (a released key, a parked waiter).
    // #2847: addressed delivery's retirement confirmation is new too, and so is #2980's erasure feed ring, and #3290's
    // run-request doorbell.
    string[] channels = [.. legacy, "wh_operating_state", "wh_lock_released", "wh_lock_waiters", "wh_addressed_retirement_confirmed",
      "wh_subject_erased", "wh_run_request"];
    await Assert.That(PgSignalWire.Bindings.Select(b => b.Channel)).IsEquivalentTo(channels);
    foreach (var channel in channels) {
      await Assert.That(shared.All.Count(s => s.ChannelName == channel)).IsEqualTo(1).Because($"{channel} is listened once");
    }
  }

  [Test]
  public async Task ACoordinationChannel_DeliversItsTypedSignal_WithThePayloadAsync() {
    var (transport, shared, _) = _createTransport();
    var sink = new RecordingSink();
    await transport.StartAsync(sink);

    shared.All.Single(s => s.ChannelName == "wh_role_released").OnNotification("whizbang:maintainer");
    shared.All.Single(s => s.ChannelName == "wh_partition_assignment").OnNotification("7:3");
    shared.All.Single(s => s.ChannelName == "wh_committed").OnNotification("");
    shared.All.Single(s => s.ChannelName == "wh_multi_stream_work").OnNotification(Guid.Empty.ToString());

    await Assert.That(sink.Received).IsEquivalentTo(new object[] {
      new RoleReleasedSignal("whizbang:maintainer"),
      new PartitionAssignmentPublishedSignal("7:3"),
      new RowsCommittedSignal(),
      new MultiStreamWorkSignal(),
    }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task ACoordinationChannel_WhoseSubscriberThrows_IsLoggedAndTheLoopContinuesAsync() {
    var logger = new CapturingSignalLogger();
    var (transport, shared, _) = _createTransport(logger: logger);
    var sink = new RecordingSink { Throw = true };
    await transport.StartAsync(sink);

    shared.All.Single(s => s.ChannelName == "wh_role_released").OnNotification("whizbang:maintainer");

    await Assert.That(sink.Received).Count().IsEqualTo(1);
    await Assert.That(logger.Messages.Any(m => m.Contains("role-released", StringComparison.Ordinal))).IsTrue()
      .Because("a failed dispatch names the signal that failed");
  }

  [Test]
  public async Task ACoordinationChannel_WhoseDispatchThrowsSynchronously_IsLoggedAndTheLoopContinuesAsync() {
    // The notification arrives on the shared connection's receive loop: a throw there would end the loop for every
    // channel, so it is logged and the next notification is still delivered.
    var logger = new CapturingSignalLogger();
    var (transport, shared, _) = _createTransport(logger: logger);
    var sink = new CountingSink { ThrowOnReceive = true };
    await transport.StartAsync(sink);
    var committed = shared.All.Single(s => s.ChannelName == "wh_committed");

    committed.OnNotification("");
    committed.OnNotification("");

    await Assert.That(sink.Received).IsEqualTo(2);
    await Assert.That(logger.Messages.Count(m => m.Contains("committed", StringComparison.Ordinal))).IsEqualTo(2);
  }

  [Test]
  public async Task TheWorkChannel_DeliversOrphanedWorkAndDeadLetters_AsSignalsAsync() {
    // The reap's orphan wake and the dead-letter trigger send these payloads on the instance channel.
    var (transport, shared, instanceId) = _createTransport();
    var sink = new RecordingSink();
    await transport.StartAsync(sink);
    var instanceSub = shared.All.Single(s => s.ChannelName == $"wh_work_i_{instanceId:D}");

    instanceSub.OnNotification("orphan");
    instanceSub.OnNotification("deadletter");

    await Assert.That(sink.Received).IsEquivalentTo(new object[] { new WorkOrphanedSignal(), new DeadLetterReadySignal() },
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task EveryPayloadSignal_HasAWireBindingAsync() {
    // A payload signal published with no binding would lose its payload on the wire; the binding is the only path.
    var payloadSignals = SignalTypeRegistry.GetAll()
      .Where(e => typeof(IPayloadSignal).IsAssignableFrom(e.SignalType))
      .Select(e => e.SignalType)
      .ToList();

    await Assert.That(payloadSignals).IsNotEmpty();
    foreach (var type in payloadSignals) {
      await Assert.That(PgSignalWire.ForType(type)).IsNotNull().Because($"{type.Name} carries a payload");
    }
  }

  // ============================================================
  // Publishing before the bus has started
  // ============================================================

  /// <summary>
  /// A publish that beats StartAsync says so, rather than claiming the signal is unregistered.
  /// </summary>
  /// <remarks>
  /// The routing maps are built in StartAsync, so a publish that arrives first has no map to
  /// consult. Reporting that as "not in the registry" was the misleading version of this message,
  /// and it hid a fleet-wide dead doorbell route for weeks — the log said the signal type was
  /// wrong when in fact the bus had never started. The distinction is the whole point of this
  /// branch.
  /// </remarks>
  [Test]
  public async Task PublishBeforeStart_ReportsTheStartOrderNotAMissingRegistrationAsync() {
    var logger = new CapturingSignalLogger();
    var (transport, _, _) = _createTransport(logger: logger);

    // No StartAsync: the routing map does not exist yet.
    await transport.PublishAsync(new ProbeSignal(), SignalTarget.Broadcast);

    await Assert.That(logger.Messages).IsNotEmpty();
    await Assert.That(logger.Messages.Any(m =>
      m.Contains("start", StringComparison.OrdinalIgnoreCase))).IsTrue()
      .Because("saying \"unregistered\" here sent people hunting a signal-type problem while the "
             + "real fault was that the bus had never started");
  }

  [Test]
  public async Task PublishBeforeStart_DoesNotThrowAsync() {
    // A doorbell that throws on a startup race would take down whatever was ringing it. Losing
    // one notify is survivable — every signal has a durable or polling backstop.
    // Surviving the call is the whole guarantee: the only other observable on this path is which
    // branch reported the skip, and PublishBeforeStart_ReportsTheStartOrderNotAMissingRegistrationAsync
    // above already pins that. Asserting it twice would restate, not strengthen.
    var (transport, _, _) = _createTransport();

    await transport.PublishAsync(new ProbeSignal(), SignalTarget.Broadcast);
  }

  private readonly record struct ProbeSignal : ISignal {
    public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;
    public static SignalTargeting Targeting => SignalTargeting.Broadcast;
  }

  /// <summary>Captures what the transport reported, at every level.</summary>
  private sealed class CapturingSignalLogger : ILogger<PostgresSignalTransport> {
    private readonly Lock _lock = new();
    private readonly List<string> _messages = [];
    public List<string> Messages { get { lock (_lock) { return [.. _messages]; } } }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      lock (_lock) { _messages.Add(formatter(state, exception)); }
    }
  }
}
