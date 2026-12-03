// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

/// <summary>
/// #1390: the receptor gate the dispatch paths call: a command takes its locks (by its operation property or its message
/// id), a fenced step runs only while its operation holds, a failed receptor gives back what it acquired, an ending
/// releases by its declared operation or by the grants its cascade carries, and a Wait command on the inbox is parked.
/// The generated registrations of the test messages (LockTestKit) are what the gate reads.
/// </summary>
[Category("Locks")]
public sealed class LockGateTests {
  [Test]
  public async Task Enter_AMessageWithNoLocksAndNoGrants_HoldsNothingAsync() {
    var kit = new LockTestKit();

    await Assert.That(await kit.Locks.EnterAsync("plain", null, default)).IsNull();
    await Assert.That(await kit.Locks.EnterAsync(new ExclusiveDone((Guid)TrackedGuid.New()), null, default)).IsNull();
  }

  [Test]
  public async Task Enter_AMessageCarryingGrants_HoldsThem_AndPassesThemOnAsync() {
    var kit = new LockTestKit();
    var message = new ExclusiveDoneCarried((Guid)TrackedGuid.New());
    CarriedGrant[] carried = [new(42, "test-exclusive", (Guid)TrackedGuid.New())];

    var held = await kit.Locks.EnterAsync(message, LockTestKit.Envelope(message, carried), default);

    await Assert.That(held!.Grants).IsEquivalentTo(carried);
    await Assert.That(held.Acquired).IsEmpty();
    await Assert.That(LockGrantCarrier.GrantsOf(LockTestKit.Envelope(message), includeAmbient: false)).IsEquivalentTo(carried);
  }

  [Test]
  public async Task Enter_TakesTheLock_ByTheOperationProperty_AndReentersOnRedeliveryAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    var message = new TakeExclusive("k", op);

    var first = await kit.Locks.EnterAsync(message, LockTestKit.Envelope(message), default);
    var redelivered = await kit.Locks.EnterAsync(message, LockTestKit.Envelope(message), default);

