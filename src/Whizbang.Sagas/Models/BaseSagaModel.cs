// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

namespace Whizbang.Sagas.Models;

/// <summary>
/// Base read-model for sagas — manages the saga-level state machine
/// (<see cref="SagaStatus"/>), per-item counts, and hook executions.
/// Every consumer projection inherits this and adds Apply methods for
/// domain events.
/// </summary>
/// <remarks>
/// <para>
/// Structural inheritance only. The state-machine methods
/// (<see cref="MarkRunningIfPending"/>, <see cref="TryComplete"/>,
/// <see cref="TryFailFast"/>, <see cref="UpdateTotalItems"/>) are pure
/// transitions safe to call from inside Apply — they read and write
/// instance state only, no I/O.
/// </para>
/// <para>
/// <c>GetItems</c> is virtual so consumer projections that embed their
/// own per-item data can override and surface it. The default
/// implementation returns an empty list, which is correct for sagas
/// that track only counters (no per-item embed in the saga row).
/// </para>
/// </remarks>
public class BaseSagaModel {

  /// <summary>
  /// The run: the saga's stream id, which a run's row is keyed by. A new row has it before any event is applied, so a
  /// projection neither sets it nor declares an id of its own.
  /// </summary>
  /// <remarks>
  /// <para>
  /// It is the id of the stream whose events the row was folded from. Read the run's own events with a model of this type.
  /// Events stored on the items' streams (<see cref="SagaItemStreams"/>) belong to a projection of
  /// <see cref="SagaItemModel"/>: a run's projection that reads them folds each item's stream onto a row of its own, whose
  /// <see cref="Id"/> is that item's stream.
  /// </para>
  /// <para>
  /// A model that declares its own <c>[StreamId]</c> under this name (<c>public new Guid Id</c>) keeps it. One that declares
  /// it under another name keeps it too, and says that it replaces this one with <c>[StreamId(Override = true)]</c>;
  /// without that, WHIZ006 warns.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/sagas/whizbang-sagas#per-item-streams-cross-pod-safe-fan-out</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaModelStreamIdTests.cs:AModelThatDeclaresNoId_IsKeyedByTheBaseModelsIdAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaModelStreamIdTests.cs:ItemsWithAStreamEach_TheRunsRowIsKeyedByTheRunAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaModelStreamIdTests.cs:ARunProjectionThatReadsItemStreams_KeepsTheRunsRowApart_AndEveryIdIsItsRowsStreamAsync</tests>
  [StreamId]
  public Guid Id { get; set; }

  /// <summary>Saga name (matches the value passed to <c>[Saga("Name")]</c>).</summary>
  public string SagaName { get; set; } = string.Empty;

  /// <summary>Consumer-domain entity id (tenant id, operation id, …) carried for filtering.</summary>
  public Guid? EntityId { get; set; }

  /// <summary>Current saga status.</summary>
  public SagaStatus Status { get; set; } = SagaStatus.Pending;

  /// <summary>Total items the saga will track.</summary>
  public int TotalItems { get; set; }

  /// <summary>Items in <see cref="SagaItemState.Completed"/>.</summary>
  public int CompletedItems { get; set; }

  /// <summary>Items in <see cref="SagaItemState.Failed"/>.</summary>
  public int FailedItems { get; set; }

  /// <summary>
  /// Identifier of the item whose terminal event triggered the saga's
  /// completion. Audit aid — traces which item "ended" the saga.
  /// </summary>
  public string? CompletedByItemIdentifier { get; set; }

  /// <summary>
  /// True once a terminal saga event has been applied to this projection.
  /// Set by Apply(SagaCompletedEvent); checked by completion handlers as
  /// defense-in-depth against the duplicate-emission race that
  /// <c>SagaCompletionGuard</c> now closes at the dispatcher level via
  /// <c>PublishOnceAsync</c>.
  /// </summary>
  public bool CompletionEventDispatched { get; set; }

