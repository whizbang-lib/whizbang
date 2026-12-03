// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Priority;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Contracts;

namespace Whizbang.Core.Tests.Locks;

/// <summary>
/// #1390: the in-memory named-lock engine holds to the store contract, on a fake clock, and its in-process re-dispatch
/// of granted parked commands.
/// </summary>
[Category("Locks")]
[InheritsTests]
public sealed class InMemoryNamedLockStoreTests : LockStoreContractTests {
  private static readonly ConditionalWeakTable<INamedLockStore, State> _states = [];

  private sealed class State {
    public required FakeTimeProvider Time { get; init; }
    public HashSet<long> Carried { get; } = [];
    public HashSet<Guid> Evicted { get; } = [];
  }

  /// <inheritdoc />
  protected override Task<INamedLockStore> CreateStoreAsync() => Task.FromResult<INamedLockStore>(_create().Store);

  private static (InMemoryNamedLockStore Store, State State) _create() {
    var state = new State { Time = new FakeTimeProvider(DateTimeOffset.UnixEpoch) };
    var store = new InMemoryNamedLockStore(state.Time) {
      CarriedBy = (token, _) => state.Carried.Contains(token),
      InstanceAlive = instance => !state.Evicted.Contains(instance),
    };
    _states.Add(store, state);
    return (store, state);
  }

