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
/// erasure, scheduled prefix truncate, the scheduled integrity checks) register at. Because that hand-off is the
/// occurrence's only delivery, it also reaches the receptors that hold the default registration, the one a receptor
/// with no <c>[FireAt]</c> gets (#3398, <see cref="OccurrenceReceptors"/>); no other row reaches them here.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.Occurrence.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceDefaultReceptors.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HostedScheduleOccurrenceTests.cs:AConsumersScheduledMessage_ReachesItsReceptorThatHasNoFireAt_OnceAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HostedScheduleOccurrenceTests.cs:AHostWithNoTransport_DeliversItsScheduledMessageToItsReceptor_OnceAsync</tests>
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
  /// <see cref="IsLocalOccurrence(OutboxWork)"/>, answered from the row as the drain fetched it, before its envelope is
  /// read. It is what a host with no transport asks of every row (#3408): this is the one kind it delivers.
  /// </summary>
  /// <param name="row">The outbox row.</param>
  /// <returns>Whether it is a destination-less schedule occurrence.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_ARowThatNeedsATransport_IsLeftExactlyAsItWas_HoweverOftenItIsOfferedAsync</tests>
  internal static bool IsLocalOccurrence(OutboxBatchRow row) =>
    string.IsNullOrEmpty(row.Destination) && _isOccurrence(row.Metadata, row.MessageId, row.MessageType);

  /// <summary>
  /// Whether the drain's hand-off of <paramref name="work"/> at <paramref name="inlineStage"/> has a receptor that holds
  /// the default registration to run (#3398): only a destination-less occurrence's, and only at
  /// <see cref="LifecycleStage.PreOutboxInline"/>. The drain's compiled stage lookup lists no outbox stage for a
  /// receptor with no <c>[FireAt]</c>, so without this answer the hand-off would be skipped as having no receptor.
  /// </summary>
  /// <param name="work">The outbox row.</param>
  /// <param name="inlineStage">The inline stage being handed over.</param>
  /// <param name="registry">The service's receptor registry.</param>
  /// <param name="messageType">The row's message type; null when its wire name resolved to no type.</param>
  /// <returns>Whether a default-registration receptor is reached by this hand-off.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceDefaultReceptors.cs:AnAttributeFreeReceptor_ReceivesADestinationlessOccurrence_Once_OnBothPathsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceDefaultReceptors.cs:ARowThatIsNotADestinationlessOccurrence_IsNeverHandedToADefaultStageReceptor_ByTheDrainAsync</tests>
  internal static bool ReachesDefaultReceptors(OutboxWork work, LifecycleStage inlineStage, IReceptorRegistry registry, Type? messageType) =>
    inlineStage == LifecycleStage.PreOutboxInline && IsLocalOccurrence(work) && OccurrenceReceptors.HasDefaultRegistration(registry, messageType);

  /// <summary>
  /// Whether <paramref name="work"/> is a schedule occurrence, with a destination or without: what the pre-fire hook is
  /// asked about and the run-as principal is applied to before anything of it runs.
  /// </summary>
  /// <param name="work">The outbox row.</param>
  /// <returns>Whether the temporal engine fired it.</returns>
  internal static bool IsOccurrence(OutboxWork work) => _isOccurrence(work.MetadataJson, work.MessageId, work.MessageType);

  private static bool _isOccurrence(string? metadataJson, Guid messageId, string messageType) =>
    // The text check first: nearly every row is an ordinary message, and its metadata is not parsed.
    metadataJson is { } metadata && metadata.Contains(SCHEDULE_ID_KEY, StringComparison.Ordinal)
    && ScheduleOccurrencePublishGate.TryReadOccurrence(metadata, messageId, messageType, out _);
}
