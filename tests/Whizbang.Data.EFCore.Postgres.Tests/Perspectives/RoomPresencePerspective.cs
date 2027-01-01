// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// An ephemeral perspective (#3478): its one event is consumed and its body reaped, so its row cannot be replayed from
/// the store, and with no snapshot below a late event a rewind of it is refused.
/// </summary>
#pragma warning disable WHIZ105
public class RoomPresencePerspective : IPerspectiveFor<RoomPresence, RoomEnteredEvent> {
  public RoomPresence Apply(RoomPresence currentData, RoomEnteredEvent @event) =>
    new() { Id = @event.RoomId, Entered = currentData.Entered + 1 };
}
#pragma warning restore WHIZ105

/// <summary>One room: how many have entered it.</summary>
public class RoomPresence {
  [StreamId]
  public Guid Id { get; set; }
  public int Entered { get; set; }
}

/// <summary>Someone entered the room; gone once consumed.</summary>
[Ephemeral]
public record RoomEnteredEvent : IEvent {
  [StreamId]
  public required Guid RoomId { get; init; }
}
