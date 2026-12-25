// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// Default <see cref="ICollectiveReplayApplier"/>. Makes collective mutations survive a perspective
/// replay/rebuild by folding the persisted collective events back into each stream's per-row replay — the
/// rebuilder itself only replays a perspective's own <c>Apply()</c> events and never runs the set-based
/// collective SQL path, so without this the mutation would be lost on rebuild.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Interleave.</strong> A collective event is its own single-event stream unless it carries an ordering
/// key, in which case it shares its key's stream. During a rebuild this loads the tenant's collective events for
/// the model being rebuilt and merges them into the stream's event list. The stream's own events keep the order the
/// runner gave them (its replay order); each collective goes in after every one of them it was committed after, by
/// commit sequence when both carry one and by message id otherwise, wherever the replay order put that event (#2449).
/// The collectives are taken in message-id order, and those sharing a stream are put in commit order among themselves,
/// the order the live sink applied them in. Tenant scoping is essential: a collective for global template
/// G in tenant A must never fold into tenant B's row for the same G.
/// </para>
/// <para>
/// <strong>Archived collectives.</strong> A collective stream archived whole has no row in the hot store. When the
/// driver hands the applier its database, the tenant's archived streams of every registered collective type are listed
/// from the stream lifecycle ledger as well, and read through the event store's archive seam like the hot ones (#1932),
/// on every replay, a rebuild too, whatever it chose for archived data (#3028 D12). A stream whose archive was deleted is
/// left out and reported (#3031).
/// </para>
/// <para>
/// <strong>Stamps.</strong> An apply recorded stamped (#3028) decided live which rows it reached, and stamped each. A
/// replay of a row folds each of its stamps right after the stamp's anchor, in stamp order, with that handler's setters
/// and no predicate, and never folds a stamped apply by the rule above; a row with no stamp of a stamped apply was not
/// reached. The collective a stamp names is read by its id wherever it lives now.
/// </para>
/// <para>
/// <strong>Apply.</strong> For each matching <c>[CollectiveApplyFor]</c> entry it invokes the handler to get the
/// spec and hands it to the per-model <see cref="ICollectiveInMemoryExecutor"/>, which evaluates the
/// self-referential <c>Where</c> and applies the setters to the one in-memory row. The <see cref="ICollectiveQuery"/>
/// it passes throws on use — replay-safe specs never call it (guaranteed by <c>WHIZ106</c>).
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/CollectiveReplayRebuildIntegrationTests.cs:Rebuild_FoldsCollectiveEvent_OnlyIntoTheTargetRowAsync</tests>
public sealed partial class CollectiveReplayApplier : ICollectiveReplayApplier {
  private const string STAMP_FOLD_PREFIX = "whizbang.collective-stamp-fold.v1";
  private readonly IReadOnlyList<CollectiveApplyEntry> _entries;
  private readonly IServiceProvider _services;
  private readonly IEventStore _eventStore;
  private readonly IEventStoreQuery _eventStoreQuery;
  private readonly IReadOnlyList<ICollectiveInMemoryExecutor> _executors;
  private readonly Func<IReadOnlyList<string>, string?, CancellationToken, Task<IReadOnlyList<Guid>>>? _archivedStreams;
  private readonly IReadOnlyList<string> _collectiveStreamTypes;
  private readonly Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, CollectiveApplyReach>>>? _reach;
  private readonly IReadOnlyList<PerspectiveFanOutEntry> _fanOuts;
  private readonly Func<IReadOnlyList<string>, FanOutMissCheck, CancellationToken, Task<int>>? _missed;
  private readonly Func<CollectiveStampQuery, CancellationToken, Task<CollectiveStampRead>>? _stamps;
  private readonly Func<CollectiveMarkerQuery, CancellationToken, Task<IReadOnlyList<CollectiveMarker>>>? _markers;
  private readonly int _markerPage;
  private readonly Func<CollectiveLossQuery, CancellationToken, Task<IReadOnlyList<CollectiveLossRow>>>? _losses;
  private readonly Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<CollectiveLossRow>>>? _forcedLosses;
  private readonly ILogger _logger;
  private readonly int _redecisionWarnThreshold;
  private readonly Func<long, int, CancellationToken, Task<IReadOnlyList<CollectivePendingApply>>>? _pending;
  private readonly Func<long, Guid, string, CancellationToken, Task>? _closeAbsence;
  private readonly Func<string, Guid, CancellationToken, Task<IReadOnlyList<CollectiveAbsenceEpisode>>>? _episodes;
  private readonly int _maxCatchUp;
  private readonly Func<string, Guid, Guid?, CancellationToken, Task<long>>? _stampMark;
  private readonly Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, Guid>>>? _collectiveStreams;
  private readonly CollectiveDefaults _defaults;
  // #3028 addendum A.5: the applies this process compared with today's code and defaults; null compares none.
  private readonly CollectiveFingerprintChecks? _fingerprintChecks;

  // #3028: the handlers whose applies of a merged collective are stamped, by the event instance the replay folds. The rule
  // before stamping folds the collective's other handlers only; the stamps fold these.
  private readonly ConditionalWeakTable<IEvent, HashSet<string>> _stampedEntries = [];

  // #3028: the merged collectives the live sink will stamp when it applies them (stamping in force and no apply of them
  // recorded before it), so one still queued is not in flight for a snapshot: its stamps say what any snapshot holds.
  private readonly ConditionalWeakTable<IEvent, object> _stampsWhenApplied = [];

  // The reach each collective a replay merged in was read with, by the event instance the replay folds (#1970). Weak, so
  // an event the replay is done with takes its reach with it.
  private readonly ConditionalWeakTable<IEvent, CollectiveApplyReach> _reaches = [];

  // The id of each collective a replay merged in, by the event instance it folds (#3048): the key its compiled spec is
  // kept under, since a store hands each row its own copy of the event. Weak, as the reaches are.
  private readonly ConditionalWeakTable<IEvent, StrongBox<Guid>> _eventIds = [];

  // Each collective's compiled spec, for the rows after the first (#3048); null when the host keeps none.
  private readonly CollectiveReplaySpecCache? _specs;
  private readonly PerspectiveMetrics? _metrics;
  // The copies this process's replays share; null when the host registered none, and each replay holds its own.
  private readonly CollectiveReplayEvents? _events;
  private static readonly KeyValuePair<string, object?> _compiledTag = new("result", "compiled");
  private static readonly KeyValuePair<string, object?> _reusedTag = new("result", "reused");
  private static readonly KeyValuePair<string, object?> _sharedTag = new("result", "shared");
  private static readonly KeyValuePair<string, object?> _ownTag = new("result", "own");

  /// <summary>Creates a replay applier that finds collective streams through the hot event store only.</summary>
  /// <param name="entries">The host's collective apply handlers, every assembly's (<c>GetCollectiveApplyEntries</c>).</param>
  /// <param name="services">For resolving handler instances by <see cref="CollectiveApplyEntry.HandlerType"/>.</param>
  /// <param name="eventStore">Reads the collective events (deserialized) by stream id.</param>
  /// <param name="eventStoreQuery">Finds the collective event stream ids for a tenant.</param>
  /// <param name="executors">The per-model in-memory executors (one per <c>TModel</c>).</param>
  public CollectiveReplayApplier(
      IReadOnlyList<CollectiveApplyEntry> entries,
      IServiceProvider services,
      IEventStore eventStore,
      IEventStoreQuery eventStoreQuery,
      IReadOnlyList<ICollectiveInMemoryExecutor> executors)
    : this(entries, services, eventStore, eventStoreQuery, executors, archivedStreams: null) {
  }

  /// <summary>
  /// Creates a replay applier that also finds the collective streams archived whole (#1932). Such a stream has no hot
  /// row, so it is listed from the stream lifecycle ledger in <paramref name="archive"/>'s database and read through
  /// <paramref name="eventStore"/>, whose archive seam serves its events. Both Postgres drivers register the applier
  /// this way.
  /// </summary>
  /// <param name="entries">The host's collective apply handlers, every assembly's (<c>GetCollectiveApplyEntries</c>).</param>
  /// <param name="services">For resolving handler instances by <see cref="CollectiveApplyEntry.HandlerType"/>.</param>
  /// <param name="eventStore">Reads the collective events (deserialized) by stream id, archived ones included.</param>
  /// <param name="eventStoreQuery">Finds the hot collective event stream ids for a tenant.</param>
  /// <param name="executors">The per-model in-memory executors (one per <c>TModel</c>).</param>
  /// <param name="archive">The service's database, whose ledger lists the archived streams; null finds the hot
  /// streams only.</param>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/CollectiveReplayRebuildIntegrationTests.cs:Rebuild_IncludeAll_FoldsACollectiveArchivedWhole_ThatIsTheRowsLastEvent_AndCheckpointsOnTheRowsOwnEventAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperArchivedCollectiveReplayTests.cs:AddCollectiveEventsDapper_TheReplayReadsTheTenantsArchivedCollectiveStreams_ListedFromTheLedgerAsync</tests>
  public CollectiveReplayApplier(
      IReadOnlyList<CollectiveApplyEntry> entries,
      IServiceProvider services,
      IEventStore eventStore,
      IEventStoreQuery eventStoreQuery,
      IReadOnlyList<ICollectiveInMemoryExecutor> executors,
      PostgresArchiveConnection? archive)
    : this(entries, services, eventStore, eventStoreQuery, executors, archive, fanOuts: []) {
  }

