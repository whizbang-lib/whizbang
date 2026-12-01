// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// An event a unit of work emitted on a stream and has not committed yet, which a fold on read applies after the stream's
/// committed events (#2640).
/// </summary>
/// <param name="MessageId">The event's message id; an event already committed under this id is folded once.</param>
/// <param name="Event">The event.</param>
/// <docs>fundamentals/perspectives/fold-on-read#pending-events</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldTests.cs:FoldAsync_FoldsThePendingEventsAfterTheCommittedOnesAsync</tests>
public sealed record PendingStreamEvent(Guid MessageId, IEvent Event) {
  /// <summary>
  /// The scope the event was emitted under, which a scoped read folds into the scope the row would take (#2674); null
  /// when it carries none.
  /// </summary>
  /// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/StreamModelScopeTests.cs:GetAsync_HandsEachPendingEventTheScopeItWasEmittedUnderAsync</tests>
  public Lenses.PerspectiveScope? Scope { get; init; }
}