  /// <summary>
  /// The run's commit-or-rollback outcome, once its signal has been applied; <see langword="null"/>
  /// before that, and always for a saga that does not signal one.
  /// </summary>
  /// <docs>fundamentals/sagas/commit-rollback#recording-it-on-the-projection</docs>
  public SagaOutcome? Outcome { get; set; }

  /// <summary>Optional human-readable summary surfaced by UI.</summary>
  public string? Summary { get; set; }

  /// <summary>Wall-clock when the row was first inserted.</summary>
  public DateTimeOffset CreatedAt { get; set; }

  /// <summary>Wall-clock of the last applied event.</summary>
  public DateTimeOffset UpdatedAt { get; set; }

  /// <summary>Wall-clock when the saga first transitioned to <see cref="SagaStatus.Running"/>.</summary>
  public DateTimeOffset? StartedAt { get; set; }

  /// <summary>Wall-clock when the saga reached a terminal status.</summary>
  public DateTimeOffset? CompletedAt { get; set; }

  /// <summary>
  /// When the run's books closed: set from its <see cref="SagaClosedEvent"/> by
  /// <see cref="Helpers.SagaApplyHelper.TrackClosed"/>, <see langword="null"/> while the run is open.
  /// </summary>
  /// <remarks>
  /// Mirrors the run's retained closed claim. Recovery reads it first because it already loads the
  /// projection; the claim is the authority when the projection has not caught up or no loader is wired.
  /// </remarks>
  /// <docs>fundamentals/sagas/closing-the-books#the-closed-marker</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync</tests>
  public DateTimeOffset? ClosedAt { get; set; }

  // ── Hooks (lazy init for pre-Rule-17 row backward compat) ────────────

  private List<SagaHookExecution>? _hooks;

  /// <summary>
  /// Framework-managed pre/post-work hook executions. Lazy-init coerces a
  /// missing JSONB key into an empty list for backward compatibility with
  /// pre-Rule-17 rows.
  /// </summary>
  public List<SagaHookExecution> Hooks {
    get => _hooks ??= [];
    set => _hooks = value;
  }

  // ── State transitions ────────────────────────────────────────────────

  /// <summary>
  /// Transitions <see cref="SagaStatus.Pending"/> to <see cref="SagaStatus.Running"/>
  /// idempotently. Called when the first item starts processing.
  /// </summary>
  /// <remarks>
  /// Subsequent calls (saga already Running, or terminal) are no-ops. In
  /// particular, this does NOT move <see cref="StartedAt"/> forward — that
  /// value records the first transition only.
  /// </remarks>
  public void MarkRunningIfPending(DateTimeOffset timestamp) {
    if (Status != SagaStatus.Pending) {
      return;
    }
    Status = SagaStatus.Running;
    StartedAt = timestamp;
  }

  /// <summary>
  /// Attempts to transition <see cref="SagaStatus.Running"/> to a terminal
  /// completion state. Returns <c>true</c> iff the transition fired.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Returns <c>false</c> when: status isn't Running; <see cref="TotalItems"/>
  /// is non-positive (e.g. downstream saga awaiting an UpdateTotalItems);
  /// or completed + failed counts haven't reached TotalItems.
  /// </para>
  /// <para>
  /// Final status is <see cref="SagaStatus.Completed"/> when all items
  /// succeeded; <see cref="SagaStatus.CompletedWithFailures"/> when any
  /// item failed but the saga ran to the end.
  /// </para>
  /// </remarks>
  public bool TryComplete(string triggeringItemIdentifier, DateTimeOffset timestamp) {
    if (Status != SagaStatus.Running) {
      return false;
    }
    if (TotalItems <= 0) {
      return false;
    }
    if ((CompletedItems + FailedItems) < TotalItems) {
      return false;
    }

    Status = FailedItems > 0 ? SagaStatus.CompletedWithFailures : SagaStatus.Completed;
    CompletedAt = timestamp;
    CompletedByItemIdentifier = triggeringItemIdentifier;
    return true;
  }

