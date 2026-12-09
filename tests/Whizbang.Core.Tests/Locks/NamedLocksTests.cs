// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

/// <summary>
/// #1390: the explicit lock API: acquire, refuse with the refusal event, re-enter, wait (granted, timed out, canceled, a
/// deadlock's victim), the order and upgrade refusals, sessions, cancellation of waits, tenant scope, and the opt-in events.
/// Every wait moves only when the fake clock is advanced or a release wakes it.
/// </summary>
[Category("Locks")]
public sealed class NamedLocksTests {
  private static readonly LockAcquireOptions _wait = new() { OnContention = LockContention.Wait, WaitTimeout = TimeSpan.FromSeconds(10) };

  [Test]
  public async Task Acquire_GrantsTheKey_AndASecondOperationIsRefusedWithTheRefusalEventAsync() {
    var kit = new LockTestKit();
    var holder = (Guid)TrackedGuid.New();

    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", holder);
    var refused = await Assert.That(async () => await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New())).Throws<LockContendedException>();

    await Assert.That(grant.Reentered).IsFalse();
    await Assert.That(refused!.Refused.Code).IsEqualTo("lock-" + LockReasons.CONTENDED);
    await Assert.That(refused.Refused.Blockers).IsEquivalentTo([holder]);
    await Assert.That(refused.Refused.OnContention).IsEqualTo(LockContention.Reject);
    await Assert.That(refused.Refused.StreamId).IsEqualTo(LockEventStreams.For("test-exclusive", "", "k"));
    await Assert.That(refused.Refusal).IsSameReferenceAs(refused.Refused);
  }

  [Test]
  public async Task Acquire_BySameOperation_ReentersAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    var first = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", op);

    var again = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", op);

    await Assert.That(again.Token).IsEqualTo(first.Token);
    await Assert.That(again.Reentered).IsTrue();
    await Assert.That(await kit.Locks.IsHeldAsync(first.Token)).IsTrue();
  }

  [Test]
  public async Task Acquire_SeveralKeys_IsAllOrNothing_AndNamesAtLeastOneAsync() {
    var kit = new LockTestKit();
    _ = await kit.Locks.AcquireAsync<TestSlotsLock>("s", (Guid)TrackedGuid.New(), new LockAcquireOptions { Permits = 3 });
    var op = (Guid)TrackedGuid.New();

    await Assert.That(async () => await kit.Locks.AcquireAsync(
      [new LockUse(TestExclusiveLock.Definition, "k"), new LockUse(TestSlotsLock.Definition, "s")], op)).Throws<LockContendedException>();
    await Assert.That(async () => await kit.Locks.AcquireAsync([], op)).Throws<ArgumentException>();
    await Assert.That(await kit.Store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
  }

  [Test]
  public async Task Acquire_ALowerOrderAfterAHigherOne_AndAnUpgrade_AreProgrammingErrorsAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", op);
    _ = await kit.Locks.AcquireAsync<TestReadWriteLock>("r", op, new LockAcquireOptions { Mode = LockMode.Shared });

    var lower = await Assert.That(async () => await kit.Locks.AcquireAsync<TestLowLock>("l", op)).Throws<LockOrderViolationException>();
    var upgrade = await Assert.That(async () => await kit.Locks.AcquireAsync<TestReadWriteLock>("r", op)).Throws<LockOrderViolationException>();

    await Assert.That(lower!.Message).Contains("higher Order");
    await Assert.That(upgrade!.Message).Contains("shared");
  }

  [Test]
  public async Task Wait_IsGrantedWhenTheHolderReleases_AndTheGrantIsTheCallersOwnAsync() {
    var kit = new LockTestKit(new LockOptions { PublishWaitStarted = true, PublishAcquired = true, PublishReleased = true });
    var holder = (Guid)TrackedGuid.New();
    var waiter = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", holder);

    var waiting = kit.Locks.AcquireAsync<TestExclusiveLock>("k", waiter, _wait);
    var pendingBeforeRelease = waiting.IsCompleted;
    _ = await kit.Locks.ReleaseAsync<TestExclusiveLock>(holder);
    kit.Locks.WakeWaiters();
    var grant = await waiting;

    await Assert.That(pendingBeforeRelease).IsFalse();
    await Assert.That(grant.OperationId).IsEqualTo(waiter);
    await Assert.That(grant.Reentered).IsFalse();
    await Assert.That(kit.Sink.Of<LockWaitStarted>().Single().OperationId).IsEqualTo(waiter);
    await Assert.That(kit.Sink.Of<LockReleased>().Single().OperationId).IsEqualTo(holder);
    await Assert.That(kit.Sink.Of<LockAcquired>().Count).IsEqualTo(2);
  }

  [Test]
  public async Task Wait_IsWokenByTheReleaseSignal_FromAnyInstanceAsync() {
    var bus = new CapturingSignalBus();
    var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var store = new InMemoryNamedLockStore(time);
    var locks = new NamedLocks(store, new LockOptions(), time, static () => (Guid)TrackedGuid.New(), () => bus, new RecordingLockEventSink(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<NamedLocks>.Instance);
    var holder = (Guid)TrackedGuid.New();
    _ = await locks.AcquireAsync<TestExclusiveLock>("k", holder);

    var waiting = locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New(), _wait);
    var second = locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New(), _wait);
    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    await bus.ReleaseAsync();
    var grant = await waiting;

    await Assert.That(grant.Reentered).IsFalse();
    await Assert.That(bus.Subscriptions).IsEqualTo(1);
    _ = await locks.ReleaseOperationAsync(grant.OperationId!.Value);
    await bus.ReleaseAsync();
    await Assert.That((await second).Reentered).IsFalse();
  }

  /// <summary>A configured signal bus that hands the test the lock-released handler.</summary>
  private sealed class CapturingSignalBus : Whizbang.Core.Signals.ISignalBus {
    private Func<Whizbang.Core.Locks.LockReleasedSignal, ValueTask>? _released;

    public int Subscriptions { get; private set; }

    public ValueTask PublishAsync<TSignal>(TSignal signal, Whizbang.Core.Signals.SignalTarget target = default,
        CancellationToken cancellationToken = default) where TSignal : Whizbang.Core.Signals.ISignal => ValueTask.CompletedTask;

    public Whizbang.Core.Signals.ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : Whizbang.Core.Signals.ISignal {
      _released = (Func<Whizbang.Core.Locks.LockReleasedSignal, ValueTask>)(object)handler;
      Subscriptions++;
      return new Subscription();
    }

    public ValueTask ReleaseAsync() => _released!(new Whizbang.Core.Locks.LockReleasedSignal("1"));

    private sealed class Subscription : Whizbang.Core.Signals.ISignalSubscription {
      public void Dispose() {
        // Nothing to release: the test bus holds one handler.
      }
    }
  }

  [Test]
  public async Task Wait_PollsWhenNothingWakesIt_AndAFreeKeyIsGrantedAtOnceAsync() {
    var kit = new LockTestKit();
    var holder = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestWaitingLock>("k", holder);

    var waiting = kit.Locks.AcquireAsync<TestWaitingLock>("k", (Guid)TrackedGuid.New());
    _ = await kit.Store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    kit.Time.Advance(kit.Options.WaitPollInterval);
    var polled = await waiting;
    var free = await kit.Locks.AcquireAsync<TestWaitingLock>("free", (Guid)TrackedGuid.New());

    await Assert.That(polled.Reentered).IsFalse();
    await Assert.That(free.Reentered).IsFalse();
  }

  [Test]
  public async Task Wait_TimesOut_GivingUpItsPlace_WithReasonTimeoutAsync() {
    var kit = new LockTestKit();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());

    var waiting = kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New(), _wait with { WaitTimeout = TimeSpan.FromSeconds(1) });
    kit.Time.Advance(TimeSpan.FromSeconds(1));
    var timedOut = await Assert.That(async () => await waiting).Throws<LockContendedException>();

    await Assert.That(timedOut!.Refused.Code).IsEqualTo("lock-" + LockReasons.TIMEOUT);
    await Assert.That(await kit.Store.WaitersAsync(LockFilter.All, default)).IsEmpty();
  }

  [Test]
  public async Task Wait_Canceled_GivesUpItsPlace_AndThrowsCancellationAsync() {
    var kit = new LockTestKit();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    using var cts = new CancellationTokenSource();

    var waiting = kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New(), _wait, cts.Token);
    await cts.CancelAsync();

    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
    await Assert.That(await kit.Store.WaitersAsync(LockFilter.All, default)).IsEmpty();
  }

  [Test]
  public async Task Wait_RemovedBeforeItsDeadline_IsRefusedAsADeadlockVictimAsync() {
    var kit = new LockTestKit();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    var canceledOp = (Guid)TrackedGuid.New();

    var canceled = kit.Locks.AcquireAsync<TestExclusiveLock>("k", canceledOp, _wait);
    var removed = await kit.Locks.CancelWaitAsync(canceledOp);
    kit.Locks.WakeWaiters();

    await Assert.That(removed.Single().Reason).IsEqualTo(LockReasons.CANCELED);
    await Assert.That(async () => await canceled).Throws<LockDeadlockException>();
  }

  [Test]
  public async Task Wait_InADeadlock_TheYoungerOperationIsRefused_AndTheOtherIsGrantedAsync() {
    var kit = new LockTestKit();
    // Two locks of one Order: the order rule (a later step only takes a higher Order) cannot keep them out of a cycle.
    var first = new LockDefinition("deadlock-first", LockKind.Exclusive, 0, LockScope.Global);
    var second = new LockDefinition("deadlock-second", LockKind.Exclusive, 0, LockScope.Global);
    var older = (Guid)TrackedGuid.New();
    var younger = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync([new LockUse(first, "k")], older);
    _ = await kit.Locks.AcquireAsync([new LockUse(second, "k")], younger);
    var olderWaits = kit.Locks.AcquireAsync([new LockUse(second, "k")], older, _wait);

    var victim = await Assert.That(async () => await kit.Locks.AcquireAsync([new LockUse(first, "k")], younger, _wait)).Throws<LockDeadlockException>();
    kit.Locks.WakeWaiters();
    var granted = await olderWaits;

    await Assert.That(victim!.Refused.Code).IsEqualTo("lock-" + LockReasons.DEADLOCK);
    await Assert.That(granted.Single().OperationId).IsEqualTo(older);
    await Assert.That(kit.Sink.Of<LockDeadlockDetected>().Single().Victim).IsEqualTo(younger);
    await Assert.That(kit.Sink.Of<LockLost>().Single().Reason).IsEqualTo(LockReasons.DEADLOCK_VICTIM);
  }

  [Test]
  public async Task Wait_ForSeveralKeys_WaitsKeyByKey_AndGivesBackWhatItWaitedForWhenItFailsAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var kit = new LockTestKit(store: faulting);
    var holder = (Guid)TrackedGuid.New();
    var op = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", holder);
    _ = await kit.Locks.AcquireAsync<TestSlotsLock>("s", holder, new LockAcquireOptions { Permits = 3 });
    LockUse[] uses = [new(TestExclusiveLock.Definition, "k"), new(TestSlotsLock.Definition, "s", Weight: 3)];
    // #2999: the deadline passes as the wait for the second key is queued, on the waiter's own flow: the clock never moves
    // from the test's thread while the waiter runs, so where the wait stands when the deadline passes is fixed.
    faulting.BeforeEnqueue = () => {
      if (faulting.Waits.Count == 2) {
        kit.Time.Advance(TimeSpan.FromSeconds(5));
      }
      return Task.CompletedTask;
    };

    var waiting = kit.Locks.AcquireAsync(uses, op, _wait with { WaitTimeout = TimeSpan.FromSeconds(5) });
    _ = await kit.Store.ReleaseTokensAsync([.. (await kit.Store.HoldingsAsync(new LockFilter("test-exclusive"), default)).Select(h => h.Token)],
      LockReasons.RELEASED, "test", default);
    kit.Locks.WakeWaiters();

    await Assert.That(async () => await waiting).Throws<LockContendedException>();
    await Assert.That(await kit.Store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
    await Assert.That(faulting.Waits).IsEquivalentTo([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)])
      .Because("each key's wait was queued before the clock moved, with the whole of the time that remained");
  }

  // #2999: the time a wait asks the store for is what remains of its deadline when it is queued, and never less than one
  // millisecond. Both outcomes are taken by construction on the injected clock: the clock moves inside the store's answer
  // to the acquire, after the engine set the deadline and before it queues the wait, or not at all.
  [Test]
  public async Task Wait_QueuedBeforeItsDeadline_AsksTheStoreForTheTimeThatRemainsAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var kit = new LockTestKit(store: faulting);
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    faulting.OnAcquire = () => kit.Time.Advance(TimeSpan.FromSeconds(4));
    using var cts = new CancellationTokenSource();

    var waiting = kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New(), _wait, cts.Token);
    await cts.CancelAsync();

    await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
    await Assert.That(faulting.Waits).IsEquivalentTo([TimeSpan.FromSeconds(6)])
      .Because("the deadline was ten seconds out and four had passed when the wait was queued");
  }

  [Test]
  public async Task Wait_WhoseDeadlinePassedBeforeItIsQueued_AsksTheStoreForOneMillisecond_AndTimesOutAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var kit = new LockTestKit(store: faulting);
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    faulting.OnAcquire = () => kit.Time.Advance(TimeSpan.FromSeconds(11));

    var waiting = kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New(), _wait);

    var timedOut = await Assert.That(async () => await waiting).Throws<LockContendedException>();
    await Assert.That(faulting.Waits).IsEquivalentTo([TimeSpan.FromMilliseconds(1)])
      .Because("a store is never asked to wait no time or less: the deadline had passed, so it is asked for the floor");
    await Assert.That(timedOut!.Refused.Code).IsEqualTo("lock-" + LockReasons.TIMEOUT);
    await Assert.That(await faulting.WaitersAsync(LockFilter.All, default)).IsEmpty();
  }

  [Test]
  public async Task Wait_ForSeveralKeys_IsGrantedOnceEveryKeyIsFreeAsync() {
    var kit = new LockTestKit();
    var holder = (Guid)TrackedGuid.New();
    var op = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", holder);
    LockUse[] uses = [new(TestExclusiveLock.Definition, "k"), new(TestSlotsLock.Definition, "s")];

    var waiting = kit.Locks.AcquireAsync(uses, op, _wait);
    _ = await kit.Locks.ReleaseOperationAsync(holder);
    kit.Locks.WakeWaiters();
    var grants = await waiting;

    await Assert.That(grants.Count).IsEqualTo(2);
    await Assert.That(grants.All(g => !g.Reentered)).IsTrue();
  }

  [Test]
  public async Task Session_IsHeld_RenewedOnItsTimer_AndReleasedOnDisposeAsync() {
    var kit = new LockTestKit();

    var session = await kit.Locks.AcquireSessionAsync<TestSessionLock>("tenant-a");
    var other = await Assert.That(async () => await kit.Locks.AcquireSessionAsync<TestSessionLock>("tenant-a")).Throws<LockContendedException>();
    var before = (await kit.Store.HoldingsAsync(LockFilter.All, default)).Single().LeaseExpiresAt;
    kit.Time.Advance(TimeSpan.FromSeconds(10));
    var after = (await kit.Store.HoldingsAsync(LockFilter.All, default)).Single().LeaseExpiresAt;
    await session.DisposeAsync();
    await session.DisposeAsync();

    await Assert.That(other).IsNotNull();
    await Assert.That(session.LockName).IsEqualTo("test-session");
    await Assert.That(session.Key).IsEqualTo("tenant-a");
    await Assert.That(after).IsGreaterThan(before);
    await Assert.That(await kit.Store.HoldingsAsync(LockFilter.All, default)).IsEmpty();
  }

  [Test]
  public async Task Session_ARefusedRenewal_FiresLostAsync() {
    var kit = new LockTestKit();
    var session = await kit.Locks.AcquireSessionAsync<TestSessionLock>("k");
    _ = await kit.Store.ReleaseTokensAsync([session.Token], LockReasons.FORCED, "test", default);

    kit.Time.Advance(TimeSpan.FromSeconds(10));

    await Assert.That(session.Lost.IsCancellationRequested).IsTrue();
    await session.DisposeAsync();
  }

  [Test]
  public async Task Session_FailingRenewals_KeepTrying_UntilTheLocalDeadline_ThenLostFiresAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var kit = new LockTestKit(store: faulting);
    var session = await kit.Locks.AcquireSessionAsync<TestSessionLock>("k");
    faulting.FailRenew = true;

    kit.Time.Advance(TimeSpan.FromSeconds(10));
    var afterOneFailure = session.Lost.IsCancellationRequested;
    kit.Time.Advance(TimeSpan.FromSeconds(10));
    kit.Time.Advance(TimeSpan.FromSeconds(10));

    await Assert.That(afterOneFailure).IsFalse();
    await Assert.That(session.Lost.IsCancellationRequested).IsTrue();
    await session.DisposeAsync();
  }

  [Test]
  public async Task Session_WaitsLikeAnyOtherUse_AndItsGrantIsItsOwnTokenAsync() {
    var kit = new LockTestKit();
    var first = await kit.Locks.AcquireSessionAsync<TestSessionLock>("k");

    var waiting = kit.Locks.AcquireSessionAsync<TestSessionLock>("k", _wait);
    await first.DisposeAsync();
    kit.Locks.WakeWaiters();
    var second = await waiting;

    await Assert.That(second.Token).IsGreaterThan(first.Token);
    await second.DisposeAsync();
  }

  [Test]
  public async Task CancelWait_RefusesEachWait_AndPublishesItsRefusalAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());
    _ = await kit.Store.EnqueueAsync(new LockWaitCall(new LockRequest(TestExclusiveLock.Definition, "", "k", LockMode.Exclusive, 1,
      TimeSpan.FromMinutes(1)), op, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)), default);

    var canceled = await kit.Locks.CancelWaitAsync(op);

    await Assert.That(canceled.Count).IsEqualTo(1);
    await Assert.That(kit.Sink.Of<LockRequestRefused>().Single().Code).IsEqualTo("lock-" + LockReasons.CANCELED);
  }

  [Test]
  public async Task ScopeKey_IsEmptyForAGlobalLock_TheTenantOtherwise_AndFailsClosedWithoutOneAsync() {
    await Assert.That(NamedLocks.ScopeKeyFor(TestExclusiveLock.Definition)).IsEqualTo("");
    await Assert.That(() => NamedLocks.ScopeKeyFor(TestTenantLock.Definition)).Throws<InvalidOperationException>();
    ScopeContextAccessor.CurrentContext = new TenantScope("tenant-7");
    try {
      await Assert.That(NamedLocks.ScopeKeyFor(TestTenantLock.Definition)).IsEqualTo("tenant-7");
    } finally {
      ScopeContextAccessor.CurrentContext = null;
    }
  }

  [Test]
  public async Task Events_AFailingSink_IsLogged_NeverThrownAsync() {
    var kit = new LockTestKit(new LockOptions { PublishAcquired = true });
    kit.Sink.Fail = true;

    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", (Guid)TrackedGuid.New());

    await Assert.That(grant.Reentered).IsFalse();
  }

  [Test]
  public async Task Events_Vacancies_PublishExpiredAndLost_ButNotARenewalAsync() {
    var kit = new LockTestKit();

    await kit.Locks.PublishVacanciesAsync([
      new LockVacancy(1, "a", "", "k", null, LockHolderKind.Operation, LockReasons.EXPIRED),
      new LockVacancy(2, "a", "", "k", null, LockHolderKind.Session, LockReasons.HOLDER_DEAD),
      new LockVacancy(3, "a", "", "k", null, LockHolderKind.Operation, LockReasons.RENEWED)], default);

    await Assert.That(kit.Sink.Of<LockExpired>().Single().Token).IsEqualTo(1);
    await Assert.That(kit.Sink.Of<LockLost>().Select(l => l.Token)).IsEquivalentTo([1L, 2L]);
  }

  [Test]
  public async Task Events_ADeadlockWithNothingReleased_StillNamesItsVictimAsync() {
    var kit = new LockTestKit();
    var victim = (Guid)TrackedGuid.New();

    await kit.Locks.PublishDeadlockAsync(new LockDeadlock([victim], victim, [], []), default);
    await kit.Locks.PublishRefusedWaitsAsync([new LockRefusedWait(1, "a", "", "k", victim, (Guid)TrackedGuid.New(), "Cmd", Parked: true, LockReasons.TIMEOUT),
      new LockRefusedWait(2, "a", "", "k", victim, null, null, Parked: false, LockReasons.TIMEOUT)], default);

    await Assert.That(kit.Sink.Of<LockDeadlockDetected>().Single().StreamId).IsEqualTo(Guid.Empty);
    await Assert.That(kit.Sink.Of<LockRequestRefused>().Single().Code).IsEqualTo("lock-" + LockReasons.TIMEOUT);
  }

  [Test]
  public async Task Events_ADeadlockIsPublishedOnTheKeyItReleased_OrElseOnTheKeyOfAWaitItRefusedAsync() {
    var kit = new LockTestKit();
    var victim = (Guid)TrackedGuid.New();

    await kit.Locks.PublishDeadlockAsync(new LockDeadlock([victim], victim,
      [new LockVacancy(1, "a", "", "released", victim, LockHolderKind.Operation, LockReasons.DEADLOCK_VICTIM)], []), default);
    await kit.Locks.PublishDeadlockAsync(new LockDeadlock([victim], victim, [],
      [new LockRefusedWait(2, "b", "", "refused", victim, null, null, Parked: false, LockReasons.DEADLOCK)]), default);

    var detected = kit.Sink.Of<LockDeadlockDetected>();
    await Assert.That(detected.Select(d => d.Key)).IsEquivalentTo(["released", "refused"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(detected[0].StreamId).IsEqualTo(LockEventStreams.For("a", "", "released"));
  }

  [Test]
  public async Task Acquire_AContentionThatNamesNoBlocker_IsRefusedOnTheFirstKeyAsked_AndPublishesNothingAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch))) {
      ContendWithoutBlockers = true,
    };
    var kit = new LockTestKit(store: faulting);

    var refused = await Assert.That(async () => await kit.Locks.AcquireAsync(
        [new LockUse(TestExclusiveLock.Definition, "first"), new LockUse(TestSlotsLock.Definition, "second")], (Guid)TrackedGuid.New()))
      .Throws<LockContendedException>();

    await Assert.That(refused!.Refused.Key).IsEqualTo("first");
    await Assert.That(refused.Refused.Blockers).IsEmpty();
  }

  [Test]
  public async Task Wait_AKeyFreedBetweenTheRefusalAndTheEnqueue_IsGrantedByTheEnqueueItselfAsync() {
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var kit = new LockTestKit(store: faulting);
    var holder = (Guid)TrackedGuid.New();
    var waiter = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", holder);
    faulting.BeforeEnqueue = async () => {
      faulting.BeforeEnqueue = null;
      _ = await kit.Store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    };

    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", waiter, _wait);

    await Assert.That(grant.OperationId).IsEqualTo(waiter);
    await Assert.That(grant.Reentered).IsFalse();
    await Assert.That(await kit.Store.WaitersAsync(LockFilter.All, default)).IsEmpty();
    await Assert.That((await kit.Store.HoldingsAsync(new LockFilter(Key: "k"), default)).Single().OperationId).IsEqualTo(waiter);
  }

  [Test]
  public async Task Session_ATickWhileAnotherRenews_AfterTheLoss_OrAfterDisposal_DoesNothingAsync() {
    var time = new ManualTimerTimeProvider();
    var faulting = new FaultingLockStore(new InMemoryNamedLockStore(time));
    var locks = new NamedLocks(faulting, new LockOptions(), time, () => Guid.Empty, () => null, new RecordingLockEventSink(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<NamedLocks>.Instance);
    var session = await locks.AcquireSessionAsync<TestSessionLock>("k");
    var timer = time.Timers.Single();

    faulting.OnRenew = () => {
      faulting.OnRenew = null;
      timer.Fire();
    };
    timer.Fire();
    var renewalsWhileBusy = faulting.Renewals;
    _ = await faulting.ReleaseTokensAsync([session.Token], LockReasons.FORCED, "test", default);
    timer.Fire();
    var lost = session.Lost.IsCancellationRequested;
    timer.Fire();
    var renewalsAfterLoss = faulting.Renewals;
    await session.DisposeAsync();
    timer.Fire();

    await Assert.That(renewalsWhileBusy).IsEqualTo(1);
    await Assert.That(lost).IsTrue();
    await Assert.That(renewalsAfterLoss).IsEqualTo(2);
    await Assert.That(faulting.Renewals).IsEqualTo(2);
  }
}