    await Assert.That(first!.Acquired.Count).IsEqualTo(1);
    await Assert.That(first.Grants.Single().OperationId).IsEqualTo(op);
    await Assert.That(redelivered!.Acquired).IsEmpty();
  }

  [Test]
  public async Task Enter_WithNoOperationProperty_TheMessageIdIsTheOperation_AndWithoutOneItIsAnErrorAsync() {
    var kit = new LockTestKit();
    var message = new TakeByMessageId("k");
    var envelope = LockTestKit.Envelope(message);

    var held = await kit.Locks.EnterAsync(message, envelope, default);

    await Assert.That(held!.Grants.Single().OperationId).IsEqualTo(envelope.MessageId.Value);
    await Assert.That(async () => await kit.Locks.EnterAsync(new TakeByMessageId("other"), null, default)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Enter_AContendedKey_IsACommandRefusal_AndWhatAnEarlierGroupAcquiredIsGivenBackAsync() {
    var kit = new LockTestKit();
    _ = await kit.Locks.AcquireAsync<TestSlotsLock>("s", (Guid)TrackedGuid.New(), new LockAcquireOptions { Permits = 3 });
    var op = (Guid)TrackedGuid.New();
    var message = new TakeTwoOperations("k", "s", op, (Guid)TrackedGuid.New());

    var refused = await Assert.That(async () => await kit.Locks.EnterAsync(message, LockTestKit.Envelope(message), default))
      .Throws<LockContendedException>();

    await Assert.That(refused).IsAssignableTo<CommandRefusedException>();
    await Assert.That(await kit.Store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
  }

  [Test]
  public async Task Enter_AFencedStep_RunsWhileItsOperationHolds_AndIsRefusedOnceItDoesNotAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", op);

    var holding = await kit.Locks.EnterAsync(new FencedStep(op), null, default);
    _ = await kit.Locks.ReleaseOperationAsync(op);
    var lost = await Assert.That(async () => await kit.Locks.EnterAsync(new FencedStep(op), null, default)).Throws<LockContendedException>();
    var nothingCarried = await Assert.That(async () => await kit.Locks.EnterAsync(new FencedByCarried((Guid)TrackedGuid.New()), null, default))
      .Throws<LockContendedException>();

    await Assert.That(holding).IsNotNull();
    await Assert.That(lost!.Refused.Code).IsEqualTo("lock-" + LockReasons.LOST);
    await Assert.That(nothingCarried!.Refused.LockName).IsEqualTo("test-exclusive");
  }

  [Test]
  public async Task Enter_AFencedStep_FindsItsOperationInTheGrantItsCascadeCarries_AndALapsedHoldingIsLostAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("k", op);
    var step = new FencedByCarried((Guid)TrackedGuid.New());
    var envelope = LockTestKit.Envelope(step, [new CarriedGrant(grant.Token, "test-exclusive", op)]);

    var held = await kit.Locks.EnterAsync(step, envelope, default);
    kit.Time.Advance(TimeSpan.FromMinutes(10));
    var lapsed = await Assert.That(async () => await kit.Locks.EnterAsync(step, envelope, default)).Throws<LockContendedException>();

    await Assert.That(held).IsNotNull();
    await Assert.That(lapsed!.Refused.Key).IsEqualTo("k");
  }

  [Test]
  public async Task Compensate_GivesBackWhatTheInvocationAcquired_NeverWhatItReenteredAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    var message = new TakeExclusive("k", op);
    var acquired = await kit.Locks.EnterAsync(message, LockTestKit.Envelope(message), default);
    var reentered = await kit.Locks.EnterAsync(message, LockTestKit.Envelope(message), default);

    await kit.Locks.CompensateAsync(reentered!);
    var afterReentered = await kit.Store.HoldingsAsync(new LockFilter(OperationId: op), default);
    await kit.Locks.CompensateAsync(acquired!);

    await Assert.That(afterReentered.Count).IsEqualTo(1);
    await Assert.That(await kit.Store.HoldingsAsync(new LockFilter(OperationId: op), default)).IsEmpty();
    await Assert.That(kit.Memory.GetHistory().Single().Reason).IsEqualTo(LockReasons.COMPENSATED);
  }

  [Test]
  public async Task End_ReleasesByTheDeclaredOperation_OrByWhatTheCascadeCarries_AndIsIdempotentAsync() {
    var kit = new LockTestKit(new LockOptions { PublishReleased = true });
    var declared = (Guid)TrackedGuid.New();
    var carried = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestExclusiveLock>("a", declared);
    var grant = await kit.Locks.AcquireAsync<TestExclusiveLock>("b", carried);
    var ending = new ExclusiveDoneCarried((Guid)TrackedGuid.New());

    var byDeclared = await kit.Locks.EndAsync(new ExclusiveDone(declared), null, default);
    var byCarried = await kit.Locks.EndAsync(ending, LockTestKit.Envelope(ending, [new CarriedGrant(grant.Token, "test-exclusive", carried),
      new CarriedGrant(7, "other-lock", (Guid)TrackedGuid.New()), new CarriedGrant(8, "test-exclusive", null)]), default);
    var again = await kit.Locks.EndAsync(new ExclusiveDone(declared), null, default);
    var notAnEnding = await kit.Locks.EndAsync(new TakeExclusive("k", declared), null, default);

    await Assert.That(byDeclared.Single().OperationId).IsEqualTo(declared);
    await Assert.That(byCarried.Single().OperationId).IsEqualTo(carried);
    await Assert.That(again).IsEmpty();
    await Assert.That(notAnEnding).IsEmpty();
    await Assert.That(kit.Sink.Of<LockReleased>().Count).IsEqualTo(2);
  }

  [Test]
  public async Task Park_OnlyAWaitCommandWhoseKeyIsNotFree_IsParkedAsync() {
    var kit = new LockTestKit(new LockOptions { PublishWaitStarted = true });
    var holder = (Guid)TrackedGuid.New();
    var free = new TakeWaiting("free", (Guid)TrackedGuid.New());
    var held = new TakeWaiting("held", (Guid)TrackedGuid.New());
    var reject = new TakeExclusive("held", (Guid)TrackedGuid.New());
    _ = await kit.Locks.AcquireAsync<TestWaitingLock>("held", holder);

    var parkedNoLocks = await kit.Locks.TryParkAsync("plain", LockTestKit.Envelope("plain"), default);
    var parkedReject = await kit.Locks.TryParkAsync(reject, LockTestKit.Envelope(reject), default);
    var parkedFree = await kit.Locks.TryParkAsync(free, LockTestKit.Envelope(free), default);
    var heldEnvelope = LockTestKit.Envelope(held);
    var parkedHeld = await kit.Locks.TryParkAsync(held, heldEnvelope, default);
    _ = await kit.Locks.ReleaseOperationAsync(holder);

    await Assert.That(parkedNoLocks).IsFalse();
    await Assert.That(parkedReject).IsFalse();
    await Assert.That(parkedFree).IsFalse();
    await Assert.That(parkedHeld).IsTrue();
    await Assert.That(kit.Sink.Of<LockWaitStarted>().Single().Parked).IsTrue();
    await Assert.That(kit.Memory.TakeGrantedParked()).IsEquivalentTo([heldEnvelope.MessageId.Value]);
    await Assert.That((await kit.Store.HoldingsAsync(new LockFilter(OperationId: held.OperationId), default)).Count).IsEqualTo(1);
  }

  [Test]
  public async Task Park_AStoreThatCannotPark_LeavesTheCommandToWaitInItsReceptorAsync() {
    var kit = new LockTestKit(store: new InMemoryNamedLockStore(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch)));
    var held = new TakeWaiting("held", (Guid)TrackedGuid.New());
    _ = await kit.Locks.AcquireAsync<TestWaitingLock>("held", (Guid)TrackedGuid.New());

    var parked = await kit.Locks.TryParkAsync(held, LockTestKit.Envelope(held), default);

    await Assert.That(parked).IsFalse();
    await Assert.That(await kit.Store.WaitersAsync(LockFilter.All, default)).IsEmpty();
  }

  [Test]
  public async Task Park_AsADeadlocksVictim_TheCommandIsDroppedAndRefusedAsync() {
    var kit = new LockTestKit();
    var older = (Guid)TrackedGuid.New();
    var younger = (Guid)TrackedGuid.New();
    _ = await kit.Locks.AcquireAsync<TestSlotsLock>("s", older, new LockAcquireOptions { Permits = 3 });
    _ = await kit.Locks.AcquireAsync<TestWaitingLock>("w", younger);
    _ = await kit.Store.EnqueueAsync(new LockWaitCall(new LockRequest(TestWaitingLock.Definition, "", "w", LockMode.Exclusive, 1,
      TimeSpan.FromMinutes(5)), older, LockHolderKind.Operation, null, Whizbang.Core.Priority.WorkBucket.Standard, null, TimeSpan.FromMinutes(1)), default);
    var command = new TakeWaiting("x", younger);
    _ = await kit.Locks.AcquireAsync<TestWaitingLock>("x", older);

    var parked = await kit.Locks.TryParkAsync(command, LockTestKit.Envelope(command), default);

    await Assert.That(parked).IsTrue();
    await Assert.That(kit.Sink.Of<LockDeadlockDetected>().Count).IsEqualTo(1);
  }

  [Test]
  public async Task Park_AnOrderViolation_IsLeftToTheReceptorsOwnAcquireAsync() {
    var kit = new LockTestKit();
    var op = (Guid)TrackedGuid.New();
    var command = new TakeWaiting("x", op);
    _ = await kit.Store.AcquireAsync(new LockAcquireCall([new LockRequest(TestTenantLock.Definition with { Scope = LockScope.Global }, "", "t",
      LockMode.Exclusive, 1, TimeSpan.FromMinutes(1))], op, LockHolderKind.Operation, null), default);

    var parked = await kit.Locks.TryParkAsync(command, LockTestKit.Envelope(command), default);

    await Assert.That(parked).IsFalse();
  }

  [Test]
  public async Task LockKeys_TurnAnyValueIntoItsInvariantText_AndRefuseABlankOneAsync() {
    var id = Guid.Parse("8a7c5e1f-3b2d-4c6a-9e8f-1d2c3b4a5f60");

    await Assert.That(LockKeys.Of("k")).IsEqualTo("k");
    await Assert.That(LockKeys.Of(id)).IsEqualTo("8a7c5e1f-3b2d-4c6a-9e8f-1d2c3b4a5f60");
    await Assert.That(LockKeys.Of(1.5m)).IsEqualTo("1.5");
    await Assert.That(LockKeys.Of(new object())).IsEqualTo("System.Object");
    await Assert.That(() => LockKeys.Of(null)).Throws<InvalidOperationException>();
    await Assert.That(() => LockKeys.Of(" ")).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Registry_KnowsEachMessagesUses_AndTheEndingsOfALockAsync() {
    await Assert.That(LockUseRegistry.For(typeof(TakeExclusive))!.Takes.Single().Definition).IsEqualTo(TestExclusiveLock.Definition);
    await Assert.That(LockUseRegistry.For(typeof(string))).IsNull();
    await Assert.That(LockUseRegistry.EndingsOf("test-exclusive")).Contains(typeof(ExclusiveDone));
    await Assert.That(LockUseRegistry.GetMessageTypes()).Contains(typeof(FencedStep));
    await Assert.That(() => LockUseRegistry.Register(null!, new LockMessageUses([], [], []))).Throws<ArgumentNullException>();
    await Assert.That(() => LockUseRegistry.Register(typeof(string), null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ReceptorLockScope_KeepsWhatACompletedBodyAcquired_AndGivesBackWhatAFailedOneDidAsync() {
    var kit = new LockTestKit();
    var kept = new TakeExclusive("kept", (Guid)TrackedGuid.New());
    var failed = new TakeExclusive("failed", (Guid)TrackedGuid.New());
    var keptFrame = new LockInvocationFrame { Held = await kit.Locks.EnterAsync(kept, LockTestKit.Envelope(kept), default) };
    var failedFrame = new LockInvocationFrame { Held = await kit.Locks.EnterAsync(failed, LockTestKit.Envelope(failed), default) };

    IReadOnlyList<CarriedGrant> inside;
    await using (var scope = new ReceptorLockScope(keptFrame, kit.Locks)) {
      inside = LockGrantCarrier.Current;
      scope.Complete();
    }
    var failedScope = new ReceptorLockScope(failedFrame, kit.Locks);
    await failedScope.DisposeAsync();
    await using (var empty = default(ReceptorLockScope)) {
      empty.Complete();
    }
    var nothingHeld = new ReceptorLockScope(new LockInvocationFrame(), kit.Locks);
    await nothingHeld.DisposeAsync();

    await Assert.That(inside.Single().OperationId).IsEqualTo(kept.OperationId);
    await Assert.That(LockGrantCarrier.Current).IsEmpty();
    await Assert.That((await kit.Store.HoldingsAsync(new LockFilter(OperationId: kept.OperationId), default)).Count).IsEqualTo(1);
    await Assert.That(await kit.Store.HoldingsAsync(new LockFilter(OperationId: failed.OperationId), default)).IsEmpty();
    await Assert.That(keptFrame.Held).IsNull();
  }

  private sealed record MixedContention(string Key, Guid OperationId);

  private sealed record ParkByMessageId(string Note);

  private sealed record ParkWithNoOperation(string Note);

  [Test]
  public async Task Enter_TakesThatDisagreeOnContention_EachResolveByItsOwnDefinition_SoAnyRejectRejectsAsync() {
    LockUseRegistry.Register(typeof(MixedContention), new LockMessageUses([
      new LockTakeUse(TestExclusiveLock.Definition, m => ((MixedContention)m).Key, m => ((MixedContention)m).OperationId, OnContention: LockContention.Reject),
      new LockTakeUse(TestWaitingLock.Definition, m => ((MixedContention)m).Key, m => ((MixedContention)m).OperationId, OnContention: LockContention.Wait)],
      [], []));
    var kit = new LockTestKit();
    var first = new MixedContention("mixed", (Guid)TrackedGuid.New());
    var second = new MixedContention("mixed", (Guid)TrackedGuid.New());

    var held = await kit.Locks.EnterAsync(first, LockTestKit.Envelope(first), default);
    var refused = await Assert.That(async () => await kit.Locks.EnterAsync(second, LockTestKit.Envelope(second), default))
      .Throws<LockContendedException>();

    await Assert.That(held!.Acquired.Count).IsEqualTo(2);
    await Assert.That(refused!.Refused.Code).IsEqualTo("lock-" + LockReasons.CONTENDED);
    await Assert.That(await kit.Store.WaitersAsync(LockFilter.All, default)).IsEmpty();
  }

  [Test]
  public async Task Park_ACommandNamingNoOperationOrKey_ParksAsItsMessageId_OnItsTenantsKeyAsync() {
    LockUseRegistry.Register(typeof(ParkByMessageId), new LockMessageUses([
      new LockTakeUse(TestTenantLock.Definition, null, _ => null, OnContention: LockContention.Wait, WaitTimeout: TimeSpan.FromSeconds(10))], [], []));
    LockUseRegistry.Register(typeof(ParkWithNoOperation), new LockMessageUses([
      new LockTakeUse(TestTenantLock.Definition, null, null, OnContention: LockContention.Wait, WaitTimeout: TimeSpan.FromSeconds(10))], [], []));
    var kit = new LockTestKit();
    var byNull = new ParkByMessageId("a");
    var byNone = new ParkWithNoOperation("b");
    var byNullEnvelope = LockTestKit.Envelope(byNull);
    var byNoneEnvelope = LockTestKit.Envelope(byNone);
    bool parkedByNull;
    bool parkedByNone;
    ScopeContextAccessor.CurrentContext = new TenantScope("tenant-park");
    try {
      _ = await kit.Locks.AcquireAsync<TestTenantLock>("tenant-park", (Guid)TrackedGuid.New());
      parkedByNull = await kit.Locks.TryParkAsync(byNull, byNullEnvelope, default);
      parkedByNone = await kit.Locks.TryParkAsync(byNone, byNoneEnvelope, default);
    } finally {
      ScopeContextAccessor.CurrentContext = null;
    }

    var waiters = await kit.Store.WaitersAsync(LockFilter.All, default);
    await Assert.That(parkedByNull).IsTrue();
    await Assert.That(parkedByNone).IsTrue();
    await Assert.That(waiters.Select(w => w.OperationId)).IsEquivalentTo(
      [(Guid?)byNullEnvelope.MessageId.Value, byNoneEnvelope.MessageId.Value], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(waiters.All(w => w.ScopeKey == "tenant-park" && w.LockKey == "tenant-park")).IsTrue();
  }

  [Test]
  public async Task SagaLocks_UsesThatDisagreeOnContention_EachResolveByItsOwnDefinition_AndAgreeingUsesShareTheirsAsync() {
    var kit = new LockTestKit();
    var sagaId = (Guid)TrackedGuid.New();

    var grants = await kit.Locks.AcquireSagaLocksAsync("mixed-saga", sagaId, (Guid)TrackedGuid.New(), [
      new SagaLockUse(TestExclusiveLock.Definition, OnContention: LockContention.Reject),
      new SagaLockUse(TestWaitingLock.Definition, OnContention: LockContention.Wait)], default);
    var agreeing = await kit.Locks.AcquireSagaLocksAsync("agreeing-saga", (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), [
      new SagaLockUse(TestExclusiveLock.Definition, OnContention: LockContention.Reject),
      new SagaLockUse(TestWaitingLock.Definition, OnContention: LockContention.Reject)], default);

    await Assert.That(grants.Count).IsEqualTo(2);
    await Assert.That(agreeing.Count).IsEqualTo(2);
    await Assert.That(grants.All(g => g.OperationId == sagaId)).IsTrue();
  }
}