  /// <summary>
  /// Attempts to fail-fast — transitions <see cref="SagaStatus.Running"/>
  /// directly to <see cref="SagaStatus.Failed"/> without waiting for the
  /// remaining items. Used by sagas where partial completion would leave
  /// the system in an unrecoverable state (e.g. embedding pipelines).
  /// Returns <c>true</c> iff the transition fired.
  /// </summary>
  public bool TryFailFast(string triggeringItemIdentifier, DateTimeOffset timestamp) {
    if (Status != SagaStatus.Running) {
      return false;
    }

    Status = SagaStatus.Failed;
    CompletedAt = timestamp;
    CompletedByItemIdentifier = triggeringItemIdentifier;
    return true;
  }

  /// <summary>
  /// Records that the watchdog stalled this run: its stall limit was reached with nothing left to resolve. Returns
  /// <c>true</c> iff the transition fired.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Called from the perspective that applies <c>SagaCompletionStalledEvent</c>. Without it the stall lived only in the
  /// published event: the run stayed merely incomplete, and a sweep that cannot read the stall claim re-armed it once
  /// per interval. A stall is not final: the run may still be re-driven, canceled, or abandoned at its deadline.
  /// </para>
  /// <para>
  /// Guarded to the two states a run can stall from. A run that already ended keeps its ending, and a re-applied event
  /// records nothing new.
  /// </para>
  /// </remarks>
  /// <param name="timestamp">When the watchdog gave up waiting.</param>
  /// <returns>Whether this call was the one that recorded it.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#stalled-runs</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackStalled_RecordsTheStallFromAnOpenRunOnlyAsync</tests>
  public bool TryStall(DateTimeOffset timestamp) {
    if (Status is not (SagaStatus.Pending or SagaStatus.Running)) {
      return false;
    }

    Status = SagaStatus.Stalled;
    UpdatedAt = timestamp;
    return true;
  }

  /// <summary>
  /// Records that the run reached its abandon timeframe with no outcome. Returns <c>true</c> iff the transition fired.
  /// </summary>
  /// <remarks>
  /// Guarded to the statuses a run can be abandoned from: open (<see cref="SagaStatus.Pending"/>,
  /// <see cref="SagaStatus.Running"/>) or stalled (<see cref="SagaStatus.Stalled"/>). A run that already ended keeps its
  /// ending, and a re-applied abandonment records nothing new. The abandonment's time becomes the run's last change,
  /// which its quiet period is measured from when no item repository is wired.
  /// </remarks>
  /// <param name="timestamp">When the run was abandoned.</param>
  /// <returns>Whether this call was the one that recorded it.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackAbandoned_RecordsTheAbandonmentFromAnOpenOrStalledRunOnlyAsync</tests>
  public bool TryAbandon(DateTimeOffset timestamp) {
    if (Status is not (SagaStatus.Pending or SagaStatus.Running or SagaStatus.Stalled)) {
      return false;
    }

    Status = SagaStatus.Abandoned;
    UpdatedAt = timestamp;
    return true;
  }

  /// <summary>
  /// Records that a caller canceled the run. Returns <c>true</c> iff the transition fired.
  /// </summary>
  /// <remarks>
  /// Guarded to the statuses a run can be canceled from: open (<see cref="SagaStatus.Pending"/>,
  /// <see cref="SagaStatus.Running"/>) or stalled by the watchdog (<see cref="SagaStatus.Stalled"/>, or
  /// <see cref="SagaStatus.Abandoned"/> as an earlier release recorded a stall). A run that already ended keeps its
  /// ending, and a re-applied cancel records nothing new. The cancel's time becomes the run's
  /// last change, which a canceled run's quiet period is measured from when no item repository is wired.
  /// </remarks>
  /// <param name="timestamp">When the cancel was asked for.</param>
  /// <returns>Whether this call was the one that recorded it.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackCanceled_RecordsTheCancelFromAnOpenRunOnlyAsync</tests>
  public bool TryCancel(DateTimeOffset timestamp) {
    if (Status is not (SagaStatus.Pending or SagaStatus.Running or SagaStatus.Stalled or SagaStatus.Abandoned)) {
      return false;
    }

    Status = SagaStatus.Canceled;
    UpdatedAt = timestamp;
    return true;
  }

