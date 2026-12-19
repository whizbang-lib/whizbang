// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Priority;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Testing.Contracts;

/// <summary>
/// The named-lock engine's contract (#1390, plan section 14): every <see cref="INamedLockStore"/> grants, refuses,
/// re-enters, hands off, reaps and breaks deadlocks the same way. Time moves only through <see cref="AgeAsync"/>, so
/// nothing here reads a clock or sleeps.
/// </summary>
/// <docs>fundamentals/locks/named-locks</docs>
[Category("Locks")]
public abstract class LockStoreContractTests {
  private const string SCOPE = "tenant-1";
  private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

  /// <summary>Creates an empty store.</summary>
  /// <returns>The store.</returns>
  protected abstract Task<INamedLockStore> CreateStoreAsync();

  /// <summary>Moves the store's time forward by <paramref name="by"/> (a database store shifts its timestamps back).</summary>
  /// <param name="store">The store.</param>
  /// <param name="by">How far.</param>
  /// <returns>A task.</returns>
  protected abstract Task AgeAsync(INamedLockStore store, TimeSpan by);

  /// <summary>Makes live work carry the grant <paramref name="token"/> (passive renewal, D3).</summary>
  /// <param name="store">The store.</param>
  /// <param name="token">The grant.</param>
  /// <returns>A task.</returns>
  protected abstract Task CarryAsync(INamedLockStore store, long token);

  /// <summary>Registers a live instance (a session holder needs one).</summary>
  /// <param name="store">The store.</param>
  /// <param name="instanceId">The instance.</param>
  /// <returns>A task.</returns>
  protected abstract Task RegisterInstanceAsync(INamedLockStore store, Guid instanceId);

  /// <summary>Evicts an instance (its session holdings are void at once).</summary>
  /// <param name="store">The store.</param>
  /// <param name="instanceId">The instance.</param>
  /// <returns>A task.</returns>
  protected abstract Task EvictInstanceAsync(INamedLockStore store, Guid instanceId);

  /// <summary>A unique lock name per test, so suites can share a database.</summary>
  /// <param name="what">What the test is about.</param>
  /// <returns>The name.</returns>
  protected static string Name(string what) => what + "-" + ((Guid)TrackedGuid.New()).ToString("N")[^8..];

  private static LockRequest _request(LockDefinition definition, string key = "k1", LockMode mode = LockMode.Exclusive, int weight = 1,
      string scope = SCOPE) => new(definition, scope, key, mode, weight, _lease);

  private static LockAcquireCall _call(Guid op, params LockRequest[] requests) =>
    new(requests, op, LockHolderKind.Operation, null, WorkBucket.Standard, (Guid)TrackedGuid.New());

  private static LockWaitCall _wait(Guid op, LockRequest request, WorkBucket priority = WorkBucket.Standard, TimeSpan? wait = null) =>
    new(request, op, LockHolderKind.Operation, null, priority, (Guid)TrackedGuid.New(), wait ?? TimeSpan.FromMinutes(1));

  private static LockDefinition _exclusive(int order = 10) => new(Name("exclusive"), LockKind.Exclusive, order);

  [Test]
  public async Task Exclusive_GrantsOneHolderPerKey_AndRefusesTheSecond_NamingTheBlockerAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var first = (Guid)TrackedGuid.New();

