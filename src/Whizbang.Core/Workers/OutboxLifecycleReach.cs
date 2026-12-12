// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Workers;

/// <summary>
/// Which outbox rows the outbox drain hands to receptors at the outbox lifecycle stages (#3009). A row with a destination
/// does, as it always has. A row with none is stored for the event store only and its receptors ran when it was
/// dispatched, with one exception: an occurrence the temporal engine fired. The engine writes an occurrence straight
/// into the outbox, so nothing dispatched it and no receptor has seen it; the outbox drain is where this service
/// receives it, at <see cref="LifecycleStage.PreOutboxInline"/>, the stage the built-in schedule receptors (scheduled
/// erasure, scheduled prefix truncate, the scheduled integrity checks) register at.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.Occurrence.cs</tests>
internal static class OutboxLifecycleReach {
  private const string SCHEDULE_ID_KEY = "\"scheduleId\"";

  /// <summary>Whether the outbox lifecycle stages fire for <paramref name="work"/>.</summary>
  /// <param name="work">The outbox row.</param>
  /// <returns>Whether receptors at the outbox stages are invoked for it.</returns>
  internal static bool Reaches(OutboxWork work) => !string.IsNullOrEmpty(work.Destination) || IsLocalOccurrence(work);

  /// <summary>
  /// Whether <paramref name="work"/> is a schedule occurrence with no destination: a message this service fired for
  /// itself, whose only delivery is the outbox drain's. Its receptor failing is therefore the delivery failing, so the
  /// row is not completed and is tried again, where a failing receptor of a row that is also sent only records the
  /// failure.
  /// </summary>
  /// <param name="work">The outbox row.</param>
  /// <returns>Whether it is a destination-less schedule occurrence.</returns>
  internal static bool IsLocalOccurrence(OutboxWork work) => string.IsNullOrEmpty(work.Destination) && IsOccurrence(work);

  /// <summary>
  /// Whether <paramref name="work"/> is a schedule occurrence, with a destination or without: what the pre-fire hook is
  /// asked about and the run-as principal is applied to before anything of it runs.
  /// </summary>
  /// <param name="work">The outbox row.</param>
  /// <returns>Whether the temporal engine fired it.</returns>
  internal static bool IsOccurrence(OutboxWork work) =>
    // The text check first: nearly every row is an ordinary message, and its metadata is not parsed.
    work.MetadataJson is { } metadata && metadata.Contains(SCHEDULE_ID_KEY, StringComparison.Ordinal)
    && ScheduleOccurrencePublishGate.TryReadOccurrence(metadata, work.MessageId, work.MessageType, out _);
}
