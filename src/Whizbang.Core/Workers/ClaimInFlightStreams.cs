// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// The streams in flight on this instance that one claim named to <c>claim_work</c>, which does not re-offer them
/// (#3194): per queue, the streams its drains (and, for the inbox, its dispatch) are working on; null for a queue with
/// none.
/// </summary>
/// <param name="Outbox">The outbox streams being drained.</param>
/// <param name="Inbox">The inbox streams being drained or dispatched.</param>
/// <param name="Perspective">The perspective streams being drained or rewound.</param>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ClaimInFlightStreamsTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerInFlightReofferTests.cs:AHeldStreamOfferedAgainAfterItsDrain_IsNotAMissedDoorbellAsync</tests>
internal readonly record struct ClaimInFlightStreams(List<Guid>? Outbox, List<Guid>? Inbox, List<Guid>? Perspective) {
  /// <summary>
  /// Whether <paramref name="batch"/> offers nothing but streams these were in flight on (#3218): no message-level work,
  /// and every stream of each queue among that queue's streams in flight. A batch offering nothing satisfies it, so a
  /// caller asks only of a batch that offered work.
  /// </summary>
  internal bool OnlyReoffers(WorkBatch batch) =>
    batch.OutboxWork.Count == 0
    && batch.InboxWork.Count == 0
    && _allIn(batch.OutboxStreamIds, Outbox)
    && _allIn(batch.InboxStreamIds, Inbox)
    && _allIn(batch.PerspectiveStreamIds, Perspective);

  private static bool _allIn(List<Guid> streamIds, List<Guid>? inFlight) =>
    streamIds.TrueForAll(id => inFlight?.Contains(id) == true);
}
