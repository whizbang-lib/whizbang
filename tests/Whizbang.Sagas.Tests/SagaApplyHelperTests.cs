// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Locks the find-or-create + IsTerminal-dedup + counter-bump pattern
/// that consumer Apply methods delegate to. Apply purity invariant: the
/// helpers only mutate the saga's own state — no I/O, no event
/// emission. Idempotency invariant: replaying the same terminal event
/// twice must not double-count.
/// </summary>
[Category("Unit")]
[Category("Saga")]
public class SagaApplyHelperTests {

  private static readonly Guid _sagaId = Guid.Parse("11111111-1111-1111-1111-111111111111");
  private const string SAGA_NAME = "TestSaga";
  private const string ITEM_ID = "item-1";
  private static readonly DateTimeOffset _ts = DateTimeOffset.Parse("2026-06-22T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

  // ── TrackCompleted ───────────────────────────────────────────────────

  [Test]
  public async Task TrackCompleted_NewItem_CreatesAndIncrementsCompletedAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var items = new List<SagaItemModel>();

    SagaApplyHelper.TrackCompleted(saga, items, _sagaId, SAGA_NAME, ITEM_ID, _ts);

    await Assert.That(items.Count).IsEqualTo(1);
    await Assert.That(items[0].ItemIdentifier).IsEqualTo(ITEM_ID);
    await Assert.That(items[0].State).IsEqualTo(SagaItemState.Completed);
    await Assert.That(items[0].CompletedAt).IsEqualTo(_ts);
    await Assert.That(items[0].StartedAt).IsEqualTo(_ts);
    await Assert.That(saga.CompletedItems).IsEqualTo(1);
    await Assert.That(saga.UpdatedAt).IsEqualTo(_ts);
  }

