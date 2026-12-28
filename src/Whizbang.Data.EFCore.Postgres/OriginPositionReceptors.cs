// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The ORIGIN's side of filling missing origin positions (#2544): answers a received <see cref="RequestOriginPositions"/>
/// with this service's commit sequence for each asked event it wrote (from its store, or its archive table when the
/// store no longer holds it), the events it holds but has not stamped yet, and the events it cannot place. While its object
/// archive is still reading back the positions of objects written before the archive kept them, an event it finds nowhere
/// is answered not stamped yet rather than unknown, so the asker asks again on its next lap (#2863). Published to the
/// asker's address, targeted at the asker, like a manifest answer.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillE2ETests.cs</tests>
public sealed partial class RequestOriginPositionsReceptor(
    IServiceScopeFactory scopeFactory,
    ILogger<RequestOriginPositionsReceptor> logger) : IReceptor<RequestOriginPositions> {

  /// <inheritdoc />
  public async ValueTask HandleAsync(RequestOriginPositions message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    await using var scope = scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var database = services.GetService<PostgresArchiveConnection>();
    var coordinator = services.GetService<IWorkCoordinator>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    if (database is null || coordinator is null || transport is null || serializer is null) {
      LogMissingInfrastructure(logger, message.RequesterService);
      return;
    }
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    // #2868: the catalog renders a stored type name the way a pre-#2266 receiver hashed it, and the asker's own renderings
    // cover a receiver on another build of the contract assembly, so a child the receiver holds under that id is placed too.
    // #2863: while the object archive still reads back positions it archived before it kept them, an event found nowhere
    // is answered not placed yet rather than unknown.
    // #2962: what the asker holds under the prefixes of the ids it asks again places a composite's children by an exact
    // correspondence with this service's copies, however the two sides numbered them.
    var store = new OriginPositionStore(database);
    var lookups = await store
      .PositionsOfAsync(message.EventIds, services.GetService<IMessageTypeCatalog>(), message.TypeRenderings, message.HeldUnderAskedPrefixes,
        services.GetService<IArchiveStore>() as PostgresObjectArchiveStore, cancellationToken)
      .ConfigureAwait(false);
    var originServiceId = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    List<Guid> unknown = [.. lookups.Where(l => l.State == "unknown").Select(l => l.EventId)];
    var answer = new OriginPositionsAnswer {
      OriginServiceId = originServiceId,
      OriginServiceName = instanceProvider?.ServiceName,
      RequestId = message.RequestId,
      // The lookup gives a positioned or archived event its sequence, always.
      Positions = [.. lookups.Where(l => l.State is "positioned" or "archived")
        .Select(l => new OriginPosition(l.EventId, l.CommitSequence!.Value) {
          // #2588: the bucket it is counted in, for an asker that excluded it.
          TenantScope = l.TenantScope, EventType = l.EventType, StreamId = l.StreamId,
          // #2865: where it counts a superseding event's key in its own lane.
          SlotPlace = l.SlotPlace,
          // #2991: for a child placed by correspondence, the id this service folds at that position.
          OriginEventId = l.OriginEventId,
          // #2994: the version it appended the event at, the asker's origin stream version for it.
          StreamVersion = l.StreamVersion,
        })],
      NotYetStamped = [.. lookups.Where(l => l.State == "unstamped").Select(l => l.EventId)],
      Unknown = unknown,
      // #3345: of those, the ones a purge of their whole stream covered, as this service's own records prove.
      Purged = await _purgedAsync(store, message.HeldPositions, unknown, options.OriginPositionFill.PurgeEvidenceMargin, cancellationToken)
        .ConfigureAwait(false),
      // #2994: this release answers each position with its stream version.
      AnswersStreamVersions = true,
      // #3087: this instance's level, from the one source its hello and heartbeat read.
      IntegrityLevel = IntegrityCapability.LevelOf(services.GetService<IntegrityCapabilityAnnouncement>()),
    };
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(answer,
      new IntegrityWireAddress(message.RequesterService, message.Topic, originServiceId), cancellationToken).ConfigureAwait(false);
    LogAnswered(logger, message.RequesterService, answer.Positions.Count, answer.NotYetStamped.Count, answer.Unknown.Count);
  }

  /// <summary>
  /// #3345: the unknown events this service proves it purged with their whole stream; null when the ask did not say where it
  /// holds its events, or nothing is proven.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  private static async Task<IReadOnlyList<Guid>?> _purgedAsync(OriginPositionStore store, IReadOnlyList<HeldPosition>? held,
      List<Guid> unknown, TimeSpan margin, CancellationToken cancellationToken) {
    if (held is null) {
      return null;
    }
    var purged = await store.PurgedOfAsync([.. held.Where(h => unknown.Contains(h.EventId))], margin, cancellationToken).ConfigureAwait(false);
    return purged.Count > 0 ? purged : null;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Answered '{RequesterService}' with origin positions: {Positioned} positioned, {NotYet} not stamped yet, {Unknown} unknown (#2544)")]
  static partial void LogAnswered(ILogger logger, string requesterService, int positioned, int notYet, int unknown);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "RequestOriginPositions from '{RequesterService}' received, but the database, work coordinator, transport or serializer is not registered; ignored")]
  static partial void LogMissingInfrastructure(ILogger logger, string requesterService);
}