  /// <summary>
  /// Creates a replay applier that also folds the host's perspective fan-outs (#2621): a rebuild or rewind of a row a
  /// fan-out targets folds the foreign events of the streams its key holds, in commit order with the row's own. A fan-out
  /// model with no registered in-memory executor gets one from its entry
  /// (<see cref="PerspectiveFanOutEntry.CreateInMemoryExecutor"/>). The EF Core driver registers the applier this way.
  /// </summary>
  /// <param name="entries">The host's collective apply handlers, every assembly's (<c>GetCollectiveApplyEntries</c>).</param>
  /// <param name="services">For resolving handler and perspective instances.</param>
  /// <param name="eventStore">Reads the collective and foreign events (deserialized) by stream id, archived ones included.</param>
  /// <param name="eventStoreQuery">Finds the hot collective event stream ids for a tenant.</param>
  /// <param name="executors">The registered per-model in-memory executors (one per <c>TModel</c>).</param>
  /// <param name="archive">The service's database, whose ledger lists the archived streams; null finds the hot
  /// streams only.</param>
  /// <param name="fanOuts">The host's fan-outs (<c>GetPerspectiveFanOutEntries</c>).</param>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-on-rebuild-and-rewind</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.cs:Rebuild_ARenameCommittedAfterOrderPlaced_FoldsIntoTheOrder_AsLiveAsync</tests>
  public CollectiveReplayApplier(
      IReadOnlyList<CollectiveApplyEntry> entries,
      IServiceProvider services,
      IEventStore eventStore,
      IEventStoreQuery eventStoreQuery,
      IReadOnlyList<ICollectiveInMemoryExecutor> executors,
      PostgresArchiveConnection? archive,
      IReadOnlyList<PerspectiveFanOutEntry> fanOuts)
    : this(entries, services, eventStore, eventStoreQuery, executors, _databaseSources(archive, services, fanOuts)) {
  }

  /// <summary>
  /// The sources a replay reads through the service's database: the archived collective streams, the live reach, the
  /// missed fan-outs, and the row's stamps (#3028). None without a database. A collective stream archived whole whose
  /// archive was deleted is left out of the archived streams and reported (#3031): no replay can fold its collectives,
  /// so a row rebuilt or rewound may lack them.
  /// </summary>
  private static ReplaySources _databaseSources(
      PostgresArchiveConnection? archive, IServiceProvider services, IReadOnlyList<PerspectiveFanOutEntry> fanOuts) {
    ArgumentNullException.ThrowIfNull(fanOuts);
    if (archive is null) {
      return new ReplaySources(ArchivedStreams: null, Reach: null, FanOuts: fanOuts);
    }
    ArgumentNullException.ThrowIfNull(services);
    var logger = services.GetService<ILogger<CollectiveReplayApplier>>()
      ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CollectiveReplayApplier>.Instance;
    return new ReplaySources(
      ArchivedStreams: async (streamTypes, tenant, ct) => {
        var list = await ArchivedCollectiveStreams.ListAsync(archive, streamTypes, tenant, ct).ConfigureAwait(false);
        if (list.Lost.Count > 0) {
          LogArchivesLost(logger, list.Lost.Count, tenant, string.Join(", ", list.Lost));
        }
        return list.Readable;
      },
      Reach: (eventIds, ct) => CollectiveApplyReach.ReadAsync(archive, eventIds, ct),
      FanOuts: fanOuts) {
      Missed = (eventTypes, check, ct) => FanOutMisses.RewindAsync(archive, eventTypes, check, ct),
      Stamps = (query, ct) => CollectiveStamps.ReadAsync(archive, query, ct),
      Markers = (query, ct) => CollectiveStamps.MarkersAsync(archive, query, ct),
      Losses = (query, ct) => CollectiveLosses.RecordAsync(archive, query, ct),
      Pending = (absenceId, limit, ct) => CollectiveStamps.PendingAsync(archive, absenceId, limit, ct),
      CloseAbsence = (absenceId, row, perspective, ct) => CollectiveStamps.CloseAsync(archive, absenceId, row, perspective, ct),
      Episodes = (model, row, ct) => CollectiveStamps.EpisodesAsync(archive, model, row, ct),
      ForcedLosses = (applies, ct) => CollectiveStamps.ForcedLossesAsync(archive, applies, ct),
      StampMark = (model, row, lastEventId, ct) => CollectiveStamps.MarkAsync(archive, model, row, lastEventId, ct),
      CollectiveStreams = (collectiveIds, ct) => CollectiveStamps.StreamsAsync(archive, collectiveIds, ct),
    };
  }

  /// <summary>Creates a replay applier whose archived collective streams come from <paramref name="archivedStreams"/>.</summary>
  /// <param name="entries">The host's collective apply handlers, every assembly's (<c>GetCollectiveApplyEntries</c>).</param>
  /// <param name="services">For resolving handler instances by <see cref="CollectiveApplyEntry.HandlerType"/>.</param>
  /// <param name="eventStore">Reads the collective events (deserialized) by stream id.</param>
  /// <param name="eventStoreQuery">Finds the hot collective event stream ids for a tenant.</param>
  /// <param name="executors">The per-model in-memory executors (one per <c>TModel</c>).</param>
  /// <param name="archivedStreams">Lists the archived streams of the given stream types in a tenant; null lists none.</param>
  /// <param name="reach">Reads how far the live sink applied the given collectives (#1970); null folds every one in full.</param>
  internal CollectiveReplayApplier(
      IReadOnlyList<CollectiveApplyEntry> entries,
      IServiceProvider services,
      IEventStore eventStore,
      IEventStoreQuery eventStoreQuery,
      IReadOnlyList<ICollectiveInMemoryExecutor> executors,
      Func<IReadOnlyList<string>, string?, CancellationToken, Task<IReadOnlyList<Guid>>>? archivedStreams,
      Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, CollectiveApplyReach>>>? reach = null)
    : this(entries, services, eventStore, eventStoreQuery, executors, new ReplaySources(archivedStreams, reach, FanOuts: [])) {
  }


  /// <summary>Creates a replay applier over the given <paramref name="sources"/>.</summary>
  internal CollectiveReplayApplier(
      IReadOnlyList<CollectiveApplyEntry> entries,
      IServiceProvider services,
      IEventStore eventStore,
      IEventStoreQuery eventStoreQuery,
      IReadOnlyList<ICollectiveInMemoryExecutor> executors,
      ReplaySources sources) {
    var (archivedStreams, reach, fanOuts) = sources;
    _missed = sources.Missed;
    _stamps = sources.Stamps;
    _markers = sources.Markers;
    _markerPage = sources.MarkerPage;
    _losses = sources.Losses;
    _pending = sources.Pending;
    _closeAbsence = sources.CloseAbsence;
    _episodes = sources.Episodes;
    _forcedLosses = sources.ForcedLosses;
    _stampMark = sources.StampMark;
    _collectiveStreams = sources.CollectiveStreams;
    ArgumentNullException.ThrowIfNull(entries);
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(eventStore);
    ArgumentNullException.ThrowIfNull(eventStoreQuery);
    ArgumentNullException.ThrowIfNull(executors);
    _entries = entries;
    _services = services;
    _eventStore = eventStore;
    _eventStoreQuery = eventStoreQuery;
    _fanOuts = fanOuts;
    _executors = _withFanOutExecutors(executors, fanOuts);
    _archivedStreams = archivedStreams;
    _reach = reach;
    // Every registered collective type, not only one model's: collectives sharing an ordering key share a stream, and
    // the ledger records a stream's type as its first event's, which can be another model's collective. A registered
    // collective's type is a concrete type a generated registration names with typeof, so it always has a full name.
    _collectiveStreamTypes = [.. entries.Select(e => TypeNameFormatter.FormatClrTypeName(e.EventType)).Distinct(StringComparer.Ordinal)];
    // #3048: the scope's replay keeps each collective's compiled spec, up to the host's capacity.
    var defaults = services.GetService<CollectiveDefaults>() ?? CollectiveDefaults.BuiltIn();
    _defaults = defaults;
    _fingerprintChecks = services.GetService<CollectiveFingerprintChecks>();
    var capacity = defaults.ReplaySpecCacheCapacity;
    _redecisionWarnThreshold = defaults.RedecisionWarnThreshold;
    _maxCatchUp = Math.Max(1, defaults.MaxCatchUpAppliesPerRewind);
    _specs = capacity > 0 ? new CollectiveReplaySpecCache(capacity) : null;
    _metrics = services.GetService<PerspectiveMetrics>();
    _events = services.GetService<CollectiveReplayEvents>();
    _logger = services.GetService<ILogger<CollectiveReplayApplier>>()
      ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CollectiveReplayApplier>.Instance;
  }

  /// <inheritdoc/>
  public async Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
      Type modelType,
      IReadOnlyList<MessageEnvelope<IEvent>> streamEvents,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(streamEvents);

    // Only fold collectives during a re-derivation (rebuild/rewind). Live drain applies them once via the
    // set-based sink path; folding here too would double-apply.
    var mode = ProcessingModeAccessor.Current;
    if (mode is not (ProcessingMode.Rebuild or ProcessingMode.Replay) || streamEvents.Count == 0) {
      return streamEvents;
    }

