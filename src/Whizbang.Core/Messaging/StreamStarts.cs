// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3044: an origin's answer about the start of one of its streams (<see cref="IntegrityManifest.StreamStarts"/>): the lowest
/// version it still holds, live or in an archive, and the version through which it cut the stream.
/// </summary>
/// <param name="StreamId">The stream asked about.</param>
/// <param name="HeldFrom">The lowest version the origin holds, live or archived; null when it holds none.</param>
/// <param name="CutThrough">The last version a cut the origin recorded removed; null when it recorded none.</param>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
public sealed record StreamStartAnswer(Guid StreamId, long? HeldFrom, long? CutThrough);

/// <summary>#3044: what the asker made of an origin's answer about a stream's start.</summary>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
public enum StreamStartOutcome {
  /// <summary>The origin still holds the stream's first versions: they were lost here, not cut, and repair resends them.</summary>
  NotTruncated = 0,

  /// <summary>The origin cut them too: the stream stays truncated through the origin's floor.</summary>
  Truncated = 1,

  /// <summary>The origin no longer holds them and recorded no cut either: reported once for an operator's decision.</summary>
  OriginLacksItToo = 2,

  /// <summary>The origin predates the question and answered nothing: the start stays unknown and is reported once.</summary>
  OriginCannotAnswer = 3,
}

/// <summary>#3044: one stream's start as an origin's answer settled it, or left it for an operator.</summary>
/// <param name="StreamId">The stream.</param>
/// <param name="Outcome">What the answer settled.</param>
/// <param name="TruncatedThrough">The floor recorded: 0 when not truncated, the origin's floor when truncated, null when
/// unsettled.</param>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
public sealed record StreamStartSettlement(Guid StreamId, StreamStartOutcome Outcome, long? TruncatedThrough);