/// <summary>
/// The ASKER's side of filling missing origin positions (#2544): applies a received <see cref="OriginPositionsAnswer"/>.
/// Only events this service holds from the answering origin without a position are filled, never an overwrite; every
/// sealed epoch that now holds a filled event is refolded; events the origin cannot place are recorded and never asked
/// again; a stream whose replay order the fill changes is rewound from its start (<see cref="OriginPositionStore.FillAsync"/>).
/// One Information line per answer says what it did.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillE2ETests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:AnswerReceptor_AnOldCopysAnswerToAPlacedChildReask_IsCountedAsIncompatible_AndTheAskStaysOpenAsync</tests>
public sealed partial class OriginPositionsAnswerReceptor(
    IServiceScopeFactory scopeFactory,
    ILogger<OriginPositionsAnswerReceptor> logger) : IReceptor<OriginPositionsAnswer> {

  /// <inheritdoc />
  public async ValueTask HandleAsync(OriginPositionsAnswer message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    await using var scope = scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var database = services.GetService<PostgresArchiveConnection>();
    if (database is null) {
      LogMissingInfrastructure(logger, message.OriginServiceId);
      return;
    }
    var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    // #2588: the answer settles the pending exclusions it names first. An excluded event is resolved by decision, so its
    // position is not filled (a fill can reorder a stream and rewind its perspectives) and its unknown answer not kept.
    var excluded = await new IntegrityExclusionStore(database).SettleAsync(message, now, cancellationToken).ConfigureAwait(false);
    if (excluded.Count > 0) {
      LogExclusionsSettled(logger, excluded.Count, message.OriginServiceName, message.OriginServiceId);
      message = message with {
        Positions = [.. message.Positions.Where(p => !excluded.Contains(p.EventId))],
        NotYetStamped = [.. message.NotYetStamped.Where(id => !excluded.Contains(id))],
        Unknown = [.. message.Unknown.Where(id => !excluded.Contains(id))],
      };
    }
    var store = new OriginPositionStore(database);
    // #3086: the answer's share of unknowns joins its origin's recent sample; an origin that answers unknown for nearly
    // everything is not caught up with, and its events are not escalated one by one (the fill step names it once).
    var fill = (services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions()).OriginPositionFill;
    var unanswerable = await store.RecordAnswersAsync(message.OriginServiceId,
      message.Positions.Count + message.NotYetStamped.Count + message.Unknown.Count, message.Unknown.Count,
      fill.UnknownHeavyMinAnswers, fill.UnknownHeavyRatio, now, cancellationToken).ConfigureAwait(false);
    // #3076: an earlier release's unknown answers about composite children are kept apart, never counted or filled.
    var unable = await _setAsideUnableAnswersAsync(services, store, message, now, cancellationToken).ConfigureAwait(false);
    if (unable.Count > 0) {
      message = message with { Unknown = [.. message.Unknown.Where(id => !unable.Contains(id))] };
    }
    message = await _resolveRepeatedUnknownAsync(services, store, message, unanswerable, now, cancellationToken).ConfigureAwait(false);
    var result = await store.FillAsync(message, now, cancellationToken).ConfigureAwait(false);
    // #3217: the answer is applied, so the walk request it answers no longer holds the walk's bound of outstanding asks.
    services.GetService<OriginPositionAskWindow>()?.Answered(message.RequestId);
    if (result.PlacedChildReasksGivenBack > 0) {
      _countIncompatible(services, INCOMPATIBLE_PLACED_CHILD_IDS);
    }
    // #3345: what the origin proved it purged is excluded by rule; only the rest is lost, and waits for an operator.
    var lost = result.OriginLost - await _excludePurgedAsync(services, store, message, fill, now, cancellationToken).ConfigureAwait(false);
    if (lost > 0) {
      LogOriginLost(logger, lost, message.OriginServiceName, message.OriginServiceId);
    }
    // #2867: a row this origin disowned goes to the known origin its first hop names, which is asked next.
    if (message.Unknown.Count > 0) {
      var returned = await store.ReturnDisownedAsync(message.OriginServiceId, message.Unknown, cancellationToken).ConfigureAwait(false);
      if (returned.Count > 0) {
        LogDisownedReturned(logger, returned.Count, message.OriginServiceName, message.OriginServiceId);
      }
    }
    // #2865: the places the origin counts superseding keys at; a copy counted elsewhere here moves there.
    List<(Guid EventId, long Place)> places = [.. message.Positions.Where(p => p.SlotPlace is not null).Select(p => (p.EventId, p.SlotPlace!.Value))];
    if (places.Count > 0) {
      var moved = await store.ApplyPlacesAsync(message.OriginServiceId, places, now, cancellationToken).ConfigureAwait(false);
      LogPlacesApplied(logger, moved, places.Count, message.OriginServiceName, message.OriginServiceId);
    }
    var metrics = services.GetService<StreamIntegrityMetrics>();
    if (metrics is not null) {
      var origin = new KeyValuePair<string, object?>("origin", message.OriginServiceName ?? message.OriginServiceId.ToString());
      metrics.OriginPositionsFilled.Add(result.Filled, origin);
      metrics.OriginPositionsUnfilled.Add(message.NotYetStamped.Count, origin, new KeyValuePair<string, object?>("answer", "not_yet_stamped"));
      metrics.OriginPositionsUnfilled.Add(message.Unknown.Count, origin, new KeyValuePair<string, object?>("answer", "unknown"));
      metrics.OriginPositionRewinds.Add(result.PerspectivesRewound);
      metrics.OriginPositionRewindsSkipped.Add(result.RewindsSkipped);
      metrics.OriginStreamVersionsFilled.Add(result.StreamVersionsFilled, origin);
    }
    await _settleStreamVersionsAsync(services, store, message, result.StreamVersionsFilled, now, cancellationToken).ConfigureAwait(false);
    if (result.FirstSkippedRewind is { } first) {
      LogRewindsSkipped(logger, result.RewindsSkipped, first.PerspectiveName, first.StreamId, first.TriggerEventId);
    }
    // #2862: an unknown answer the fill did not record was recorded before: the origin answered it unknown again.
    LogFilled(logger, result.Filled, message.Positions.Count, message.OriginServiceName, message.OriginServiceId,
      message.NotYetStamped.Count, result.UnknownRecorded, message.Unknown.Count - result.UnknownRecorded,
      result.StreamsReordered, result.PerspectivesRewound, result.StreamVersionsFilled);
  }

  /// <summary>
  /// #3345: excludes by rule the surplus events the answer proves the origin purged with their whole stream, while
  /// <see cref="OriginPositionFillOptions.ExcludePurgedSurplus"/> is on. Only an event the answer also calls unknown counts.
  /// </summary>
  /// <returns>How many events it excluded.</returns>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:Fill_AnAnswerNamingPurgedEvents_ExcludesThemWhileTheRuleIsOn_CountsThem_AndWarnsOfTheRestAsync</tests>
  private async Task<int> _excludePurgedAsync(IServiceProvider services, OriginPositionStore store, OriginPositionsAnswer message,
      OriginPositionFillOptions fill, DateTimeOffset now, CancellationToken cancellationToken) {
    if (!fill.ExcludePurgedSurplus || message.Purged is not { } purged) {
      return 0;
    }
    var excluded = await store.ExcludePurgedSurplusAsync(message.OriginServiceId, [.. purged.Intersect(message.Unknown)],
      services.GetService<IServiceInstanceProvider>()?.ServiceName, now, cancellationToken).ConfigureAwait(false);
    if (excluded > 0) {
      LogPurgedExcluded(logger, excluded, message.OriginServiceName, message.OriginServiceId);
      services.GetService<StreamIntegrityMetrics>()?.PurgedSurplusExcluded.Add(excluded,
        new KeyValuePair<string, object?>("origin", message.OriginServiceName ?? message.OriginServiceId.ToString()));
    }
    return excluded;
  }

  [LoggerMessage(EventId = 14, Level = LogLevel.Information,
    Message = "{Count} event(s) this service holds at positions inside a sealed epoch were excluded from integrity by rule: " +
              "'{OriginServiceName}' ({OriginServiceId}) purged their whole stream and no longer counts them. Nothing is " +
              "deleted, and an operator can unexclude them (Whizbang:StreamIntegrity:OriginPositionFill:ExcludePurgedSurplus, #3345)")]
  static partial void LogPurgedExcluded(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  /// <summary>
  /// #2994: says how many received events the answer gave their origin stream version, and, for an answer from an origin
  /// of an earlier release (it carries no versions and does not say it answers them), sets that origin's version walk
  /// back to the first event it named and holds it for the fill's lap pause, so the history is asked again once the
  /// origin is upgraded.
  /// </summary>
  private async Task _settleStreamVersionsAsync(
      IServiceProvider services, OriginPositionStore store, OriginPositionsAnswer message, int filled, DateTimeOffset now,
      CancellationToken cancellationToken) {
    if (filled > 0) {
      LogStreamVersionsFilled(logger, filled, message.OriginServiceName, message.OriginServiceId);
    }
    if (message.AnswersStreamVersions || message.Positions.Count == 0) {
      return;
    }
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var askAgainAt = now + options.OriginPositionFill.LapPause;
    if (await store.AskVersionsAgainAsync(message.OriginServiceId, [.. message.Positions.Select(p => p.EventId)], askAgainAt, cancellationToken)
        .ConfigureAwait(false)) {
      LogStreamVersionsNotAnswered(logger, message.OriginServiceName, message.OriginServiceId, askAgainAt);
    }
  }

  /// <summary>
  /// #3076, #3087: an answer from an instance below the level that places composite children
  /// (<see cref="OriginPositionsAnswer.IntegrityLevel"/>) says a composite child is unknown because it cannot try, not
  /// because the child cannot be placed: it is not evidence, counted in <c>incompatible_answers{kind=composite_child_unknown}</c>. Each such
  /// child it answered unknown is recorded as an unable answer, which the unknown-answer bound and its backoff do not count,
  /// and is left out of the answer that is resolved and filled. Once the origin answers as a release that can, its children
  /// are asked again at once (<c>wh_record_origin_answers_ids</c>). #3264: likewise, an answer from an instance that names
  /// composite child ids but cannot set a legacy twin aside (below <see cref="IntegrityCapability.SETS_ASIDE_LEGACY_TWINS"/>)
  /// is not evidence about the siblings of a twin (<c>wh_origin_position_record_unable_twin_answers</c>); the twin's own
  /// legacy copy, which every release answers unknown, still counts.
  /// </summary>
  /// <returns>The composite children set aside.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  /// <docs>resilience/legacy-composite-children#an-earlier-origin-cannot-set-a-twin-aside</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceOriginBeforeTwinSetAsideTests.cs:AConsumerUpgradedBeforeItsOrigin_NeverCountsTheOldOriginsUnknownForATwinsSiblings_AndSealsToTheHeadAsync</tests>
  private async Task<IReadOnlySet<Guid>> _setAsideUnableAnswersAsync(IServiceProvider services,
      OriginPositionStore store, OriginPositionsAnswer message, DateTimeOffset now, CancellationToken cancellationToken) {
    if (message.IntegrityLevel >= IntegrityCapability.SETS_ASIDE_LEGACY_TWINS || message.Unknown.Count == 0) {
      return _none;
    }
    var namesIds = message.IntegrityLevel >= IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS;
    var unable = namesIds
      ? await store.RecordUnableTwinAnswersAsync(message.OriginServiceId, message.Unknown, now, cancellationToken).ConfigureAwait(false)
      : await store.RecordUnableAnswersAsync(message.OriginServiceId, message.Unknown, now, cancellationToken).ConfigureAwait(false);
    if (unable.Count > 0) {
      if (namesIds) {
        LogUnableTwinAnswersSetAside(logger, unable.Count, message.OriginServiceName, message.OriginServiceId);
      } else {
        LogUnableAnswersSetAside(logger, unable.Count, message.OriginServiceName, message.OriginServiceId);
      }
      _countIncompatible(services, INCOMPATIBLE_COMPOSITE_CHILD_UNKNOWN);
    }
    return unable;
  }

  // #3087: the questions an answer's level could not answer, as incompatible_answers counts them.
  private const string INCOMPATIBLE_COMPOSITE_CHILD_UNKNOWN = "composite_child_unknown";
  private const string INCOMPATIBLE_PLACED_CHILD_IDS = "placed_child_ids";

  private static void _countIncompatible(IServiceProvider services, string kind) =>
    services.GetService<StreamIntegrityMetrics>()?.IncompatibleAnswers.Add(1, new KeyValuePair<string, object?>("kind", kind));

  private static readonly IReadOnlySet<Guid> _none = new HashSet<Guid>();

  [LoggerMessage(EventId = 11, Level = LogLevel.Information,
    Message = "{Count} composite child event(s) answered unknown by '{OriginServiceName}' ({OriginServiceId}), a release that " +
              "cannot place composite children: not counted toward the unknown-answer bound, asked again at the recheck " +
              "interval, and at once when it answers as a release that can (#3076)")]
  static partial void LogUnableAnswersSetAside(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 12, Level = LogLevel.Information,
    Message = "{Count} legacy composite child event(s) beside a twin answered unknown by '{OriginServiceName}' ({OriginServiceId}), " +
              "a release that cannot set the twin aside: not counted toward the unknown-answer bound, asked again at the " +
              "recheck interval, and at once when it answers as a release that can (#3264)")]
  static partial void LogUnableTwinAnswersSetAside(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  /// <summary>
  /// #2818: before the answer is filled, counts its unknown answers against the events already recorded unknown and
  /// resolves each answered unknown <see cref="OriginPositionFillOptions.UnknownAnswersBeforeResolution"/> times: one whose
  /// stream holds the origin's copy is excluded by rule, and left out of the answer so the fill records nothing for it;
  /// the rest are reported for an operator's exclusion. #3015: each such event is reported (a Warning and the
  /// <c>origin_positions_escalated</c> counter) once, by the answer that first leaves it for an operator.
  /// </summary>
  /// <returns>The answer, without the events excluded by rule.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownBackoffTests.cs</tests>
  private async Task<OriginPositionsAnswer> _resolveRepeatedUnknownAsync(
      IServiceProvider services, OriginPositionStore store, OriginPositionsAnswer message, bool unanswerable, DateTimeOffset now,
      CancellationToken cancellationToken) {
    if (message.Unknown.Count == 0) {
      return message;
    }
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var resolved = await store.ResolveRepeatedUnknownAsync(message.OriginServiceId, message.Unknown,
      options.OriginPositionFill.UnknownAnswersBeforeResolution, services.GetService<IServiceInstanceProvider>()?.ServiceName, now,
      cancellationToken).ConfigureAwait(false);
    var byRule = resolved.Where(r => r.Excluded).Select(r => r.EventId).ToHashSet();
    // #3015: an event left for an operator is escalated once, by the answer that first leaves it there; later answers of
    // the same event, on the backoff, report nothing new.
    var escalated = resolved.Count(r => !r.Excluded && r.Escalated);
    if (escalated > 0) {
      // #3086: an origin that answers unknown for nearly everything is named once by the fill step; its events are not
      // escalated one by one. They are still counted, and the awaiting-operator gauge still holds them.
      if (!unanswerable) {
        LogUnknownAwaitingOperator(logger, escalated, message.OriginServiceName, message.OriginServiceId,
          options.OriginPositionFill.UnknownAnswersBeforeResolution);
      }
      services.GetService<StreamIntegrityMetrics>()?.OriginPositionsEscalated.Add(escalated,
        new KeyValuePair<string, object?>("origin", message.OriginServiceName ?? message.OriginServiceId.ToString()));
    }
    if (byRule.Count == 0) {
      return message;
    }
    LogUnknownExcludedByRule(logger, byRule.Count, message.OriginServiceName, message.OriginServiceId);
    return message with { Unknown = [.. message.Unknown.Where(id => !byRule.Contains(id))] };
  }

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
    Message = "{Count} event(s) this service holds at positions inside a sealed epoch were answered unknown by " +
              "'{OriginServiceName}' ({OriginServiceId}): the origin no longer holds them, in its store, its archive or any " +
              "record of a purge, so the epoch cannot match and the seal stays below it. Nothing excludes them on its own: " +
              "wh_origin_surplus_checks names each one (answer 2), and an operator who accepts the loss excludes them through " +
              "the reversible exclusion path (origin_lost_positioned_events, #3266)")]
  static partial void LogOriginLost(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "{Count} event(s) '{OriginServiceName}' ({OriginServiceId}) answered unknown went to the known origin their first " +
              "hop names, the service that wrote or answered them, which is asked for their position next (#2867)")]
  static partial void LogDisownedReturned(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "{Count} event(s) received from '{OriginServiceName}' ({OriginServiceId}) were answered unknown by it {Answers} " +
              "times and their stream holds no copy of theirs from it: their windows stay undecided until an operator " +
              "excludes them (selection: OriginServiceId = {OriginServiceId}, Unresolved = UnknownAnswers). Each event is " +
              "reported once; the origin is asked about it again only on a backoff (#2818, #3015)")]
  static partial void LogUnknownAwaitingOperator(ILogger logger, int count, string? originServiceName, Guid originServiceId, int answers);

  [LoggerMessage(EventId = 6, Level = LogLevel.Information,
    Message = "Excluded {Count} event(s) from integrity by rule: '{OriginServiceName}' ({OriginServiceId}) answered each " +
              "unknown, and its stream holds the origin's copy of it (#2818)")]
  static partial void LogUnknownExcludedByRule(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property.")]
  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Filled {Filled} of {Answered} origin position(s) answered by '{OriginServiceName}' ({OriginServiceId}); " +
              "{NotYet} not stamped there yet (asked again next lap), {Unknown} newly unknown there, {Repeated} answered " +
              "unknown again (each asked again only after the recheck interval); " +
              "{Reordered} stream(s) reordered, {Rewound} perspective cursor(s) rewound; {VersionsGiven} given their origin " +
              "stream version, which a position already held does not stop (#2544, #2862, #3256)")]
  static partial void LogFilled(ILogger logger, int filled, int answered, string? originServiceName, Guid originServiceId,
    int notYet, int unknown, int repeated, int reordered, int rewound, int versionsGiven);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "Skipped {Count} rewind(s) the filled positions asked for: no event at or after the changed version that the " +
              "perspective reads still has a body (reaped past its retention), so nothing can be replayed and the cursor " +
              "stays where it is (first: perspective {PerspectiveName}, stream {StreamId}, from event {TriggerEventId}) (#2591)")]
  static partial void LogRewindsSkipped(ILogger logger, int count, string perspectiveName, Guid streamId, Guid triggerEventId);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "Moved {Moved} of {Answered} superseding key(s) to the place '{OriginServiceName}' ({OriginServiceId}) counts " +
              "them at; the sealed epochs of both places were refolded (#2865)")]
  static partial void LogPlacesApplied(ILogger logger, int moved, int answered, string? originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "The answer from '{OriginServiceName}' ({OriginServiceId}) named {Count} event(s) excluded from integrity: their " +
              "marks are settled, and their positions are not filled (#2588)")]
  static partial void LogExclusionsSettled(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 9, Level = LogLevel.Information,
    Message = "Gave {Count} received event(s) the origin stream version '{OriginServiceName}' ({OriginServiceId}) answered " +
              "(#2994). The received-stream re-sequence stores each stream whose order they change and rewinds its perspectives")]
  static partial void LogStreamVersionsFilled(ILogger logger, int count, string? originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 10, Level = LogLevel.Information,
    Message = "'{OriginServiceName}' ({OriginServiceId}) runs a release that answers no origin stream versions (#2994): its " +
              "received history is asked for them again from {AskAgainAt}, and is ordered by commit sequence until it answers")]
  static partial void LogStreamVersionsNotAnswered(ILogger logger, string? originServiceName, Guid originServiceId, DateTimeOffset askAgainAt);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Origin positions answered by {OriginServiceId} received, but no database connection is registered; ignored")]
  static partial void LogMissingInfrastructure(ILogger logger, Guid originServiceId);
}

/// <summary>
/// Registers the origin-position receptors (#2544) with <see cref="IReceptorRegistry"/> at startup, deferred at every
/// stage (<see cref="IntegrityDeliveryRegistration"/>): answering and filling run on the maintainer's integrity delivery
/// drain, like every integrity exchange.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReceptorRegistrationEnforcementTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The registrar never logs. It receives the loggers for the receptors it constructs and hands them straight over, so each category names the type that actually writes the entries.")]
internal sealed class OriginPositionReceptorRegistrar(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    ILogger<RequestOriginPositionsReceptor> requestLogger,
    ILogger<OriginPositionsAnswerReceptor> answerLogger) : IHostedService {

  public Task StartAsync(CancellationToken cancellationToken) {
    var registry = services.GetService<IReceptorRegistry>();
    if (registry is null or INullDefault) {
      return Task.CompletedTask;
    }
    registry.RegisterIntegrityReceptor(new RequestOriginPositionsReceptor(scopeFactory, requestLogger), services, scopeFactory);
    registry.RegisterIntegrityReceptor(new OriginPositionsAnswerReceptor(scopeFactory, answerLogger), services, scopeFactory);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
