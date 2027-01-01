// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Repositories;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests.Services;

/// <summary>
/// Locks the watchdog re-arm and abandon semantics of
/// <see cref="BaseSagaService{T1,T2,T3,T4,T5,T6,T7,T8,T9}.TryRecoverViaWatchdogTickAsync"/>.
/// Per the framework docstring on
/// <see cref="ISagaCompletionWatchdogTickEvent.RescheduleCount"/>, the receptor
/// "drives the exponential backoff schedule (30s → 2m → 8m → 30m → abandon)" —
/// this test fixture is the executable specification of that promise.
/// </summary>
[Category("Unit")]
[Category("Saga")]
public class TryRecoverViaWatchdogTickAsyncTests {

  private const string SAGA_NAME = "TestSaga";
  private static readonly Guid _sagaId = Guid.Parse("11111111-1111-1111-1111-111111111111");
  private static readonly Guid _entityId = Guid.Parse("22222222-2222-2222-2222-222222222222");
  private static readonly Guid _itemNamespace = Guid.Parse("8b4c3d2e-1f0a-4b9c-a8d7-e6f5a4b3c2d1");

  [Test]
  public async Task FirstReArm_NoSnapshot_UsesInitialBudgetAsync() {
    // The post-Initiate watchdog tick has no LastObservedAt — this is the FIRST re-arm,
    // so the framework has no rate measurement to base ETA on yet. It must fall back to
    // ComputeInitialWatchdogBudget (30s + items*100ms = 30s + 0.3s ≈ 30s clamped to floor).
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 1, Failed: 0, InProgress: 2),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var firstTick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 0,
      LastObservedAt = null,  // first re-arm — no prior measurement
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(firstTick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var ticks = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().ToList();
    await Assert.That(ticks.Count).IsEqualTo(1);
    await Assert.That(ticks[0].RescheduleCount).IsEqualTo(1);
    await Assert.That(ticks[0].ConsecutiveStallCount).IsEqualTo(0)
      .Because("no snapshot existed, so no delta could be computed — stall counter stays at 0.");
    await Assert.That(ticks[0].LastObservedAt.HasValue).IsTrue()
      .Because("the re-armed tick MUST carry the snapshot forward so the NEXT re-arm can compute delta.");
    await Assert.That(ticks[0].LastObservedCompleted).IsEqualTo(1);

    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(28));
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromSeconds(35))
      .Because("first re-arm falls back to ComputeInitialWatchdogBudget = 30s + items*100ms = 30.3s, clamped to MinWatchdogDelay floor of 30s.");
  }

  [Test]
  public async Task FirstReArm_InitialBudgetBelowTheFloor_ReArmsAtTheFloorAsync() {
    // A host that raises MinWatchdogDelay above the initial budget (30s + items*100ms) must still get
    // the floor it asked for: the clamp lifts a too-short delay up to the minimum, it does not only
    // cap a too-long one at the maximum.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 1, Failed: 0, InProgress: 2),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 },
      options: new SagaOptions { MinWatchdogDelay = TimeSpan.FromMinutes(2) });

    var firstTick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 0,
      LastObservedAt = null,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(firstTick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(115))
      .Because("the initial budget of about 30s is below the 2-minute floor, so the floor wins");
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromMinutes(2));
  }

  [Test]
  public async Task ProgressBetweenTicks_NextDelayIsEtaBasedAsync() {
    // Previous tick saw 100 done; current sees 200 done over 10s elapsed → rate = 10/s.
    // 50 items remain → ETA = 5s, plus 30s safety margin = 35s. The floor (30s) is below
    // this so the result must be the ETA + margin.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 250, Completed: 200, Failed: 0, InProgress: 50),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 250 });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 2,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10),
      LastObservedCompleted = 100,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 0,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var nextTick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(nextTick.ConsecutiveStallCount).IsEqualTo(0)
      .Because("progress was observed — stall counter must reset to 0.");
    await Assert.That(nextTick.LastObservedCompleted).IsEqualTo(200)
      .Because("the snapshot moves forward — next tick measures rate against current values.");

    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(30))
      .Because("ETA (5s) + safety margin (30s) = 35s; clamped to MinWatchdogDelay (30s) floor minimum.");
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromSeconds(40))
      .Because("ETA-based delay must NOT use the 8m / 30m exponential tiers — that defeats the point of the adaptive scheduler.");
  }

  [Test]
  public async Task NoProgressBetweenTicks_StallCounterIncrementsAndBacksOffAsync() {
    // No items completed between ticks (delta = 0). The framework must:
    // (1) Increment ConsecutiveStallCount.
    // (2) Widen the next interval exponentially: MinDelay * Multiplier^stallCount.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 10, Completed: 7, Failed: 0, InProgress: 3),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 10 });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 1,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(45),
      LastObservedCompleted = 7,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 0,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var nextTick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(nextTick.ConsecutiveStallCount).IsEqualTo(1)
      .Because("zero delta between ticks — stall counter MUST increment so eventual abandon is reachable.");

    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(58))
      .Because("stall 1 backoff = MinDelay (30s) * 2^1 = 60s — only stuck sagas back off exponentially.");
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromSeconds(62));
  }

  /// <summary>
  /// The watchdog's stall limit stalls the run and nothing more (#2693, decision 14): the stall event is published and
  /// the chain ends, but the run's ending is not decided, no rollback is signaled and nothing is closed, so an operator
  /// may re-drive it until its deadline abandons it.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandonment-is-final</docs>
  [Test]
  public async Task StallLimit_RunIsStalledNotFinalAsync() {
    // ConsecutiveStallCount has reached MaxConsecutiveStalls-1 (3 with default 4). A FOURTH
    // stall on this tick stalls the run: it is stuck and operators need to triage.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 10, Completed: 7, Failed: 0, InProgress: 3),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 10 });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 4,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10),
      LastObservedCompleted = 7,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 3,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Stalled);
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Any()).IsFalse()
      .Because("no further re-arm past MaxConsecutiveStalls — operator triage required.");
    var abandoned = emitter.Published.OfType<SagaCompletionStalledEvent>().Single();
    await Assert.That(abandoned.StreamId).IsEqualTo(_sagaId);
    await Assert.That(abandoned.RescheduleCount).IsEqualTo(4)
      .Because("the stall carries the rescheduleCount of the LAST tick that observed it, for operator forensics.");
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>()).IsEmpty().Because("a stall is not final");
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty();
    await Assert.That(emitter.ClaimKeys).DoesNotContain($"saga-completed:{SAGA_NAME}:{_sagaId}")
      .Because("the finality claim is left for the deadline, a cancel or a completion after a re-drive");
  }

  /// <summary>
  /// The abandonment is published under the saga's abandonment claim, which is what the stranded-saga
  /// sweep reads to leave the saga alone afterward.
  /// </summary>
  [Test]
  public async Task MaxConsecutiveStalls_StallsUnderTheRunsStallClaimAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(new SagaItemAggregate(Total: 10, Completed: 7, Failed: 0, InProgress: 3), items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 10 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(7, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Stalled);
    await Assert.That(emitter.ClaimKeys).Contains($"saga-abandoned:{SAGA_NAME}:{_sagaId}")
      .Because("the claim is the record of the abandonment every consumer has, whether or not its perspective applies the event");
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>A saga already abandoned is not announced as abandoned a second time.</summary>
  /// <remarks>
  /// A second tick can still reach the stall limit, from a chain started before the abandonment. The
  /// claim is already held, so it publishes nothing, and the outcome still says what the saga is.
  /// </remarks>
  [Test]
  public async Task MaxConsecutiveStalls_StallAlreadyClaimed_PublishesNoSecondStallEventAsync() {
    var emitter = new RecordingEmitter { WinClaims = false };
    var svc = new TestSagaService(emitter,
      new FakeItemRepository(new SagaItemAggregate(Total: 10, Completed: 7, Failed: 0, InProgress: 3), items: []),
      new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 10 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(7, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Stalled);
    await Assert.That(emitter.Published).IsEmpty()
      .Because("the saga was abandoned once; announcing it again tells an operator nothing new");
  }

  [Test]
  public async Task ProgressAfterStalls_ResetsStallCounterAsync() {
    // ConsecutiveStallCount = 2 from prior ticks, BUT progress was just made.
    // The framework MUST reset stallCount to 0 — slow sagas that eventually move
    // forward shouldn't trigger abandon based on past inactivity.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 10, Completed: 8, Failed: 0, InProgress: 2),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 10 });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 3,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10),
      LastObservedCompleted = 7,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 2,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var nextTick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(nextTick.ConsecutiveStallCount).IsEqualTo(0)
      .Because("progress observed — past stalls don't count anymore. Resetting prevents healthy-but-slow sagas from being abandoned.");
  }

  [Test]
  public async Task NextDelay_ClampedAtMaxAsync() {
    // Computed delay (long ETA from slow rate) must NOT exceed MaxWatchdogDelay.
    // 1 item done in 60s → rate = 0.0167/s. 999 remaining → ETA ≈ 16.6 hours.
    // Clamp ceiling is 30 min.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 1000, Completed: 1, Failed: 0, InProgress: 999),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 1000 });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 1,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(60),
      LastObservedCompleted = 0,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 0,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(2))
      .Because("MaxWatchdogDelay = 30min ceiling. A long ETA from slow observed rate must be clamped or the saga goes hours without being re-checked.");
  }

  [Test]
  public async Task EveryRecordedItemTerminalWhileFanOutIsIncomplete_ReArmsAtTheFloorAsync() {
    // Recovery declines because the saga expects 300 items and only 250 have rows yet, but every
    // row that exists is terminal. Progress WAS observed (150 items since the last snapshot) so
    // this is not a stall, but there is nothing outstanding to project an ETA over. The scheduler
    // has to fall through to "everything's done" semantics: re-arm at the floor so the next tick
    // re-checks completion promptly, and leave the stall counter alone.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 250, Completed: 250, Failed: 0, InProgress: 0),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel {
        Id = _sagaId,
        SagaName = SAGA_NAME,
        EntityId = _entityId,
        TotalItems = 300,
      });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 2,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10),
      LastObservedCompleted = 100,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 0,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    var nextTick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(nextTick.ConsecutiveStallCount).IsEqualTo(0)
      .Because("150 items reached terminal since the previous snapshot — counting that as a stall would march a saga that is visibly finishing toward a spurious abandon.");

    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(28));
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromSeconds(35))
      .Because("with zero items outstanding there is no ETA to project, so the delay must be the MinWatchdogDelay floor (30s) — the stall tier (60s at stall 1) would leave an already-finished saga unchecked for twice as long.");
  }

  // ── A tick that arrives after its saga is done ends the chain ──

  /// <summary>
  /// A tick for a saga whose completion was already dispatched (the per-item fast path finished it
  /// before the tick fired, which is the normal case) ends the watchdog chain.
  /// </summary>
  [Test]
  public async Task CompletedSaga_TickWithProgress_EndsTheChainAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 250, Completed: 250, Failed: 0, InProgress: 0),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel {
        Id = _sagaId,
        SagaName = SAGA_NAME,
        EntityId = _entityId,
        TotalItems = 250,
        CompletionEventDispatched = true,
      });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 0,
      LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10),
      LastObservedCompleted = 100,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published).IsEmpty()
      .Because("a completed saga needs no next tick and no completion event: re-arming would wake it again for nothing, on every saga");
  }

  /// <summary>
  /// A completed saga at the stall limit is neither abandoned nor has its leftover items failed.
  /// </summary>
  /// <remarks>
  /// A fail-fast saga completes as Failed on its first failure and leaves the rest of its items
  /// non-terminal. Before the fix a late tick counted that as a stall, failed the leftovers after
  /// the fact and finally published an abandon event for a saga that had finished.
  /// </remarks>
  [Test]
  public async Task CompletedSaga_TickAtTheStallLimit_NeitherResolvesItemsNorAbandonsAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 0, Failed: 1, InProgress: 2),
        items: [_item("a", SagaItemState.Failed), _item("b", SagaItemState.Running), _item("c", SagaItemState.Pending)]),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel {
        Id = _sagaId,
        SagaName = SAGA_NAME,
        EntityId = _entityId,
        TotalItems = 3,
        CompletionEventDispatched = true,
      });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(completed: 0, failed: 1), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>().Any()).IsFalse()
      .Because("abandoning a saga that completed normally sends operators to triage work that is not stuck");
    await Assert.That(emitter.Published.OfType<TestItemFailedEvent>().Any()).IsFalse()
      .Because("items left non-terminal on a completed saga belong to it as they are; failing them rewrites a finished outcome");
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Any()).IsFalse();
  }

  /// <summary>
  /// A tick for a saga the projection loader cannot find (deleted, or never known) ends the chain.
  /// </summary>
  [Test]
  public async Task MissingSaga_TickEndsTheChainAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 0, Completed: 0, Failed: 0, InProgress: 0),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: null);

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(completed: 0, failed: 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.SagaNotFound);
    await Assert.That(emitter.Published).IsEmpty()
      .Because("there is nothing to watch: no next tick, no abandon event for a saga that does not exist, no item to resolve");
  }

  [Test]
  public async Task SnapshotTimestampAheadOfLocalClock_ReArmsAtTheFloorAsync() {
    // Multi-pod clock skew: the previous tick was stamped by a pod whose clock runs ahead, so
    // "elapsed since last observation" comes out negative on this pod. Progress is real
    // (100 -> 200) and 50 items are still outstanding, so the ETA branch would otherwise
    // divide by that negative interval. The guard has to reject the degenerate interval and
    // re-arm at the floor; a delay derived from a negative rate would schedule the next tick
    // in the past, which the outbox picks up immediately and spins on.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 250, Completed: 200, Failed: 0, InProgress: 50),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel {
        Id = _sagaId,
        SagaName = SAGA_NAME,
        EntityId = _entityId,
        TotalItems = 250,
      });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 2,
      LastObservedAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5),  // skewed ahead
      LastObservedCompleted = 100,
      LastObservedFailed = 0,
      ConsecutiveStallCount = 0,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    await Assert.That(emitter.LastScheduledFor!.Value).IsGreaterThan(DateTimeOffset.UtcNow)
      .Because("a next-tick instant in the past is due the moment it is written, so the watchdog would re-fire in a tight loop.");

    var nextTick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(nextTick.ConsecutiveStallCount).IsEqualTo(0)
      .Because("100 items reached terminal since the previous snapshot — a skewed timestamp must not be read as a stall.");

    var elapsed = emitter.LastScheduledFor!.Value - DateTimeOffset.UtcNow;
    await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(28));
    await Assert.That(elapsed).IsLessThanOrEqualTo(TimeSpan.FromSeconds(35))
      .Because("the unusable interval falls back to the MinWatchdogDelay floor (30s), not to the stall tier (60s at stall 1) and not to an ETA computed from a negative rate.");
  }

  [Test]
  public async Task Complete_RecoversWithoutReArmAsync() {
    // Aggregate already shows complete; TryRecoverViaWatchdogAsync drives the
    // emission and the tick receptor MUST NOT re-arm.
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 3, Failed: 0, InProgress: 0),
        items: [
          new SagaItemModel { Id = Guid.NewGuid(), SagaId = _sagaId, SagaName = SAGA_NAME, ItemIdentifier = "a", State = SagaItemState.Completed },
          new SagaItemModel { Id = Guid.NewGuid(), SagaId = _sagaId, SagaName = SAGA_NAME, ItemIdentifier = "b", State = SagaItemState.Completed },
          new SagaItemModel { Id = Guid.NewGuid(), SagaId = _sagaId, SagaName = SAGA_NAME, ItemIdentifier = "c", State = SagaItemState.Completed },
        ]),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var tick = new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 0,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Recovered);
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Any()).IsFalse();
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>().Any()).IsFalse();
    await Assert.That(emitter.Published.OfType<TestCompletedEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>
  /// A tick delivered to the framework's router reaches a hand-written saga service and drives it
  /// through the same recovery lifecycle a generated receiver would.
  /// </summary>
  /// <remarks>
  /// This is the path that was missing. A hand-written saga armed its watchdog, the tick was
  /// delivered on time, and with no receiver it was discarded — so the recovery below never ran and a
  /// stranded saga was never completed, re-armed or abandoned.
  /// </remarks>
  [Test]
  public async Task RoutedTick_ReachesAHandWrittenSagaService_AndReArmsAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 1, Failed: 0, InProgress: 2),
        items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });
    var services = new ServiceCollection();
    services.AddScoped<ISagaWatchdogParticipant>(_ => svc);
    await using var sp = services.BuildServiceProvider();
    var router = new SagaWatchdogTickRouter(sp.GetRequiredService<IServiceScopeFactory>());

    await Assert.That(((ISagaWatchdogParticipant)svc).SagaName).IsEqualTo(SAGA_NAME)
      .Because("the router addresses ticks by the name the service armed them with");

    await router.HandleAsync(new SagaCompletionWatchdogTickEvent {
      StreamId = _sagaId,
      SagaName = SAGA_NAME,
      EntityId = _entityId,
      RescheduleCount = 0,
    }, CancellationToken.None);

    var reArmed = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(reArmed.RescheduleCount).IsEqualTo(1)
      .Because("a saga still in progress re-arms rather than being left without a next wake-up");
    await Assert.That(emitter.LastScheduledFor.HasValue).IsTrue()
      .Because("the re-arm is scheduled for a future time, not fired at once");
  }

  // ── Stranded items: a lost worker is resolved, not the whole saga abandoned ──

  private static SagaCompletionWatchdogTickEvent _tickAtTheStallLimit(int completed, int failed) => new() {
    StreamId = _sagaId,
    SagaName = SAGA_NAME,
    EntityId = _entityId,
    RescheduleCount = 4,
    LastObservedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10),
    LastObservedCompleted = completed,
    LastObservedFailed = failed,
    ConsecutiveStallCount = 3,
  };

  private static SagaItemModel _item(string id, SagaItemState state) => new() {
    SagaId = _sagaId,
    SagaName = SAGA_NAME,
    ItemIdentifier = id,
    DisplayName = "Item " + id,
    State = state,
    StartedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(12),
    AttemptCount = 1,
  };

  /// <summary>
  /// An item whose worker was lost is failed with a reason, so the saga can finish; the saga itself
  /// is not abandoned for the sake of one item.
  /// </summary>
  /// <remarks>
  /// Reaching the stall limit means no item has moved across every watchdog check. An item still
  /// non-terminal then, with no terminal event in the store either, was being processed by a worker
  /// that is gone: nothing will ever finish it. Abandoning the saga discarded every item that did
  /// finish along with it.
  /// </remarks>
  [Test]
  public async Task MaxConsecutiveStalls_WithAStrandedItem_FailsItAndReArmsInsteadOfAbandoningAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 2, Failed: 0, InProgress: 1),
        items: [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Completed), _item("c", SagaItemState.Running)]),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>()).IsEmpty()
      .Because("one lost item must not throw away the items that finished");
    var failed = emitter.Published.OfType<TestItemFailedEvent>().Single();
    await Assert.That(failed.ItemIdentifier).IsEqualTo("c");
    await Assert.That(failed.ErrorMessage).Contains("lost")
      .Because("the failure has to say why it happened, or it reads as a domain error in the item itself");
    var next = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();
    await Assert.That(next.ConsecutiveStallCount).IsEqualTo(0)
      .Because("the failure needs time to land before the saga is judged stuck again");
  }

  /// <summary>
  /// Of two items left running, only the one with no terminal event anywhere is failed; the one the
  /// store already records as finished is left for the reconciler.
  /// </summary>
  /// <remarks>
  /// Both look identical in the item projection. The store tells them apart: one finished and only
  /// its projection row is behind, the other lost its worker. Failing the first would record a
  /// failure for work that succeeded.
  /// </remarks>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task MaxConsecutiveStalls_ItemAlreadyTerminalInTheStore_IsNotFailedAgainAsync() {
    using var processWide = new ProcessWideSagaNamespace();
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 3, Completed: 1, Failed: 0, InProgress: 2),
        items: [_item("a", SagaItemState.Completed), _item("finished", SagaItemState.Running), _item("lost", SagaItemState.Running)]),
      terminalReader: new KeyedTerminalReader(new Dictionary<Guid, SagaItemTerminalOutcome> {
        [SagaItemStreams.Of(_itemNamespace, _sagaId, "finished")] = SagaItemTerminalOutcome.Completed,
      }),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 },
      options: _hostOptions());

    processWide.RegisterElsewhere();
    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(1, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed)
      .Because("the precondition: the saga is not yet reconcilable, so resolution actually runs");
    await Assert.That(emitter.Published.OfType<TestItemFailedEvent>().Select(e => e.ItemIdentifier)).IsEquivalentTo(["lost"])
      .Because("the store already records 'finished' as done; failing it would report a failure for work that succeeded");
  }

  [Test]
  public async Task MaxConsecutiveStalls_ConsumerRedrivesTheItem_ItIsNotFailedAsync() {
    var emitter = new RecordingEmitter();
    var redriven = new List<string>();
    var svc = new TestSagaService(
      emitter,
      new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 2, Completed: 1, Failed: 0, InProgress: 1),
        items: [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Running)]),
      new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 2 }) {
      Redrive = item => { redriven.Add(item.ItemIdentifier); return true; },
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(1, 0), CancellationToken.None);

    await Assert.That(redriven).IsEquivalentTo(["b"]);
    await Assert.That(emitter.Published.OfType<TestItemFailedEvent>()).IsEmpty()
      .Because("a service that can re-dispatch the work decides; the item stays in progress");
    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
  }

  /// <summary>
  /// The whole path for a worker lost mid-item: the saga ends completed with one failure, never
  /// abandoned and never left running.
  /// </summary>
  /// <remarks>
  /// Before, a saga in this state sat at "in progress" indefinitely: the item was marked started,
  /// the message that would finish it was gone with its worker, nothing retried it and nothing
  /// dead-lettered it. Now the stall limit resolves the item and the next check completes the saga.
  /// </remarks>
  [Test]
  public async Task StrandedByALostWorker_EndsCompletedWithOneFailure_NotAbandonedAsync() {
    var repository = new MutableItemRepository(
      new SagaItemAggregate(Total: 3, Completed: 2, Failed: 0, InProgress: 1),
      [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Completed), _item("c", SagaItemState.Running)]);
    var (svc, emitter) = _buildService(repository, new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var first = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 0), CancellationToken.None);
    var next = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single();

    // The failed-item event lands, and the item projection catches up with it.
    repository.Agg = new SagaItemAggregate(Total: 3, Completed: 2, Failed: 1, InProgress: 0);
    repository.Items = [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Completed), _item("c", SagaItemState.Failed)];
    var second = await svc.TryRecoverViaWatchdogTickAsync(next, CancellationToken.None);

    await Assert.That(first).IsEqualTo(WatchdogTickOutcome.ReArmed);
    await Assert.That(second).IsEqualTo(WatchdogTickOutcome.Recovered);
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>()).IsEmpty();
    var completed = emitter.Published.OfType<TestCompletedEvent>().Single();
    await Assert.That(completed.CompletedItems).IsEqualTo(2);
    await Assert.That(completed.FailedItems).IsEqualTo(1)
      .Because("the saga reports the lost item as a failure rather than hiding it or hanging on it");
  }

  /// <summary>
  /// When failing the stranded item is what finishes the saga, it completes on the same tick rather
  /// than waiting for another.
  /// </summary>
  [Test]
  public async Task MaxConsecutiveStalls_FailingTheStrandedItemFinishesTheSaga_CompletesAtOnceAsync() {
    var repository = new MutableItemRepository(
      new SagaItemAggregate(Total: 2, Completed: 1, Failed: 0, InProgress: 1),
      [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Running)]);
    // The item projection applies the failure as soon as it is published, as an inline projection would.
    var emitter = new RecordingEmitter {
      OnPublished = evt => {
        if (evt is TestItemFailedEvent) {
          repository.Agg = new SagaItemAggregate(Total: 2, Completed: 1, Failed: 1, InProgress: 0);
          repository.Items = [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Failed)];
        }
      },
    };
    var svc = new TestSagaService(emitter, repository, new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 2 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(1, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Recovered);
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>()).IsEmpty()
      .Because("a finished saga needs no further wake-up");
    await Assert.That(emitter.Published.OfType<TestCompletedEvent>().Single().FailedItems).IsEqualTo(1);
  }

  /// <summary>
  /// Without an item repository nothing can be enumerated, so the stall limit abandons exactly as it
  /// always did.
  /// </summary>
  [Test]
  public async Task MaxConsecutiveStalls_WithNoItemRepository_StallsAsBeforeAsync() {
    var emitter = new RecordingEmitter();
    var svc = new TestSagaService(emitter, itemRepository: null!, new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(0, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Stalled);
    await Assert.That(emitter.Published.OfType<TestItemFailedEvent>()).IsEmpty();
  }

  /// <summary>
  /// Without a terminal reader there is no store to consult, and a stranded item is still resolved.
  /// </summary>
  [Test]
  public async Task MaxConsecutiveStalls_WithNoTerminalReader_StillFailsTheStrandedItemAsync() {
    var emitter = new RecordingEmitter();
    var svc = new TestSagaService(emitter,
      new FakeItemRepository(
        agg: new SagaItemAggregate(Total: 2, Completed: 1, Failed: 0, InProgress: 1),
        items: [_item("a", SagaItemState.Completed), _item("b", SagaItemState.Pending)]),
      terminalReader: null!,
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 2 });

    await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(1, 0), CancellationToken.None);

    await Assert.That(emitter.Published.OfType<TestItemFailedEvent>().Single().ItemIdentifier).IsEqualTo("b")
      .Because("an item never dispatched is as stranded as one whose worker died");
  }

  // ── Items that never got a row: the fan-out stopped before starting them ──

  private static List<SagaItemModel> _rows(int completed, int failed, int offset = 0) => [
    .. Enumerable.Range(offset, completed).Select(i => _item($"i{i:D3}", SagaItemState.Completed)),
    .. Enumerable.Range(offset + completed, failed).Select(i => _item($"i{i:D3}", SagaItemState.Failed)),
  ];

  /// <summary>
  /// A saga whose fan-out stopped partway completes, with the items that never started counted as
  /// failed, instead of being abandoned with every finished item discarded.
  /// </summary>
  /// <remarks>
  /// The worker died after starting 337 of 350 items. The reconciler counts terminal rows against the
  /// saga's total and can never reach it, and stranded-item resolution only looks at rows that exist,
  /// so it resolved nothing and the saga was abandoned. With every recorded row terminal at the stall
  /// limit, nothing else can move: the 13 items with no row were never going to start.
  /// </remarks>
  [Test]
  public async Task MaxConsecutiveStalls_ItemsWithNoRow_AreFailedAndTheSagaCompletesAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(new SagaItemAggregate(Total: 337, Completed: 336, Failed: 1, InProgress: 0), _rows(336, 1)),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 350 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(336, 1), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Recovered);
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>()).IsEmpty()
      .Because("abandoning would discard the 336 items that finished over 13 that were never started");
    var completed = emitter.Published.OfType<TestCompletedEvent>().Single();
    await Assert.That(completed.FinalStatus).IsEqualTo(SagaStatus.CompletedWithFailures);
    await Assert.That(completed.CompletedItems).IsEqualTo(336);
    await Assert.That(completed.FailedItems).IsEqualTo(14)
      .Because("the one item that failed and the 13 that never started are all items that did not complete");
    await Assert.That(completed.TotalItems).IsEqualTo(350);
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>()).IsEmpty();
  }

  /// <summary>
  /// A service that can say which items the saga was started with has each one that never got a row
  /// failed by name, as a stranded item is, so the failure shows against the item itself.
  /// </summary>
  /// <remarks>
  /// Preferred over counting the missing items as failed: each gets a failed event and an item row, so
  /// an operator can see which items did not run. A missing item the store already records as
  /// terminal is left alone, and one the service re-dispatches stays in progress.
  /// </remarks>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task MaxConsecutiveStalls_ExpectedItemsKnown_FailsEachItemThatNeverGotARowAsync() {
    using var processWide = new ProcessWideSagaNamespace();
    var expected = Enumerable.Range(0, 350).Select(i => $"i{i:D3}").ToList();
    var emitter = new RecordingEmitter();
    var redriven = new List<string>();
    var svc = new TestSagaService(
      emitter,
      new FakeItemRepository(new SagaItemAggregate(Total: 337, Completed: 336, Failed: 1, InProgress: 0), _rows(336, 1)),
      new KeyedTerminalReader(new Dictionary<Guid, SagaItemTerminalOutcome> {
        [SagaItemStreams.Of(_itemNamespace, _sagaId, "i337")] = SagaItemTerminalOutcome.Completed,
      }),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 350 },
      _hostOptions()) {
      ExpectedItems = [.. expected, "i349"],
      Redrive = item => {
        redriven.Add(item.ItemIdentifier);
        return item.ItemIdentifier == "i338";
      },
    };

    processWide.RegisterElsewhere();
    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(336, 1), CancellationToken.None);

    var failed = emitter.Published.OfType<TestItemFailedEvent>().ToList();
    await Assert.That(failed.Select(f => f.ItemIdentifier)).IsEquivalentTo(expected.Skip(339))
      .Because("i337 is already terminal in the store and i338 was re-dispatched; the other eleven never started");
    await Assert.That(failed.All(f => f.ErrorMessage.Contains("never started", StringComparison.Ordinal))).IsTrue()
      .Because("the reason has to say the item was never started, not that its worker was lost");
    await Assert.That(redriven).IsEquivalentTo(expected.Skip(338))
      .Because("an item with no row is offered for re-dispatch like a stranded one, and a duplicate expected id is offered once");
    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed)
      .Because("the failures need time to land before the saga is judged again");
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Single().ConsecutiveStallCount).IsEqualTo(0);
    await Assert.That(emitter.Published.OfType<SagaCompletionStalledEvent>()).IsEmpty();
  }

  /// <summary>
  /// A row the store already records as finished counts as it finished when the missing items are
  /// counted as failed: its projection row is merely behind.
  /// </summary>
  [Test]
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task MaxConsecutiveStalls_ItemsWithNoRowAndARowBehindTheStore_CountsWhatTheStoreRecordsAsync() {
    using var processWide = new ProcessWideSagaNamespace();
    var rows = new List<SagaItemModel>(_rows(2, 0)) { _item("done-in-store", SagaItemState.Running), _item("failed-in-store", SagaItemState.Running) };
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(new SagaItemAggregate(Total: 4, Completed: 2, Failed: 0, InProgress: 2), rows),
      terminalReader: new KeyedTerminalReader(new Dictionary<Guid, SagaItemTerminalOutcome> {
        [SagaItemStreams.Of(_itemNamespace, _sagaId, "done-in-store")] = SagaItemTerminalOutcome.Completed,
        [SagaItemStreams.Of(_itemNamespace, _sagaId, "failed-in-store")] = SagaItemTerminalOutcome.Failed,
      }),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 6 },
      options: _hostOptions());

    processWide.RegisterElsewhere();
    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Recovered);
    var completed = emitter.Published.OfType<TestCompletedEvent>().Single();
    await Assert.That(completed.CompletedItems).IsEqualTo(3);
    await Assert.That(completed.FailedItems).IsEqualTo(3);
  }

  /// <summary>Without a terminal reader the recorded rows alone are counted.</summary>
  [Test]
  public async Task MaxConsecutiveStalls_ItemsWithNoRowAndNoTerminalReader_CompletesFromTheRowsAsync() {
    var emitter = new RecordingEmitter();
    var svc = new TestSagaService(emitter,
      new FakeItemRepository(new SagaItemAggregate(Total: 3, Completed: 2, Failed: 1, InProgress: 0), _rows(2, 1)),
      terminalReader: null!,
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 5 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 1), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Recovered);
    await Assert.That(emitter.Published.OfType<TestCompletedEvent>().Single().FailedItems).IsEqualTo(3);
  }

  /// <summary>
  /// A saga that recorded no item row at all is abandoned, not completed: with nothing recorded there
  /// is no evidence to complete it on, unless the service can say which items it expected.
  /// </summary>
  [Test]
  public async Task MaxConsecutiveStalls_NoItemRowAtAll_IsStalledUnlessTheExpectedItemsAreKnownAsync() {
    var (svc, emitter) = _buildService(
      itemRepository: new FakeItemRepository(new SagaItemAggregate(Total: 0, Completed: 0, Failed: 0, InProgress: 0), items: []),
      terminalReader: new FakeTerminalReader(),
      projection: new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 2 });
    var knowing = new TestSagaService(new RecordingEmitter(),
      new FakeItemRepository(new SagaItemAggregate(Total: 0, Completed: 0, Failed: 0, InProgress: 0), items: []),
      new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 2 }) {
      ExpectedItems = ["a", "b"],
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(0, 0), CancellationToken.None);
    var knowingOutcome = await knowing.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(0, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Stalled);
    await Assert.That(emitter.Published.OfType<TestCompletedEvent>()).IsEmpty();
    await Assert.That(knowingOutcome).IsEqualTo(WatchdogTickOutcome.ReArmed)
      .Because("with the expected items known, each is failed by name and the saga completes once the failures land");
  }

  /// <summary>
  /// Counting the missing items as failed needs the saga's total, so a saga whose total cannot be read
  /// is abandoned as before.
  /// </summary>
  /// <param name="noLoader">The service has no projection loader, rather than a saga with no known total.</param>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task MaxConsecutiveStalls_ItemsWithNoRowButNoKnownTotal_IsStalledAsync(bool noLoader) {
    var emitter = new RecordingEmitter();
    var svc = new TestSagaService(emitter,
      new FakeItemRepository(new SagaItemAggregate(Total: 2, Completed: 2, Failed: 0, InProgress: 0), _rows(2, 0)),
      new FakeTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 0 }) {
      NoProjectionLoader = noLoader,
    };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.Stalled);
    await Assert.That(emitter.Published.OfType<TestCompletedEvent>()).IsEmpty();
  }

  // ── Closure is read before progress (#2690) ────────────────────────────

  /// <summary>
  /// A closed run whose item progress was reclaimed ends its chain on the closure read alone: the
  /// projection's counts, the item repository and the item streams are never consulted, so a missing
  /// terminal event can never read as "not terminal" and strand the tick.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-closed-marker-is-a-claim</docs>
  [Test]
  public async Task ClosedRun_ItemProgressReclaimed_TickEndsTheChainWithoutReadingAnItemStreamAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero))));
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(SAGA_NAME, _sagaId), Guid.CreateVersion7(), CancellationToken.None);
    var svc = new TestSagaService(emitter,
      new ThrowingItemRepository(),
      new ThrowingTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(0, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published).IsEmpty().Because("a closed run gets no next tick, no stall and no completion");
  }

  /// <summary>A projection that records the closure ends the chain before any claim is read.</summary>
  [Test]
  public async Task ClosedRun_ProjectionRecordsClosure_TickEndsTheChainWithoutReadingClaimsAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero))));
    var svc = new TestSagaService(emitter, new ThrowingItemRepository(), new ThrowingTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3, ClosedAt = DateTimeOffset.UnixEpoch });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(0, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.ClaimReads).IsEmpty();
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>
  /// A run whose ending was decided but whose winner died before its follow-ups (final, not closed) is
  /// finished by the next tick: it reads the finality claim's holder, runs that ending's follow-ups and
  /// closes the run, without deciding a second time.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-one-claim-decides-the-ending</docs>
  [Test]
  public async Task FinalUnclosedRun_TickReadsTheHolderAndFinishesThatDecisionAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero))));
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(SAGA_NAME, _sagaId),
      SagaFinalityGuard.HolderId(SAGA_NAME, _sagaId, SagaStatus.CompletedWithFailures), CancellationToken.None);
    var svc = new TestSagaService(emitter,
      new FakeItemRepository(new SagaItemAggregate(Total: 3, Completed: 2, Failed: 1, InProgress: 0), items: []),
      new ThrowingTerminalReader(),
      new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = _entityId, TotalItems = 3 });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 1), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published.OfType<TestCompletedEvent>()).IsEmpty().Because("the ending was decided once already");
    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That(closed.FinalStatus).IsEqualTo(SagaStatus.CompletedWithFailures);
    await Assert.That((closed.TotalItems, closed.CompletedItems, closed.FailedItems)).IsEqualTo((3, 2, 1));
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>()).IsEmpty();
  }

  /// <summary>
  /// A final, unclosed run whose holder the store cannot read is left for an operator: the tick logs it
  /// and ends the chain rather than guess between commit and rollback.
  /// </summary>
  [Test]
  public async Task FinalUnclosedRun_StoreCannotReadHolders_TickLogsAndLeavesItAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero)))) { CannotReadHolders = true };
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(SAGA_NAME, _sagaId),
      SagaFinalityGuard.HolderId(SAGA_NAME, _sagaId, SagaStatus.Completed), CancellationToken.None);
    var logger = new CapturingLogger();
    var svc = new TestSagaService(emitter, new ThrowingItemRepository(), new ThrowingTerminalReader(),
      projection: null, options: null, logger: logger) { NoProjectionLoader = true };

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(0, 0), CancellationToken.None);
    var recovered = await svc.TryRecoverViaWatchdogAsync(new SagaContext(_sagaId, _entityId), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AwaitingOperator);
    await Assert.That(recovered).IsFalse();
    await Assert.That(emitter.Published).IsEmpty();
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(_sagaId.ToString(), StringComparison.Ordinal))).IsTrue()
      .Because("a run left for an operator is one the operator has to be told about");
  }

  /// <summary>
  /// Mixed fleet: a run an instance of the previous release completed (its finality claim held under no
  /// holder this release can name) is closed by the next tick a newer instance handles, from the ending
  /// its projection recorded.
  /// </summary>
  [Test]
  public async Task CompletedByAnOlderInstance_TickClosesItFromTheProjectionAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero))));
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(SAGA_NAME, _sagaId), Guid.CreateVersion7(), CancellationToken.None);
    var svc = new TestSagaService(emitter,
      new FakeItemRepository(new SagaItemAggregate(Total: 2, Completed: 2, Failed: 0, InProgress: 0), items: []),
      new ThrowingTerminalReader(),
      new BaseSagaModel {
        Id = _sagaId,
        SagaName = SAGA_NAME,
        EntityId = _entityId,
        TotalItems = 2,
        CompletedItems = 2,
        Status = SagaStatus.Completed,
        CompletionEventDispatched = true,
        CreatedAt = DateTimeOffset.UnixEpoch,
        CompletedAt = DateTimeOffset.UnixEpoch.AddMinutes(9),
      });

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(_tickAtTheStallLimit(2, 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That(closed.FinalStatus).IsEqualTo(SagaStatus.Completed);
    await Assert.That((closed.TotalItems, closed.CompletedItems, closed.FailedItems)).IsEqualTo((2, 2, 0));
    await Assert.That(closed.InitiatedAt).IsEqualTo((DateTimeOffset?)DateTimeOffset.UnixEpoch);
    await Assert.That(closed.FinalAt).IsEqualTo(DateTimeOffset.UnixEpoch.AddMinutes(9))
      .Because("the ending was decided when the projection recorded the completion, not when the tick closed it");
  }

  private sealed class ThrowingItemRepository : ISagaItemRepository {
    public Task<SagaItemAggregate> GetAggregateForSagaAsync(Guid sagaId, CancellationToken cancellationToken)
      => throw new InvalidOperationException("a closed run's item rows are never read");
    public Task<IReadOnlyList<SagaItemModel>> GetItemsAsync(Guid sagaId, CancellationToken cancellationToken)
      => throw new InvalidOperationException("a closed run's item rows are never read");
  }

  private sealed class ThrowingTerminalReader : ISagaItemTerminalReader {
    public Task<SagaItemTerminalOutcome> CheckAsync(Guid perItemStreamId, CancellationToken cancellationToken)
      => throw new InvalidOperationException("a closed or final run's item streams are never read");
  }

  private sealed class CapturingLogger : ILogger {
    private readonly Lock _lock = new();
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    public IReadOnlyList<(LogLevel Level, string Message)> Entries {
      get {
        lock (_lock) {
          return [.. _entries];
        }
      }
    }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_lock) {
        _entries.Add((logLevel, formatter(state, exception)));
      }
    }
  }

  // ── Builder + test doubles ─────────────────────────────────────────────

  /// <summary>
  /// Options as a host's <c>AddWhizbangSagas</c> registers them, under a namespace of their own, so the service derives
  /// per-item stream ids the way the test keys its reader rather than through the process-wide namespace, which any
  /// registration elsewhere in the process can change mid-test (see <see cref="ProcessWideSagaNamespace"/>).
  /// </summary>
  private static SagaOptions _hostOptions() =>
    new() { PerItemStreamNamespace = _itemNamespace, RegisteredWithHost = true };

  private static (TestSagaService, RecordingEmitter) _buildService(
      ISagaItemRepository itemRepository,
      ISagaItemTerminalReader terminalReader,
      BaseSagaModel? projection,
      SagaOptions? options = null) {
    var emitter = new RecordingEmitter();
    var svc = new TestSagaService(emitter, itemRepository, terminalReader, projection, options);
    return (svc, emitter);
  }

  private sealed class FakeItemRepository(SagaItemAggregate agg, IReadOnlyList<SagaItemModel> items) : ISagaItemRepository {
    public Task<SagaItemAggregate> GetAggregateForSagaAsync(Guid sagaId, CancellationToken cancellationToken)
      => Task.FromResult(agg);
    public Task<IReadOnlyList<SagaItemModel>> GetItemsAsync(Guid sagaId, CancellationToken cancellationToken)
      => Task.FromResult(items);
  }

  private sealed class FakeTerminalReader : ISagaItemTerminalReader {
    public Task<SagaItemTerminalOutcome> CheckAsync(Guid perItemStreamId, CancellationToken cancellationToken)
      => Task.FromResult(SagaItemTerminalOutcome.NotTerminal);
  }

  private sealed class KeyedTerminalReader(IReadOnlyDictionary<Guid, SagaItemTerminalOutcome> outcomes) : ISagaItemTerminalReader {
    public Task<SagaItemTerminalOutcome> CheckAsync(Guid perItemStreamId, CancellationToken cancellationToken)
      => Task.FromResult(outcomes.TryGetValue(perItemStreamId, out var outcome) ? outcome : SagaItemTerminalOutcome.NotTerminal);
  }

  private sealed class MutableItemRepository(SagaItemAggregate agg, IReadOnlyList<SagaItemModel> items) : ISagaItemRepository {
    public SagaItemAggregate Agg { get; set; } = agg;
    public IReadOnlyList<SagaItemModel> Items { get; set; } = items;
    public Task<SagaItemAggregate> GetAggregateForSagaAsync(Guid sagaId, CancellationToken cancellationToken)
      => Task.FromResult(Agg);
    public Task<IReadOnlyList<SagaItemModel>> GetItemsAsync(Guid sagaId, CancellationToken cancellationToken)
      => Task.FromResult(Items);
  }

  private sealed class RecordingEmitter : ISagaEventEmitter {
    public List<IEvent> Published { get; } = [];
    public DateTimeOffset? LastScheduledFor { get; private set; }
    public Action<IEvent>? OnPublished { get; init; }
    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent {
      Published.Add(eventData);
      OnPublished?.Invoke(eventData);
      return Task.CompletedTask;
    }
    public Task PublishAsync<TEvent>(TEvent eventData, DateTimeOffset? scheduledFor) where TEvent : IEvent {
      Published.Add(eventData);
      LastScheduledFor = scheduledFor;
      return Task.CompletedTask;
    }
    public List<string> ClaimKeys { get; } = [];
    public bool WinClaims { get; init; } = true;
    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent {
      ClaimKeys.Add(claimKey);
      if (WinClaims) {
        Published.Add(eventData);
      }
      return Task.FromResult(WinClaims);
    }
  }

  // Test event types match the TryRecoverViaWatchdogAsyncTests fixture; this is
  // intentionally duplicated to keep each test fixture self-contained.

  private sealed class TestInitiatedEvent : ISagaInitiatedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public IReadOnlyList<string> ItemIdentifiers { get; set; } = [];
    public IReadOnlyList<string>? HookNames { get; set; }
    public int TotalItems { get; set; }
  }
  private sealed class TestItemsDispatchedEvent : ISagaItemsDispatchedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public int TotalItems { get; set; }
    public int SuccessfullyDispatched { get; set; }
    public int FailedToDispatch { get; set; }
  }
  private sealed class TestItemStartedEvent : ISagaItemStartedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public Guid SagaId { get; set; }
    public string ItemIdentifier { get; set; } = "";
    public string? DisplayName { get; set; }
  }
  private sealed class TestItemCompletedEvent : ISagaItemCompletedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public Guid SagaId { get; set; }
    public string ItemIdentifier { get; set; } = "";
    public string? DisplayName { get; set; }
  }
  private sealed class TestItemFailedEvent : ISagaItemFailedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public Guid SagaId { get; set; }
    public string ItemIdentifier { get; set; } = "";
    public string? DisplayName { get; set; }
    public string ErrorMessage { get; set; } = "";
    public string? ErrorDetails { get; set; }
  }
  private sealed class TestCompletedEvent : ISagaCompletedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public SagaStatus FinalStatus { get; set; }
    public string? CompletedByItemIdentifier { get; set; }
    public int CompletedItems { get; set; }
    public int FailedItems { get; set; }
    public int TotalItems { get; set; }
  }
  private sealed class TestResetEvent : ISagaResetEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public string ItemIdentifier { get; set; } = "";
    public SagaItemState PreviousStatus { get; set; }
  }
  private sealed class TestHookStartedEvent : ISagaHookStartedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public string HookName { get; set; } = "";
    public string? DisplayName { get; set; }
  }
  private sealed class TestHookCompletedEvent : ISagaHookCompletedEvent {
    public string SagaName { get; set; } = SAGA_NAME;
    public Guid EntityId { get; set; }
    public string HookName { get; set; } = "";
    public string? DisplayName { get; set; }
    public SagaItemState Status { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorDetails { get; set; }
  }

  private sealed class TestSagaService(
      ISagaEventEmitter emitter,
      ISagaItemRepository itemRepository,
      ISagaItemTerminalReader terminalReader,
      BaseSagaModel? projection,
      SagaOptions? options = null,
      ILogger? logger = null)
    : BaseSagaService<TestInitiatedEvent, TestItemsDispatchedEvent, TestItemStartedEvent, TestItemCompletedEvent,
                      TestItemFailedEvent, TestCompletedEvent, TestResetEvent, TestHookStartedEvent, TestHookCompletedEvent>(
        SAGA_NAME, emitter, itemRepository, terminalReader, options ?? new SagaOptions(), logger ?? NullLogger<TestSagaService>.Instance) {

    private readonly BaseSagaModel? _projection = projection;

    /// <summary>When set, stands in for a service that can re-dispatch a stranded item's work.</summary>
    public Func<SagaItemModel, bool>? Redrive { get; init; }

    /// <summary>When set, stands in for a service that knows every item the saga was started with.</summary>
    public IReadOnlyList<string>? ExpectedItems { get; init; }

    /// <summary>When set, reads the projection through the framework default, as a service with no loader does.</summary>
    public bool NoProjectionLoader { get; init; }

    protected override Task<IReadOnlyList<string>?> LoadExpectedItemIdentifiersAsync(SagaContext ctx, CancellationToken cancellationToken)
      => ExpectedItems is null ? base.LoadExpectedItemIdentifiersAsync(ctx, cancellationToken) : Task.FromResult<IReadOnlyList<string>?>(ExpectedItems);

    protected override Task<bool> TryRedriveStrandedItemAsync(SagaContext ctx, SagaItemModel item, CancellationToken cancellationToken)
      => Redrive is null ? base.TryRedriveStrandedItemAsync(ctx, item, cancellationToken) : Task.FromResult(Redrive(item));

    protected override Task<BaseSagaModel?> LoadProjectionAsync(Guid sagaId, CancellationToken cancellationToken)
      => NoProjectionLoader ? base.LoadProjectionAsync(sagaId, cancellationToken) : Task.FromResult(_projection);

    protected override TestInitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count, HookNames = hookNames };
    protected override TestItemsDispatchedEvent BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, TotalItems = totalItems, SuccessfullyDispatched = successfullyDispatched, FailedToDispatch = failedToDispatch };
    protected override TestItemStartedEvent BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, DisplayName = displayName };
    protected override TestItemCompletedEvent BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, DisplayName = displayName };
    protected override TestItemFailedEvent BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, DisplayName = displayName, ErrorMessage = errorMessage, ErrorDetails = errorDetails };
    protected override TestCompletedEvent BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, FinalStatus = finalStatus, CompletedByItemIdentifier = completedByItemIdentifier, CompletedItems = completedItems, FailedItems = failedItems, TotalItems = totalItems };
    protected override TestResetEvent BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, ItemIdentifier = itemIdentifier, PreviousStatus = previousStatus };
    protected override TestHookStartedEvent BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, HookName = hookName, DisplayName = displayName };
    protected override TestHookCompletedEvent BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, HookName = hookName, Status = status, ErrorMessage = errorMessage, ErrorDetails = errorDetails };
  }
}
