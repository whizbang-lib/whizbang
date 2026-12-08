// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2933: the drain fetch's verdict that an event follows a perspective's cursor in the stream's order counts only for
/// that perspective, and only against the same cursor position it was judged against.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/FollowsCursorOrder.cs</code-under-test>
public class FollowsCursorOrderTests {
  private sealed record Noted : IEvent;

  private static StreamEventData _row(Guid eventId, string? perspective, long? followsAt) => new() {
    StreamId = Guid.Empty,
    EventId = eventId,
    EventType = "T",
    EventData = "{}",
    EventWorkId = (Guid)TrackedGuid.New(),
    PerspectiveName = perspective,
    FollowsCursorAt = followsAt,
  };

  private static MessageEnvelope<IEvent> _envelope(Guid eventId) => new() {
    MessageId = MessageId.From(eventId),
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    Hops = [],
    Payload = new Noted(),
  };

  [Test]
  public async Task FollowsTheCursor_IsTrueOnlyForTheRowsPerspective_AndTheSameCursorAsync() {
    var row = _row((Guid)TrackedGuid.New(), "P", followsAt: 201);

    await Assert.That(FollowsCursorOrder.FollowsTheCursor(row, "P", 201)).IsTrue();
    await Assert.That(FollowsCursorOrder.FollowsTheCursor(row, "P", 250)).IsFalse().Because("judged against another cursor");
    await Assert.That(FollowsCursorOrder.FollowsTheCursor(row, "Q", 201)).IsFalse().Because("another perspective's row");
    await Assert.That(FollowsCursorOrder.FollowsTheCursor(row, "P", null)).IsFalse().Because("a cursor with no commit sequence");
    await Assert.That(FollowsCursorOrder.FollowsTheCursor(_row(row.EventId, "P", followsAt: null), "P", null)).IsFalse()
      .Because("no verdict and no cursor sequence are not a match");
  }

  [Test]
  public async Task FollowsTheRow_IsTrueOnlyForTheSamePerspectiveAndPositionAsync() {
    var envelope = _envelope((Guid)TrackedGuid.New());
    await Assert.That(FollowsCursorOrder.FollowsTheRow(envelope, "P", 201)).IsFalse().Because("no verdict at all");

    envelope.FollowsCursorAt = new Dictionary<string, long>(StringComparer.Ordinal) { ["P"] = 201 };

    await Assert.That(FollowsCursorOrder.FollowsTheRow(envelope, "P", 201)).IsTrue();
    await Assert.That(FollowsCursorOrder.FollowsTheRow(envelope, "P", 250)).IsFalse().Because("the row records another position");
    await Assert.That(FollowsCursorOrder.FollowsTheRow(envelope, "P", null)).IsFalse().Because("the row records no position");
    await Assert.That(FollowsCursorOrder.FollowsTheRow(envelope, "Q", 201)).IsFalse().Because("another perspective's row");
  }

  [Test]
  public async Task Carry_PutsEachPerspectivesVerdictOnTheEnvelope_AndNoneWhereThereIsNoneAsync() {
    var (judged, plain) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var events = new[] { _envelope(judged), _envelope(plain) };
    var rows = new[] {
      _row(judged, "P", followsAt: 201),
      _row(judged, "Q", followsAt: null),
      _row(judged, null, followsAt: 300),   // a driver that names no perspective carries nothing
      _row(plain, "P", followsAt: null),
    }.ToLookup(r => r.EventId);
    events[1].FollowsCursorAt = new Dictionary<string, long> { ["P"] = 1 };   // a stale verdict is replaced

    FollowsCursorOrder.Carry(events, rows);

    await Assert.That(events[0].FollowsCursorAt!.Count).IsEqualTo(1);
    await Assert.That(events[0].FollowsCursorAt!["P"]).IsEqualTo(201L);
    await Assert.That(events[1].FollowsCursorAt).IsNull();
  }
}
