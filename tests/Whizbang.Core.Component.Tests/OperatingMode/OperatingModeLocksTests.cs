// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Locks;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Signals;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2714: the operating mode's locks. A held capability is a holding; a message that needs it parks on the key, and a
/// later message of its stream parks behind it with no database read for any other stream; a transition (and start)
/// releases the holdings whose capability no longer holds and re-dispatches what was handed off.
/// </summary>
/// <summary>
/// A receptor needing billing.email, so the generator records the capability in this assembly too: reconciliation opens
/// a holding for each capability a receptor here declares.
/// </summary>
[RequiresCapability("billing.email")]
internal sealed class SendsLockedEmail;

[Category("OperatingMode")]
public class OperatingModeLocksTests {
  private const string EMAIL = "billing.email";
  private static readonly Guid _instance = Guid.Parse("22222222-2222-4222-8222-222222222222");

  /// <summary>The lock tables in memory: records every call.</summary>
  internal sealed class FakeLockStore : ILockStore {
    private long _next = 100;
    public List<string> Calls { get; } = [];
    public Dictionary<string, long> Held { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<LockHolding> Holdings { get; } = [];
    public bool Parks { get; set; } = true;
    public Queue<IReadOnlyList<Guid>> Redispatches { get; } = new();
    public ParkedMessages Parked { get; set; } = ParkedMessages.None;
    public Exception? FailParked { get; set; }

    public Task<long> AcquireHoldAsync(string lockName, string scopeKey, string lockKey, LockHolderKind holderKind, Guid instanceId,
        CancellationToken cancellationToken) {
      Calls.Add($"acquire:{lockKey}");
      if (!Held.TryGetValue(lockKey, out var token)) {
        token = ++_next;
        Held[lockKey] = token;
      }
      return Task.FromResult(token);
    }

    public Task<bool> ReleaseAsync(long token, string reason, string actor, CancellationToken cancellationToken) {
      Calls.Add($"release:{token}:{reason}:{actor}");
      return Task.FromResult(true);
    }

    public Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken) {
      Calls.Add($"force:{token}:{reason}:{actor}");
      return Task.FromResult(true);
    }

    public Task<bool> ParkInboxMessageAsync(Guid messageId, string? lockName, string? lockKey, LockHolderKind? holdAs, Guid instanceId,
        CancellationToken cancellationToken) {
      Calls.Add($"park:{lockKey ?? "behind"}:{holdAs}");
      return Task.FromResult(Parks);
    }

    public Task<IReadOnlyList<Guid>> RedispatchParkedAsync(int maxRuns, CancellationToken cancellationToken) {
      Calls.Add("redispatch");
      return Task.FromResult(Redispatches.Count > 0 ? Redispatches.Dequeue() : (IReadOnlyList<Guid>)[]);
    }

    public Task<ParkedMessages> ParkedAsync(CancellationToken cancellationToken) {
      Calls.Add("parked");
      return FailParked is { } failure ? Task.FromException<ParkedMessages>(failure) : Task.FromResult(Parked);
    }

    public Task<IReadOnlyList<LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<LockHolding>>(Holdings);
  }

  /// <summary>A signal bus that keeps every handler it was subscribed with.</summary>
  private sealed class CapturingSignalBus : ISignalBus {
    public List<object> Handlers { get; } = [];

    public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
        where TSignal : ISignal => ValueTask.CompletedTask;

    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
      Handlers.Add(handler);
      return new Subscription();
    }

    public Func<TSignal, ValueTask> Of<TSignal>() => Handlers.OfType<Func<TSignal, ValueTask>>().Single();

