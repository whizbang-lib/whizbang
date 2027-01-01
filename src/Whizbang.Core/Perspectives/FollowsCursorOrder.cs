// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The drain's verdict that an event follows a perspective's cursor in the stream's order although the consumer stored it
/// below the cursor (#2933), and the one test every check that compares local commit sequences asks of it.
/// </summary>
/// <remarks>
/// <para>
/// A received stream's order is its events' origin positions (#2801): a replay deals each origin's events into the
/// places that origin holds, in the origin's order. An event the consumer stored before another, but that its origin
/// placed after it, has a lower local commit sequence than the cursor on that other event and still comes after it. The
/// drain fetch (migration 1052) judges each row from the cursor's origin marks and names the cursor's commit sequence on a
/// row that follows it. That verdict holds only for that cursor: the worker's inversion detector trusts it when its own
/// cursor holds the same commit sequence, and the runner's idempotency checks when the row records it.
/// </para>
/// <para>
/// A real inversion, an event before the cursor in its origin's order, carries no verdict and is rewound for as before.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FollowsCursorOrderTests.cs</tests>
internal static class FollowsCursorOrder {
  /// <summary>
  /// Whether <paramref name="row"/>'s verdict for <paramref name="perspectiveName"/> names
  /// <paramref name="cursorCommitSequence"/>: the event follows the cursor at that commit sequence in the stream's order.
  /// </summary>
  /// <param name="row">A fetched row.</param>
  /// <param name="perspectiveName">The perspective whose cursor is compared.</param>
  /// <param name="cursorCommitSequence">The commit sequence the caller's cursor holds; null when it holds none.</param>
  /// <returns>True only when the fetch judged the row against that same cursor and found it follows.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FollowsCursorOrderTests.cs:FollowsTheCursor_IsTrueOnlyForTheRowsPerspective_AndTheSameCursorAsync</tests>
  internal static bool FollowsTheCursor(StreamEventData row, string perspectiveName, long? cursorCommitSequence) =>
    cursorCommitSequence is not null
    && row.FollowsCursorAt == cursorCommitSequence
    && string.Equals(row.PerspectiveName, perspectiveName, StringComparison.Ordinal);

  /// <summary>
  /// Whether <paramref name="envelope"/> follows the row of <paramref name="perspectiveName"/> that records
  /// <paramref name="rowCommitSequence"/>: the drain carried a verdict for that perspective naming that commit sequence.
  /// </summary>
  /// <param name="envelope">An event of the batch.</param>
  /// <param name="perspectiveName">The perspective whose row is compared.</param>
  /// <param name="rowCommitSequence">The commit sequence the row records; null when it records none.</param>
  /// <returns>True only when the verdict was judged against the position the row records.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FollowsCursorOrderTests.cs:FollowsTheRow_IsTrueOnlyForTheSamePerspectiveAndPositionAsync</tests>
  internal static bool FollowsTheRow(MessageEnvelope<IEvent> envelope, string perspectiveName, long? rowCommitSequence) =>
    envelope.FollowsCursorAt is { } verdicts
    && verdicts.TryGetValue(perspectiveName, out var cursor)
    && cursor == rowCommitSequence;

  /// <summary>
  /// Carries each row's verdict onto its event's envelope, keyed by the row's perspective (#2933). An envelope with no
  /// verdict keeps none.
  /// </summary>
  /// <param name="events">The batch's events.</param>
  /// <param name="rawByEventId">The batch's fetched rows by event.</param>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FollowsCursorOrderTests.cs:Carry_PutsEachPerspectivesVerdictOnTheEnvelope_AndNoneWhereThereIsNoneAsync</tests>
  internal static void Carry(IEnumerable<MessageEnvelope<IEvent>> events, ILookup<Guid, StreamEventData> rawByEventId) {
    foreach (var envelope in events) {
      Dictionary<string, long>? verdicts = null;
      foreach (var row in rawByEventId[envelope.MessageId.Value]) {
        if (row is { FollowsCursorAt: long cursor, PerspectiveName: { } perspective }) {
          (verdicts ??= new Dictionary<string, long>(StringComparer.Ordinal))[perspective] = cursor;
        }
      }
      envelope.FollowsCursorAt = verdicts;
    }
  }
}
