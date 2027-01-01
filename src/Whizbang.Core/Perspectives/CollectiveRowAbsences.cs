// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// How a record left the covered set (#3028 addendum A.7): soft deleted while an apply may defer it, archived with its
/// stream (the <c>Archive</c> or <c>Drop</c> row policy), or evicted by row retention.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
public enum CollectiveAbsenceKind : short {
  /// <summary>The record was soft deleted (#3063); it stays in its table.</summary>
  SoftDeleted = 1,

  /// <summary>The record moved out with its stream (<c>Archive</c> row policy).</summary>
  Archived = 2,

  /// <summary>The record was deleted with its stream (<c>Drop</c> row policy).</summary>
  Dropped = 3,

  /// <summary>The record was deleted by row retention and comes back when its stream wakes.</summary>
  Evicted = 4,
}

/// <summary>
/// A record leaving the covered set (#3028 addendum A.7, Option C): what its write records so that, when it returns, the
/// applies that passed it while it was away are caught up there.
/// </summary>
/// <param name="Kind">How it left.</param>
/// <param name="LifeId">The life that left: the id of the event that started it.</param>
/// <param name="Tenant">The record's tenant, or null.</param>
/// <param name="LeftEventId">The record's last folded event when it left.</param>
/// <param name="LeftCommitSequence">That event's commit sequence, or null.</param>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
public readonly record struct CollectiveAbsenceDeparture(
  CollectiveAbsenceKind Kind, Guid LifeId, string? Tenant, Guid? LeftEventId, long? LeftCommitSequence);

/// <summary>
/// What a record's write records about its absence (#3028 addendum A.7): its departure, or its return at
/// <see cref="ReturnEventId"/>, which flags the record's cursor so the rewind catches up what passed it while away.
/// </summary>
/// <param name="ModelName">The model's CLR name, as its stamps record it.</param>
/// <param name="CollectiveTypes">The stored type names of the model's collectives: a model with none records nothing.</param>
/// <param name="PerspectiveName">The perspective whose cursor a return flags.</param>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveRowAbsencesTests.cs</tests>
public sealed record CollectiveRowAbsenceChange(string ModelName, IReadOnlyList<string> CollectiveTypes, string PerspectiveName) {
  /// <summary>The record's departure, or null.</summary>
  public CollectiveAbsenceDeparture? Departure { get; init; }

  /// <summary>The event the record returned at, or null.</summary>
  public Guid? ReturnEventId { get; init; }

  /// <summary>
  /// The collectives a replay's decisions deferred for the deleted record (#3028 H43): added to its open absence as
  /// unfinished, so its undelete catches them up.
  /// </summary>
  public IReadOnlyList<Guid> Deferred { get; init; } = [];

  /// <summary>
  /// Whether the write makes the record again where it had none (#3028 H38): when the record was away from its table
  /// (archived, dropped or evicted), this is its return, at the event it left on. Checked only on a write that creates
  /// the record, so a write that updates one pays nothing.
  /// </summary>
  public bool Recreates { get; init; }
}

/// <summary>
/// The absence a perspective write in this flow records (#3028 addendum A.7), carried beside the write as
/// <see cref="PerspectiveRowLife"/> carries a write's life, and recorded in the write's own statement.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveRowAbsencesTests.cs</tests>
public static class CollectiveRowAbsences {
  private static readonly AsyncLocal<(Guid RowId, CollectiveRowAbsenceChange Change)?> _current = new();

  /// <summary>The absence this flow's write of <paramref name="rowId"/> records, or null.</summary>
  /// <param name="rowId">The row written.</param>
  /// <returns>The change, or null.</returns>
  public static CollectiveRowAbsenceChange? For(Guid rowId) =>
    _current.Value is { } current && current.RowId == rowId ? current.Change : null;

  /// <summary>
  /// Records <paramref name="change"/> with this flow's writes of <paramref name="rowId"/> until the handle is disposed.
  /// Synchronous on purpose, as <see cref="PerspectiveRowLife.Begin"/> is.
  /// </summary>
  /// <param name="rowId">The row written.</param>
  /// <param name="change">The absence.</param>
  /// <returns>A handle that restores what this flow carried before.</returns>
  public static IDisposable Begin(Guid rowId, CollectiveRowAbsenceChange change) {
    ArgumentNullException.ThrowIfNull(change);
    var outer = _current.Value;
    _current.Value = (rowId, change);
    return new Handle(outer);
  }

  private sealed class Handle((Guid RowId, CollectiveRowAbsenceChange Change)? outer) : IDisposable {
    public void Dispose() => _current.Value = outer;
  }
}
