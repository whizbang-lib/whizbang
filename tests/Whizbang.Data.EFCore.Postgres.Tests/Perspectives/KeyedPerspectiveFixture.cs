// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.Tests;

// In the root test namespace like the other fixture contexts (see SplitProjectionShapesFixture). Keyed perspectives
// (#3013) in a context of their own, so the table, its composite key, the EF Core key, the keyed store registration, the
// generated runners and the typed lookups are all the generated ones. See KeyedPerspectiveIntegrationTests.

/// <summary>One row per item of an owner's stream.</summary>
public sealed record KeyedAssignment {
  /// <summary>The owner: the stream.</summary>
  [StreamId] public Guid OwnerId { get; init; }

  /// <summary>The item: the row key.</summary>
  [RowKey(Order = 1)] public Guid ItemId { get; init; }

  /// <summary>The level proposed for the item.</summary>
  public Guid? ProposedLevelId { get; init; }

  /// <summary>Whether the item's assignment is approved.</summary>
  public bool IsApproved { get; init; }

  /// <summary>How many one-row events changed the row.</summary>
  public int Changes { get; init; }
}

/// <summary>A level proposed for an item.</summary>
public sealed record KeyedAssignmentProposed([property: StreamId] Guid OwnerId, Guid ItemId, Guid LevelId) : IEvent;

/// <summary>An item's assignment approved.</summary>
public sealed record KeyedAssignmentApproved([property: StreamId] Guid OwnerId, Guid ItemId) : IEvent;

/// <summary>An item's assignment refused; its Apply throws, failing the batch.</summary>
public sealed record KeyedAssignmentRefused([property: StreamId] Guid OwnerId, Guid ItemId) : IEvent;

/// <summary>A level removed: every row proposing it is cleared.</summary>
public sealed record KeyedLevelRemoved([property: StreamId] Guid OwnerId, Guid LevelId) : IEvent;

/// <summary>Every row whose approval is <paramref name="Approved"/> removed.</summary>
public sealed record KeyedAssignmentsReset([property: StreamId] Guid OwnerId, bool Approved) : IEvent;

/// <summary>The keyed perspective over <see cref="KeyedAssignment"/>.</summary>
[WhizbangPerspective("keyed")]
public sealed class KeyedAssignments :
    IRouteOne<KeyedAssignment, KeyedAssignmentProposed>,
    IRouteOne<KeyedAssignment, KeyedAssignmentApproved>,
    IRouteOne<KeyedAssignment, KeyedAssignmentRefused>,
    IRouteMany<KeyedAssignment, KeyedLevelRemoved>,
    IRouteMany<KeyedAssignment, KeyedAssignmentsReset> {
  // RowKey is static (it reads only the event); the generated runner calls a static or an instance RowKey alike.

  /// <summary>The row of the proposed item.</summary>
  public static Guid RowKey(KeyedAssignmentProposed e) => e.ItemId;

  /// <summary>The row of the approved item.</summary>
  public static Guid RowKey(KeyedAssignmentApproved e) => e.ItemId;

  /// <summary>The row of the refused item.</summary>
  public static Guid RowKey(KeyedAssignmentRefused e) => e.ItemId;

  /// <inheritdoc />
  public KeyedAssignment Apply(KeyedAssignment current, KeyedAssignmentProposed eventData) =>
    current with { ProposedLevelId = eventData.LevelId, Changes = current.Changes + 1 };

  /// <inheritdoc />
  public KeyedAssignment Apply(KeyedAssignment current, KeyedAssignmentApproved eventData) =>
    current with { IsApproved = true, Changes = current.Changes + 1 };

  /// <inheritdoc />
  public KeyedAssignment Apply(KeyedAssignment current, KeyedAssignmentRefused eventData) =>
    throw new InvalidOperationException("A refused assignment fails its batch.");

#pragma warning disable WHIZ204 // deliberate: the tests change rows by a field that is not the leading key part, which a stream's few rows answer without an index
  /// <inheritdoc />
  public RowsChange<KeyedAssignment> Change(KeyedLevelRemoved eventData) =>
    RowsChange.Update<KeyedAssignment>(
      where: r => r.ProposedLevelId == eventData.LevelId,
      setters: s => s.SetProperty(r => r.ProposedLevelId, (Guid?)null));

  /// <inheritdoc />
  public RowsChange<KeyedAssignment> Change(KeyedAssignmentsReset eventData) =>
    RowsChange.Delete<KeyedAssignment>(where: r => r.IsApproved == eventData.Approved);
#pragma warning restore WHIZ204
}

/// <summary>One row per (level, criterion) of an owner's stream.</summary>
public sealed record KeyedLevelCell {
  /// <summary>The owner: the stream.</summary>
  [StreamId] public Guid OwnerId { get; init; }

  /// <summary>The criterion: the second key part.</summary>
  [RowKey(Order = 2)] public Guid CriterionId { get; init; }

  /// <summary>The level: the first key part.</summary>
  [RowKey(Order = 1)] public Guid LevelId { get; init; }

  /// <summary>What the cell says.</summary>
  public string Content { get; init; } = "";
}

