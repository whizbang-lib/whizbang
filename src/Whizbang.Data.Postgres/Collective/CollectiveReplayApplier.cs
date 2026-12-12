// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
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
/// from the stream lifecycle ledger as well, and read through the event store's archive seam like the hot ones (#1932):
/// always on a rewind, and on a rebuild only under <see cref="RebuildArchivedData.IncludeAll"/> (#1931).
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
public sealed class CollectiveReplayApplier : ICollectiveReplayApplier {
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

  // The reach each collective a replay merged in was read with, by the event instance the replay folds (#1970). Weak, so
  // an event the replay is done with takes its reach with it.
  private readonly ConditionalWeakTable<IEvent, CollectiveApplyReach> _reaches = [];

  // The id of each collective a replay merged in, by the event instance it folds (#3048): the key its compiled spec is
  // kept under, since a store hands each row its own copy of the event. Weak, as the reaches are.
  private readonly ConditionalWeakTable<IEvent, StrongBox<Guid>> _eventIds = [];

  // Each collective's compiled spec, for the rows after the first (#3048); null when the host keeps none.
  private readonly CollectiveReplaySpecCache? _specs;
  private readonly PerspectiveMetrics? _metrics;
  private static readonly KeyValuePair<string, object?> _compiledTag = new("result", "compiled");
  private static readonly KeyValuePair<string, object?> _reusedTag = new("result", "reused");
  private static readonly KeyValuePair<string, object?> _sharedTag = new("result", "shared");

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
    : this(entries, services, eventStore, eventStoreQuery, executors, new ReplaySources(
        ArchivedStreams: archive is null
          ? null
          : (streamTypes, tenant, ct) => ArchivedCollectiveStreams.ListAsync(archive, streamTypes, tenant, ct),
        Reach: archive is null
          ? null
          : (eventIds, ct) => CollectiveApplyReach.ReadAsync(archive, eventIds, ct),
        FanOuts: fanOuts ?? throw new ArgumentNullException(nameof(fanOuts))) {
      Missed = archive is null
          ? null
          : (eventTypes, check, ct) => FanOutMisses.RewindAsync(archive, eventTypes, check, ct),
    }) {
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
    var capacity = (services.GetService<CollectiveApplyOptions>() ?? CollectiveApplyOptions.Default).ReplaySpecCacheCapacity;
    _specs = capacity > 0 ? new CollectiveReplaySpecCache(capacity) : null;
    _metrics = services.GetService<PerspectiveMetrics>();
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
  /// <remarks>
  /// The collectives are found as <see cref="InterleaveForReplayAsync"/> finds them, the collective streams archived whole
  /// included on a rewind and, in a rebuild, only under <see cref="RebuildArchivedData.IncludeAll"/>; those
  /// <paramref name="start"/> does not <see cref="CollectiveReplayStart.Follows"/> are left out before they are ordered.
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
    var streamIds = positions.Where(p => start.Follows(p.EventId, p.CommitSequence)).Select(p => p.StreamId).Distinct().ToList();
    if (_archivedStreams is not null && _foldsStreamsArchivedWhole()) {
      // A collective stream archived whole has no hot row; the ledger lists it, and the read below goes through the
      // archive. A stream the hot store already named is read once.
      var named = new HashSet<Guid>(streamIds);
      streamIds.AddRange((await _archivedStreams(_collectiveStreamTypes, tenantId, cancellationToken).ConfigureAwait(false))
        .Where(named.Add));
    }
    if (streamIds.Count == 0) {
      return streamEvents;
    }

    var allCollectives = new List<MessageEnvelope<IEvent>>();
    var byStream = new List<List<MessageEnvelope<IEvent>>>();
    // #2936: the streams are read together, one round trip for all of them, where the store reads in batches.
    var batch = await _eventStore.ReadPolymorphicManyAsync(
      [.. streamIds.Select(static id => (id, (Guid?)null))], collectiveTypes, cancellationToken).ConfigureAwait(false);
    foreach (var streamId in streamIds) {
      var collectives = new List<MessageEnvelope<IEvent>>();
      if (batch is not null) {
        // The batch maps every stream it was asked for, an empty one to an empty list.
        collectives.AddRange(batch[streamId].Where(e => e.Payload is ICollectiveEvent).Where(start.Follows));
      } else {
        await foreach (var envelope in _eventStore
            .ReadPolymorphicAsync(streamId, null, collectiveTypes, cancellationToken)
            .Where(e => e.Payload is ICollectiveEvent)
            .Where(start.Follows)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false)) {
          collectives.Add(envelope);
        }
      }
      allCollectives.AddRange(collectives);
      byStream.Add(collectives);
    }

