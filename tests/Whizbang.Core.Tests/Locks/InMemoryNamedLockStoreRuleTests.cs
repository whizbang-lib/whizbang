// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Priority;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

/// <summary>
/// #1390: the in-memory engine's rules where holders and waiters of different kinds meet on one key: a session (no
/// operation), the operating mode, an operation's own holding, a granted waiter not yet picked up, and a parked command.
/// Each test names the rule of migration 882 it holds the in-memory store to.
/// </summary>
[Category("Locks")]
public sealed class InMemoryNamedLockStoreRuleTests {
  private static readonly LockDefinition _exclusive = new("mem-exclusive", LockKind.Exclusive, 10, LockScope.Global);
  private static readonly LockDefinition _slots = new("mem-slots", LockKind.Semaphore, 30, LockScope.Global, Permits: 3);
  private static readonly LockDefinition _high = new("mem-high", LockKind.Exclusive, 50, LockScope.Global);

  private static (InMemoryNamedLockStore Store, FakeTimeProvider Time) _create() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    return (new InMemoryNamedLockStore(time) { CanPark = true }, time);
  }

  private static LockRequest _request(LockDefinition definition, string key, int weight = 1, TimeSpan? lease = null) =>
    new(definition, "", key, LockMode.Exclusive, weight, lease ?? TimeSpan.FromMinutes(1));

  private static LockAcquireCall _acquire(LockRequest request, Guid? operationId, LockHolderKind kind = LockHolderKind.Operation) =>
    new([request], operationId, kind, null);

  private static LockWaitCall _wait(LockRequest request, Guid? operationId) =>
    new(request, operationId, operationId is null ? LockHolderKind.Session : LockHolderKind.Operation, null, WorkBucket.Standard, null,
      TimeSpan.FromMinutes(1));

  private static async Task<long> _holdAsync(InMemoryNamedLockStore store, LockRequest request, Guid? operationId,
      LockHolderKind kind = LockHolderKind.Operation) {
    var result = await store.AcquireAsync(_acquire(request, operationId, kind), default);
    return result.Grants.Single().Token;
  }

  [Test]
  public async Task Acquire_JudgesEachHoldingByItsOperation_ASessionHasNoneAndBlocksEveryoneAsync() {
    var (store, _) = _create();
    var a = (Guid)TrackedGuid.New();
    var b = (Guid)TrackedGuid.New();
    _ = await _holdAsync(store, _request(_high, "h"), a);
    var session = await _holdAsync(store, _request(_exclusive, "e"), null, LockHolderKind.Session);

    var operationBehindSession = await store.AcquireAsync(_acquire(_request(_exclusive, "e"), b), default);
    var sessionBehindOperation = await store.AcquireAsync(_acquire(_request(_high, "h"), null, LockHolderKind.Session), default);
    var lowerAfterHigher = await store.AcquireAsync(_acquire(_request(_exclusive, "e2"), a), default);
    var lowerFirst = await store.AcquireAsync(_acquire(_request(_slots, "s"), b), default);
    var higherAfterLower = await store.AcquireAsync(_acquire(_request(_high, "h2"), b), default);

    await Assert.That(operationBehindSession.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(operationBehindSession.Blockers.Single().Token).IsEqualTo(session);
    await Assert.That(sessionBehindOperation.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(sessionBehindOperation.Blockers.Single().OperationId).IsEqualTo(a);
    await Assert.That(lowerAfterHigher.Outcome).IsEqualTo(LockAcquireOutcome.OrderViolation);
    await Assert.That(lowerFirst.IsGranted).IsTrue();
    await Assert.That(higherAfterLower.IsGranted).IsTrue();
  }

  [Test]
  public async Task Holdings_AndWaiters_MatchEveryPartOfTheFilterAsync() {
    var (store, _) = _create();
    var a = (Guid)TrackedGuid.New();
    _ = await _holdAsync(store, _request(_exclusive, "x"), a);
    _ = await _holdAsync(store, _request(_slots, "y"), (Guid)TrackedGuid.New());
    _ = await _holdAsync(store, _request(_high, "z"), null, LockHolderKind.Session);

    async Task<int> Count(LockFilter filter) => (await store.HoldingsAsync(filter, default)).Count;

    await Assert.That(await Count(new LockFilter("mem-exclusive"))).IsEqualTo(1);
    await Assert.That(await Count(new LockFilter(ScopeKey: ""))).IsEqualTo(3);
    await Assert.That(await Count(new LockFilter(ScopeKey: "tenant-other"))).IsEqualTo(0);
    await Assert.That(await Count(new LockFilter(Key: "y"))).IsEqualTo(1);
    await Assert.That(await Count(new LockFilter(OperationId: a))).IsEqualTo(1);
    await Assert.That(await Count(new LockFilter("mem-exclusive", "", "x", a))).IsEqualTo(1);
    await Assert.That(await Count(new LockFilter("mem-exclusive", "", "y", a))).IsEqualTo(0);
    await Assert.That((await store.WaitersAsync(new LockFilter(ScopeKey: "tenant-other"), default)).Count).IsEqualTo(0);
  }

  [Test]
  public async Task ReleaseOperation_ReleasesOnlyItsOwnHoldings_OfTheNamedLockAsync() {
    var (store, _) = _create();
    var a = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    _ = await _holdAsync(store, _request(_exclusive, "x"), a);
    var slot = await _holdAsync(store, _request(_slots, "y"), a);
    _ = await _holdAsync(store, _request(_slots, "y"), other);
    _ = await _holdAsync(store, _request(_high, "session"), null, LockHolderKind.Session);

    var released = await store.ReleaseOperationAsync(a, "mem-slots", LockReasons.RELEASED, "test", default);

    await Assert.That(released.Select(v => v.Token)).IsEquivalentTo([slot]);
    await Assert.That((await store.HoldingsAsync(LockFilter.All, default)).Count).IsEqualTo(3);
  }

  [Test]
  public async Task RenewOperation_RenewsItsLiveHoldings_NotOneThatLapsed_NorTheOperatingModesAsync() {
    var (store, time) = _create();
    var a = (Guid)TrackedGuid.New();
    _ = await _holdAsync(store, _request(_exclusive, "short", lease: TimeSpan.FromMinutes(1)), a);
    _ = await _holdAsync(store, _request(_exclusive, "long", lease: TimeSpan.FromMinutes(10)), a);
    _ = await _holdAsync(store, _request(_exclusive, "mode"), a, LockHolderKind.OperatingMode);
    _ = await _holdAsync(store, _request(_exclusive, "other", lease: TimeSpan.FromMinutes(10)), (Guid)TrackedGuid.New());
    _ = await _holdAsync(store, _request(_exclusive, "session", lease: TimeSpan.FromMinutes(10)), null, LockHolderKind.Session);
    time.Advance(TimeSpan.FromMinutes(2));

    var renewed = await store.RenewOperationAsync(a, default);

    await Assert.That(renewed).IsEqualTo(1);
  }

  [Test]
  public async Task Pickup_OfAGrantWhoseHoldingIsAlreadyGone_IsGrantedWithNoLeaseAsync() {
    var (store, _) = _create();
    var granted = await store.EnqueueAsync(_wait(_request(_exclusive, "free"), (Guid)TrackedGuid.New()), default);
    _ = await store.ReleaseTokensAsync([granted.GrantedToken!.Value], LockReasons.FORCED, "test", default);

    var pickup = await store.PickupAsync(granted.RequestSeq!.Value, default);

    await Assert.That(pickup.State).IsEqualTo(LockPickupState.Granted);
    await Assert.That(pickup.Token).IsEqualTo(granted.GrantedToken);
    await Assert.That(pickup.LeaseExpiresAt).IsNull();
  }

  [Test]
  public async Task CancelWaits_CancelsTheOperationsWaits_ButNotOneAlreadyGrantedAsync() {
    var (store, _) = _create();
    var op = (Guid)TrackedGuid.New();
    _ = await _holdAsync(store, _request(_exclusive, "held"), (Guid)TrackedGuid.New());
    var granted = await store.EnqueueAsync(_wait(_request(_exclusive, "free"), op), default);
    var waiting = await store.EnqueueAsync(_wait(_request(_exclusive, "held"), op), default);
    _ = await store.EnqueueAsync(_wait(_request(_exclusive, "held"), null), default);

    var canceled = await store.CancelWaitsAsync(op, default);

    await Assert.That(granted.GrantedToken.HasValue).IsTrue();
    await Assert.That(canceled.Select(w => w.RequestSeq)).IsEquivalentTo([waiting.RequestSeq!.Value]);
  }

  [Test]
  public async Task Reap_LeavesTheOperatingMode_AParkedWait_AndAHandOffStillInItsPickupWindowAsync() {
    var (store, time) = _create();
    var mode = await _holdAsync(store, _request(_exclusive, "mode", lease: TimeSpan.FromSeconds(1)), null, LockHolderKind.OperatingMode);
    _ = await _holdAsync(store, _request(_exclusive, "held", lease: TimeSpan.FromMinutes(10)), (Guid)TrackedGuid.New());
    _ = await store.EnqueueAsync(_wait(_request(_exclusive, "held"), (Guid)TrackedGuid.New()), default);
    var parked = await store.ParkAsync((Guid)TrackedGuid.New(), _wait(_request(_exclusive, "held"), (Guid)TrackedGuid.New()), default);
    var lapsed = await store.EnqueueAsync(_wait(_request(_exclusive, "first", lease: TimeSpan.FromMinutes(10)), (Guid)TrackedGuid.New()), default);
    time.Advance(TimeSpan.FromSeconds(40));
    var fresh = await store.EnqueueAsync(_wait(_request(_exclusive, "second", lease: TimeSpan.FromMinutes(10)), (Guid)TrackedGuid.New()), default);

    var reaped = await store.ReapAsync(10, TimeSpan.FromSeconds(30), default);

    await Assert.That(reaped.Holdings.Select(v => (v.Token, v.Reason))).IsEquivalentTo([(lapsed.GrantedToken!.Value, LockReasons.STUCK_WAITER)]);
    await Assert.That(reaped.Waits).IsEmpty();
    await Assert.That(await store.IsHeldAsync(mode, default)).IsTrue();
    await Assert.That(await store.IsHeldAsync(fresh.GrantedToken!.Value, default)).IsTrue();
    await Assert.That((await store.WaitersAsync(LockFilter.All, default)).Select(w => w.RequestSeq)).Contains(parked.RequestSeq!.Value);
  }

  [Test]
  public async Task Purge_ForgetsOnlyAKeyWithNoHoldingAndNoWaiterAsync() {
    var (store, _) = _create();
    _ = await _holdAsync(store, _request(_exclusive, "held"), (Guid)TrackedGuid.New());
    _ = store.EnqueueUnchecked(_wait(_request(_exclusive, "waited"), (Guid)TrackedGuid.New()));
    _ = store.EnqueueUnchecked(_wait(_request(_slots, "idle"), (Guid)TrackedGuid.New()));
    _ = store.EnqueueUnchecked(_wait(new LockRequest(_exclusive with { Scope = LockScope.Tenant }, "tenant-a", "idle", LockMode.Exclusive, 1,
      TimeSpan.FromMinutes(1)), (Guid)TrackedGuid.New()));
    var idle = await _holdAsync(store, _request(_exclusive, "idle"), (Guid)TrackedGuid.New());
    _ = await store.ReleaseTokensAsync([idle], LockReasons.RELEASED, "test", default);

    var purged = await store.PurgeAsync(TimeSpan.FromDays(1), 100, default);
    var again = await store.PurgeAsync(TimeSpan.FromDays(1), 100, default);

    await Assert.That(purged).IsEqualTo(1);
    await Assert.That(again).IsEqualTo(0);
  }

  [Test]
  public async Task Failover_SuspectsOnlyTheHoldingsGrantedInItsWindow_NeverTheOperatingModesAsync() {
    var (store, time) = _create();
    _ = await store.CheckFailoverAsync("timeline-1", TimeSpan.FromMinutes(1), 0, default);
    _ = await _holdAsync(store, _request(_exclusive, "old", lease: TimeSpan.FromHours(1)), (Guid)TrackedGuid.New());
    time.Advance(TimeSpan.FromMinutes(10));
    _ = await _holdAsync(store, _request(_exclusive, "mode"), null, LockHolderKind.OperatingMode);
    var recent = await _holdAsync(store, _request(_exclusive, "recent"), (Guid)TrackedGuid.New());

    var result = await store.CheckFailoverAsync("timeline-2", TimeSpan.FromMinutes(1), 0, default);

    await Assert.That(result.FailedOver).IsTrue();
    await Assert.That(result.Suspects.Select(s => s.Token)).IsEquivalentTo([recent]);
  }

  [Test]
  public async Task DefinitionDrift_NamesAKindOrAPermitCountThatChanged_AndNothingElseAsync() {
    var (store, _) = _create();
    _ = await _holdAsync(store, _request(_slots, "s"), (Guid)TrackedGuid.New());
    _ = await _holdAsync(store, _request(_exclusive, "e"), (Guid)TrackedGuid.New());
    _ = await _holdAsync(store, _request(_high, "h"), (Guid)TrackedGuid.New());

    var drift = await store.DefinitionDriftAsync(
      [_slots with { Permits = 4 }, _exclusive with { Kind = LockKind.ReadWrite }, _high], default);

    await Assert.That(drift.Select(d => (d.LockName, d.StoredKind, d.StoredPermits))).IsEquivalentTo(
      [("mem-exclusive", LockKind.Exclusive, 1), ("mem-slots", LockKind.Semaphore, 3)]);
  }

  [Test]
  public async Task Enqueue_AWaiterIsGrantedItsOperationsOwnHolding_ElseANewOne_WhereItFitsAsync() {
    var (store, _) = _create();
    var a = (Guid)TrackedGuid.New();
    var own = await _holdAsync(store, _request(_slots, "s"), a);

    var reentered = await store.EnqueueAsync(_wait(_request(_slots, "s"), a), default);
    var session = await store.EnqueueAsync(_wait(_request(_slots, "s"), null), default);
    var other = await store.EnqueueAsync(_wait(_request(_slots, "s"), (Guid)TrackedGuid.New()), default);

    await Assert.That(reentered.GrantedToken).IsEqualTo(own);
    await Assert.That(session.GrantedToken.HasValue).IsTrue();
    await Assert.That(session.GrantedToken).IsNotEqualTo(own);
    await Assert.That(other.GrantedToken.HasValue).IsTrue();
    await Assert.That((await store.HoldingsAsync(LockFilter.All, default)).Count).IsEqualTo(3);
  }

  [Test]
  public async Task Enqueue_AWaitBehindASessionAndItsOwnHolding_WaitsForNoOperation_SoItIsNoDeadlockAsync() {
    var (store, _) = _create();
    var waiter = (Guid)TrackedGuid.New();
    var definition = _slots with { Permits = 2 };
    _ = await _holdAsync(store, _request(definition, "c"), null, LockHolderKind.Session);
    _ = await _holdAsync(store, _request(definition, "c"), waiter);

    var waits = await store.EnqueueAsync(_wait(_request(definition, "c", weight: 2), waiter), default);

    await Assert.That(waits.Deadlock).IsNull();
    await Assert.That(waits.RequestSeq.HasValue).IsTrue();
    await Assert.That(waits.GrantedToken).IsNull();
  }

  [Test]
  public async Task Deadlock_TheVictimKeepsItsGrantedHandOff_AndEveryHoldingNoCycleMemberWaitsForAsync() {
    var (store, _) = _create();
    var older = (Guid)TrackedGuid.New();
    var victim = (Guid)TrackedGuid.New();
    _ = await _holdAsync(store, _request(_exclusive, "a"), older);
    var victimsB = await _holdAsync(store, _request(_exclusive, "b"), victim);
    _ = await _holdAsync(store, _request(_high, "session"), null, LockHolderKind.Session);
    var handOff = await store.EnqueueAsync(_wait(_request(_exclusive, "free"), victim), default);
    _ = store.EnqueueUnchecked(_wait(_request(_exclusive, "free"), null));
    _ = store.EnqueueUnchecked(_wait(_request(_exclusive, "free"), (Guid)TrackedGuid.New()));
    _ = store.EnqueueUnchecked(_wait(_request(_exclusive, "a"), victim));

    var closing = await store.EnqueueAsync(_wait(_request(_exclusive, "b"), older), default);

    var deadlock = closing.Deadlock!;
    await Assert.That(deadlock.Victim).IsEqualTo(victim);
    await Assert.That(deadlock.Released.Select(v => v.Token)).IsEquivalentTo([victimsB]);
    await Assert.That(deadlock.RefusedWaits.Single().LockKey).IsEqualTo("a");
    await Assert.That(await store.IsHeldAsync(handOff.GrantedToken!.Value, default)).IsTrue();
  }
}