  /// <summary>
  /// Records the run's books from its closing event, once: everything a closed row carries, so a rebuild
  /// that folds the closing event alone (after the run's progress was reclaimed) yields the same closed row
  /// the live chain of events built.
  /// </summary>
  /// <param name="closed">The run's closing event.</param>
  /// <returns><see langword="false"/> when the run was already closed, and nothing changed.</returns>
  /// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaApplyHelperTests.cs:TrackClosed_Twice_RecordsItOnceAsync</tests>
  public bool TryClose(SagaClosedEvent closed) {
    ArgumentNullException.ThrowIfNull(closed);
    if (ClosedAt is not null) {
      return false;
    }
    Id = closed.StreamId;
    SagaName = closed.SagaName;
    EntityId = closed.EntityId;
    Status = closed.FinalStatus;
    TotalItems = closed.TotalItems;
    CompletedItems = closed.CompletedItems;
    FailedItems = closed.FailedItems;
    CompletionEventDispatched = true;
    Outcome = closed.Outcome;
    CreatedAt = closed.InitiatedAt ?? CreatedAt;
    CompletedAt = closed.FinalAt;
    ClosedAt = closed.ClosedAt;
    UpdatedAt = closed.ClosedAt;
    return true;
  }

  /// <summary>
  /// Records the run's commit-or-rollback outcome. Returns <c>true</c> iff this call recorded it.
  /// </summary>
  /// <remarks>
  /// The first outcome stands. The framework publishes one per run, so a second can only be a replay
  /// or a duplicate, and letting it flip the recorded outcome would show a rolled-back run as
  /// committed. Not guarded on <see cref="Status"/>: an explicit rollback (a cancel) arrives before the
  /// run has a terminal status, and is still the run's outcome.
  /// </remarks>
  /// <param name="outcome">The outcome the signal carried.</param>
  /// <param name="timestamp">When it was signaled, from the event.</param>
  /// <returns>Whether this call was the one that recorded it.</returns>
  public bool TryRecordOutcome(SagaOutcome outcome, DateTimeOffset timestamp) {
    if (Outcome is not null) {
      return false;
    }

    Outcome = outcome;
    UpdatedAt = timestamp;
    return true;
  }

  /// <summary>
  /// Updates the total-items count, typically by a downstream saga
  /// receiving the real count from an upstream completion. The
  /// <see cref="TryComplete"/> guard on <see cref="TotalItems"/> &lt;= 0
  /// prevents premature completion before this fires.
  /// </summary>
  public void UpdateTotalItems(int totalItems, DateTimeOffset timestamp) {
    TotalItems = totalItems;
    UpdatedAt = timestamp;
  }

  // ── Item / hook surface for downstream consumers ─────────────────────

  /// <summary>
  /// Returns per-item detail for dashboard rendering. Concrete sagas
  /// override to return their embedded items (the field-context,
  /// section-context, etc. lists that implement <see cref="ISagaItem"/>).
  /// Sagas that only track counters return an empty list.
  /// </summary>
  /// <remarks>
  /// CONTRACT: the returned list is a LIVE REFERENCE to the projection's
  /// internal storage. Callers must not mutate it. The return type
  /// <see cref="IReadOnlyList{T}"/> expresses that contract, not
  /// underlying immutability.
  /// </remarks>
  public virtual IReadOnlyList<ISagaItem> GetItems() => [];

  /// <summary>
  /// Returns hook execution records for dashboard rendering. Live
  /// reference to <see cref="Hooks"/> — same read-only contract as
  /// <see cref="GetItems"/>.
  /// </summary>
  public virtual IReadOnlyList<SagaHookExecution> GetHooks() => Hooks;
}