    var tenantId = streamEvents[0].GetCurrentScope()?.Scope.TenantId;
    return await _interleaveAsync(modelType, streamEvents, new CollectiveReplayStart(tenantId), cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  /// <remarks>A replay from the stream's start: every stamp of the row folds at its anchor (#3028 I1).</remarks>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveStampedReplayTests.cs</tests>
  public async Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
      Type modelType,
      IReadOnlyList<MessageEnvelope<IEvent>> streamEvents,
      Guid rowId,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(streamEvents);
    var mode = ProcessingModeAccessor.Current;
    if (mode is not (ProcessingMode.Rebuild or ProcessingMode.Replay) || streamEvents.Count == 0) {
      return streamEvents;
    }
    var start = new CollectiveReplayStart(streamEvents[0].GetCurrentScope()?.Scope.TenantId) { RowId = rowId, StampMark = 0 };
    return await _interleaveAsync(modelType, streamEvents, start, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveStampedReplayTests.cs</tests>
  public async Task<long?> StampMarkAsync(Type modelType, Guid rowId, Guid? lastEventId, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(modelType);
    return _stampMark is null
      ? null
      : await _stampMark(TypeNameFormatter.FormatClrTypeName(modelType), rowId, lastEventId, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc/>
  /// <remarks>
  /// The collectives are found as <see cref="InterleaveForReplayAsync(Type, IReadOnlyList{MessageEnvelope{IEvent}}, CancellationToken)"/>
  /// finds them, the collective streams archived whole included; those <paramref name="start"/> does not
  /// <see cref="CollectiveReplayStart.Follows"/> are left out before they are ordered. When the start names its row, the
  /// row's stamps fold at their anchors (#3028).
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_OutsideARebuild_MergesTheCollectivesAfterTheStart_OnlyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_WithNoStreamEvents_ReturnsTheCollectivesAloneAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_RefusesNullArgumentsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_CancelledWhileItReadsTheCollectiveStreams_StopsReadingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/CollectiveReplayRebuildIntegrationTests.cs:Rewind_FromASnapshot_DoesNotFoldAgainACollectiveCommittedBeforeItAsync</tests>
  public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveAfterAsync(
      Type modelType,
      IReadOnlyList<MessageEnvelope<IEvent>> streamEvents,
      CollectiveReplayStart start,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(streamEvents);
    ArgumentNullException.ThrowIfNull(start);
    return _interleaveAsync(modelType, streamEvents, start, cancellationToken);
  }

  /// <summary>
  /// Merges into <paramref name="streamEvents"/> the collectives of <paramref name="start"/>'s tenant for
  /// <paramref name="modelType"/> committed after <paramref name="start"/>.
  /// </summary>
  private async Task<IReadOnlyList<MessageEnvelope<IEvent>>> _interleaveAsync(
      Type modelType,
      IReadOnlyList<MessageEnvelope<IEvent>> streamEvents,
      CollectiveReplayStart start,
      CancellationToken cancellationToken) {
    var collectiveTypes = _entries
      .Where(e => e.ModelType == modelType)
      .Select(e => e.EventType)
      .Distinct()
      .ToList();
    if (collectiveTypes.Count == 0) {
      return streamEvents;
    }

    var tenantId = start.TenantId;
    // The event store persists EventType via TypeNameFormatter ("Namespace.TypeName, AssemblyName"), not
    // Type.FullName — match that format so the filter finds the collective streams.
    var typeNames = collectiveTypes.ConvertAll(TypeNameFormatter.Format);

    // Each collective's stream and commit position: the stream says which collectives share an ordering key, the
    // position says the order the live sink applied them in.
    var positions = await _toListAsync(
      CollectivePositions(_eventStoreQuery.Query, typeNames, tenantId),
      cancellationToken).ConfigureAwait(false);
    // #2936: a stream none of whose collectives follows the start has nothing to fold, so it is not read.
    var streamIds = positions.Where(p => start.FollowsCommitSequence(p.CommitSequence)).Select(p => p.StreamId).Distinct().ToList();
    if (_archivedStreams is not null) {
      // A collective stream archived whole has no hot row; the ledger lists it, and the read below goes through the
      // archive. A stream the hot store already named is read once. Every replay reads them, a rebuild too (#3028 D12):
      // collective streams are small, and a rebuild that left one out dropped its collectives and reported success.
      var named = new HashSet<Guid>(streamIds);
      streamIds.AddRange((await _archivedStreams(_collectiveStreamTypes, tenantId, cancellationToken).ConfigureAwait(false))
        .Where(named.Add));
    }

    var read = new HashSet<Guid>();
    var byStream = await _readCollectivesAsync(modelType, streamIds, collectiveTypes, start.Follows, read, cancellationToken).ConfigureAwait(false);
    // #3031: a collective applied before stamping that nothing can read any more is left out, and recorded.
    await _recordLossesAsync(modelType, tenantId, read, cancellationToken).ConfigureAwait(false);
    var allCollectives = byStream.SelectMany(static c => c).ToList();
    _rememberIds(allCollectives);
    await _readReachAsync(allCollectives, cancellationToken).ConfigureAwait(false);
    var stamping = await _readStampingAsync(modelType, start, allCollectives, cancellationToken).ConfigureAwait(false);
    // #3028: a collective whose every apply to this model is stamped folds through its stamps only, never by the rule before
    // stamping, so it leaves the merge; one partly stamped keeps its other handlers there.
    var legacy = byStream.ConvertAll(collectives => collectives.Where(c => !_foldsThroughStampsOnly(modelType, c, stamping)).ToList());
    var legacyCollectives = legacy.SelectMany(static c => c).ToList();

    // #3192: collectives of different streams share no stream position, so they are put in commit order alone, the order
    // the merge below places them in (CollectiveReplayStart.FollowsStart): an unstamped one after every stamped one, as the
    // stamper numbers it (197). A key stream's own collectives are then put in its commit order.
    var commitOf = _commitSequences(legacy, positions);
    var orderedCollectives = _inCommitOrder(legacyCollectives, commitOf);
    _putSharedStreamsInCommitOrder(orderedCollectives, legacy, commitOf);
    var folds = await _stampedFoldsAsync(modelType, streamEvents, start, stamping, allCollectives, cancellationToken).ConfigureAwait(false);
    // #3028 addendum A.5: each stamped apply is compared with today's code and defaults once per process, and reported.
    await _compareFingerprintsAsync(modelType, folds, cancellationToken).ConfigureAwait(false);
    // #3028 I3: a history change decides again the applies whose cut is at or after it; the others fold as recorded.
    var placed = await _decisionsAsync(modelType, streamEvents, start, stamping, folds, allCollectives, cancellationToken).ConfigureAwait(false);
    // #3028 A.7: the applies that passed the row while it was away fold at its return point.
    placed = _withCatchUps(placed, await _catchUpsAsync(modelType, streamEvents, start, stamping, allCollectives, cancellationToken).ConfigureAwait(false));
    if (orderedCollectives.Count == 0 && placed.Count == 0) {
      return streamEvents;
    }
    var merged = _mergeIntoStreamOrder(streamEvents, orderedCollectives, commitOf);
    return placed.Count == 0 ? merged : _placeFolds(merged, streamEvents, placed);
  }

  /// <summary>
  /// Reads the collectives of <paramref name="streamIds"/> the start follows, stream by stream: each batch in this replay's
  /// turn, and each collective from the one copy the process's replays of the model hold (<see cref="CollectiveReplayEvents"/>).
  /// </summary>
  private async Task<List<List<MessageEnvelope<IEvent>>>> _readCollectivesAsync(
      Type modelType, List<Guid> streamIds, List<Type> collectiveTypes, Func<MessageEnvelope<IEvent>, bool> follows,
      HashSet<Guid>? read, CancellationToken cancellationToken) {
    var byStream = new List<List<MessageEnvelope<IEvent>>>();
    if (streamIds.Count == 0) {
      return byStream;
    }
    // #3028 D12: collective streams are read through the archive whatever a rebuild chose for its rows' archived data.
    var choice = RebuildArchivedDataAccessor.Current;
    RebuildArchivedDataAccessor.Current = RebuildArchivedData.IncludeAll;
    try {
      await (_events is null
        ? readAsync(streamIds)
        : _events.ReadInTurnAsync(streamIds, readAsync, cancellationToken)).ConfigureAwait(false);
    } finally {
      RebuildArchivedDataAccessor.Current = choice;
    }
    return byStream;

    async Task readAsync(IReadOnlyList<Guid> streams) {
      var from = byStream.Count;
      await _readEachAsync(streams, collectiveTypes, follows, byStream, read, cancellationToken).ConfigureAwait(false);
      foreach (var collective in byStream.Skip(from).SelectMany(static c => c)) {
        _share(modelType, collective);
      }
    }
  }

  /// <summary>Takes the copy another replay holds of <paramref name="collective"/>, or leaves this one for the next, and counts which.</summary>
  private void _share(Type modelType, MessageEnvelope<IEvent> collective) {
    var shared = _events?.Share(modelType, collective, payload => _sharesValues(modelType, collective.MessageId.Value, payload)) == true;
    _metrics?.CollectiveReplayEvents.Add(1, shared ? _sharedTag : _ownTag);
  }

  /// <summary>
  /// Whether rows may fold <paramref name="payload"/> from one copy (#3055): every handler of it for the model sets only
  /// immutable values. No, when an executor or a handler cannot say: a handler that throws fails the fold of a row it
  /// reaches, as it always did, and never the read of a row it does not.
  /// </summary>
  private bool _sharesValues(Type modelType, Guid collectiveId, IEvent payload) {
    var eventType = payload.GetType();
    try {
      return _resolveExecutor(modelType) is ICompilingCollectiveInMemoryExecutor executor
        && _entries.Where(e => e.ModelType == modelType && e.EventType == eventType).All(e => executor.SharesValues(
          e.Invoker(_services.GetRequiredService(e.HandlerType), (ICollectiveEvent)payload, NoReplayQuery.Instance)));
    } catch (Exception ex) {
      LogSharingNotDecided(_logger, ex, collectiveId, modelType);
      return false;
    }
  }

  private async Task _readEachAsync(
      IReadOnlyList<Guid> streamIds, List<Type> collectiveTypes, Func<MessageEnvelope<IEvent>, bool> follows,
      List<List<MessageEnvelope<IEvent>>> byStream, HashSet<Guid>? read, CancellationToken cancellationToken) {
    // Every collective read, before the start filters it: what the replay can read, whether or not it folds it (#3031).
    bool seen(MessageEnvelope<IEvent> e) {
      read?.Add(e.MessageId.Value);
      return true;
    }
    // #2936: the streams are read together, one round trip for a batch of them, where the store reads in batches.
    var batch = await _eventStore.ReadPolymorphicManyAsync(
      [.. streamIds.Select(static id => (id, (Guid?)null))], collectiveTypes, cancellationToken).ConfigureAwait(false);
    foreach (var streamId in streamIds) {
      var collectives = new List<MessageEnvelope<IEvent>>();
      if (batch is not null) {
        // The batch maps every stream it was asked for, an empty one to an empty list.
        collectives.AddRange(batch[streamId].Where(e => e.Payload is ICollectiveEvent).Where(seen).Where(follows));
      } else {
        await foreach (var envelope in _eventStore
            .ReadPolymorphicAsync(streamId, null, collectiveTypes, cancellationToken)
            .Where(e => e.Payload is ICollectiveEvent)
            .Where(seen)
            .Where(follows)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false)) {
          collectives.Add(envelope);
        }
      }
      byStream.Add(collectives);
    }
  }

  /// <summary>
  /// Reads how far the live sink applied each collective the replay merges in (#1970), and keeps it with the event the
  /// replay folds, so <see cref="ApplyInMemory"/> folds each handler's apply only into the rows it reached.
  /// </summary>
  private async Task _readReachAsync(List<MessageEnvelope<IEvent>> collectives, CancellationToken cancellationToken) {
    if (_reach is null || collectives.Count == 0) {
      return;
    }
    var reaches = await _reach([.. collectives.Select(c => c.MessageId.Value)], cancellationToken).ConfigureAwait(false);
    foreach (var collective in collectives) {
      // An earlier replay of this applier may have held the same copy, so what it read of it goes when this one reads none.
      if (reaches.TryGetValue(collective.MessageId.Value, out var reach)) {
        _reaches.AddOrUpdate(collective.Payload, reach);
      } else {
        _reaches.Remove(collective.Payload);
      }
    }
  }

  /// <summary>Keeps the id of each collective the replay merged in with the event it folds (#3048).</summary>
  private void _rememberIds(List<MessageEnvelope<IEvent>> collectives) {
    foreach (var collective in collectives) {
      _eventIds.AddOrUpdate(collective.Payload, new StrongBox<Guid>(collective.MessageId.Value));
    }
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/CollectiveReplayRebuildIntegrationTests.cs:Rewind_ThatMeetsACollectiveStillInFlight_TakesNoSnapshotAsync</tests>
  public bool IsInFlight(IEvent collectiveEvent) {
    ArgumentNullException.ThrowIfNull(collectiveEvent);
    // #3028: a stamp is a decision already made, and a collective the sink will stamp is placed by its stamps whenever it
    // reaches the row, so neither leaves a snapshot unable to say what it holds.
    return collectiveEvent is not StampedCollectiveEvent
      && !_stampsWhenApplied.TryGetValue(collectiveEvent, out _)
      && _reaches.TryGetValue(collectiveEvent, out var reach) && reach.Queued;
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:FoldsFanOutsInto_IsTrueOnlyForAModelAFanOutTargetsAsync</tests>
  public bool FoldsFanOutsInto(Type modelType) {
    ArgumentNullException.ThrowIfNull(modelType);
    return _fanOuts.Any(f => f.ModelType == modelType);
  }

  /// <inheritdoc/>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:FanOutKeysOf_NamesEachStreamTheModelsKeysHold_OnceAsync</tests>
  public IReadOnlyList<Guid> FanOutKeysOf(Type modelType, object currentModel) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(currentModel);
    List<Guid>? keys = null;
    ICollectiveInMemoryExecutor? executor = null;
    foreach (var fanOut in _fanOuts) {
      if (fanOut.ModelType != modelType) {
        continue;
      }
      executor ??= _resolveExecutor(modelType);
      if (executor.FanOutKeyOf(fanOut, currentModel) is Guid key && !(keys ??= []).Contains(key)) {
        keys.Add(key);
      }
    }
    return keys ?? (IReadOnlyList<Guid>)[];
  }

  /// <inheritdoc/>
  /// <remarks>
  /// The stream is read by its id, as any stream a replay reads (an index-backed read of <c>(stream_id, version)</c>), for
  /// the model's fan-out types only, through the event store's archive seam: a foreign stream archived through a prefix
  /// or whole is read as the replay reads its own (#1931). A foreign event of another tenant, or of none, targets no row
  /// here, as live. Each is wrapped as the live sink wraps it, with no hops, so the row keeps its own scope as it does
  /// live, where the set-based update never writes it.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:InterleaveFanOutsAsync_MergesTheStreamsFanOutsAfterTheStart_InTheTenant_AsCollectivesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:InterleaveFanOutsAsync_ForAModelWithNoFanOut_OrAStartWithNoTenant_ReturnsTheEventsUntouchedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:InterleaveFanOutsAsync_MergesByCommitOrder_NeverByEventIdAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:InterleaveFanOutsAsync_PutsAReceivedStreamsFanOutsInItsProducersOrderAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:InterleaveFanOutsAsync_CancelledWhileItReadsTheKeysStream_StopsReadingAsync</tests>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-commit-order</docs>
  public async Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveFanOutsAsync(
      Type modelType,
      IReadOnlyList<MessageEnvelope<IEvent>> remaining,
      Guid keyStreamId,
      CollectiveReplayStart start,
      CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(remaining);
    ArgumentNullException.ThrowIfNull(start);
    var types = _fanOuts.Where(f => f.ModelType == modelType).Select(f => f.EventType).Distinct().ToList();
    if (types.Count == 0 || start.TenantId is not { } tenantId) {
      return remaining;
    }
    var read = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in _eventStore
        .ReadPolymorphicAsync(keyStreamId, null, types, cancellationToken)
        .Where(e => e.GetCurrentScope()?.Scope.TenantId == tenantId)
        .Where(start.Follows)
        .WithCancellation(cancellationToken)
        .ConfigureAwait(false)) {
      read.Add(envelope);
    }
    if (read.Count == 0) {
      return remaining;
    }
    // The foreign stream's own replay order (#1627, #1629): a received stream stored out of its producer's order folds in
    // the order a replay of that stream would.
    // #2994: by the stream order rule in force for this service's store.
    var rule = await StreamOrderRules.InForceAsync(_services, cancellationToken).ConfigureAwait(false);
    var fanOuts = ReplayEventOrder.Order(read, rule).Select(e => _asFanOut(e, keyStreamId, tenantId)).ToList();
    _rememberIds(fanOuts);
    await _readReachAsync(fanOuts, cancellationToken).ConfigureAwait(false);
    return _mergeIntoStreamOrder(remaining, fanOuts, static e => e.LocalCommitSequence);
  }

  /// <inheritdoc/>
  /// <remarks>
  /// Read with the driver's database (the one a collective stream archived whole is listed from); an applier made without
  /// one checks nothing. A row with no tenant, or no key holding a stream, is reached by no fan-out, so nothing is asked.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:RewindIfFanOutsMissedAsync_AsksTheDatabaseForTheRowsKeys_InTheModelsFanOutTypesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/FanOutReplayApplierTests.cs:RewindIfFanOutsMissedAsync_AsksNothing_WithNoDatabase_NoFanOut_NoTenantOrNoKeyAsync</tests>
  public Task<int> RewindIfFanOutsMissedAsync(Type modelType, FanOutMissCheck check, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(check);
    var types = _fanOuts.Where(f => f.ModelType == modelType).Select(f => TypeNameFormatter.Format(f.EventType)).Distinct(StringComparer.Ordinal).ToList();
    return _missed is null || types.Count == 0 || check.TenantId is null || check.Keys.Count == 0
      ? Task.FromResult(0)
      : _missed(types, check, cancellationToken);
  }

  // A foreign event as the replay folds it: a collective of its stream and tenant, at its stream position, with no hops.
  private static MessageEnvelope<IEvent> _asFanOut(MessageEnvelope<IEvent> envelope, Guid streamId, string tenantId) => new() {
    MessageId = envelope.MessageId,
    Payload = PerspectiveFanOutEntry.CollectiveEventFor(envelope.Payload, streamId, tenantId),
    Hops = [],
    DispatchContext = envelope.DispatchContext,
    Flags = envelope.Flags,
    LocalCommitSequence = envelope.LocalCommitSequence,
    LocalStreamVersion = envelope.LocalStreamVersion,
  };

  /// <summary>
  /// What the replay of <paramref name="start"/>'s row reads about stamping (#3028): nothing when the driver keeps no
  /// stamps or the caller names no row, so the replay keeps the rule before stamping for every collective.
  /// </summary>
  private async Task<CollectiveStampRead> _readStampingAsync(
      Type modelType, CollectiveReplayStart start, List<MessageEnvelope<IEvent>> collectives, CancellationToken cancellationToken) {
    if (_stamps is null || start.RowId is not Guid row) {
      return CollectiveStampRead.None;
    }
    var read = await _stamps(
      new CollectiveStampQuery(
        TypeNameFormatter.FormatClrTypeName(modelType), row, start.StampMark, [.. collectives.Select(static c => c.MessageId.Value)],
        start.PerspectiveName),
      cancellationToken)
      .ConfigureAwait(false);
    // #3028 D5: the applies the legacy settling pass settles leave the rule before stamping; the pass decides each again at
    // its commit-order cut instead, as a stamped apply's marker.
    if (CollectiveRedecisionScope.For(TypeNameFormatter.FormatClrTypeName(modelType)) is { Legacy: true } legacy) {
      var settled = new HashSet<(Guid CollectiveId, string EntryKey)>(read.StampedApplies);
      settled.UnionWith(legacy.Applies.Values.Select(static t => (t.CollectiveId, t.EntryKey)));
      read = read with { StampedApplies = settled };
    }
    foreach (var collective in collectives) {
      var keys = _modelEntryKeys(modelType, collective.Payload.GetType());
      var stamped = keys.Where(k => read.StampedApplies.Contains((collective.MessageId.Value, k))).ToHashSet(StringComparer.Ordinal);
      // As with the reach: what an earlier replay of this applier read of the same copy goes when this one reads none.
      if (stamped.Count > 0) {
        _stampedEntries.AddOrUpdate(collective.Payload, stamped);
      } else {
        _stampedEntries.Remove(collective.Payload);
      }
      // Stamping in force and no apply of this model recorded before it: when the sink applies it, it stamps.
      _reaches.TryGetValue(collective.Payload, out var reach);
      if (read.StampingInForce && keys.All(k => stamped.Contains(k) || reach?.Records(k) != true)) {
        _stampsWhenApplied.AddOrUpdate(collective.Payload, collective.Payload);
      } else {
        _stampsWhenApplied.Remove(collective.Payload);
      }
    }
    return read;
  }

  /// <summary>The entry keys of the handlers that apply <paramref name="eventType"/> to <paramref name="modelType"/>.</summary>
  private List<string> _modelEntryKeys(Type modelType, Type eventType) =>
    [.. _entries.Where(e => e.ModelType == modelType && e.EventType == eventType).Select(static e => e.EntryKey)];

  /// <summary>Whether every apply of <paramref name="collective"/> to the model is stamped, so only its stamps fold it.</summary>
  private bool _foldsThroughStampsOnly(Type modelType, MessageEnvelope<IEvent> collective, CollectiveStampRead stamping) {
    // A merged collective is of one of the model's collective types, so it has at least one handler here.
    return _modelEntryKeys(modelType, collective.Payload.GetType())
      .TrueForAll(k => stamping.StampedApplies.Contains((collective.MessageId.Value, k)));
  }

  /// <summary>A stamp the replay folds, its collective's stored envelope, and the stream event it folds after.</summary>
  /// <param name="Stamp">The stamp.</param>
  /// <param name="Collective">The collective, as stored.</param>
  /// <param name="After">The index of the stream event it folds after; -1 before every one.</param>
  private sealed record StampedFold(CollectiveStampFold Stamp, MessageEnvelope<IEvent> Collective, int After);

  /// <summary>
  /// The row's stamps this replay folds (#3028 I1, I5), each placed after its anchor: those above the start's stamp mark,
  /// or, from a snapshot that records no stamp mark, those anchored at the snapshot's event or at an event the replay
  /// folds. A stamp anchored at the start's event folds before the stream's events; one whose anchor the replay does not
  /// fold is placed after every event committed at or before its anchor (#3028 E16), by the collective's own commit
  /// sequence when its anchor recorded none. Each collective is read by its id (the referenced-payload read), and a
  /// replay that cannot read one it needs fails, naming it (#3031).
  /// </summary>
  private async Task<List<StampedFold>> _stampedFoldsAsync(
      Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CollectiveStampRead stamping,
      List<MessageEnvelope<IEvent>> read, CancellationToken cancellationToken) {
    if (stamping.Stamps.Count == 0) {
      return [];
    }
    var at = new Dictionary<Guid, int>(streamEvents.Count);
    for (var i = 0; i < streamEvents.Count; i++) {
      at.TryAdd(streamEvents[i].MessageId.Value, i);
    }
    var chosen = new List<(CollectiveStampFold Stamp, int? After)>();
    foreach (var stamp in stamping.Stamps) {
      if (_placement(stamp, start, at) is { } placement) {
        chosen.Add((stamp, placement.After));
      }
    }
    if (chosen.Count == 0) {
      return [];
    }
    var lostRecords = chosen.Where(static c => c.Stamp.CollectiveId is null).Select(static c => c.Stamp.ApplyId).ToList();
    if (lostRecords.Count > 0) {
      throw new InvalidOperationException(
        $"A replay of {TypeNameFormatter.DisplayName(modelType)} row {start.RowId} needs the stamps of apply {string.Join(", ", lostRecords)}, "
        + "whose apply record is gone, so it cannot tell which collective they fold (#3031). The row is left as it was.");
    }
    var (collectives, missing) = await _referencedCollectivesAsync(
      [.. chosen.Select(static c => (c.Stamp.CollectiveId!.Value, c.Stamp.Tenant))], read, modelType, cancellationToken)
      .ConfigureAwait(false);
    await _leaveOutForcedLossesAsync(modelType, start, missing,
      [.. chosen.Select(static c => (c.Stamp.CollectiveId!.Value, c.Stamp.ApplyId))], cancellationToken).ConfigureAwait(false);
    var folds = new List<StampedFold>(chosen.Count);
    foreach (var (stamp, after) in chosen) {
      if (!collectives.TryGetValue(stamp.CollectiveId!.Value, out var collective)) {
        continue;
      }
      folds.Add(new StampedFold(stamp, collective,
        after ?? _afterCommitted(streamEvents, stamp.AnchorCommitSequence ?? collective.LocalCommitSequence)));
    }
    return folds;
  }

  /// <summary>
  /// Whether the replay folds <paramref name="stamp"/>, and where: after the stream event at the index it returns, before
  /// every one (-1), or by its commit position (a null index). Null when the replay does not fold it.
  /// </summary>
  private static Placement? _placement(CollectiveStampFold stamp, CollectiveReplayStart start, Dictionary<Guid, int> at) {
    // The read returns only the stamps above the start's stamp mark (CollectiveStamps.ReadAsync), so each of them folds.
    if (stamp.AnchorEventId is Guid anchor && at.TryGetValue(anchor, out var index)) {
      return new Placement(index);
    }
    if (start.AfterEventId is Guid after && stamp.AnchorEventId == after) {
      return new Placement(-1);
    }
    // The anchor is not among the events this replay folds: removed from the stream, or before the start. A snapshot that
    // records no stamp mark holds the stamps anchored before it, so only one anchored after its event by commit order folds.
    if (start.StampMark is null
        && !(stamp.AnchorCommitSequence is long anchored && start.AfterCommitSequence is long from && anchored > from)) {
      return null;
    }
    return new Placement(null);
  }

  /// <summary>Where a stamp folds: after the stream event at <see cref="After"/>, -1 before every one, or null by its commit position.</summary>
  private readonly record struct Placement(int? After);

  /// <summary>The index of the last stream event committed at or before <paramref name="cut"/>; -1 when there is none.</summary>
  private static int _afterCommitted(IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, long? cut) {
    var after = -1;
    if (cut is long sequence) {
      for (var i = 0; i < streamEvents.Count; i++) {
        if (streamEvents[i].LocalCommitSequence is long committed && committed <= sequence) {
          after = i;
        }
      }
    }
    return after;
  }

  /// <summary>
  /// The collectives <paramref name="stamps"/> name (#3028 referenced-payload reads): those the merge read already, the
  /// rest read by id from the hot store, then from the archives of their apply's tenant; and those that are nowhere, which
  /// the caller leaves out when a forced purge recorded the loss and otherwise fails on, naming them (#3031).
  /// </summary>
  private async Task<(Dictionary<Guid, MessageEnvelope<IEvent>> Found, List<Guid> Missing)> _referencedCollectivesAsync(
      List<(Guid CollectiveId, string? Tenant)> stamps, List<MessageEnvelope<IEvent>> read, Type modelType,
      CancellationToken cancellationToken) {
    var found = new Dictionary<Guid, MessageEnvelope<IEvent>>();
    var wanted = stamps.Select(static s => s.CollectiveId).ToHashSet();
    foreach (var collective in read.Where(c => wanted.Contains(c.MessageId.Value))) {
      found.TryAdd(collective.MessageId.Value, collective);
    }
    var types = _entries.Where(e => e.ModelType == modelType).Select(static e => e.EventType).Distinct().ToList();
    var missing = wanted.Where(id => !found.ContainsKey(id)).ToList();
    if (missing.Count > 0 && _collectiveStreams is not null) {
      var hot = await _collectiveStreams(missing, cancellationToken).ConfigureAwait(false);
      await _findAsync(modelType, [.. hot.Values.Distinct()], types, wanted, found, cancellationToken).ConfigureAwait(false);
      missing.RemoveAll(found.ContainsKey);
    }
    if (missing.Count > 0 && _archivedStreams is not null) {
      foreach (var tenant in stamps.Where(s => missing.Contains(s.CollectiveId)).Select(static s => s.Tenant).Distinct()) {
        var archived = await _archivedStreams(_collectiveStreamTypes, tenant, cancellationToken).ConfigureAwait(false);
        await _findAsync(modelType, [.. archived], types, wanted, found, cancellationToken).ConfigureAwait(false);
      }
      missing.RemoveAll(found.ContainsKey);
    }
    _rememberIds([.. found.Values]);
    return (found, missing);
  }

  /// <summary>
  /// The collectives a replay folds but cannot read (#3031): those whose stream an operator purged anyway are left out and
  /// reported, as a lost legacy collective is (#3028 D8, the owner's decision 2); any other fails the replay, naming it, and
  /// the row is left as it was rather than rebuilt without it.
  /// </summary>
  private async Task _leaveOutForcedLossesAsync(
      Type modelType, CollectiveReplayStart start, List<Guid> missing, List<(Guid CollectiveId, long ApplyId)> applies,
      CancellationToken cancellationToken) {
    if (missing.Count == 0) {
      return;
    }
    var forced = await _forcedLossesAsync(
      modelType, [.. applies.Where(a => missing.Contains(a.CollectiveId)).Select(static a => a.ApplyId).Distinct()], cancellationToken)
      .ConfigureAwait(false);
    var unread = missing.Where(id => !forced.Contains(id)).ToList();
    if (unread.Count > 0) {
      throw new InvalidOperationException(
        $"A replay of {TypeNameFormatter.DisplayName(modelType)} row {start.RowId} folds collective {string.Join(", ", unread)}, which "
        + "reached the row live, but its event can no longer be read: its stream was purged or its archive deleted (#3031). The row "
        + "is left as it was rather than rebuilt without it.");
    }
  }

  /// <summary>Reads <paramref name="streamIds"/> and keeps the collectives of <paramref name="wanted"/> they hold.</summary>
  private async Task _findAsync(
      Type modelType, List<Guid> streamIds, List<Type> types, HashSet<Guid> wanted, Dictionary<Guid, MessageEnvelope<IEvent>> found,
      CancellationToken cancellationToken) {
    foreach (var collective in (await _readCollectivesAsync(modelType, streamIds, types, static _ => true, read: null, cancellationToken).ConfigureAwait(false))
        .SelectMany(static c => c)
        .Where(c => wanted.Contains(c.MessageId.Value))) {
      found.TryAdd(collective.MessageId.Value, collective);
    }
  }

  /// <summary>
  /// Puts each placed fold into <paramref name="merged"/> right after the stream event it folds after (several in the
  /// order given), those before every stream event first.
  /// </summary>
  private static List<MessageEnvelope<IEvent>> _placeFolds(
      List<MessageEnvelope<IEvent>> merged, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, List<PlacedFold> folds) {
    var byAfter = folds.ToLookup(static f => f.After, static f => f.Envelope);
    var placed = new List<MessageEnvelope<IEvent>>(merged.Count + folds.Count);
    placed.AddRange(byAfter[-1]);
    var next = 0;
    foreach (var envelope in merged) {
      placed.Add(envelope);
      if (next < streamEvents.Count && ReferenceEquals(envelope, streamEvents[next])) {
        placed.AddRange(byAfter[next]);
        next++;
      }
    }
    return placed;
  }

  /// <summary>
  /// A fold the replay places after the stream event at <see cref="After"/> (-1 before every one): a stamp or a decision
  /// of the apply <see cref="ApplyId"/>.
  /// </summary>
  private readonly record struct PlacedFold(int After, MessageEnvelope<IEvent> Envelope, long ApplyId);

  // A stamp as the replay folds it: the collective it names, wrapped with the stamp, under an id of the stamp's own so a
  // second pass of the replay recognizes it, at the collective's commit position.
  private static MessageEnvelope<IEvent> _asStampedFold(StampedFold fold) => new() {
    MessageId = global::Whizbang.Core.ValueObjects.MessageId.From(_stampId(fold.Stamp)),
    Payload = new StampedCollectiveEvent((ICollectiveEvent)fold.Collective.Payload, fold.Stamp.EntryKey!, fold.Stamp.Seq),
    Hops = [],
    DispatchContext = fold.Collective.DispatchContext,
    Flags = fold.Collective.Flags,
    LocalCommitSequence = fold.Collective.LocalCommitSequence,
    LocalStreamVersion = fold.Collective.LocalStreamVersion,
  };

  // The stamp's id, a message id the runner folds once across the replay's passes: derived at its collective's position
  // (a UUIDv7, the framework's derived layout), from the collective and the stamp's order, so every pass derives the same.
  private static Guid _stampId(CollectiveStampFold stamp) {
    var collective = stamp.CollectiveId!.Value;
    return DerivedIdentity.AtTheSamePosition(collective, string.Concat(
      STAMP_FOLD_PREFIX, "\n", collective.ToString("N"), "\n", stamp.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture)));
  }

  /// <summary>
  /// Merges the collectives into the stream's own events without reordering the stream's events: the runner hands
  /// them over already in replay order (origin, then commit, then id), and re-sorting the whole list by id folded a
  /// stream whose first event carried its highest id with that event last, so the rebuild's write carried a stale
  /// commit sequence and the store's ordering guard refused it (#1346). A collective goes after every stream event it
  /// was committed after, wherever the replay put that event. The replay order need not rise with the commit sequence: a
  /// late-arriving event replays at its origin position (#2257, #2379), and placing a collective before the first event
  /// committed after it put it ahead of that late event and of the older events replaying after it, which then overwrote
  /// it (#2449). So a collective precedes a stream event only when it precedes that event and every event after it, read
  /// from <see cref="_suffixFloors"/>. "Committed after" is <see cref="CollectiveReplayStart.FollowsStart"/>'s rule, by
  /// commit sequences alone (#3192): an unstamped collective follows every stream event, stamped or not, so it folds
  /// last, and an id never places it (a derived id keeps its cause's timestamp, #2274).
  /// </summary>
  /// <param name="streamEvents">The stream's events, in replay order.</param>
  /// <param name="collectives">The collectives, in commit order (<see cref="_inCommitOrder"/>).</param>
  /// <param name="commitOf">Each collective's commit sequence, null while unstamped.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_WithALateEventReplayedAtItsOrigin_KeepsEachCollectiveAfterEveryEventItFollowedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_WithAnUnsequencedLateEvent_KeepsEachCollectiveAfterEveryEventItFollowedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Rebuild_WithTheStamperBehind_FoldsAnUnstampedRenameAfterTheStampedEventItCommittedAfter_AsLiveAsync</tests>
  private static List<MessageEnvelope<IEvent>> _mergeIntoStreamOrder(
      IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, List<MessageEnvelope<IEvent>> collectives,
      Func<MessageEnvelope<IEvent>, long?> commitOf) {
    var floors = _suffixFloors(streamEvents);
    var merged = new List<MessageEnvelope<IEvent>>(streamEvents.Count + collectives.Count);
    var next = 0;
    foreach (var collective in collectives) {
      // It precedes every event the suffix holds when it follows none of them: it follows a stamped event only past its
      // sequence, so the lowest stamped sequence of the suffix decides, and every unstamped one it follows (#3192).
      while (next < streamEvents.Count
          && CollectiveReplayStart.FollowsStart(startNamed: true, floors[next], commitOf(collective))) {
        merged.Add(streamEvents[next++]);
      }
      merged.Add(collective);
    }
    merged.AddRange(streamEvents.Skip(next));
    return merged;
  }

  /// <summary>
  /// The lowest commit sequence among a stream event and every event after it in replay order, of those that carry one;
  /// null where none of them does. A collective that follows none of those events precedes all of them.
  /// </summary>
  private static long?[] _suffixFloors(IReadOnlyList<MessageEnvelope<IEvent>> streamEvents) {
    var floors = new long?[streamEvents.Count];
    long? sequence = null;
    for (var i = streamEvents.Count - 1; i >= 0; i--) {
      if (streamEvents[i].LocalCommitSequence is long eventSequence) {
        sequence = sequence is long lowest && lowest <= eventSequence ? lowest : eventSequence;
      }
      floors[i] = sequence;
    }
    return floors;
  }

  /// <summary>
  /// #3192: collectives in commit order, the order <see cref="_mergeIntoStreamOrder"/> places them in: stamped ones by
  /// their sequence, then the unstamped ones, which the stamper numbers after every stamped event. Collectives of
  /// different streams share no other position, so an unstamped one is put by its version on its stream and, between
  /// streams, by its id's canonical text, a deterministic tie-break that places nothing before a stamped event.
  /// </summary>
  private static List<MessageEnvelope<IEvent>> _inCommitOrder(
      List<MessageEnvelope<IEvent>> collectives, Func<MessageEnvelope<IEvent>, long?> commitOf) =>
    [.. collectives
      .OrderBy(c => commitOf(c) is null)
      .ThenBy(commitOf)
      .ThenBy(static c => c.LocalStreamVersion)
      .ThenBy(static c => c.MessageId.Value.ToString("D"), StringComparer.Ordinal)];

  /// <summary>
  /// Each collective's commit sequence: where the positions read placed it, else the one its event carries back (a
  /// collective whose stream is archived whole has no hot position, #1932).
  /// </summary>
  private static Func<MessageEnvelope<IEvent>, long?> _commitSequences(
      List<List<MessageEnvelope<IEvent>>> byStream, List<CollectivePosition> positions) {
    var commitSequence = new Dictionary<Guid, long?>();
    foreach (var position in positions) {
      commitSequence.TryAdd(position.EventId, position.CommitSequence);
    }
    foreach (var collective in byStream.SelectMany(c => c)) {
      commitSequence.TryAdd(collective.MessageId.Value, collective.LocalCommitSequence);
    }
    return collective => commitSequence.GetValueOrDefault(collective.MessageId.Value);
  }

  /// <summary>
  /// Collectives that share an ordering key share a stream, and the live sink applied that stream in commit order
  /// (<c>wh_collective_sink_queue</c>: <c>commit_sequence</c>, an unstamped event last, its <c>version</c> breaking the
  /// tie). An event id is minted before commit, so two of them can have ids in the opposite order; left in id order
  /// the replay would fold the earlier commit last and end where live did not. They change places among themselves
  /// only, in the slots the merge gave them, so every other event keeps its place in the fold. A collective whose stream
  /// is archived whole has no hot position, and its commit sequence is the one its event carries back from the archive.
  /// </summary>
  private static void _putSharedStreamsInCommitOrder(
      List<MessageEnvelope<IEvent>> ordered, List<List<MessageEnvelope<IEvent>>> byStream,
      Func<MessageEnvelope<IEvent>, long?> commitOf) {
    foreach (var collectives in byStream.Where(c => c.Count > 1)) {
      var members = new HashSet<Guid>(collectives.Select(e => e.MessageId.Value));
      var slots = new List<int>();
      for (var i = 0; i < ordered.Count; i++) {
        if (members.Contains(ordered[i].MessageId.Value)) {
          slots.Add(i);
        }
      }
      var inCommitOrder = collectives
        .OrderBy(e => commitOf(e) is null)
        .ThenBy(commitOf)
        // #2551: an unstamped one by its version on the stream, never by id.
        .ThenBy(static e => e.LocalStreamVersion)
        .ToList();
      for (var i = 0; i < slots.Count; i++) {
        ordered[slots[i]] = inCommitOrder[i];
      }
    }
  }

  /// <summary>Where one collective sits: its stream, its id and its commit sequence.</summary>
  internal sealed record CollectivePosition(Guid StreamId, Guid EventId, long? CommitSequence);

  /// <summary>
  /// The event-store read that finds every collective of <paramref name="typeNames"/> in one tenant, and where each
  /// one sits.
  /// </summary>
  /// <remarks>
  /// A provider translates <c>Scope.TenantId</c> to <c>scope ->> 't'</c> with the key as a literal, which is the
  /// expression <c>idx_event_store_type_tenant</c> is built on, and the type list to <c>event_type = ANY(...)</c>,
  /// the index's leading key. A key bound as a parameter could never match that index, so the read would scan
  /// every row of the requested types. Kept as its own member so the emitted SQL and its plan can be pinned.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectivePositionQueryPlanTests.cs:CollectivePositions_SendsTheTenantKeyAsALiteralAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectivePositionQueryPlanTests.cs:CollectivePositions_OnALargeStore_ReadsTheTypeAndTenantIndexAsync</tests>
  internal static IQueryable<CollectivePosition> CollectivePositions(
      IQueryable<EventStoreRecord> events, List<string> typeNames, string? tenantId) =>
    events
      .Where(r => typeNames.Contains(r.EventType) && r.Scope!.TenantId == tenantId)
      .Select(r => new CollectivePosition(r.StreamId, r.Id, r.CommitSequence));

  /// <inheritdoc/>
  public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(currentModel);
    ArgumentNullException.ThrowIfNull(collectiveEvent);

    if (collectiveEvent is FanOutCollectiveEvent fanOut) {
      return _applyFanOutInMemory(modelType, currentModel, streamId, fanOut);
    }
    if (collectiveEvent is StampedCollectiveEvent stamped) {
      return _applyStamped(modelType, currentModel, streamId, stamped);
    }
    if (collectiveEvent is RedecidedCollectiveEvent redecided) {
      return _applyRedecided(modelType, currentModel, streamId, redecided);
    }
    if (collectiveEvent is not ICollectiveEvent evt) {
      return currentModel;
    }

    var eventType = collectiveEvent.GetType();
    var executor = _resolveExecutor(modelType);
    var model = currentModel;
    // How far the live sink applied it, when the replay read that (#1970): each handler's apply folds only into the rows
    // it reached, or that it will never reach.
    _reaches.TryGetValue(collectiveEvent, out var reach);
    // #3028: a handler whose apply is stamped folds through its stamps, never here.
    _stampedEntries.TryGetValue(collectiveEvent, out var stampedEntries);

    // Every [CollectiveApplyFor] entry for this (event, model) runs — mirrors the live dispatcher, which fans
    // out to all matching entries (e.g. two applies on one model).
    for (var apply = 0; apply < _entries.Count; apply++) {
      var entry = _entries[apply];
      if (entry.ModelType != modelType || entry.EventType != eventType
          || reach?.Reaches(entry.EntryKey, streamId) == false
          || stampedEntries?.Contains(entry.EntryKey) == true) {
        continue;
      }
      var handler = _services.GetRequiredService(entry.HandlerType);
      model = _fold(executor, apply, collectiveEvent, () => entry.Invoker(handler, evt, NoReplayQuery.Instance), model, streamId);
    }
    return model;
  }

  /// <summary>
  /// Folds one stamp into one row (#3028 I1): the stamped handler's setters, with the collective's values, and no
  /// predicate: the stamp records that the apply reached the row live. A handler this release no longer has folds nothing,
  /// as its apply no longer exists.
  /// </summary>
  private object _applyStamped(Type modelType, object currentModel, Guid streamId, StampedCollectiveEvent stamped) {
    var collective = stamped.Collective;
    var eventType = collective.GetType();
    var model = currentModel;
    for (var apply = 0; apply < _entries.Count; apply++) {
      var entry = _entries[apply];
      if (entry.ModelType != modelType || entry.EventType != eventType
          || !string.Equals(entry.EntryKey, stamped.EntryKey, StringComparison.Ordinal)) {
        continue;
      }
      var handler = _services.GetRequiredService(entry.HandlerType);
      model = _fold(_resolveExecutor(modelType), apply, collective, () => entry.Invoker(handler, collective, NoReplayQuery.Instance),
        model, streamId, reached: true);
    }
    return model;
  }

  /// <summary>
  /// Folds one apply of a collective into one row (#3048). An executor that compiles takes the collective's spec compiled
  /// for an earlier row of this replay when it has one, and compiles it for the rows after this one when it has not; the
  /// spec is built from this row's event only when the row is in the cohort, for this row's own values. An event this
  /// replay did not read has no id to keep it under, and a host that keeps none compiles every fold, as before. A spec
  /// whose every value is immutable is not built again at all: its rows fold the values it was compiled from (#3055).
  /// </summary>
  /// <param name="executor">The model's in-memory executor.</param>
  /// <param name="apply">The apply's place among the replay's applies: the entries, then the fan-outs.</param>
  /// <param name="collectiveEvent">The event the replay folds.</param>
  /// <param name="build">Builds the apply's spec from this row's event.</param>
  /// <param name="model">The row.</param>
  /// <param name="streamId">The row's id.</param>
  /// <param name="reached">True for a stamp (#3028): the apply reached the row live, so its setters fold with no predicate.</param>
  /// <returns>The row, folded.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:AReplay_CompilesEachCollectiveOnce_AndReusesIt_ForEveryRowAfterTheFirstAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveTheReplayDidNotRead_IsFoldedAndCompiledEachTimeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveSettingOnlyImmutableValues_IsBuiltOnce_AndItsValuesFoldEveryRowAsync</tests>
  private object _fold(
      ICollectiveInMemoryExecutor executor, int apply, IEvent collectiveEvent, Func<object> build, object model, Guid streamId,
      bool reached = false) {
    if (executor is not ICompilingCollectiveInMemoryExecutor compiling) {
      return reached ? executor.ApplySettersToRow(build(), model) : executor.ApplyToRow(build(), model, streamId);
    }
    if (_specs is null || !_eventIds.TryGetValue(collectiveEvent, out var eventId)) {
      _metrics?.CollectiveReplaySpecs.Add(1, _compiledTag);
      return reached ? executor.ApplySettersToRow(build(), model) : executor.ApplyToRow(build(), model, streamId);
    }
    object? built = null;
    var compiled = _specs.GetOrAdd(apply, eventId.Value, () => {
      built = build();
      return compiling.Compile(built);
    }, out var reused);
    var reuse = compiled.SharesValues ? _sharedTag : _reusedTag;
    _metrics?.CollectiveReplaySpecs.Add(1, reused ? reuse : _compiledTag);
    // The row that compiled it folds the spec it compiled from; a later row builds its own, from its own event, unless
    // the spec's values are immutable, when it folds those (#3055) and never calls this.
    return reached
      ? compiled.ApplySetters(() => built ?? build(), model)
      : compiled.ApplyToRow(() => built ?? build(), model, streamId);
  }

  /// <summary>
  /// Folds a foreign event into one row (#2621), through each fan-out of its type to the model: only while the row's key
  /// holds the event's stream, as the live update finds the row by that key, and only into a row the live sink reached or
  /// will reach (#1970), as a collective folds.
  /// </summary>
  private object _applyFanOutInMemory(Type modelType, object currentModel, Guid rowId, FanOutCollectiveEvent fanOut) {
    var stream = ((FanOutScope)fanOut.Scope).StreamId;
    var eventType = fanOut.Event.GetType();
    _reaches.TryGetValue(fanOut, out var reach);
    var model = currentModel;
    ICollectiveInMemoryExecutor? executor = null;
    for (var index = 0; index < _fanOuts.Count; index++) {
      var entry = _fanOuts[index];
      if (entry.ModelType != modelType || entry.EventType != eventType || reach?.Reaches(entry.EntryKey, rowId) == false) {
        continue;
      }
      executor ??= _resolveExecutor(modelType);
      if (executor.FanOutKeyOf(entry, model) != stream) {
        continue;
      }
      var perspective = _services.GetRequiredService(entry.PerspectiveType);
      // A fan-out's place follows the entries', so it never shares a compiled spec with a collective entry (#3048).
      model = _fold(executor, _entries.Count + index, fanOut, () => entry.Invoker(perspective, fanOut.Event), model, rowId);
    }
    return model;
  }

  /// <inheritdoc/>
  /// <remarks>The model's fan-out types are named too (#2621): a foreign event a fan-out folds is, to a replay, one more
  /// event of another stream that changes the row, as a collective is.</remarks>
  public IReadOnlyList<string> CollectiveEventTypeNamesFor(string modelTypeName) {
    ArgumentNullException.ThrowIfNull(modelTypeName);
    var name = modelTypeName.StartsWith("global::", StringComparison.Ordinal) ? modelTypeName["global::".Length..] : modelTypeName;
    // A registered collective's model is the concrete model type a generated registration names with
    // typeof, so it always has a CLR full name; there is no unnamed model to skip.
    bool named(Type model) => string.Equals(TypeNameFormatter.FormatClrTypeName(model).Replace('+', '.'), name, StringComparison.Ordinal);
    return [.. _entries.Where(e => named(e.ModelType)).Select(e => e.EventType)
      .Concat(_fanOuts.Where(f => named(f.ModelType)).Select(f => f.EventType))
      .Select(TypeNameFormatter.Format)
      .Distinct(StringComparer.Ordinal)];
  }

  // The registered executors, then one from each fan-out model's entry that has none (#2621), so a model a fan-out
  // targets folds on replay with no executor registered by hand.
  private static List<ICollectiveInMemoryExecutor> _withFanOutExecutors(
      IReadOnlyList<ICollectiveInMemoryExecutor> registered, IReadOnlyList<PerspectiveFanOutEntry> fanOuts) {
    var executors = new List<ICollectiveInMemoryExecutor>(registered);
    var models = new HashSet<Type>(registered.Select(e => e.ModelType));
    foreach (var fanOut in fanOuts) {
      if (fanOut.CreateInMemoryExecutor is { } create && models.Add(fanOut.ModelType)) {
        executors.Add(create(CollectiveInMemoryExecutorFactory.Instance));
      }
    }
    return executors;
  }

  private ICollectiveInMemoryExecutor _resolveExecutor(Type modelType) {
    foreach (var e in _executors) {
      if (e.ModelType == modelType) {
        return e;
      }
    }
    throw new InvalidOperationException(
      $"No ICollectiveInMemoryExecutor registered for ModelType='{TypeNameFormatter.DisplayName(modelType)}'. " +
      $"AddCollectiveExecutorEFCore<{TypeNameFormatter.ForLog(modelType)}>()/AddCollectiveExecutorDapper<{TypeNameFormatter.ForLog(modelType)}>() registers it " +
      "alongside the SQL executor — required so this model's collective events survive a perspective rebuild.");
  }

  // Core's rebuilder uses the same shape (its ToListAsync helper is internal to Core); replicate it so the
  // event-store IQueryable materializes for both the EF (IAsyncEnumerable) and Dapper (in-memory) providers.
  private static async Task<List<T>> _toListAsync<T>(IQueryable<T> source, CancellationToken ct) {
    var list = new List<T>();
    if (source is IAsyncEnumerable<T> asyncEnumerable) {
      await foreach (var item in asyncEnumerable.WithCancellation(ct).ConfigureAwait(false)) {
        list.Add(item);
      }
    } else {
      list.AddRange(source);
    }
    return list;
  }

  /// <summary>Where a replay finds what the hot collective read does not: archived streams, the live reach, fan-outs.</summary>
  /// <param name="ArchivedStreams">Lists the archived streams of the given stream types in a tenant; null lists none.</param>
  /// <param name="Reach">Reads how far the live sink applied the given collectives (#1970); null folds every one in full.</param>
  /// <param name="FanOuts">The host's fan-outs (#2621).</param>
  internal sealed record ReplaySources(
    Func<IReadOnlyList<string>, string?, CancellationToken, Task<IReadOnlyList<Guid>>>? ArchivedStreams,
    Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, CollectiveApplyReach>>>? Reach,
    IReadOnlyList<PerspectiveFanOutEntry> FanOuts) {
    /// <summary>Rewinds a written row that missed an applied fan-out (#2622); null checks none.</summary>
    public Func<IReadOnlyList<string>, FanOutMissCheck, CancellationToken, Task<int>>? Missed { get; init; }

    /// <summary>
    /// Reads a row's stamps above a stamp mark, the stamped applies of the merged collectives and where the row's history
    /// changed (#3028); null folds no stamp.
    /// </summary>
    public Func<CollectiveStampQuery, CancellationToken, Task<CollectiveStampRead>>? Stamps { get; init; }

    /// <summary>Reads one page of a row's markers (#3028 I3); null decides no marker again.</summary>
    public Func<CollectiveMarkerQuery, CancellationToken, Task<IReadOnlyList<CollectiveMarker>>>? Markers { get; init; }

    /// <summary>Finds and records the collectives applied before stamping that no replay can read (#3031); null finds none.</summary>
    public Func<CollectiveLossQuery, CancellationToken, Task<IReadOnlyList<CollectiveLossRow>>>? Losses { get; init; }

    /// <summary>Reads the applies pending at an absence's return (#3028 A.7); null catches up nothing.</summary>
    public Func<long, int, CancellationToken, Task<IReadOnlyList<CollectivePendingApply>>>? Pending { get; init; }

    /// <summary>Closes an absence with nothing pending, releasing its cursor's catch-up (#3028 A.7); null closes none.</summary>
    public Func<long, Guid, string, CancellationToken, Task>? CloseAbsence { get; init; }

    /// <summary>
    /// Reads a record's episodes away from its table that ended in a return (#3028 A.7), so a recapture decides an apply that
    /// passed it while away at the return; null reads none.
    /// </summary>
    internal Func<string, Guid, CancellationToken, Task<IReadOnlyList<CollectiveAbsenceEpisode>>>? Episodes { get; init; }
    /// <summary>
    /// Finds the forced losses among the given applies: a collective whose stream an operator purged anyway (#3028 D8, the
    /// owner's decision 2); null finds none, so a replay that cannot read a stamped collective fails naming it.
    /// </summary>
    public Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<CollectiveLossRow>>>? ForcedLosses { get; init; }

    /// <summary>How many markers one read returns (#3028 section 5: pages of 1,000).</summary>
    public int MarkerPage { get; init; } = 1000;

    /// <summary>Reads the stamp mark of a row's snapshot (#3028 I5); null records none.</summary>
    public Func<string, Guid, Guid?, CancellationToken, Task<long>>? StampMark { get; init; }

    /// <summary>Finds the hot streams of collectives by id (#3028 referenced-payload reads); null finds none.</summary>
    public Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, Guid>>>? CollectiveStreams { get; init; }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Error,
    Message = "{Count} collective stream(s) of tenant {TenantId} were archived whole and their archive deleted, so no replay can fold their collectives; rows rebuilt or rewound may lack them (#3031): {StreamIds}")]
  static partial void LogArchivesLost(ILogger logger, int count, string? tenantId, string streamIds);