    var granted = await store.AcquireAsync(_call(first, _request(definition)), default);
    var refused = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);

    await Assert.That(granted.IsGranted).IsTrue();
    await Assert.That(granted.Grants[0].Reentered).IsFalse();
    await Assert.That(refused.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(refused.Grants).IsEmpty();
    await Assert.That(refused.Blockers.Single().OperationId).IsEqualTo(first);
    await Assert.That(refused.Blockers.Single().Token).IsEqualTo(granted.Grants[0].Token);
    await Assert.That(refused.Blockers.Single().Queued).IsFalse();
  }

  [Test]
  public async Task Exclusive_OtherKeysAndOtherScopes_DoNotContendAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);

    var otherKey = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, key: "k2")), default);
    var otherScope = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, scope: "tenant-2")), default);

    await Assert.That(otherKey.IsGranted).IsTrue();
    await Assert.That(otherScope.IsGranted).IsTrue();
  }

  [Test]
  public async Task Reentry_BySameOperation_ReturnsTheSameHoldingAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var op = (Guid)TrackedGuid.New();
    var first = await store.AcquireAsync(_call(op, _request(definition)), default);

    var again = await store.AcquireAsync(_call(op, _request(definition)), default);

    await Assert.That(again.IsGranted).IsTrue();
    await Assert.That(again.Grants[0].Token).IsEqualTo(first.Grants[0].Token);
    await Assert.That(again.Grants[0].Reentered).IsTrue();
    await Assert.That((await store.HoldingsAsync(new LockFilter(definition.Name), default)).Count).IsEqualTo(1);
  }

  [Test]
  public async Task Tokens_AreMonotonicPerKey_AcrossHoldersAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var first = (Guid)TrackedGuid.New();
    var one = await store.AcquireAsync(_call(first, _request(definition)), default);
    _ = await store.ReleaseOperationAsync(first, null, LockReasons.RELEASED, "test", default);

    var two = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);

    await Assert.That(two.Grants[0].Token).IsGreaterThan(one.Grants[0].Token);
  }

  [Test]
  public async Task ReadWrite_SharedHoldersCoexist_AndExclusiveExcludesBothWaysAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("rw"), LockKind.ReadWrite, 10);

    var readerA = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, mode: LockMode.Shared)), default);
    var readerB = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, mode: LockMode.Shared)), default);
    var writer = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, mode: LockMode.Exclusive)), default);
    var writerKey2 = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, key: "k2", mode: LockMode.Exclusive)), default);
    var readerOnKey2 = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, key: "k2", mode: LockMode.Shared)), default);

    await Assert.That(readerA.IsGranted).IsTrue();
    await Assert.That(readerB.IsGranted).IsTrue();
    await Assert.That(readerA.Grants[0].Mode).IsEqualTo(LockMode.Shared);
    await Assert.That(writer.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(writer.Blockers.Count).IsEqualTo(2);
    await Assert.That(writerKey2.IsGranted).IsTrue();
    await Assert.That(readerOnKey2.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
  }

  [Test]
  public async Task ReadWrite_SharedToExclusiveUpgrade_IsRefusedAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("rw"), LockKind.ReadWrite, 10);
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(op, _request(definition, mode: LockMode.Shared)), default);

    var upgrade = await store.AcquireAsync(_call(op, _request(definition, mode: LockMode.Exclusive)), default);
    var reenterShared = await store.AcquireAsync(_call(op, _request(definition, mode: LockMode.Shared)), default);

    await Assert.That(upgrade.Outcome).IsEqualTo(LockAcquireOutcome.UpgradeRefused);
    await Assert.That(reenterShared.IsGranted).IsTrue();
  }

  [Test]
  public async Task ReadWrite_AnExclusiveHolder_ReentersShared_AsItsExclusiveHoldingAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("rw"), LockKind.ReadWrite, 10);
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(op, _request(definition, mode: LockMode.Exclusive)), default);

    var shared = await store.AcquireAsync(_call(op, _request(definition, mode: LockMode.Shared)), default);

    await Assert.That(shared.IsGranted).IsTrue();
    await Assert.That(shared.Grants[0].Mode).IsEqualTo(LockMode.Exclusive);
  }

  [Test]
  public async Task Semaphore_GrantsWhileTheWeightsFitThePermitsAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("sem"), LockKind.Semaphore, 30, Permits: 4);

    var three = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, weight: 3)), default);
    var two = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, weight: 2)), default);
    var one = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, weight: 1)), default);
    var another = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, weight: 1)), default);

    await Assert.That(three.IsGranted).IsTrue();
    await Assert.That(two.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(one.IsGranted).IsTrue();
    await Assert.That(another.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    var holdings = await store.HoldingsAsync(new LockFilter(definition.Name), default);
    await Assert.That(holdings.Sum(h => h.Permits)).IsEqualTo(4);
  }

  [Test]
  public async Task MultiAcquire_IsAllOrNothingAsync() {
    var store = await CreateStoreAsync();
    var a = _exclusive(10);
    var b = _exclusive(20);
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(b)), default);
    var op = (Guid)TrackedGuid.New();

    var both = await store.AcquireAsync(_call(op, _request(a), _request(b)), default);

    await Assert.That(both.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(await store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
    var free = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(a)), default);
    await Assert.That(free.IsGranted).IsTrue();
  }

  [Test]
  public async Task OrderRule_ALaterStepMayOnlyTakeAHigherOrder_AsAMultiAcquireMayTakeAnyAsync() {
    var store = await CreateStoreAsync();
    var low = _exclusive(10);
    var high = _exclusive(20);
    var higher = _exclusive(30);
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(op, _request(high)), default);

    var lower = await store.AcquireAsync(_call(op, _request(low)), default);
    var up = await store.AcquireAsync(_call(op, _request(higher)), default);
    var together = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(low, key: "k9"), _request(higher, key: "k9")), default);

    await Assert.That(lower.Outcome).IsEqualTo(LockAcquireOutcome.OrderViolation);
    await Assert.That(lower.Blockers.Single().LockName).IsEqualTo(high.Name);
    await Assert.That(up.IsGranted).IsTrue();
    await Assert.That(together.IsGranted).IsTrue();
  }

  [Test]
  public async Task Release_ByOperation_ByLock_AndByToken_AndAStaleTokenIsANoOpAsync() {
    var store = await CreateStoreAsync();
    var a = _exclusive(10);
    var b = _exclusive(20);
    var op = (Guid)TrackedGuid.New();
    var granted = await store.AcquireAsync(_call(op, _request(a), _request(b)), default);

    var onlyA = await store.ReleaseOperationAsync(op, a.Name, LockReasons.RELEASED, "test", default);
    var rest = await store.ReleaseOperationAsync(op, null, LockReasons.RELEASED, "test", default);
    var none = await store.ReleaseOperationAsync(op, null, LockReasons.RELEASED, "test", default);
    var stale = await store.ReleaseTokensAsync([granted.Grants[0].Token], LockReasons.RELEASED, "test", default);

    await Assert.That(onlyA.Single().LockName).IsEqualTo(a.Name);
    await Assert.That(rest.Single().LockName).IsEqualTo(b.Name);
    await Assert.That(none).IsEmpty();
    await Assert.That(stale).IsEmpty();
  }

  [Test]
  public async Task Fencing_ATokenIsValidOnlyWhileItHolds_AndAfterItsLeaseItIsNotAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var op = (Guid)TrackedGuid.New();
    var token = (await store.AcquireAsync(_call(op, _request(definition)), default)).Grants[0].Token;
    var other = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, key: "k2")), default)).Grants[0].Token;

    var whileHeld = await store.IsHeldAsync(token, default);
    _ = await store.ReleaseOperationAsync(op, null, LockReasons.RELEASED, "test", default);
    var afterRelease = await store.IsHeldAsync(token, default);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));
    var afterLease = await store.IsHeldAsync(other, default);

    await Assert.That(whileHeld).IsTrue();
    await Assert.That(afterRelease).IsFalse();
    await Assert.That(afterLease).IsFalse();
  }

  [Test]
  public async Task AnExpiredHolding_IsTakenOver_WithItsReasonAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var first = (Guid)TrackedGuid.New();
    var old = await store.AcquireAsync(_call(first, _request(definition)), default);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));

    var next = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);

    await Assert.That(next.IsGranted).IsTrue();
    await Assert.That(next.Vacancies.Single().Token).IsEqualTo(old.Grants[0].Token);
    await Assert.That(next.Vacancies.Single().Reason).IsEqualTo(LockReasons.EXPIRED);
    await Assert.That(next.Vacancies.Single().OperationId).IsEqualTo(first);
  }

  [Test]
  public async Task AnExpiredHolding_LiveWorkCarries_IsRenewed_NotTakenOverAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var held = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    await CarryAsync(store, held.Grants[0].Token);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));

    var next = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    await Assert.That(next.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(next.Vacancies.Single().Renewed).IsTrue();
    await Assert.That(reaped.Holdings).IsEmpty();
    await Assert.That(await store.IsHeldAsync(held.Grants[0].Token, default)).IsTrue();
  }

  [Test]
  public async Task TheReaper_ExpiresAHolding_OrRenewsOneLiveWorkCarriesAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var lapsed = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var carried = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, key: "k2")), default);
    await CarryAsync(store, carried.Grants[0].Token);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    var byToken = reaped.Holdings.Where(h => h.LockName == definition.Name).ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(byToken[lapsed.Grants[0].Token]).IsEqualTo(LockReasons.EXPIRED);
    await Assert.That(byToken[carried.Grants[0].Token]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(await store.IsHeldAsync(carried.Grants[0].Token, default)).IsTrue();
  }

  /// <summary>
  /// #3152: the fence and the reaper ask one rule, so a holding whose lease ran out while live work still carries its
  /// grant is held to both, whichever asks first: the fence before the sweep that renews it, and after. One holding is an
  /// operation's and one a saga's, the two holders live work renews.
  /// </summary>
  [Test]
  public async Task AnExpiredHolding_LiveWorkCarries_IsHeldByTheFence_AsTheReaperJudgesItAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var fencedFirst = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default)).Grants[0].Token;
    var sagaCall = _call((Guid)TrackedGuid.New(), _request(definition, key: "k2")) with {
      HolderKind = LockHolderKind.Saga,
      SagaName = "Saga",
      SagaId = (Guid)TrackedGuid.New(),
    };
    var reapedFirst = (await store.AcquireAsync(sagaCall, default)).Grants[0].Token;
    await CarryAsync(store, fencedFirst);
    await CarryAsync(store, reapedFirst);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));

    var heldBeforeTheSweep = await store.IsHeldAsync(fencedFirst, default);
    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);
    var heldAfterTheSweep = await store.IsHeldAsync(reapedFirst, default);

    var byToken = reaped.Holdings.Where(h => h.LockName == definition.Name).ToDictionary(h => h.Token, h => h.Reason);
    await Assert.That(heldBeforeTheSweep).IsTrue().Because("the reaper renews it, so the fence must not call it lost first");
    await Assert.That(byToken[fencedFirst]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(byToken[reapedFirst]).IsEqualTo(LockReasons.RENEWED);
    await Assert.That(heldAfterTheSweep).IsTrue();
  }

  /// <summary>
  /// #3152: a holder's own renewal (by token, or of every holding of its operation, as a saga's watchdog renews) renews a
  /// holding whose lease ran out while live work still carries its grant, as the reaper would, and still refuses one
  /// nothing carries.
  /// </summary>
  [Test]
  public async Task AnExpiredHolding_LiveWorkCarries_IsRenewedByItsHolder_AsTheReaperWouldAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var byOperation = (Guid)TrackedGuid.New();
    var lapsedOperation = (Guid)TrackedGuid.New();
    var carried = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default)).Grants[0].Token;
    var carriedOfOperation = (await store.AcquireAsync(_call(byOperation, _request(definition, key: "k2")), default)).Grants[0].Token;
    var lapsed = (await store.AcquireAsync(_call(lapsedOperation, _request(definition, key: "k3")), default)).Grants[0].Token;
    await CarryAsync(store, carried);
    await CarryAsync(store, carriedOfOperation);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));

    var renewed = await store.RenewAsync([carried, lapsed], default);
    var renewedOfOperation = await store.RenewOperationAsync(byOperation, default);
    var renewedOfLapsedOperation = await store.RenewOperationAsync(lapsedOperation, default);

    await Assert.That(renewed.Count).IsEqualTo(1);
    await Assert.That(renewed.ContainsKey(carried)).IsTrue();
    await Assert.That(renewedOfOperation).IsEqualTo(1);
    await Assert.That(renewedOfLapsedOperation).IsEqualTo(0);
    await Assert.That(await store.IsHeldAsync(lapsed, default)).IsFalse();
  }

  [Test]
  public async Task Waiting_IsFifo_ANewcomerIsQueuedBehindAWaiter_AndReleaseHandsOffAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var holder = (Guid)TrackedGuid.New();
    var waiter = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(holder, _request(definition)), default);
    var queued = await store.EnqueueAsync(_wait(waiter, _request(definition)), default);

    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    var newcomer = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var pickup = await store.PickupAsync(queued.RequestSeq!.Value, default);
    var again = await store.PickupAsync(queued.RequestSeq.Value, default);

    await Assert.That(queued.GrantedToken).IsNull();
    await Assert.That(newcomer.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(pickup.State).IsEqualTo(LockPickupState.Granted);
    var holding = (await store.HoldingsAsync(new LockFilter(definition.Name), default)).Single();
    await Assert.That(holding.Token).IsEqualTo(pickup.Token!.Value);
    await Assert.That(holding.OperationId).IsEqualTo(waiter);
    await Assert.That(again.State).IsEqualTo(LockPickupState.Gone);
  }

  [Test]
  public async Task Waiting_AQueuedWaiterBlocksANewcomer_EvenWhenTheNewcomerFitsAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var queued = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition)), default);

    var newcomer = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var pending = await store.PickupAsync(queued.RequestSeq!.Value, default);

    await Assert.That(newcomer.Blockers.Any(b => b.Queued)).IsTrue();
    await Assert.That(pending.State).IsEqualTo(LockPickupState.Pending);
  }

  [Test]
  public async Task Waiting_AFreeKey_IsGrantedAtEnqueueAsync() {
    var store = await CreateStoreAsync();

    var queued = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(_exclusive())), default);
    var pickup = await store.PickupAsync(queued.RequestSeq!.Value, default);

    await Assert.That(queued.GrantedToken.HasValue).IsTrue();
    await Assert.That(pickup.Token).IsEqualTo(queued.GrantedToken);
  }

  [Test]
  public async Task Waiting_AHeavyWaiterIsNotPassed_ByALighterOneThatWouldFitAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("sem"), LockKind.Semaphore, 30, Permits: 4);
    var holder = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(holder, _request(definition, weight: 3)), default);
    var heavy = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition, weight: 2)), default);

    var light = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, weight: 1)), default);
    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    var heavyPickup = await store.PickupAsync(heavy.RequestSeq!.Value, default);

    await Assert.That(light.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(heavyPickup.State).IsEqualTo(LockPickupState.Granted);
  }

  [Test]
  public async Task Waiting_WriterPreference_SharedRequestsQueueBehindAWaitingWriterAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("rw"), LockKind.ReadWrite, 10);
    var reader = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(reader, _request(definition, mode: LockMode.Shared)), default);
    var writer = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition, mode: LockMode.Exclusive)), default);

    var lateReader = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, mode: LockMode.Shared)), default);
    _ = await store.ReleaseOperationAsync(reader, null, LockReasons.RELEASED, "test", default);

    await Assert.That(lateReader.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That((await store.PickupAsync(writer.RequestSeq!.Value, default)).State).IsEqualTo(LockPickupState.Granted);
  }

  [Test]
  public async Task Waiting_AHandOffNeverPickedUp_LapsesAsAStuckWaiter_AndTheNextIsGrantedAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var holder = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(holder, _request(definition)), default);
    var gone = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition), wait: TimeSpan.FromHours(1)), default);
    var next = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition), wait: TimeSpan.FromHours(1)), default);
    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    await AgeAsync(store, TimeSpan.FromMinutes(1));

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    await Assert.That(reaped.Holdings.Single(h => h.LockName == definition.Name).Reason).IsEqualTo(LockReasons.STUCK_WAITER);
    await Assert.That((await store.PickupAsync(gone.RequestSeq!.Value, default)).State).IsEqualTo(LockPickupState.Gone);
    await Assert.That((await store.PickupAsync(next.RequestSeq!.Value, default)).State).IsEqualTo(LockPickupState.Granted);
  }

  [Test]
  public async Task Waiting_AWaitPastItsDeadline_IsReapedAsATimeoutAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var op = (Guid)TrackedGuid.New();
    var queued = await store.EnqueueAsync(_wait(op, _request(definition), wait: TimeSpan.FromSeconds(30)), default);
    await AgeAsync(store, TimeSpan.FromMinutes(1));

    var reaped = await store.ReapAsync(100, TimeSpan.FromSeconds(30), default);

    var refused = reaped.Waits.Single(w => w.LockName == definition.Name);
    await Assert.That(refused.RequestSeq).IsEqualTo(queued.RequestSeq!.Value);
    await Assert.That(refused.Reason).IsEqualTo(LockReasons.TIMEOUT);
    await Assert.That(refused.OperationId).IsEqualTo(op);
    await Assert.That(refused.Parked).IsFalse();
  }

  [Test]
  public async Task Waiting_AbandoningAGrantedWait_ReleasesItsHolding_AndAPendingOneLetsTheQueueMoveAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var holder = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(holder, _request(definition)), default);
    var first = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition)), default);
    var second = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition)), default);

    var abandonedPending = await store.AbandonWaitAsync(first.RequestSeq!.Value, LockReasons.CANCELED, default);
    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    var abandonedGranted = await store.AbandonWaitAsync(second.RequestSeq!.Value, LockReasons.TIMEOUT, default);
    var abandonedAgain = await store.AbandonWaitAsync(second.RequestSeq.Value, LockReasons.TIMEOUT, default);

    await Assert.That(abandonedPending).IsTrue();
    await Assert.That(abandonedGranted).IsTrue();
    await Assert.That(abandonedAgain).IsFalse();
    await Assert.That(await store.HoldingsAsync(new LockFilter(definition.Name), default)).IsEmpty();
  }

  [Test]
  public async Task Waiting_CancelingAnOperationsWaits_RemovesThemAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    var op = (Guid)TrackedGuid.New();
    _ = await store.EnqueueAsync(_wait(op, _request(definition)), default);

    var canceled = await store.CancelWaitsAsync(op, default);
    var waiters = await store.WaitersAsync(new LockFilter(definition.Name), default);

    await Assert.That(canceled.Single().Reason).IsEqualTo(LockReasons.CANCELED);
    await Assert.That(waiters).IsEmpty();
  }

  [Test]
  public async Task Deadlock_OnEnqueue_TheLeastUrgentOperationIsTheVictim_AndTheOtherIsGrantedAsync() {
    var store = await CreateStoreAsync();
    var first = _exclusive(10);
    var second = _exclusive(20);
    var urgent = (Guid)TrackedGuid.New();
    var idle = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(urgent, _request(first)) with { Priority = WorkBucket.Interactive }, default);
    _ = await store.AcquireAsync(_call(idle, _request(second)) with { Priority = WorkBucket.Idle }, default);
    var urgentWait = await store.EnqueueAsync(_wait(urgent, _request(second), WorkBucket.Interactive), default);

    var idleWait = await store.EnqueueAsync(_wait(idle, _request(first), WorkBucket.Idle), default);

    await Assert.That(idleWait.Deadlock).IsNotNull();
    await Assert.That(idleWait.Deadlock!.Victim).IsEqualTo(idle);
    await Assert.That(idleWait.Deadlock.Cycle).Contains(urgent);
    await Assert.That(idleWait.Deadlock.Released.Single().LockName).IsEqualTo(second.Name);
    await Assert.That(idleWait.Deadlock.Released.Single().Reason).IsEqualTo(LockReasons.DEADLOCK_VICTIM);
    await Assert.That(idleWait.Deadlock.RefusedWaits.Single().Reason).IsEqualTo(LockReasons.DEADLOCK);
    await Assert.That(idleWait.RequestSeq).IsNull();
    await Assert.That((await store.PickupAsync(urgentWait.RequestSeq!.Value, default)).State).IsEqualTo(LockPickupState.Granted);
  }

  [Test]
  public async Task Deadlock_InOneBucket_TheYoungestOperationIsTheVictimAsync() {
    var store = await CreateStoreAsync();
    var first = _exclusive(10);
    var second = _exclusive(20);
    var older = (Guid)TrackedGuid.New();
    var younger = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(older, _request(first)), default);
    _ = await store.AcquireAsync(_call(younger, _request(second)), default);
    var youngerWait = await store.EnqueueAsync(_wait(younger, _request(first)), default);

    var olderWait = await store.EnqueueAsync(_wait(older, _request(second)), default);

    await Assert.That(olderWait.Deadlock!.Victim).IsEqualTo(younger);
    await Assert.That(olderWait.GrantedToken.HasValue).IsTrue();
    await Assert.That((await store.PickupAsync(youngerWait.RequestSeq!.Value, default)).State).IsEqualTo(LockPickupState.Gone);
  }

  [Test]
  public async Task Deadlock_TheScan_FindsNothingWithoutACycleAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default);
    _ = await store.EnqueueAsync(_wait((Guid)TrackedGuid.New(), _request(definition)), default);

    var found = await store.FindDeadlocksAsync(10, default);

    await Assert.That(found).IsEmpty();
  }

  [Test]
  public async Task Session_AHoldingIsVoidAsSoonAsItsInstanceIsEvicted_AndTakenOverAsync() {
    var store = await CreateStoreAsync();
    var definition = new LockDefinition(Name("session"), LockKind.Session, 40, Lease: TimeSpan.FromSeconds(30));
    var instance = (Guid)TrackedGuid.New();
    await RegisterInstanceAsync(store, instance);
    var call = new LockAcquireCall([_request(definition)], null, LockHolderKind.Session, instance);
    var held = await store.AcquireAsync(call, default);
    var refused = await store.AcquireAsync(call with { InstanceId = (Guid)TrackedGuid.New() }, default);

    var successor = (Guid)TrackedGuid.New();
    await RegisterInstanceAsync(store, successor);
    await EvictInstanceAsync(store, instance);
    var next = await store.AcquireAsync(call with { InstanceId = successor }, default);

    await Assert.That(held.IsGranted).IsTrue();
    await Assert.That(refused.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(next.IsGranted).IsTrue();
    await Assert.That(next.Vacancies.Single().Reason).IsEqualTo(LockReasons.HOLDER_DEAD);
  }

  [Test]
  public async Task Renew_ExtendsALiveHolding_AndRefusesALapsedOneAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var live = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default)).Grants[0];
    await AgeAsync(store, TimeSpan.FromMinutes(1));
    var aged = (await store.HoldingsAsync(new LockFilter(definition.Name), default)).Single().LeaseExpiresAt;
    var renewed = await store.RenewAsync([live.Token], default);
    await AgeAsync(store, _lease + TimeSpan.FromSeconds(1));

    var lapsed = await store.RenewAsync([live.Token], default);

    await Assert.That(renewed[live.Token]).IsGreaterThan(aged);
    await Assert.That(lapsed).IsEmpty();
  }

  [Test]
  public async Task RenewOperation_RenewsEveryLiveHoldingOfTheOperationAsync() {
    var store = await CreateStoreAsync();
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(op, _request(_exclusive(10)), _request(_exclusive(20))), default);

    var renewed = await store.RenewOperationAsync(op, default);
    var none = await store.RenewOperationAsync((Guid)TrackedGuid.New(), default);

    await Assert.That(renewed).IsEqualTo(2);
    await Assert.That(none).IsEqualTo(0);
  }

  [Test]
  public async Task Purge_DeletesOldHistoryAndIdleKeys_AndTokensNeverRepeatAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var op = (Guid)TrackedGuid.New();
    var first = (await store.AcquireAsync(_call(op, _request(definition)), default)).Grants[0].Token;
    _ = await store.ReleaseOperationAsync(op, null, LockReasons.RELEASED, "test", default);
    await AgeAsync(store, TimeSpan.FromDays(2));

    var purged = await store.PurgeAsync(TimeSpan.FromDays(1), 10_000, default);
    var next = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default)).Grants[0].Token;

    await Assert.That(purged).IsGreaterThanOrEqualTo(2);
    await Assert.That(next).IsGreaterThan(first);
  }

  [Test]
  public async Task Failover_TheFirstCheckRecords_ASameTimelineIsNothing_AndANewOneMarksRecentGrantsAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var epoch = "timeline-" + ((Guid)TrackedGuid.New()).ToString("N");
    var recorded = await store.CheckFailoverAsync(epoch, TimeSpan.FromMinutes(1), 1000, default);
    var same = await store.CheckFailoverAsync(epoch, TimeSpan.FromMinutes(1), 1000, default);
    var before = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition)), default)).Grants[0].Token;

    var failed = await store.CheckFailoverAsync(epoch + "-promoted", TimeSpan.FromMinutes(1), 1000, default);
    var after = (await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(definition, key: "k2")), default)).Grants[0].Token;

    await Assert.That(recorded.FailedOver).IsFalse();
    await Assert.That(same.FailedOver).IsFalse();
    await Assert.That(failed.FailedOver).IsTrue();
    await Assert.That(failed.Suspects.Select(s => s.Token)).Contains(before);
    await Assert.That(after - before).IsGreaterThan(1000L);
    var holding = (await store.HoldingsAsync(new LockFilter(definition.Name, Key: "k1"), default)).Single();
    await Assert.That(holding.FailoverSuspect).IsTrue();
  }

  [Test]
  public async Task DefinitionChange_AppliesToNewAcquires_AndKeepsTheGrantedHoldingsAsync() {
    var store = await CreateStoreAsync();
    var name = Name("sem");
    var wide = new LockDefinition(name, LockKind.Semaphore, 30, Permits: 3);
    var narrow = wide with { Permits = 1 };
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(wide)), default);
    _ = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(wide)), default);

    var drift = await store.DefinitionDriftAsync([narrow], default);
    var refused = await store.AcquireAsync(_call((Guid)TrackedGuid.New(), _request(narrow)), default);
    var holdings = await store.HoldingsAsync(new LockFilter(name), default);
    var settled = await store.DefinitionDriftAsync([narrow], default);

    await Assert.That(drift.Single().StoredPermits).IsEqualTo(3);
    await Assert.That(drift.Single().Holdings).IsEqualTo(2);
    await Assert.That(refused.Outcome).IsEqualTo(LockAcquireOutcome.Contended);
    await Assert.That(holdings.Count).IsEqualTo(2);
    await Assert.That(settled).IsEmpty();
  }

  [Test]
  public async Task Lists_FilterByLockKeyAndOperation_AndCarryWhatAnOperatorNeedsAsync() {
    var store = await CreateStoreAsync();
    var definition = _exclusive();
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(_call(op, _request(definition)) with { Priority = WorkBucket.Background }, default);
    var waiter = (Guid)TrackedGuid.New();
    _ = await store.EnqueueAsync(_wait(waiter, _request(definition), WorkBucket.Idle), default);

    var byOp = await store.HoldingsAsync(new LockFilter(OperationId: op), default);
    var byKey = await store.HoldingsAsync(new LockFilter(definition.Name, SCOPE, "k1"), default);
    var otherKey = await store.HoldingsAsync(new LockFilter(definition.Name, SCOPE, "nope"), default);
    var waiters = await store.WaitersAsync(new LockFilter(definition.Name), default);

    await Assert.That(byOp.Single().Priority).IsEqualTo(WorkBucket.Background);
    await Assert.That(byOp.Single().Order).IsEqualTo(10);
    await Assert.That(byKey.Count).IsEqualTo(1);
    await Assert.That(otherKey).IsEmpty();
    await Assert.That(waiters.Single().OperationId).IsEqualTo(waiter);
    await Assert.That(waiters.Single().Priority).IsEqualTo(WorkBucket.Idle);
    await Assert.That(waiters.Single().Parked).IsFalse();
  }
}