/// <summary>A cell written.</summary>
public sealed record KeyedCellWritten([property: StreamId] Guid OwnerId, Guid LevelId, Guid CriterionId, string Content) : IEvent;

/// <summary>The keyed perspective over <see cref="KeyedLevelCell"/>.</summary>
[WhizbangPerspective("keyed")]
public sealed class KeyedLevelCells : IRouteOne<KeyedLevelCell, KeyedCellWritten> {
  /// <summary>The cell's level and criterion.</summary>
  public static (Guid LevelId, Guid CriterionId) RowKey(KeyedCellWritten e) => (e.LevelId, e.CriterionId);

  /// <inheritdoc />
  public KeyedLevelCell Apply(KeyedLevelCell current, KeyedCellWritten eventData) => current with { Content = eventData.Content };
}

/// <summary>A keyed model whose rows expire, registered as a row time to live by the integration tests.</summary>
public sealed record KeyedExpiringTag {
  /// <summary>The owner: the stream.</summary>
  [StreamId] public Guid OwnerId { get; init; }

  /// <summary>The tag: the row key.</summary>
  [RowKey(Order = 1)] public string Name { get; init; } = "";
}

/// <summary>A tag used.</summary>
public sealed record KeyedTagUsed([property: StreamId] Guid OwnerId, string Name) : IEvent;

/// <summary>The keyed perspective over <see cref="KeyedExpiringTag"/>.</summary>
[WhizbangPerspective("keyed")]
public sealed class KeyedExpiringTags : IRouteOne<KeyedExpiringTag, KeyedTagUsed> {
  /// <summary>The tag's name.</summary>
  public static string RowKey(KeyedTagUsed e) => e.Name;

  /// <inheritdoc />
  public KeyedExpiringTag Apply(KeyedExpiringTag current, KeyedTagUsed eventData) => current;
}

/// <summary>A seat's strongly typed id: a row-key part stored as the Guid it wraps.</summary>
[WhizbangId(AcceptAnyVersion = true)]
public readonly partial struct KeyedSeatId;

/// <summary>A time slot: a row-key part stored as its number.</summary>
public enum KeyedSlotKind {
  /// <summary>The morning slot.</summary>
  Morning = 1,

  /// <summary>The evening slot.</summary>
  Evening = 2,
}

/// <summary>One row per (seat, slot) of an owner's stream: a strongly typed id part and an enumeration part.</summary>
public sealed record KeyedSeat {
  /// <summary>The owner: the stream.</summary>
  [StreamId] public Guid OwnerId { get; init; }

  /// <summary>The seat: the first key part.</summary>
  [RowKey(Order = 1)] public KeyedSeatId SeatId { get; init; }

  /// <summary>The slot: the second key part.</summary>
  [RowKey(Order = 2)] public KeyedSlotKind Kind { get; init; }

  /// <summary>How many times the seat was used in the slot.</summary>
  public int Uses { get; init; }
}

/// <summary>A seat used in a slot.</summary>
public sealed record KeyedSeatUsed([property: StreamId] Guid OwnerId, Guid SeatId, KeyedSlotKind Kind) : IEvent;

/// <summary>Every seat of a slot released.</summary>
public sealed record KeyedSlotReleased([property: StreamId] Guid OwnerId, KeyedSlotKind Kind) : IEvent;

/// <summary>Every slot of a seat released.</summary>
public sealed record KeyedSeatReleased([property: StreamId] Guid OwnerId, Guid SeatId) : IEvent;

/// <summary>The keyed perspective over <see cref="KeyedSeat"/>.</summary>
[WhizbangPerspective("keyed")]
public sealed class KeyedSeats :
    IRouteOne<KeyedSeat, KeyedSeatUsed>,
    IRouteMany<KeyedSeat, KeyedSlotReleased>,
    IRouteMany<KeyedSeat, KeyedSeatReleased> {
  /// <summary>The seat and slot.</summary>
  public static (KeyedSeatId SeatId, KeyedSlotKind Kind) RowKey(KeyedSeatUsed e) => (KeyedSeatId.From(e.SeatId), e.Kind);

  /// <inheritdoc />
  public KeyedSeat Apply(KeyedSeat current, KeyedSeatUsed eventData) => current with { Uses = current.Uses + 1 };

#pragma warning disable WHIZ204 // deliberate: the tests change rows by the second key part alone, which a stream's few rows answer without an index
  /// <inheritdoc />
  public RowsChange<KeyedSeat> Change(KeyedSlotReleased eventData) =>
    RowsChange.Delete<KeyedSeat>(r => r.Kind == eventData.Kind);
#pragma warning restore WHIZ204

  /// <inheritdoc />
  public RowsChange<KeyedSeat> Change(KeyedSeatReleased eventData) {
    var seat = KeyedSeatId.From(eventData.SeatId);
    return RowsChange.Delete<KeyedSeat>(r => r.SeatId == seat);
  }
}

/// <summary>The context that holds the keyed models and nothing else.</summary>
[WhizbangDbContext("keyed", Schema = "public")]
public partial class KeyedPerspectivesDbContext(DbContextOptions<KeyedPerspectivesDbContext> options) : DbContext(options) {
}
