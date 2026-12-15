// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One recorded decision of a collective apply that a history change puts in question (#3028 I3): the row's history
/// changed at or before the apply's cut, so the replay decides again there, on the new history. The predicate is evaluated
/// against the row as the replay has folded it at the cut: when it matches, the handler's setters fold and the decision is
/// recorded with the new anchor; when it does not, nothing folds and the decision is recorded as not reached.
/// </summary>
/// <remarks>
/// Built by a collective replay applier and handed to the runner among the events a rewind folds; never stored, sent or
/// serialized. The applier folds it in <see cref="ICollectiveReplayApplier.ApplyInMemory"/>, which sets
/// <see cref="Reached"/>; the runner then writes the decisions with the row (<see cref="CollectiveRowDecisions"/>).
/// </remarks>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveRedecisionReplayTests.cs</tests>
// WHIZ110 asks for a pinned identity so a stored type survives renames. This type is never stored, sent or serialized.
#pragma warning disable WHIZ110
internal sealed class RedecidedCollectiveEvent : ICollectiveEvent {
#pragma warning restore WHIZ110
  /// <summary>Wraps the decision of <paramref name="applyId"/> at its cut.</summary>
  /// <param name="collective">The stored collective the apply ran.</param>
  /// <param name="entryKey">The apply's handler, as its <see cref="CollectiveApplyEntry.EntryKey"/>.</param>
  /// <param name="applyId">The apply's id.</param>
  /// <param name="anchorEventId">The row's last folded event at the cut, or null when the cut is before every event.</param>
  /// <param name="anchorCommitSequence">That event's commit sequence, or null when it carries none.</param>
  /// <param name="wasReached">Whether the apply's recorded decision was "reached" before the change.</param>
  public RedecidedCollectiveEvent(
      ICollectiveEvent collective, string entryKey, long applyId, Guid? anchorEventId, long? anchorCommitSequence, bool wasReached) {
    ArgumentNullException.ThrowIfNull(collective);
    ArgumentException.ThrowIfNullOrWhiteSpace(entryKey);
    Collective = collective;
    EntryKey = entryKey;
    ApplyId = applyId;
    AnchorEventId = anchorEventId;
    AnchorCommitSequence = anchorCommitSequence;
    WasReached = wasReached;
  }

  /// <summary>The stored collective the apply ran.</summary>
  public ICollectiveEvent Collective { get; }

  /// <summary>The apply's handler.</summary>
  public string EntryKey { get; }

  /// <summary>The apply's id.</summary>
  public long ApplyId { get; }

  /// <summary>The row's last folded event at the cut: the anchor a decision of "reached" records.</summary>
  public Guid? AnchorEventId { get; }

  /// <summary>The anchor's commit sequence.</summary>
  public long? AnchorCommitSequence { get; }

  /// <summary>Whether the apply's recorded decision was "reached" before the change.</summary>
  public bool WasReached { get; }

  /// <summary>
  /// The absence this decision catches up (#3028 A.7): an apply that passed the record while it was away, decided at its
  /// return point; null for a decision a history change asked for.
  /// </summary>
  public long? AbsenceId { get; init; }

  /// <summary>Whether this is the absence's last pending apply, so its catch-up is done once it is written.</summary>
  public bool ClosesAbsence { get; init; }

  /// <summary>The new decision, set when the replay folds it; null until then.</summary>
  public bool? Reached { get; set; }

  /// <summary>The stored collective's own event id: what a deferred decision adds to the record's open absence.</summary>
  public Guid CollectiveEventId { get; init; }

  /// <summary>
  /// What the apply recorded for a soft-deleted record (#3028 addendum A.1, bits 0 and 1 of its coverage), or a recapture's
  /// target for it (addendum A.6). A decision at a cut where the record is deleted follows it (H43): under
  /// <see cref="SoftDeletedRowTreatment.Defer"/> or <see cref="SoftDeletedRowTreatment.Skip"/> the apply does not reach the
  /// record, and under Defer it is pending at the record's undelete. An apply that recorded none applies in place, as
  /// applies did before coverage was recorded.
  /// </summary>
  public SoftDeletedRowTreatment SoftDeletedRows { get; init; } = SoftDeletedRowTreatment.Apply;

  /// <summary>
  /// Whether the replay found the record deleted at the cut and the apply defers deleted records: not reached now, and
  /// pending at the record's undelete (#3028 H43). Set when the replay folds it.
  /// </summary>
  public bool Deferred { get; set; }

  /// <summary>The record's life at the cut, set when the replay folds it: the record its decision is written with.</summary>
  public Guid? LifeId { get; set; }

  /// <summary>
  /// Whether the record was away from its table (archived, dropped or evicted) when the apply passed it, and the treatment the
  /// decision is made under never applies it to such a record (<see cref="AbsentRowTreatment.Skip"/>, #3028 addendum A.7): the
  /// apply does not reach the record, whatever its predicate says.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveOptionsRecaptureTests.cs:H56_CoverageMismatch_ReDecideOn_RowsReDecided_AndTheRecordedOptionsReplacedAsync</tests>
  public bool LeftOut { get; init; }

  /// <inheritdoc/>
  public CollectiveScope Scope => Collective.Scope;
}
