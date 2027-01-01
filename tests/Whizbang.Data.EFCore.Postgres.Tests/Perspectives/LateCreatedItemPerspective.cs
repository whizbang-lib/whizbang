// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A perspective that keeps no row for a stream it has not seen created (#2788): a Created event makes the row, and a
/// Noted event for a stream with no row is dropped (no model, no action), the shape a read model takes when an update
/// means nothing without the record it updates. Folded in the wrong order, the row is created after its notes were
/// dropped and holds none of them; folded in the origin's order, it holds every note.
/// </summary>
#pragma warning disable WHIZ105
public class LateCreatedItemPerspective :
    IPerspectiveFor<LateCreatedItem, LateItemCreatedEvent>,
    IPerspectiveWithActionsFor<LateCreatedItem, LateItemNotedEvent> {
  public LateCreatedItemPerspective() { }

  public LateCreatedItem Apply(LateCreatedItem currentData, LateItemCreatedEvent @event) =>
    new() { Id = @event.StreamId, Name = @event.Name, Notes = currentData.Notes, LastNote = currentData.LastNote };

  public ApplyResult<LateCreatedItem> Apply(LateCreatedItem currentData, LateItemNotedEvent @event) =>
    string.IsNullOrEmpty(currentData.Name)
      ? ApplyResult<LateCreatedItem>.None()
      : new LateCreatedItem { Id = currentData.Id, Name = currentData.Name, Notes = currentData.Notes + 1, LastNote = @event.Text };
}
#pragma warning restore WHIZ105

/// <summary>One item: its name once created, how many notes were folded into it, and the last one.</summary>
public class LateCreatedItem {
  [StreamId]
  public Guid Id { get; set; }
  public string Name { get; set; } = "";
  public int Notes { get; set; }
  public string LastNote { get; set; } = "";
}

/// <summary>Creates the item.</summary>
public record LateItemCreatedEvent : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string Name { get; init; }
}

/// <summary>Adds a note to an item that exists; dropped for one that does not.</summary>
public record LateItemNotedEvent : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string Text { get; init; }
}