    private sealed class Subscription : ISignalSubscription {
      public void Dispose() { }
    }
  }

  private static OperatingCapabilityDeclaration _declare(CapabilityOutcome isolated) {
    var services = new ServiceCollection();
    services.AddOperatingCapability(EMAIL, c => c.When(ISOLATED, isolated));
    return (OperatingCapabilityDeclaration)services.Single(d => d.ServiceType == typeof(OperatingCapabilityDeclaration)).ImplementationInstance!;
  }

  private static (OperatingModeLocks Locks, FakeLockStore Store, TestOptionsMonitor Options, OperatingStateEngine Engine) _build(
      string mode = ISOLATED, ISignalBus? bus = null, IMeterFactory? meters = null, TimeProvider? time = null, IOperatingStateStore? stateStore = null,
      EnvironmentFence? fence = null) {
    var options = TestOptionsMonitor.Of(mode, "env-a");
    var engine = Engines.Build(options, stateStore, fence, declarations: [_declare(CapabilityOutcome.Hold)]);
    var store = new FakeLockStore();
    var locks = new OperatingModeLocks(store, engine, () => _instance, () => bus, time ?? new FakeTimeProvider(DateTimeOffset.UnixEpoch),
      NullLogger<OperatingModeLocks>.Instance, meters);
    return (locks, store, options, engine);
  }

  /// <summary>A lock event sink that drops every event.</summary>
  private sealed class DiscardingLockEventSink : ILockEventSink {
    public ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }

  [Test]
  public async Task LockAdministration_AnOperatingModeHolding_IsReleasedThroughTheOperatingMode_WhenTheHostRunsOneAsync() {
    var (modeLocks, modeStore, _, _) = _build(NORMAL);
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var memory = new InMemoryNamedLockStore(time);
    var named = new NamedLocks(memory, new LockOptions(), time, () => _instance, () => null, new DiscardingLockEventSink(),
      NullLogger<NamedLocks>.Instance);
    var request = new LockRequest(new LockDefinition(OperatingModeLocks.CAPABILITY_LOCK, LockKind.Exclusive, 1), OperatingModeLocks.SCOPE, EMAIL,
      LockMode.Exclusive, 1, TimeSpan.FromMinutes(1));
    var held = (await memory.AcquireAsync(new LockAcquireCall([request], null, LockHolderKind.OperatingMode, _instance), CancellationToken.None))
      .Grants.Single().Token;

    var throughTheMode = await new LockAdministration(named, () => modeLocks).ForceReleaseAsync(held, "operator-1", "drill", CancellationToken.None);
    var stillHeld = (await memory.HoldingsAsync(LockFilter.All, CancellationToken.None)).Count;
    var withNoMode = await new LockAdministration(named, () => null).ForceReleaseAsync(held, "operator-1", "tidy", CancellationToken.None);

    await Assert.That(throughTheMode).IsTrue();
    await Assert.That(modeStore.Calls).Contains($"force:{held}:drill:operator-1");
    await Assert.That(stillHeld).IsEqualTo(1);
    await Assert.That(withNoMode).IsTrue();
    await Assert.That(await memory.HoldingsAsync(LockFilter.All, CancellationToken.None)).IsEmpty();
  }

  [Test]
  public async Task Park_HoldsTheCapabilitysKeyInTheParkItself_AndRemembersTheStreamAsync() {
    var (locks, store, _, _) = _build();
    var stream = Guid.NewGuid();

    var first = await locks.ParkAsync(Guid.NewGuid(), EMAIL, stream, CancellationToken.None);
    var second = await locks.ParkAsync(Guid.NewGuid(), EMAIL, null, CancellationToken.None);

    await Assert.That(first).IsTrue();
    await Assert.That(second).IsTrue();
    // Each park holds the key in the same statement when nobody does (a holding released behind the operating mode's
    // back is held again before the message waits), so no separate acquire is made and no token is remembered.
    await Assert.That(store.Calls).IsEquivalentTo(["park:billing.email:OperatingMode", "park:billing.email:OperatingMode"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(locks.HasParked(stream)).IsTrue();
    await Assert.That(locks.HasParked(Guid.NewGuid())).IsFalse();
    await Assert.That(locks.HasParked(null)).IsFalse();
    await Assert.That(async () => await locks.ParkAsync(Guid.NewGuid(), " ", stream, CancellationToken.None)).Throws<ArgumentException>();

    // A park the store refuses (the row is gone) remembers nothing.
    store.Parks = false;
    var other = Guid.NewGuid();
    await Assert.That(await locks.ParkAsync(Guid.NewGuid(), EMAIL, other, CancellationToken.None)).IsFalse();
    await Assert.That(locks.HasParked(other)).IsFalse();
  }

  [Test]
  public async Task ParkBehind_ReadsNothing_ForAStreamWithNothingParked_AndParksBehindOneThatHasAsync() {
    var (locks, store, _, _) = _build();
    var stream = Guid.NewGuid();

    await Assert.That(await locks.ParkBehindAsync(Guid.NewGuid(), stream, CancellationToken.None)).IsFalse();
    await Assert.That(await locks.ParkBehindAsync(Guid.NewGuid(), null, CancellationToken.None)).IsFalse();
    await Assert.That(store.Calls).IsEmpty();

    _ = await locks.ParkAsync(Guid.NewGuid(), EMAIL, stream, CancellationToken.None);
    var behind = await locks.ParkBehindAsync(Guid.NewGuid(), stream, CancellationToken.None);

    await Assert.That(behind).IsTrue();
    await Assert.That(store.Calls[^1]).IsEqualTo("park:behind:");
  }

  [Test]
  public async Task Reconcile_ReleasesWhatNoLongerHolds_KeepsWhatDoes_OpensWhatANewHoldNeeds_AndRedispatchesAsync() {
    var (locks, store, options, engine) = _build(mode: NORMAL);
    var reconciled = 0;
    locks.Reconciled += () => reconciled++;
    var at = DateTimeOffset.UnixEpoch;
    store.Holdings.Add(new LockHolding(7, OperatingModeLocks.CAPABILITY_LOCK, "", EMAIL, LockMode.Exclusive, LockHolderKind.OperatingMode, null, at, 2, at));
    store.Holdings.Add(new LockHolding(8, OperatingModeLocks.CAPABILITY_LOCK, "", "partners.gone", LockMode.Exclusive, LockHolderKind.OperatingMode, null, at, 1, at));
    store.Holdings.Add(new LockHolding(9, OperatingModeLocks.CAPABILITY_LOCK, "", "other", LockMode.Exclusive, LockHolderKind.Operation, null, at, 0, null));
    store.Redispatches.Enqueue([Guid.NewGuid(), Guid.NewGuid()]);
    store.Parked = new ParkedMessages(1, at, [Guid.NewGuid()]);

    // Normal: billing.email is Allow, so its holding is released; a capability nobody declares stays held.
    await locks.ApplyAsync(engine.Current, CancellationToken.None);

    await Assert.That(store.Calls).Contains("release:7:billing.email is Allow in operating mode Normal:operating-mode");
    await Assert.That(store.Calls.Any(c => c.StartsWith("release:8", StringComparison.Ordinal))).IsFalse();
    await Assert.That(store.Calls.Any(c => c.StartsWith("release:9", StringComparison.Ordinal))).IsFalse();
    await Assert.That(store.Calls.Count(c => c == "redispatch")).IsEqualTo(2);
    await Assert.That(locks.Parked.Messages).IsEqualTo(1);
    await Assert.That(reconciled).IsEqualTo(1);

    // Isolated: billing.email resolves to Hold, so its holding is opened when the database has none (as after a release
    // made behind the operating mode's back), and a held one is kept, not opened again.
    options.Set(new OperatingModeOptions { Mode = ISOLATED, EnvironmentId = "env-a" });
    store.Calls.Clear();
    store.Holdings.Clear();
    await locks.ReconcileAsync(engine.Current, CancellationToken.None);
    await Assert.That(store.Calls).Contains("acquire:" + EMAIL);
    store.Holdings.Add(new LockHolding(store.Held[EMAIL], OperatingModeLocks.CAPABILITY_LOCK, "", EMAIL, LockMode.Exclusive,
      LockHolderKind.OperatingMode, null, at, 0, null));
    store.Calls.Clear();
    await locks.ReconcileAsync(engine.Current, CancellationToken.None);
    await Assert.That(store.Calls.Any(c => c.StartsWith("acquire", StringComparison.Ordinal) || c.StartsWith("release", StringComparison.Ordinal))).IsFalse();
    await Assert.That(async () => await locks.ReconcileAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #2988: the holdings are in the datastore and are every instance's. An instance that cannot reach it leaves them alone,
  /// and reconciles them on the transition that reports it back.
  /// </summary>
  [Test]
  public async Task WhileTheDatastoreIsUnreachable_NothingIsReconciled_UntilItAnswersAgainAsync() {
    var (locks, store, _, engine) = _build(mode: NORMAL);
    var lost = await engine.ApplyDatastoreAsync(
      new DatastoreCondition(false, true, DatastoreFailureReasons.CONNECTION_REFUSED, DateTimeOffset.UnixEpoch), CancellationToken.None);

    await locks.ApplyAsync(lost, CancellationToken.None);
    await Assert.That(store.Calls).IsEmpty();
    await locks.ApplyAsync(await engine.ApplyDatastoreAsync(DatastoreCondition.Connected, CancellationToken.None), CancellationToken.None);

    await Assert.That(store.Calls).Contains("redispatch");
    await Assert.That(async () => await locks.ApplyAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ForceRelease_OfTheOperatingModesHolding_IsRefusedWhileItsCapabilityHolds_AndAnyOtherIsPassedOnAsync() {
    var (locks, store, options, engine) = _build();
    var at = DateTimeOffset.UnixEpoch;
    store.Holdings.Add(new LockHolding(7, OperatingModeLocks.CAPABILITY_LOCK, "", EMAIL, LockMode.Exclusive, LockHolderKind.OperatingMode, null, at, 1, at));
    store.Holdings.Add(new LockHolding(9, "orders.lock", "", "o-1", LockMode.Exclusive, LockHolderKind.Operation, null, at, 0, null));
    _ = await engine.EnsureResolvedAsync();

    // Isolated: billing.email holds, so releasing its holding by hand would return what it parked to be held again.
    var refusal = await Assert.That(async () => await locks.ForceReleaseAsync(7, "operator-1", "drill", CancellationToken.None))
      .Throws<InvalidOperationException>();
    await Assert.That(refusal!.Message).Contains("billing.email");
    await Assert.That(refusal.Message).Contains("change the operating mode");
    // Another kind's holding, and a token that is no holding at all, are the store's to answer.
    await Assert.That(await locks.ForceReleaseAsync(9, "operator-1", "stuck", CancellationToken.None)).IsTrue();
    await Assert.That(await locks.ForceReleaseAsync(404, "operator-1", "gone", CancellationToken.None)).IsTrue();
    await Assert.That(await locks.ListHoldingsAsync(null, CancellationToken.None)).Count().IsEqualTo(2);

    // Normal: billing.email no longer holds, so its holding may be released by hand.
    options.Set(new OperatingModeOptions { Mode = NORMAL, EnvironmentId = "env-a" });
    await Assert.That(await locks.ForceReleaseAsync(7, "operator-1", "tidy", CancellationToken.None)).IsTrue();
    await Assert.That(store.Calls.Where(c => c.StartsWith("force:", StringComparison.Ordinal))).IsEquivalentTo(
      ["force:9:stuck:operator-1", "force:404:gone:operator-1", "force:7:tidy:operator-1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Health_ReportsParkedMessagesAsPausedByDesign_AndTheGaugesCountThemAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddMinutes(10));
    var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var meters = services.GetRequiredService<IMeterFactory>();
    using var parkedGauge = new MetricCollector<long>(meters, OperatingStateEngine.METER_NAME, OperatingModeLocks.PARKED_GAUGE);
    using var ageGauge = new MetricCollector<double>(meters, OperatingStateEngine.METER_NAME, OperatingModeLocks.OLDEST_AGE_GAUGE);
    var (locks, store, _, _) = _build(meters: meters, time: time);

    var idle = await locks.ReportAsync(CancellationToken.None);
    await Assert.That(idle.State).IsEqualTo(ComponentState.Operational);
    await Assert.That(locks.OldestAge).IsEqualTo(TimeSpan.Zero);
    await Assert.That(locks.Component).IsEqualTo(OperatingModeLocks.COMPONENT_NAME);

    store.Parked = new ParkedMessages(3, DateTimeOffset.UnixEpoch, []);
    await locks.RefreshAsync(CancellationToken.None);
    var parked = await locks.ReportAsync(CancellationToken.None);
    parkedGauge.RecordObservableInstruments();
    ageGauge.RecordObservableInstruments();

    await Assert.That(parked.State).IsEqualTo(ComponentState.PausedByDesign);
    await Assert.That(parked.Detail).Contains("3 messages parked");
    await Assert.That(parkedGauge.LastMeasurement!.Value).IsEqualTo(3);
    await Assert.That(ageGauge.LastMeasurement!.Value).IsEqualTo(600);
  }

  [Test]
  public async Task Start_HearsParksAndReleases_AndReconcilesOnceTheStateIsResolvedAsync() {
    var bus = new CapturingSignalBus();
    var (locks, store, _, _) = _build(bus: bus);
    var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    locks.Reconciled += () => reconciled.TrySetResult();

    await locks.StartAsync(CancellationToken.None);
    await reconciled.Task;
    store.Calls.Clear();
    await bus.Of<LockReleasedSignal>()(new LockReleasedSignal("7"));
    await bus.Of<LockWaiterParkedSignal>()(new LockWaiterParkedSignal(""));

    // The fakes complete synchronously, so each signal's step has run.
    await Assert.That(store.Calls).IsEquivalentTo(["redispatch", "parked", "parked"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

    // A failing step is logged and does not reach the signal bus.
    store.FailParked = new InvalidOperationException("database down");
    await bus.Of<LockWaiterParkedSignal>()(new LockWaiterParkedSignal(""));
    await locks.StopAsync(CancellationToken.None);
    locks.Dispose();
  }

  /// <summary>A state store whose read fails until it is told to stop failing.</summary>
  private sealed class FailingStateStore : IOperatingStateStore {
    private readonly FakeOperatingStateStore _inner = new();
    public Exception? Fail { get; set; } = new InvalidOperationException("database down");
    public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<PersistedOperatingState?> ReadAsync(CancellationToken cancellationToken) {
      if (Fail is { } failure) {
        Failed.TrySetResult();
        return Task.FromException<PersistedOperatingState?>(failure);
      }
      return _inner.ReadAsync(cancellationToken);
    }

    public Task<PersistedOperatingState> WriteAsync(string mode, Guid requestId, string reason, string actor, Guid? bindingId,
        CancellationToken cancellationToken) => _inner.WriteAsync(mode, requestId, reason, actor, bindingId, cancellationToken);

    public Task RecordAsync(OperatingStateSource source, string fromMode, string toMode, string reason, string actor,
        CancellationToken cancellationToken) => _inner.RecordAsync(source, fromMode, toMode, reason, actor, cancellationToken);

    public Task<PersistedOperatingState?> WriteFleetAsync(Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange request, string mode,
        Guid? bindingId, CancellationToken cancellationToken) => _inner.WriteFleetAsync(request, mode, bindingId, cancellationToken);
  }

  [Test]
  public async Task Start_WaitsForTheResolutionThatFailedAtFirst_AndWithoutABusHearsNothingAsync() {
    var stateStore = new FailingStateStore();
    var (locks, store, _, engine) = _build(stateStore: stateStore);
    var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    locks.Reconciled += () => reconciled.TrySetResult();

    await locks.StartAsync(CancellationToken.None);
    await stateStore.Failed.Task;
    // The resolution the start asked for failed; nothing is reconciled until another resolves the state.
    await Assert.That(reconciled.Task.IsCompleted).IsFalse();
    stateStore.Fail = null;
    while (true) {
      try {
        _ = await engine.EnsureResolvedAsync();
        break;
      } catch (InvalidOperationException) {
        // The failed resolution was still the shared one; the next call starts a fresh one.
      }
    }
    await reconciled.Task;

    await Assert.That(store.Calls).Contains("redispatch");
    await locks.StopAsync(CancellationToken.None);
    locks.Dispose();
  }

  [Test]
  public async Task Signals_CarryTheirPayload_AndTheLocksRefuseMissingArgumentsAsync() {
    await Assert.That(LockReleasedSignal.FromPayload("7").Payload).IsEqualTo("7");
    await Assert.That(LockReleasedSignal.DeliveryClass).IsEqualTo(SignalDeliveryClass.Durable);
    await Assert.That(LockReleasedSignal.Targeting).IsEqualTo(SignalTargeting.Broadcast);
    await Assert.That(LockWaiterParkedSignal.FromPayload("s").Payload).IsEqualTo("s");
    await Assert.That(LockWaiterParkedSignal.DeliveryClass).IsEqualTo(SignalDeliveryClass.Durable);
    await Assert.That(LockWaiterParkedSignal.Targeting).IsEqualTo(SignalTargeting.Broadcast);
    await Assert.That(ParkedMessages.None.Messages).IsEqualTo(0);

    var (_, store, _, engine) = _build();
    var log = NullLogger<OperatingModeLocks>.Instance;
    static Guid id() => _instance;
    static ISignalBus? bus() => null;
    await Assert.That(() => new OperatingModeLocks(null!, engine, id, bus, new FakeTimeProvider(DateTimeOffset.UnixEpoch), log, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeLocks(store, null!, id, bus, new FakeTimeProvider(DateTimeOffset.UnixEpoch), log, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeLocks(store, engine, null!, bus, new FakeTimeProvider(DateTimeOffset.UnixEpoch), log, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeLocks(store, engine, id, null!, new FakeTimeProvider(DateTimeOffset.UnixEpoch), log, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeLocks(store, engine, id, bus, null!, log, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeLocks(store, engine, id, bus, new FakeTimeProvider(DateTimeOffset.UnixEpoch), null!, null)).Throws<ArgumentNullException>();
  }
}