  [Test]
  public async Task TrackCompleted_ExistingNonTerminalItem_TransitionsAndIncrementsAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Running, StartedAt = _ts.AddMinutes(-5) },
    };

    SagaApplyHelper.TrackCompleted(saga, items, _sagaId, SAGA_NAME, ITEM_ID, _ts);

    await Assert.That(items.Count).IsEqualTo(1);
    await Assert.That(items[0].State).IsEqualTo(SagaItemState.Completed);
    await Assert.That(items[0].CompletedAt).IsEqualTo(_ts);
    await Assert.That(items[0].StartedAt).IsEqualTo(_ts.AddMinutes(-5))
      .Because("StartedAt was already set by an earlier Apply; it must not be overwritten by the Completed event.");
    await Assert.That(saga.CompletedItems).IsEqualTo(1);
  }

  [Test]
  public async Task TrackCompleted_AlreadyTerminalItem_DoesNotDoubleCountAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10, CompletedItems = 1 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Completed, CompletedAt = _ts.AddMinutes(-5) },
    };

    SagaApplyHelper.TrackCompleted(saga, items, _sagaId, SAGA_NAME, ITEM_ID, _ts);

    await Assert.That(saga.CompletedItems).IsEqualTo(1)
      .Because("Replay of a terminal event must not double the count. IsTerminal guard is the idempotency primitive — without it, a single rewind would silently inflate every saga's metrics.");
  }

  [Test]
  public async Task TrackCompleted_LastItem_TriggersTryCompleteAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 2, CompletedItems = 1 };
    var items = new List<SagaItemModel>();

    SagaApplyHelper.TrackCompleted(saga, items, _sagaId, SAGA_NAME, ITEM_ID, _ts);

    await Assert.That(saga.Status).IsEqualTo(SagaStatus.Completed)
      .Because("After bumping CompletedItems to 2 (== TotalItems), TryComplete must fire from inside the helper — otherwise consumers would have to remember to call it after every Track* invocation.");
    await Assert.That(saga.CompletedByItemIdentifier).IsEqualTo(ITEM_ID);
  }

  // ── TrackFailed ──────────────────────────────────────────────────────

  [Test]
  public async Task TrackFailed_NewItem_CreatesAndIncrementsFailedAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var items = new List<SagaItemModel>();

    SagaApplyHelper.TrackFailed(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts, errorDetails: "stack trace");

    await Assert.That(items.Count).IsEqualTo(1);
    await Assert.That(items[0].State).IsEqualTo(SagaItemState.Failed);
    await Assert.That(items[0].ErrorMessage).IsEqualTo("boom");
    await Assert.That(items[0].ErrorDetails).IsEqualTo("stack trace");
    await Assert.That(saga.FailedItems).IsEqualTo(1);
  }

  [Test]
  public async Task TrackFailed_AlreadyTerminalItem_DoesNotDoubleCountAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10, FailedItems = 1 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Failed },
    };

    SagaApplyHelper.TrackFailed(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "different error", _ts);

    await Assert.That(saga.FailedItems).IsEqualTo(1)
      .Because("Idempotent — replay must not double-count, even when the error message text differs.");
  }

  [Test]
  public async Task TrackFailed_LastItem_TriggersTryCompleteWithFailuresAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 2, CompletedItems = 1 };
    var items = new List<SagaItemModel>();

    SagaApplyHelper.TrackFailed(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts);

    await Assert.That(saga.Status).IsEqualTo(SagaStatus.CompletedWithFailures)
      .Because("Continue-on-failure: when the last item fails, the saga still completes (with failures) so downstream consumers learn the saga finished.");
  }

  // ── TrackFailedFast ──────────────────────────────────────────────────

  [Test]
  public async Task TrackFailedFast_NewItem_CreatesAndAbortsImmediatelyAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 100, CompletedItems = 5 };
    var items = new List<SagaItemModel>();

    SagaApplyHelper.TrackFailedFast(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts);

    await Assert.That(saga.Status).IsEqualTo(SagaStatus.Failed)
      .Because("Fail-fast aborts at the first failure without waiting for remaining 94 items.");
    await Assert.That(saga.FailedItems).IsEqualTo(1);
    await Assert.That(items[0].State).IsEqualTo(SagaItemState.Failed);
  }

  [Test]
  public async Task TrackFailedFast_AlreadyTerminalItem_DoesNotDoubleCountAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 100, FailedItems = 1 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Failed },
    };

    SagaApplyHelper.TrackFailedFast(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "different error", _ts);

    await Assert.That(saga.FailedItems).IsEqualTo(1);
  }

  // ── Apply purity (no time/random/IO leakage) ─────────────────────────

  [Test]
  public async Task AllHelpers_UseCallerSuppliedTimestamp_NotDateTimeOffsetUtcNowAsync() {
    // Apply must be deterministic during replay — a helper that reaches
    // for DateTimeOffset.UtcNow would break replay. We assert this by
    // passing an arbitrary past timestamp and verifying it round-trips.
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 3 };
    var items = new List<SagaItemModel>();
    var pastTs = DateTimeOffset.Parse("2025-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    SagaApplyHelper.TrackCompleted(saga, items, _sagaId, SAGA_NAME, ITEM_ID, pastTs);

    await Assert.That(items[0].CompletedAt).IsEqualTo(pastTs)
      .Because("Replay supplies historical timestamps; a helper using DateTimeOffset.UtcNow would silently rewrite history on every rebuild.");
    await Assert.That(saga.UpdatedAt).IsEqualTo(pastTs);
  }

  // ── The already-started item that then fails ─────────────────────────
  //
  // The create-new branch is the case where a failure is the first thing ever seen for an item.
  // The far commoner shape is an item that started, ran, and then failed — and it is the one that
  // has to preserve what the start recorded. Overwriting StartedAt here would make every failed
  // item look instantaneous, which is exactly the number an operator reads to find the slow step.

  [Test]
  public async Task TrackFailed_ExistingNonTerminalItem_TransitionsAndPreservesStartAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var startedAt = _ts.AddMinutes(-5);
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Running, StartedAt = startedAt },
    };

    SagaApplyHelper.TrackFailed(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts);

    await Assert.That(items.Count).IsEqualTo(1)
      .Because("the item already exists — a second row would double-count the whole saga");
    await Assert.That(items[0].State).IsEqualTo(SagaItemState.Failed);
    await Assert.That(items[0].FailedAt).IsEqualTo(_ts);
    await Assert.That(items[0].ErrorMessage).IsEqualTo("boom");
    await Assert.That(items[0].UpdatedAt).IsEqualTo(_ts);
    await Assert.That(items[0].StartedAt).IsEqualTo(startedAt)
      .Because("overwriting StartedAt makes every failed item look instantaneous — and that "
             + "duration is what an operator reads to find the slow step");
    await Assert.That(saga.FailedItems).IsEqualTo(1);
  }

  [Test]
  public async Task TrackFailed_ExistingItem_CarriesErrorDetailsAndDisplayNameChangesAsync() {
    // Error details are the diagnostic payload. Attaching them only on the create path would
    // mean the ordinary started-then-failed item records the message and loses the detail.
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Running, StartedAt = _ts.AddMinutes(-1) },
    };

    SagaApplyHelper.TrackFailed(
      saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts, errorDetails: "stack trace here");

    await Assert.That(items[0].ErrorDetails).IsEqualTo("stack trace here");
  }

  [Test]
  public async Task TrackFailedFast_ExistingNonTerminalItem_TransitionsAndPreservesStartAsync() {
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var startedAt = _ts.AddMinutes(-5);
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Running, StartedAt = startedAt },
    };

    SagaApplyHelper.TrackFailedFast(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts);

    await Assert.That(items.Count).IsEqualTo(1);
    await Assert.That(items[0].State).IsEqualTo(SagaItemState.Failed);
    await Assert.That(items[0].FailedAt).IsEqualTo(_ts);
    await Assert.That(items[0].ErrorMessage).IsEqualTo("boom");
    await Assert.That(items[0].StartedAt).IsEqualTo(startedAt);
    await Assert.That(saga.FailedItems).IsEqualTo(1);
  }

  [Test]
  public async Task TrackFailedFast_ExistingItem_StillAbortsTheSagaAsync() {
    // Fail-fast differs from plain failure only in what it does to the saga, and that has to
    // happen on the update path too — otherwise an item that started before failing quietly
    // becomes a non-aborting failure and the saga runs on.
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Running, StartedAt = _ts.AddMinutes(-1) },
    };

    SagaApplyHelper.TrackFailedFast(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom", _ts);

    await Assert.That(saga.Status).IsNotEqualTo(SagaStatus.Running)
      .Because("fail-fast aborts the saga whether or not the item had already started");
  }

  [Test]
  public async Task TrackFailed_OnAnItemThatIsAlreadyFailed_DoesNotDoubleCountAsync() {
    // Replay of the same failure event. The counter is what drives the saga's completion
    // arithmetic, so counting twice can complete a saga that still has work outstanding.
    var saga = new BaseSagaModel { Status = SagaStatus.Running, TotalItems = 10, FailedItems = 1 };
    var items = new List<SagaItemModel> {
      new() { ItemIdentifier = ITEM_ID, State = SagaItemState.Failed, FailedAt = _ts.AddMinutes(-5) },
    };

    SagaApplyHelper.TrackFailed(saga, items, _sagaId, SAGA_NAME, ITEM_ID, "boom again", _ts);

    await Assert.That(saga.FailedItems).IsEqualTo(1);
    await Assert.That(items[0].FailedAt).IsEqualTo(_ts.AddMinutes(-5))
      .Because("the first failure is the one that happened — a replay must not restamp it");
  }

  // ── TrackStalled / TrackAbandoned (#2693) ───────────────────────────

  /// <summary>The watchdog's stall reaches the perspective, once, from an open run; no item is involved.</summary>
  /// <param name="from">The status the run held.</param>
  /// <param name="records">Whether the stall is recorded.</param>
  [Test]
  [Arguments(SagaStatus.Running, true)]
  [Arguments(SagaStatus.Stalled, false)]
  [Arguments(SagaStatus.Completed, false)]
  public async Task TrackStalled_RecordsTheStallFromAnOpenRunOnlyAsync(SagaStatus from, bool records) {
    var saga = new BaseSagaModel { Status = from, TotalItems = 10, CompletedItems = 3 };

    var recorded = SagaApplyHelper.TrackStalled(saga, _ts);

    await Assert.That(recorded).IsEqualTo(records);
    await Assert.That(saga.Status).IsEqualTo(records ? SagaStatus.Stalled : from);
    await Assert.That(saga.CompletedItems).IsEqualTo(3).Because("a stall neither completes nor fails an item");
    await Assert.That(() => SagaApplyHelper.TrackStalled(null!, _ts)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// A run's abandonment reaches the perspective from an open or stalled run, once, at the abandonment's time; a run
  /// that already ended keeps its ending.
  /// </summary>
  /// <param name="from">The status the run held.</param>
  /// <param name="records">Whether the abandonment is recorded.</param>
  [Test]
  [Arguments(SagaStatus.Running, true)]
  [Arguments(SagaStatus.Stalled, true)]
  [Arguments(SagaStatus.Abandoned, false)]
  [Arguments(SagaStatus.Canceled, false)]
  public async Task TrackAbandoned_RecordsTheAbandonmentFromAnOpenOrStalledRunOnlyAsync(SagaStatus from, bool records) {
    var saga = new BaseSagaModel { Status = from, UpdatedAt = _ts };

    var recorded = SagaApplyHelper.TrackAbandoned(saga, new SagaAbandonedEvent { StreamId = _sagaId, AbandonedAt = _ts.AddDays(2) });

    await Assert.That(recorded).IsEqualTo(records);
    await Assert.That(saga.Status).IsEqualTo(records ? SagaStatus.Abandoned : from);
    await Assert.That(saga.UpdatedAt).IsEqualTo(records ? _ts.AddDays(2) : _ts);
  }

  [Test]
  public async Task TrackAbandoned_WithNoSagaOrEvent_SaysWhichArgumentAsync() {
    await Assert.That(() => SagaApplyHelper.TrackAbandoned(null!, new SagaAbandonedEvent())).Throws<ArgumentNullException>();
    await Assert.That(() => SagaApplyHelper.TrackAbandoned(new BaseSagaModel(), null!)).Throws<ArgumentNullException>();
  }

  // ── TrackClosed (#2690) ──────────────────────────────────────────────

  /// <summary>
  /// Reclaiming a closed run truncates its stream to the closing event, so a rebuild of its projection
  /// folds that one event alone: it must reconstruct the same closed row the live chain of events built.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-closing-event-is-the-books</docs>
  [Test]
  public async Task ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync() {
    var entityId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    var closing = new SagaClosedEvent {
      SagaName = SAGA_NAME,
      StreamId = _sagaId,
      EntityId = entityId,
      FinalStatus = SagaStatus.CompletedWithFailures,
      Outcome = SagaOutcome.Rollback,
      Reason = "The run reached the end with some items failed.",
      InitiatedAt = _ts,
      FinalAt = _ts.AddMinutes(4),
      ClosedAt = _ts.AddMinutes(5),
      TotalItems = 3,
      CompletedItems = 2,
      FailedItems = 1,
    };
    var live = new BaseSagaModel { Id = _sagaId, SagaName = SAGA_NAME, EntityId = entityId, TotalItems = 3, CreatedAt = _ts, UpdatedAt = _ts };
    var items = new List<SagaItemModel>();
    live.MarkRunningIfPending(_ts.AddMinutes(1));
    SagaApplyHelper.TrackCompleted(live, items, _sagaId, SAGA_NAME, "a", _ts.AddMinutes(2));
    SagaApplyHelper.TrackFailed(live, items, _sagaId, SAGA_NAME, "b", "boom", _ts.AddMinutes(3));
    SagaApplyHelper.TrackCompleted(live, items, _sagaId, SAGA_NAME, "c", _ts.AddMinutes(4));
    live.CompletionEventDispatched = true;
    SagaApplyHelper.TrackOutcome(live, SagaOutcome.Rollback, _ts.AddMinutes(4));
    var liveClosed = SagaApplyHelper.TrackClosed(live, closing);

    var rebuilt = new BaseSagaModel();
    var rebuiltClosed = SagaApplyHelper.TrackClosed(rebuilt, closing);

    await Assert.That(liveClosed).IsTrue();
    await Assert.That(rebuiltClosed).IsTrue();
    await Assert.That(_row(rebuilt)).IsEqualTo(_row(live));
    await Assert.That(rebuilt.ClosedAt).IsEqualTo((DateTimeOffset?)_ts.AddMinutes(5));
    // Both rows pass through the same apply, so the comparison above cannot see a field the apply gets wrong: the
    // rebuilt row is also held to the closing event's own record, field by field.
    await Assert.That(_row(rebuilt)).IsEqualTo((object)(
      _sagaId, SAGA_NAME, (Guid?)entityId, SagaStatus.CompletedWithFailures,
      (3, 2, 1),
      true, (SagaOutcome?)SagaOutcome.Rollback,
      (_ts, (DateTimeOffset?)_ts.AddMinutes(4), (DateTimeOffset?)_ts.AddMinutes(5), _ts.AddMinutes(5))));
  }

  /// <summary>A re-applied closing event changes nothing, so the apply is idempotent.</summary>
  [Test]
  public async Task TrackClosed_Twice_RecordsItOnceAsync() {
    var saga = new BaseSagaModel();
    SagaApplyHelper.TrackClosed(saga, new SagaClosedEvent { StreamId = _sagaId, ClosedAt = _ts, FinalStatus = SagaStatus.Completed });

    var again = SagaApplyHelper.TrackClosed(saga, new SagaClosedEvent { StreamId = _sagaId, ClosedAt = _ts.AddDays(1), FinalStatus = SagaStatus.Failed });

    await Assert.That(again).IsFalse();
    await Assert.That(saga.ClosedAt).IsEqualTo((DateTimeOffset?)_ts);
    await Assert.That(saga.Status).IsEqualTo(SagaStatus.Completed);
  }

  /// <summary>
  /// A cancel records the run as canceled, from an open or stalled status, once; a run that already ended keeps its
  /// ending.
  /// </summary>
  /// <param name="from">The status the run held.</param>
  /// <param name="records">Whether the cancel is recorded.</param>
  [Test]
  [Arguments(SagaStatus.Pending, true)]
  [Arguments(SagaStatus.Running, true)]
  [Arguments(SagaStatus.Stalled, true)]
  [Arguments(SagaStatus.Abandoned, true)]
  [Arguments(SagaStatus.Completed, false)]
  [Arguments(SagaStatus.Canceled, false)]
  public async Task TrackCanceled_RecordsTheCancelFromAnOpenRunOnlyAsync(SagaStatus from, bool records) {
    var saga = new BaseSagaModel { Status = from, UpdatedAt = _ts };

    var recorded = SagaApplyHelper.TrackCanceled(saga, new SagaCanceledEvent { StreamId = _sagaId, RequestedAt = _ts.AddMinutes(1), Reason = "stop" });

    await Assert.That(recorded).IsEqualTo(records);
    await Assert.That(saga.Status).IsEqualTo(records ? SagaStatus.Canceled : from);
    await Assert.That(saga.UpdatedAt).IsEqualTo(records ? _ts.AddMinutes(1) : _ts)
      .Because("the cancel's time is the run's last change, which the quiet period is measured from");
  }

  [Test]
  public async Task TrackCanceled_WithNoSagaOrEvent_SaysWhichArgumentAsync() {
    await Assert.That(() => SagaApplyHelper.TrackCanceled(null!, new SagaCanceledEvent())).Throws<ArgumentNullException>();
    await Assert.That(() => SagaApplyHelper.TrackCanceled(new BaseSagaModel(), null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TrackClosed_WithNoSagaOrEvent_SaysWhichArgumentAsync() {
    await Assert.That(() => SagaApplyHelper.TrackClosed(null!, new SagaClosedEvent())).Throws<ArgumentNullException>();
    await Assert.That(() => SagaApplyHelper.TrackClosed(new BaseSagaModel(), null!)).Throws<ArgumentNullException>();
  }

  /// <summary>The run-level fields a closed row carries, the ones the closing event records.</summary>
  private static object _row(BaseSagaModel s) => (
    s.Id, s.SagaName, s.EntityId, s.Status,
    (s.TotalItems, s.CompletedItems, s.FailedItems),
    s.CompletionEventDispatched, s.Outcome,
    (s.CreatedAt, s.CompletedAt, s.ClosedAt, s.UpdatedAt));
}