  [LoggerMessage(EventId = 3, Level = LogLevel.Warning,
    Message = "A rewind of {ModelName} row {RowId} decides {Count} collective applies again after its history changed, past the warning threshold of {Threshold} (CollectiveDefaults.RedecisionWarnThreshold, #3028 I3)")]
  static partial void LogManyRedecisions(ILogger logger, int count, string modelName, Guid? rowId, int threshold);

  [LoggerMessage(EventId = 8, Level = LogLevel.Error,
    Message = "Collective {CollectiveId} (apply {ApplyId}, handler {EntryKey}) of tenant {TenantId} can no longer be read: an operator purged its stream with ForceCollectiveLoss, and its loss report names it. Replays of {ModelName} leave it out, so the rows it reached, rebuilt or rewound, lack it (#3028 D8). This is its one alert")]
  static partial void LogForcedCollectiveLost(ILogger logger, Guid collectiveId, long applyId, string entryKey, string? tenantId, string modelName);

  [LoggerMessage(EventId = 2, Level = LogLevel.Error,
    Message = "Collective {CollectiveId} (apply {ApplyId}, handler {EntryKey}) of tenant {TenantId} was applied before stamping and can no longer be read: its stream was archived and the archive deleted, or purged. Replays of {ModelName} leave it out, so rows rebuilt or rewound lack it (#3031). The loss is recorded on the apply; this is its one alert")]
  static partial void LogCollectiveLost(ILogger logger, Guid collectiveId, long applyId, string entryKey, string? tenantId, string modelName);

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Collective apply {ApplyId} ({EntryKey}, collective {CollectiveId}) recorded options that today's defaults no longer resolve; replay keeps the recorded options. A recapture re-decides it (#3028 addendum A.5)")]
  static partial void LogOptionsMismatch(ILogger logger, long applyId, string entryKey, Guid? collectiveId);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Collective apply {ApplyId} ({EntryKey}, collective {CollectiveId}) ran a predicate the handler no longer renders; its recorded decisions stand, and a history change re-decides with today's predicate. A recapture re-decides it (#3028 addendum A.5)")]
  static partial void LogPredicateMismatch(ILogger logger, long applyId, string entryKey, Guid? collectiveId);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Collective apply {ApplyId} ({EntryKey}, collective {CollectiveId}) ran setters the handler no longer renders; a replay folds today's setters at the recorded anchors, so a rebuilt row can differ from its live row. Rebuild advised for {ModelName} (#3028 addendum A.5)")]
  static partial void LogSettersMismatch(ILogger logger, long applyId, string entryKey, Guid? collectiveId, string modelName);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Could not compare collective apply {ApplyId} ({EntryKey}) with today's code and defaults; the replay goes on without the comparison (#3028 addendum A.5)")]
  static partial void LogFingerprintCompareFailed(ILogger logger, Exception exception, long applyId, string entryKey);

  [LoggerMessage(EventId = 9, Level = LogLevel.Debug,
    Message = "Could not tell whether collective {CollectiveId} sets only immutable values on {ModelType}, so each replay holds its own copy of it; the fold of a row it reaches fails if its handler still does")]
  static partial void LogSharingNotDecided(ILogger logger, Exception exception, Guid collectiveId, Type modelType);

  // A collective apply reaching replay is guaranteed self-referential by WHIZ106, so it never queries siblings.
  // If one does, fail loudly rather than silently produce a wrong rebuild.
  internal sealed class NoReplayQuery : ICollectiveQuery {
    public static readonly NoReplayQuery Instance = new();
    public IQueryable<PerspectiveRow<TOther>> Of<TOther>() where TOther : class =>
      throw new NotSupportedException(
        "A collective apply reached the in-memory replay path but called ICollectiveQuery.Of<>() — an apply-time " +
        "cross-perspective query. Such specs are not replayable (the WHIZ106 analyzer should have failed the build). " +
        "Resolve the cross-query before event creation and carry the result on the event.");
  }
}
