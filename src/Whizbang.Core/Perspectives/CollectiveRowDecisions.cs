// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// One collective apply a rewind decided again on a row after the row's history changed (#3028 I3).
/// </summary>
/// <param name="ApplyId">The apply's id.</param>
/// <param name="Reached">The new decision: whether the apply reaches the row at its cut.</param>
/// <param name="WasReached">The decision recorded before the change.</param>
/// <param name="AnchorEventId">The row's last folded event at the cut: the anchor a decision of "reached" records.</param>
/// <param name="AnchorCommitSequence">That event's commit sequence, or null when it carries none.</param>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveRowDecisionsTests.cs</tests>
public readonly record struct CollectiveRowDecision(
  long ApplyId, bool Reached, bool WasReached, Guid? AnchorEventId, long? AnchorCommitSequence);

/// <summary>
/// The decisions a rewind made again on one row (#3028 I3), written with the row: a store writes each decision of
/// "reached" as a stamp at its new anchor (a new stamp order, so a snapshot's stamp mark stays below it), deletes the stamp
/// of each decision of "not reached", and deletes the row's snapshots after the rewind's start (E29), in the statement
/// that writes the row, so the row and its stamps never disagree.
/// </summary>
/// <param name="ModelName">The model's CLR name, as its stamps record it.</param>
/// <param name="PerspectiveName">The perspective whose snapshots of the row are deleted.</param>
/// <param name="StartEventId">The event the rewind started after (its snapshot's), or null for a rewind from the stream's start.</param>
/// <param name="Decisions">The decisions, in the order the rewind folded them.</param>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveRowDecisionsTests.cs</tests>
public sealed record CollectiveRowDecisionSet(
  string ModelName, string PerspectiveName, Guid? StartEventId, IReadOnlyList<CollectiveRowDecision> Decisions) {
  /// <summary>
  /// The catch-ups these decisions advance (#3028 A.7): each absence, the last apply this rewind decided for it, and
  /// whether nothing is left pending, which closes it and releases the catch-up its cursor kept flagged.
  /// </summary>
  public IReadOnlyList<CollectiveCatchUp> CatchUps { get; init; } = [];
}

/// <summary>How far one rewind caught up an absence (#3028 A.7).</summary>
/// <param name="AbsenceId">The absence.</param>
/// <param name="ThroughApplyId">The last apply this rewind decided for it.</param>
/// <param name="Done">Whether nothing is left pending.</param>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
public readonly record struct CollectiveCatchUp(long AbsenceId, long ThroughApplyId, bool Done);

/// <summary>
/// What a replay that writes nothing decided again on one row (#3028 addendum A.6, D5): each decision, and whether the row
/// the replay ended with differs from the stored one.
/// </summary>
/// <param name="Decisions">The decisions, in the order the replay folded them.</param>
/// <param name="RowDiffers">Whether the replayed row differs from the stored row.</param>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
public sealed record CollectiveRowRedecision(IReadOnlyList<CollectiveRowDecision> Decisions, bool RowDiffers) {
  /// <summary>Nothing decided again, and the row as stored.</summary>
  public static CollectiveRowRedecision Unchanged { get; } = new([], false);
}

/// <summary>
/// The decisions a perspective write in this flow carries (#3028 I3), beside the write rather than through every store
/// overload, as <see cref="PerspectiveRowLife"/> carries a write's life. A store that keeps stamps reads it in its upsert;
/// a write with none in scope writes the row alone.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveRowDecisionsTests.cs</tests>
public static class CollectiveRowDecisions {
  private static readonly AsyncLocal<(Guid RowId, CollectiveRowDecisionSet Set)?> _current = new();

  /// <summary>The decisions this flow's write of <paramref name="rowId"/> carries, or null.</summary>
  /// <param name="rowId">The row written.</param>
  /// <returns>The decisions, or null.</returns>
  public static CollectiveRowDecisionSet? For(Guid rowId) =>
    _current.Value is { } current && current.RowId == rowId ? current.Set : null;

  /// <summary>
  /// Carries <paramref name="set"/> with this flow's writes of <paramref name="rowId"/> until the handle is disposed.
  /// Synchronous on purpose, as <see cref="PerspectiveRowLife.Begin"/> is: the caller that awaits the write begins it.
  /// </summary>
  /// <param name="rowId">The row written.</param>
  /// <param name="set">The decisions.</param>
  /// <returns>A handle that restores what this flow carried before.</returns>
  public static IDisposable Begin(Guid rowId, CollectiveRowDecisionSet set) {
    ArgumentNullException.ThrowIfNull(set);
    var outer = _current.Value;
    _current.Value = (rowId, set);
    return new Handle(outer);
  }

  private sealed class Handle((Guid RowId, CollectiveRowDecisionSet Set)? outer) : IDisposable {
    public void Dispose() => _current.Value = outer;
  }
}