    _rememberIds(allCollectives);
    await _readReachAsync(allCollectives, cancellationToken).ConfigureAwait(false);
    // Collectives of different streams share no stream position: the merge below places each by its commit sequence, and
    // one without a commit sequence by its id (#2449), the replay's one fallback for an unstamped event (#2551). This
    // starting order is that fallback, by the id's canonical text, the order Postgres gives a uuid; a key stream's own
    // collectives are then put in its commit order.
    var orderedCollectives = allCollectives.OrderBy(static e => e.MessageId.Value.ToString("D"), StringComparer.Ordinal).ToList();
    _putSharedStreamsInCommitOrder(orderedCollectives, byStream, positions);
    return _mergeIntoStreamOrder(streamEvents, orderedCollectives);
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
      if (reaches.TryGetValue(collective.MessageId.Value, out var reach)) {
        _reaches.AddOrUpdate(collective.Payload, reach);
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
    return _reaches.TryGetValue(collectiveEvent, out var reach) && reach.Queued;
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
    return _mergeIntoStreamOrder(remaining, fanOuts);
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
  /// Whether this replay folds the collective streams archived whole (#1931): a rewind (a replay) always does, as rewinds
  /// read through the archive; a rebuild only under <see cref="RebuildArchivedData.IncludeAll"/>, the choice that
  /// includes streams archived whole.
  /// </summary>
  private static bool _foldsStreamsArchivedWhole() =>
    ProcessingModeAccessor.Current is not ProcessingMode.Rebuild
    || RebuildArchivedDataAccessor.Current == RebuildArchivedData.IncludeAll;

  /// <summary>
  /// Merges the collectives into the stream's own events without reordering the stream's events: the runner hands
  /// them over already in replay order (origin, then commit, then id), and re-sorting the whole list by id folded a
  /// stream whose first event carried its highest id with that event last, so the rebuild's write carried a stale
  /// commit sequence and the store's ordering guard refused it (#1346). A collective goes after every stream event it
  /// was committed after (by commit sequence when both carry one, by message id otherwise), wherever the replay put that
  /// event. The replay order need not rise with the commit sequence: a late-arriving event replays at its origin
  /// position (#2257, #2379), and placing a collective before the first event committed after it put it ahead of that
  /// late event and of the older events replaying after it, which then overwrote it (#2449). So a collective precedes a
  /// stream event only when it precedes that event and every event after it, read from <see cref="_suffixFloors"/>.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_WithALateEventReplayedAtItsOrigin_KeepsEachCollectiveAfterEveryEventItFollowedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_WithAnUnsequencedLateEvent_KeepsEachCollectiveAfterEveryEventItFollowedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayApplierCoverageTests.cs:InterleaveAfterAsync_WhenOnlyUnsequencedEventsFollow_PlacesASequencedCollectiveByTheirIdsAsync</tests>
  private static List<MessageEnvelope<IEvent>> _mergeIntoStreamOrder(
      IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, List<MessageEnvelope<IEvent>> collectives) {
    var floors = _suffixFloors(streamEvents);
    var merged = new List<MessageEnvelope<IEvent>>(streamEvents.Count + collectives.Count);
    var next = 0;
    foreach (var collective in collectives) {
      while (next < streamEvents.Count && !_precedesAll(collective, floors[next])) {
        merged.Add(streamEvents[next++]);
      }
      merged.Add(collective);
    }
    merged.AddRange(streamEvents.Skip(next));
    return merged;
  }

  /// <summary>
  /// The lowest positions among a stream event and every event after it in replay order: the lowest commit sequence of
  /// those that carry one, the lowest id of those that carry none, and the lowest id of all of them.
  /// </summary>
  private readonly record struct SuffixFloor(long? Sequence, Guid? UnsequencedId, Guid Id);

  /// <summary>The <see cref="SuffixFloor"/> at each position of <paramref name="streamEvents"/>, built from the end.</summary>
  private static SuffixFloor[] _suffixFloors(IReadOnlyList<MessageEnvelope<IEvent>> streamEvents) {
    var floors = new SuffixFloor[streamEvents.Count];
    long? sequence = null;
    Guid? unsequencedId = null;
    Guid? id = null;
    for (var i = streamEvents.Count - 1; i >= 0; i--) {
      var streamEvent = streamEvents[i];
      var eventId = streamEvent.MessageId.Value;
      if (streamEvent.LocalCommitSequence is long eventSequence) {
        sequence = sequence is long lowest && lowest <= eventSequence ? lowest : eventSequence;
      } else {
        unsequencedId = _lower(unsequencedId, eventId);
      }
      id = _lower(id, eventId);
      floors[i] = new SuffixFloor(sequence, unsequencedId, id.Value);
    }
    return floors;
  }

  private static Guid _lower(Guid? current, Guid candidate) =>
    current is Guid lowest && lowest.CompareTo(candidate) <= 0 ? lowest : candidate;

  /// <summary>
  /// Whether <paramref name="collective"/> was committed before every stream event <paramref name="floor"/> covers: by
  /// commit sequence against those that carry one when it does, and by message id against the rest.
  /// </summary>
  private static bool _precedesAll(MessageEnvelope<IEvent> collective, SuffixFloor floor) {
    var id = collective.MessageId.Value;
    return collective.LocalCommitSequence is long sequence
      ? (floor.Sequence is not long lowest || sequence < lowest)
        && (floor.UnsequencedId is not Guid unsequenced || id.CompareTo(unsequenced) < 0)
      : id.CompareTo(floor.Id) < 0;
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
      List<MessageEnvelope<IEvent>> ordered, List<List<MessageEnvelope<IEvent>>> byStream, List<CollectivePosition> positions) {
    var commitSequence = new Dictionary<Guid, long?>();
    foreach (var position in positions) {
      commitSequence.TryAdd(position.EventId, position.CommitSequence);
    }
    // A collective with no hot row, read back through the archive (#1932), carries its commit sequence on its event.
    foreach (var collective in byStream.SelectMany(c => c)) {
      commitSequence.TryAdd(collective.MessageId.Value, collective.LocalCommitSequence);
    }

    long? commitOf(MessageEnvelope<IEvent> collective) => commitSequence.GetValueOrDefault(collective.MessageId.Value);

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
    if (collectiveEvent is not ICollectiveEvent evt) {
      return currentModel;
    }

    var eventType = collectiveEvent.GetType();
    var executor = _resolveExecutor(modelType);
    var model = currentModel;
    // How far the live sink applied it, when the replay read that (#1970): each handler's apply folds only into the rows
    // it reached, or that it will never reach.
    _reaches.TryGetValue(collectiveEvent, out var reach);

    // Every [CollectiveApplyFor] entry for this (event, model) runs — mirrors the live dispatcher, which fans
    // out to all matching entries (e.g. two applies on one model).
    for (var apply = 0; apply < _entries.Count; apply++) {
      var entry = _entries[apply];
      if (entry.ModelType != modelType || entry.EventType != eventType
          || reach?.Reaches(entry.EntryKey, streamId) == false) {
        continue;
      }
      var handler = _services.GetRequiredService(entry.HandlerType);
      model = _fold(executor, apply, collectiveEvent, () => entry.Invoker(handler, evt, NoReplayQuery.Instance), model, streamId);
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
  /// <returns>The row, folded.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:AReplay_CompilesEachCollectiveOnce_AndReusesIt_ForEveryRowAfterTheFirstAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveTheReplayDidNotRead_IsFoldedAndCompiledEachTimeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveSettingOnlyImmutableValues_IsBuiltOnce_AndItsValuesFoldEveryRowAsync</tests>
  private object _fold(
      ICollectiveInMemoryExecutor executor, int apply, IEvent collectiveEvent, Func<object> build, object model, Guid streamId) {
    if (executor is not ICompilingCollectiveInMemoryExecutor compiling) {
      return executor.ApplyToRow(build(), model, streamId);
    }
    if (_specs is null || !_eventIds.TryGetValue(collectiveEvent, out var eventId)) {
      _metrics?.CollectiveReplaySpecs.Add(1, _compiledTag);
      return executor.ApplyToRow(build(), model, streamId);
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
    return compiled.ApplyToRow(() => built ?? build(), model, streamId);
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
  }

  // A collective apply reaching replay is guaranteed self-referential by WHIZ106, so it never queries siblings.
  // If one does, fail loudly rather than silently produce a wrong rebuild.
  private sealed class NoReplayQuery : ICollectiveQuery {
    public static readonly NoReplayQuery Instance = new();
    public IQueryable<PerspectiveRow<TOther>> Of<TOther>() where TOther : class =>
      throw new NotSupportedException(
        "A collective apply reached the in-memory replay path but called ICollectiveQuery.Of<>() — an apply-time " +
        "cross-perspective query. Such specs are not replayable (the WHIZ106 analyzer should have failed the build). " +
        "Resolve the cross-query before event creation and carry the result on the event.");
  }
}