  /// <inheritdoc />
  protected override Task AgeAsync(INamedLockStore store, TimeSpan by) {
    _states.GetValue(store, static _ => throw new InvalidOperationException()).Time.Advance(by);
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  protected override Task CarryAsync(INamedLockStore store, long token) {
    _states.GetValue(store, static _ => throw new InvalidOperationException()).Carried.Add(token);
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  protected override Task RegisterInstanceAsync(INamedLockStore store, Guid instanceId) => Task.CompletedTask;

  /// <inheritdoc />
  protected override Task EvictInstanceAsync(INamedLockStore store, Guid instanceId) {
    _states.GetValue(store, static _ => throw new InvalidOperationException()).Evicted.Add(instanceId);
    return Task.CompletedTask;
  }

  private static LockRequest _request(LockDefinition definition, string key = "k1") =>
    new(definition, "tenant-1", key, LockMode.Exclusive, 1, TimeSpan.FromMinutes(5));

  [Test]
  public async Task AParkedCommand_IsHandedToTheReDispatcherOnGrant_HoldingItsKeyAsync() {
    var (store, _) = _create();
    var definition = new LockDefinition(Name("parked"), LockKind.Exclusive, 10);
    var holder = (Guid)TrackedGuid.New();
    var command = (Guid)TrackedGuid.New();
    var op = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(new LockAcquireCall([_request(definition)], holder, LockHolderKind.Operation, null), default);
    var parked = await store.ParkAsync(command, new LockWaitCall(_request(definition), op, LockHolderKind.Operation, null,
      WorkBucket.Standard, null, TimeSpan.FromMinutes(1)), default);
    var waiters = await store.WaitersAsync(LockFilter.All, default);

    var beforeRelease = store.TakeGrantedParked();
    _ = await store.ReleaseOperationAsync(holder, null, LockReasons.RELEASED, "test", default);
    var granted = store.TakeGrantedParked();
    var reentered = await store.AcquireAsync(new LockAcquireCall([_request(definition)], op, LockHolderKind.Operation, null), default);

    await Assert.That(parked.RequestSeq.HasValue).IsTrue();
    await Assert.That(waiters.Single().Parked).IsTrue();
    await Assert.That(waiters.Single().MessageId).IsEqualTo(command);
    await Assert.That(beforeRelease).IsEmpty();
    await Assert.That(granted).IsEquivalentTo([command]);
    await Assert.That(reentered.Grants.Single().Reentered).IsTrue();
  }

  [Test]
  public async Task AParkedCommandPastItsDeadline_IsReapedAsARefusedParkedWaitAsync() {
    var (store, state) = _create();
    var definition = new LockDefinition(Name("parked"), LockKind.Exclusive, 10);
    var command = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(new LockAcquireCall([_request(definition)], (Guid)TrackedGuid.New(), LockHolderKind.Operation, null), default);
    _ = await store.ParkAsync(command, new LockWaitCall(_request(definition), (Guid)TrackedGuid.New(), LockHolderKind.Operation, null,
      WorkBucket.Standard, null, TimeSpan.FromSeconds(10)), default);
    state.Time.Advance(TimeSpan.FromMinutes(1));

    var reaped = await store.ReapAsync(10, TimeSpan.FromSeconds(30), default);

    await Assert.That(reaped.Waits.Single().Parked).IsTrue();
    await Assert.That(reaped.Waits.Single().MessageId).IsEqualTo(command);
  }

  [Test]
  public async Task TheDeadlockScan_BreaksACycleTheEnqueueCheckDidNotSeeAsync() {
    var (store, _) = _create();
    var first = new LockDefinition(Name("a"), LockKind.Exclusive, 10);
    var second = new LockDefinition(Name("b"), LockKind.Exclusive, 20);
    var one = (Guid)TrackedGuid.New();
    var two = (Guid)TrackedGuid.New();
    _ = await store.AcquireAsync(new LockAcquireCall([_request(first)], one, LockHolderKind.Operation, null), default);
    _ = await store.AcquireAsync(new LockAcquireCall([_request(second)], two, LockHolderKind.Operation, null), default);
    store.EnqueueUnchecked(new LockWaitCall(_request(second), one, LockHolderKind.Operation, null, WorkBucket.Standard, null, TimeSpan.FromMinutes(1)));
    store.EnqueueUnchecked(new LockWaitCall(_request(first), two, LockHolderKind.Operation, null, WorkBucket.Idle, null, TimeSpan.FromMinutes(1)));

    var found = await store.FindDeadlocksAsync(10, default);
    var again = await store.FindDeadlocksAsync(10, default);

    await Assert.That(found.Single().Victim).IsEqualTo(two);
    await Assert.That(again).IsEmpty();
  }

  [Test]
  public async Task TheDeadlockScan_StopsAtItsLimitAsync() {
    var (store, _) = _create();
    for (var i = 0; i < 2; i++) {
      var first = new LockDefinition(Name("a"), LockKind.Exclusive, 10);
      var second = new LockDefinition(Name("b"), LockKind.Exclusive, 20);
      var one = (Guid)TrackedGuid.New();
      var two = (Guid)TrackedGuid.New();
      _ = await store.AcquireAsync(new LockAcquireCall([_request(first)], one, LockHolderKind.Operation, null), default);
      _ = await store.AcquireAsync(new LockAcquireCall([_request(second)], two, LockHolderKind.Operation, null), default);
      store.EnqueueUnchecked(new LockWaitCall(_request(second), one, LockHolderKind.Operation, null, WorkBucket.Standard, null, TimeSpan.FromMinutes(1)));
      store.EnqueueUnchecked(new LockWaitCall(_request(first), two, LockHolderKind.Operation, null, WorkBucket.Standard, null, TimeSpan.FromMinutes(1)));
    }

    var found = await store.FindDeadlocksAsync(1, default);

    await Assert.That(found.Count).IsEqualTo(1);
  }

  [Test]
  public async Task AHistoryRow_IsWrittenForEveryVacancyAsync() {
    var (store, _) = _create();
    var definition = new LockDefinition(Name("h"), LockKind.Exclusive, 10);
    var op = (Guid)TrackedGuid.New();
    var token = (await store.AcquireAsync(new LockAcquireCall([_request(definition)], op, LockHolderKind.Operation, null), default)).Grants[0].Token;

    _ = await store.ReleaseOperationAsync(op, null, LockReasons.COMPENSATED, "test", default);

    await Assert.That(store.GetHistory()).Contains((token, LockReasons.COMPENSATED));
  }

  [Test]
  public async Task WithoutHooks_NothingCarriesAGrant_AndEveryInstanceIsAliveAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var store = new InMemoryNamedLockStore(time);
    var definition = new LockDefinition(Name("plain"), LockKind.Exclusive, 10);
    var session = new LockDefinition(Name("session"), LockKind.Session, 10);
    _ = await store.AcquireAsync(new LockAcquireCall([_request(definition)], (Guid)TrackedGuid.New(), LockHolderKind.Operation, null), default);
    var sessionHeld = await store.AcquireAsync(new LockAcquireCall([_request(session)], null, LockHolderKind.Session, (Guid)TrackedGuid.New()), default);
    var sessionHeldIsValid = await store.IsHeldAsync(sessionHeld.Grants[0].Token, default);
    time.Advance(TimeSpan.FromMinutes(6));

    var reaped = await store.ReapAsync(10, TimeSpan.FromSeconds(30), default);

    await Assert.That(sessionHeldIsValid).IsTrue();
    await Assert.That(reaped.Holdings.Select(h => h.Reason).Distinct()).IsEquivalentTo([LockReasons.EXPIRED]);
  }

  [Test]
  public async Task TheOperatingModesHoldings_NeverExpire_AndAreNotRenewedAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var store = new InMemoryNamedLockStore(time);
    var definition = new LockDefinition(Name("capability"), LockKind.Exclusive, 0);
    var held = await store.AcquireAsync(new LockAcquireCall([_request(definition)], (Guid)TrackedGuid.New(), LockHolderKind.OperatingMode, null), default);
    var lease = held.Grants[0].LeaseExpiresAt;
    time.Advance(TimeSpan.FromDays(1));

    var stillHeld = await store.IsHeldAsync(held.Grants[0].Token, default);
    var renewed = await store.RenewAsync([held.Grants[0].Token], default);
    var reentered = await store.AcquireAsync(new LockAcquireCall([_request(definition)], held.Grants[0].OperationId, LockHolderKind.OperatingMode, null), default);

    await Assert.That(stillHeld).IsTrue();
    await Assert.That(renewed).IsEmpty();
    await Assert.That(reentered.Grants[0].LeaseExpiresAt).IsEqualTo(lease);
  }

  [Test]
  public async Task ACallValidatesItsRequestsAsync() {
    var store = new InMemoryNamedLockStore(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
    var definition = new LockDefinition(Name("v"), LockKind.Exclusive, 10);
    var noLease = new LockRequest(definition, "", "k", LockMode.Exclusive, 1, TimeSpan.Zero);

    await Assert.That(async () => await store.AcquireAsync(new LockAcquireCall([noLease], null, LockHolderKind.Session, null), default))
      .Throws<ArgumentException>();
    await Assert.That(async () => await store.EnqueueAsync(new LockWaitCall(noLease, null, LockHolderKind.Session, null, WorkBucket.Standard, null, TimeSpan.FromSeconds(1)), default))
      .Throws<ArgumentException>();
    await Assert.That(async () => await store.ParkAsync((Guid)TrackedGuid.New(), new LockWaitCall(noLease, null, LockHolderKind.Session, null, WorkBucket.Standard, null, TimeSpan.FromSeconds(1)), default))
      .Throws<ArgumentException>();
  }
}
