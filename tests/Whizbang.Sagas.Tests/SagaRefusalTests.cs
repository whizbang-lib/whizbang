// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Sagas.Helpers;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A run that is final or closed refuses new work with <see cref="SagaRunClosedException"/>, a command refusal (#2691,
/// decision 5 of the closing-the-books design): an item starting or finishing, an item reset, a dispatch record, a
/// re-drive and a second initiation of the same run. The gate reads the run's finality and closed claims in one read,
/// remembers a final or closed answer for good and an open one for <see cref="SagaOptions.RunStateCacheTtl"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaRunClosedException.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaRunStateCache.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaRefusalTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// The refusal is a <see cref="CommandRefusedException"/> with the saga code, so inside a receptor the command
  /// completes with no retry and no dead letter and the sender can branch on the code.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-final-run-refuses-new-work</docs>
  [Test]
  public async Task SagaRunClosedException_IsACommandRefusalWithTheSagaCodeAsync() {
    var sagaId = Guid.CreateVersion7();

    CommandRefusedException closed = new SagaRunClosedException("Import", sagaId, isClosed: true);
    var final = new SagaRunClosedException("Import", sagaId, isClosed: false);
    CommandRefusedException open = new SagaRunOpenException("Import", sagaId, SagaRunState.Final);

    await Assert.That(closed.Code).IsEqualTo("saga-run-closed");
    await Assert.That(SagaRunClosedException.CODE).IsEqualTo("saga-run-closed");
    await Assert.That(((SagaRunClosedException)closed).SagaName).IsEqualTo("Import");
    await Assert.That(((SagaRunClosedException)closed).SagaId).IsEqualTo(sagaId);
    await Assert.That(((SagaRunClosedException)closed).IsClosed).IsTrue();
    await Assert.That(closed.Reason).Contains(sagaId.ToString());
    await Assert.That(final.IsClosed).IsFalse();
    await Assert.That(final.Reason).IsNotEqualTo(closed.Reason)
      .Because("a run that is final but not closed says so, so an operator knows its books are still to close");
    await Assert.That(open.Code).IsEqualTo("saga-run-open");
    await Assert.That(((SagaRunOpenException)open).State).IsEqualTo(SagaRunState.Final);
    await Assert.That(((SagaRunOpenException)open).SagaName).IsEqualTo("Import");
    await Assert.That(((SagaRunOpenException)open).SagaId).IsEqualTo(sagaId);
  }

  /// <summary>Every call that adds work to a run is refused once the run is final or closed, and publishes nothing.</summary>
  /// <param name="operation">The call.</param>
  /// <param name="held">Which claim the run holds: its finality or its closed claim.</param>
  [Test]
  [MethodDataSource(nameof(Refusals))]
  public async Task Operation_FinalOrClosedRun_IsRefusedAndPublishesNothingAsync(string operation, string held) {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var key = held == "closed"
      ? SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId)
      : SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId);
    await emitter.Claims.TryClaimAsync(key, Guid.CreateVersion7(), CancellationToken.None);
    await emitter.Claims.TryClaimAsync(SagaStallGuard.ClaimKey(svc.Name, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var refused = await Assert.That(() => _runAsync(svc, ctx, operation)).ThrowsExactly<SagaRunClosedException>();

    await Assert.That(refused!.IsClosed).IsEqualTo(held == "closed");
    await Assert.That(refused.SagaName).IsEqualTo(svc.Name);
    await Assert.That(refused.SagaId).IsEqualTo(ctx.SagaId);
    await Assert.That(emitter.Published).IsEmpty();
    await Assert.That(emitter.Claims.IsHeld(SagaStallGuard.ClaimKey(svc.Name, ctx.SagaId))).IsTrue()
      .Because("a refused re-drive releases nothing");
  }

  /// <summary>The calls the gate guards, each against a final and a closed run.</summary>
  public static IEnumerable<(string Operation, string Held)> Refusals() =>
    from operation in _operations
    from held in _held
    select (operation, held);

  private static readonly string[] _operations = ["initiate", "dispatched", "started", "completed", "failed", "reset", "redrive"];
  private static readonly string[] _held = ["finality", "closed"];

  /// <summary>Resetting an item of a closed run is refused: the run cannot take the item back.</summary>
  [Test]
  public async Task ResetItem_ClosedRun_IsRefusedAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None);
    var published = emitter.Published.Count;

    var refused = await Assert.That(() => svc.ResetItemAsync(ctx, "a", SagaItemState.Completed, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();

    await Assert.That(refused!.IsClosed).IsTrue();
    await Assert.That(emitter.Published.Count).IsEqualTo(published);
  }

  /// <summary>A run id whose books are closed cannot be initiated again; a new run takes a new id.</summary>
  [Test]
  public async Task Initiate_ExistingClosedId_IsRefusedAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var refused = await Assert.That(() => svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();

    await Assert.That(refused!.IsClosed).IsTrue();
    await Assert.That(emitter.Published).IsEmpty().Because("neither the initiation nor its watchdog tick is published");
  }

  /// <summary>
  /// An open answer is trusted for the TTL, so items of a busy run cost one read per interval rather than one each; a
  /// final answer is kept for good, since finality never reverts.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-final-run-refuses-new-work</docs>
  [Test]
  public async Task GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync() {
    var (svc, emitter, clock) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var gateKeys = new[] { SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId), SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId) };

    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "b", SagaItemState.Running, null, CancellationToken.None);

    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(1).Because("the open answer is trusted for the TTL");
    await Assert.That(emitter.ClaimReads[0]).IsEquivalentTo(gateKeys).Because("one read asks about finality and closure together");

    // Another instance decides the run's ending. Inside the TTL this instance still sees it open.
    await emitter.Claims.TryClaimAsync(gateKeys[0], Guid.CreateVersion7(), CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(1));
    await svc.UpdateItemAsync(ctx, "c", SagaItemState.Running, null, CancellationToken.None);
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(1);

    // Past the TTL it reads again, and refuses.
    clock.Advance(TimeSpan.FromSeconds(1));
    await Assert.That(() => svc.UpdateItemAsync(ctx, "d", SagaItemState.Running, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(2);

    // The final answer is kept for good: no read however long after.
    clock.Advance(TimeSpan.FromDays(30));
    await Assert.That(() => svc.FailItemAsync(ctx, "e", "late", null, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(2);
  }

  /// <summary>A TTL of zero trusts no open answer: every call reads the claims.</summary>
  [Test]
  public async Task GateRead_TtlZero_ReadsOnEveryCallAsync() {
    var (svc, emitter, _) = _build(ttl: TimeSpan.Zero);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "b", SagaItemState.Running, null, CancellationToken.None);

    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(2);
  }

  /// <summary>
  /// The instance that completed and closed a run refuses its late work without reading a claim: closing records the
  /// answer in the gate's memory.
  /// </summary>
  [Test]
  public async Task Gate_OnTheInstanceThatClosedTheRun_RefusesWithoutAReadAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None);
    var reads = emitter.ClaimReads.Count;

    var refused = await Assert.That(() => svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();

    await Assert.That(refused!.IsClosed).IsTrue();
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(reads);
  }

  /// <summary>
  /// A run whose completion this instance decided but could not close (a follow-up failed) is refused as final, not
  /// closed, without a read.
  /// </summary>
  [Test]
  public async Task Gate_OnTheInstanceThatDecidedTheEnding_RefusesAsFinalWithoutAReadAsync() {
    var (svc, emitter, _) = _build();
    emitter.FailPublishing = typeof(SagaClosedEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    var reads = emitter.ClaimReads.Count;

    var refused = await Assert.That(() => svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();

    await Assert.That(refused!.IsClosed).IsFalse();
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(reads);
  }

  /// <summary>An open run's work goes through: the gate refuses only final and closed runs.</summary>
  [Test]
  public async Task Operation_OpenRun_IsNotRefusedAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.InitiateSagaAsync(ctx, ["a", "b"], null, CancellationToken.None);
    await svc.ItemsDispatchedAsync(ctx, 2, 2, 0, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None);
    await svc.ResetItemAsync(ctx, "a", SagaItemState.Running, CancellationToken.None);

    await Assert.That(emitter.Published.Count).IsEqualTo(5).Because("initiated, its tick, dispatched, started, reset");
  }

  /// <summary>
  /// The gate's memory is bounded: past its capacity it forgets the run used least recently, which then costs one more
  /// read; a run used since is kept.
  /// </summary>
  [Test]
  public async Task RunStateCache_PastItsCapacity_ForgetsTheLeastRecentlyUsedRunAsync() {
    var cache = new SagaRunStateCache(capacity: 2);
    var (first, second, third) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

    cache.Set("S", first, SagaRunState.Final, until: null);
    cache.Set("S", second, SagaRunState.Final, until: null);
    _ = cache.TryGet("S", first, _start);
    cache.Set("S", third, SagaRunState.Closed, until: null);

    await Assert.That(cache.TryGet("S", first, _start)).IsEqualTo(SagaRunState.Final);
    await Assert.That(cache.TryGet("S", second, _start)).IsNull();
    await Assert.That(cache.TryGet("S", third, _start)).IsEqualTo(SagaRunState.Closed);
  }

  /// <summary>
  /// A run remembered as final never goes back to open, even when a stale open read arrives after it; a later closed
  /// answer replaces it; an open answer is replaced by a newer one.
  /// </summary>
  [Test]
  public async Task RunStateCache_FinalityNeverReverts_AndClosureReplacesItAsync() {
    var cache = new SagaRunStateCache();
    var sagaId = Guid.CreateVersion7();

    cache.Set("S", sagaId, SagaRunState.Open, _start.AddSeconds(1));
    cache.Set("S", sagaId, SagaRunState.Open, _start.AddSeconds(5));
    await Assert.That(cache.TryGet("S", sagaId, _start.AddSeconds(2))).IsEqualTo(SagaRunState.Open)
      .Because("a newer open answer replaces an older one");

    cache.Set("S", sagaId, SagaRunState.Final, until: null);
    cache.Set("S", sagaId, SagaRunState.Open, _start.AddSeconds(10));
    await Assert.That(cache.TryGet("S", sagaId, _start)).IsEqualTo(SagaRunState.Final);

    cache.Set("S", sagaId, SagaRunState.Closed, until: null);
    cache.Set("S", sagaId, SagaRunState.Final, until: null);
    await Assert.That(cache.TryGet("S", sagaId, _start)).IsEqualTo(SagaRunState.Closed);
  }

  private static Task _runAsync(ClosingSagaService svc, SagaContext ctx, string operation) => operation switch {
    "initiate" => svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None),
    "dispatched" => svc.ItemsDispatchedAsync(ctx, 1, 1, 0, CancellationToken.None),
    "started" => svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None),
    "completed" => svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None),
    "failed" => svc.FailItemAsync(ctx, "a", "boom", null, null, CancellationToken.None),
    "reset" => svc.ResetItemAsync(ctx, "a", SagaItemState.Failed, CancellationToken.None),
    _ => svc.ReDriveStalledSagaAsync(ctx, CancellationToken.None),
  };

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock) _build(TimeSpan? ttl = null) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock };
    if (ttl is { } t) {
      options.RunStateCacheTtl = t;
    }
    var name = $"Refusal-{Guid.CreateVersion7():N}";
    return (new ClosingSagaService(name, emitter, itemRepository: null, projection: null, options, logger: null), emitter, clock);
  }
}
