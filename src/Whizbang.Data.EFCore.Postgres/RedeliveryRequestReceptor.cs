// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Stream-integrity R1b — the built-in origin-side bridge that turns a received
/// <see cref="RequestRedeliveryCommand"/> into a coordinator selection
/// (<see cref="IWorkCoordinator.SelectRedeliveryEventsAsync"/>) pumped back to the wire as
/// targeted <see cref="RedeliveryComposite"/> bundles (<see cref="RedeliveryPump"/>). Lives in the
/// driver assembly (not <c>Whizbang.Core</c>) because a receptor in Core would make the
/// receptor-discovery generator emit dispatcher registrations that collide with every consumer's;
/// and the selection needs the Postgres store anyway. The requester's <c>MaxEvents</c> is clamped
/// by this origin's <see cref="RedeliveryPumpOptions.MaxEventsPerRequest"/> — a requester can
/// never raise the origin's storm cap. Inert (logged) if the host lacks the transport, event
/// store, coordinator, or event-type provider.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryRequestReceptorTests.cs</tests>
public sealed partial class RedeliveryRequestReceptor(
    IServiceScopeFactory scopeFactory,
    ILogger<RedeliveryRequestReceptor> logger) : IReceptor<RequestRedeliveryCommand> {
  /// <summary>The tag naming why a request was ignored or an event refused.</summary>
  private const string REASON_TAG = "reason";

  /// <inheritdoc />
  public async ValueTask HandleAsync(RequestRedeliveryCommand message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    // #2365: the answer joins the requester's trace; every bundle carries this span back, with the request's id.
    using var span = IntegrityTracing.StartAnswer(IntegrityTracing.KIND_REDELIVERY, message.RequesterService,
      new IntegrityTraceLink(message.RequestId, message.TraceParent));
    await using var scope = scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var coordinator = services.GetService<IWorkCoordinator>();
    var transport = services.GetService<ITransport>();
    var envelopeSerializer = services.GetService<IEnvelopeSerializer>();
    if (coordinator is null || transport is null || envelopeSerializer is null) {
      LogMissingInfrastructure(logger, coordinator is null, transport is null, envelopeSerializer is null);
      return;
    }

    var metrics = services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    metrics?.RedeliveryRequestsReceived.Add(1);

    // #2032: a backfill broadcast on a shared topic reaches its sender too, and answering it re-ships this store to
    // itself. Service names compare without case, as the transport consumer compares them.
    var instanceProvider = services.GetService<IServiceInstanceProvider>()
      ?? Whizbang.Core.Observability.UnknownServiceInstanceProvider.Instance;
    if (string.Equals(message.RequesterService, instanceProvider.ServiceName, StringComparison.OrdinalIgnoreCase)) {
      metrics?.RedeliveryRequestsIgnored.Add(1, new KeyValuePair<string, object?>(REASON_TAG, "own_request"));
      LogOwnRequestIgnored(logger, message.RequesterService);
      return;
    }

    // Report-only is bilateral: serving a re-delivery request is the repair act on the origin side (and
    // the memory-heavy one), so an origin that opted down declines. Returning completes the inbox row; a
    // declined request is discarded, never retried. Report-only opts out of AUTOMATIC repair, so a request
    // an operator made for named streams is served (#1028).
    var integrity = services.GetService<Microsoft.Extensions.Options.IOptions<StreamIntegrityOptions>>()?.Value;
    if (!message.OperatorRequested && !RepairTraffic.IsRepairEnabled(integrity)) {
      metrics?.RepairTrafficDiscarded.Add(1, new KeyValuePair<string, object?>("role", "origin_request"));
      IntegrityTracing.SetOutcome(span, IntegrityTracing.OUTCOME_DECLINED);
      LogRepairRequestDeclined(logger, message.RequesterService, message.Topic);
      return;
    }
    // #2362: a repair the integrity comparison asked for is served only while the pair applies the same rules to the
    // types it shares; a request from a release that predates the fingerprint is refused too. An operator's request and
    // a subscription backfill window are not judged by a digest, so they are served whatever the rules.
    if (!message.OperatorRequested && message.BackfillId is null
        && !(await IntegrityPairGuard.Resolve(services)
          .AdmitAsync(coordinator, message.RequesterService, IntegrityPairSide.Origin, message.RuleFingerprint, cancellationToken)
          .ConfigureAwait(false)).IsAgreed) {
      metrics?.RedeliveryRequestsIgnored.Add(1, new KeyValuePair<string, object?>(REASON_TAG, "pair_halted"));
      IntegrityTracing.SetOutcome(span, IntegrityTracing.OUTCOME_PAIR_HALTED);
      return;
    }
    var buildTimer = System.Diagnostics.Stopwatch.StartNew();
    var options = services.GetService<RedeliveryPumpOptions>() ?? new RedeliveryPumpOptions();
    var cap = options.MaxEventsPerRequest;
    var maxEvents = message.MaxEvents is { } requested ? Math.Min(requested, cap) : cap;
    var pageSize = Math.Max(1, options.SelectPageSize);

    // One repair build at a time (RedeliveryBuildGate): the service's own gate, or the process's when it registers none.
    var buildGate = services.GetService<RedeliveryBuildGate>() ?? RedeliveryBuildGate.Process;
    await buildGate.EnterAsync(cancellationToken).ConfigureAwait(false);
    try {
      // Phase B: the bundle names THIS origin so fanned-out children carry their original source
      // identity and repaired windows recount correctly at the consumer.
      var originServiceId = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
      var pump = new RedeliveryPump(
        transport, envelopeSerializer,
        // A host with no telemetry identity still redelivers; the bundle names an explicitly
        // unknown origin, which is what passing null used to produce. Requiring the provider
        // here turned an absent identity into a failed redelivery.
        instanceProvider,
        // A host that never registered the event mint still redelivers with the default grouping,
        // which is what the pump's own fallback used to supply.
        compositeFactory: services.GetService<Whizbang.Core.Minting.ICompositeFactory>()
          ?? new Whizbang.Core.Minting.CompositeFactory(),
        options: options) {
        OperatorRequested = message.OperatorRequested,
        // #2867: every selection below is AuthoredBy this service (#2032), so every bundle says its writer answered.
        AnsweredByWriter = true,
        // #2078: the answer is an integrity control message, so it expires at the broker like the request did.
        AnswerTimeToLive = TimeSpan.FromMinutes((integrity ?? new StreamIntegrityOptions()).ControlMessageTimeToLiveMinutes),
        // #2092: a backfill window ships across streams, every bundle on the backfill's session.
        BundleStreamId = message.BackfillId,
        // #2268: a requester that files each child under its own stream is answered across streams by scope.
        BundleAcrossStreams = message.AcceptsStreamSpanningBundles,
        // #2365: every bundle names the request it answers and carries the answer span's trace link.
        RequestId = message.RequestId,
        TraceParent = IntegrityTracing.CurrentTraceParent,
        // #2704: bundles are measured as the transport serializes them, run through the outbox's post-serialize hooks,
        // and an event too large for the transport ships as a body-offload claim when a body store is configured.
        JsonOptions = services.GetService<System.Text.Json.JsonSerializerOptions>(),
        PostSerializeHooks = services.GetService<Whizbang.Core.Offloads.PostSerializeHookChain>(),
        OffloadsOversizedBodies = !string.IsNullOrWhiteSpace(
          services.GetService<Microsoft.Extensions.Options.IOptionsMonitor<Whizbang.Core.Offloads.MessageBodyOffloadOptions>>()?.CurrentValue.ProviderName),
      };

      // #2008: only events of types this service owns are its own; the rest were received from their authors.
      var ownedDomains = services.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Routing.RoutingOptions>>()?
        .Value.OwnedDomains ?? new HashSet<string>();
      // #2970: the archive this origin reads through for the events it wrote and archived, within one budget per answer.
      var serve = new Serve(coordinator, pump, metrics, originServiceId, instanceProvider.ServiceName, ownedDomains, maxEvents, pageSize) {
        Archive = _archiveSource(services, options),
        // #3073: a backfill window reads several budgets, within its own byte bound, so a large deficit closes in few windows.
        Budget = message.BackfillId is null ? options.OrdinaryAnswerBudget() : options.BackfillAnswerBudget(),
      };
      if (message.BackfillId is { } backfillId) {
        await _answerWindowAsync(message, backfillId, serve, cancellationToken).ConfigureAwait(false);
        _reportRefused(pump, metrics, message.RequesterService);
        _reportArchiveBudget(serve, message.RequesterService, "window");
        return;
      }
      var notServed = _notServed(message, serve);
      var (totalShipped, totalComposites) = await _serveOrdinaryAsync(message, serve, notServed, cancellationToken).ConfigureAwait(false);
      _reportRefused(pump, metrics, message.RequesterService);
      _reportArchiveBudget(serve, message.RequesterService, "ordinary");

      if (totalShipped == 0) {
        // #2703: still answered, with one empty bundle naming the requested types this origin does not serve.
        LogNothingSelected(logger, message.RequesterService, notServed.Count);
        return;
      }
      metrics?.RedeliveryEventsShipped.Add(totalShipped);
      IntegrityTracing.SetCount(span, IntegrityTracing.ATTR_EVENTS, totalShipped);
      metrics?.RedeliveryBuildDuration.Record(buildTimer.Elapsed.TotalSeconds);
      LogRedeliveryPublished(logger, totalShipped, totalComposites, message.RequesterService, message.Topic);
    } finally {
      buildGate.Exit();
    }
  }

  /// <summary>
  /// #2704: counts and logs the events the answer left out because each alone is over the transport's message size limit
  /// and no body store takes it. The rest of the answer shipped, and each refused event's stream was named partial on it.
  /// </summary>
  private void _reportRefused(RedeliveryPump pump, Whizbang.Core.Observability.StreamIntegrityMetrics? metrics, string requester) {
    if (pump.RefusedEventIds.Count == 0) {
      return;
    }
    metrics?.RedeliveryEventsRefused.Add(pump.RefusedEventIds.Count,
      new KeyValuePair<string, object?>(REASON_TAG, Whizbang.Core.Observability.StreamIntegrityMetrics.REFUSED_TOO_LARGE));
    LogEventsRefused(logger, pump.RefusedEventIds.Count, requester, pump.RefusedEventIds[0]);
  }

  /// <summary>What one serve needs, held together so each path takes it whole.</summary>
  private sealed record Serve(
    IWorkCoordinator Coordinator, RedeliveryPump Pump, Whizbang.Core.Observability.StreamIntegrityMetrics? Metrics,
    Guid OriginServiceId, string OriginServiceName, IReadOnlySet<string> OwnedDomains, int MaxEvents, int PageSize) {
    /// <summary>#2970: the archive the answer reads through, or null when there is none or the read-through is off.</summary>
    public IArchivedRedeliverySource? Archive { get; init; }

    /// <summary>#2970: what the whole answer may read of the archive's objects.</summary>
    public required ArchivedRedeliveryBudget Budget { get; init; }
  }

  /// <summary>
  /// #2970: the archive this origin reads through: the one the host registered, or, on Postgres, the archive table and the
  /// archive coordinator's objects. None when <see cref="RedeliveryPumpOptions.MaxArchiveObjectsPerAnswer"/> turns the
  /// read-through off.
  /// </summary>
  private static IArchivedRedeliverySource? _archiveSource(IServiceProvider services, RedeliveryPumpOptions options) {
    if (options.MaxArchiveObjectsPerAnswer <= 0) {
      return null;
    }
    return services.GetService<IArchivedRedeliverySource>()
      ?? (services.GetService<Whizbang.Data.Postgres.PostgresArchiveConnection>() is { } database
        ? new Whizbang.Data.Postgres.PostgresArchivedRedeliverySource(database,
            services.GetService<Whizbang.Core.Archival.IArchiveStore>() as Whizbang.Data.Postgres.PostgresObjectArchiveStore,
            services.GetService<ILogger<Whizbang.Data.Postgres.PostgresArchivedRedeliverySource>>())
        : null);
  }

  /// <summary>#2970: an answer that stopped at its archive budget is counted and logged once; the next ask goes on.</summary>
  private void _reportArchiveBudget(Serve serve, string requester, string kind) {
    if (!serve.Budget.Exhausted) {
      return;
    }
    serve.Metrics?.RedeliveryAnswersCapped.Add(1, new KeyValuePair<string, object?>("kind", Whizbang.Core.Observability.StreamIntegrityMetrics.CAPPED_ARCHIVE_BUDGET));
    LogArchiveBudgetReached(logger, requester, serve.Budget.ObjectsRead, serve.Budget.BytesRead, kind);
  }

  /// <summary>
  /// #2970: counts the archived events an answer left out because their archive object could not be read, and names them
  /// in a log line. They stay a deficit at the requester, never sealed over.
  /// </summary>
  private void _reportUnreadable(Serve serve, ArchivedRedeliveryRead read, string requester) {
    if (read.Unreadable.Count == 0) {
      return;
    }
    serve.Metrics?.RedeliveryEventsRefused.Add(read.Unreadable.Count,
      new KeyValuePair<string, object?>(REASON_TAG, Whizbang.Core.Observability.StreamIntegrityMetrics.REFUSED_ARCHIVE_UNREADABLE));
    LogArchivedEventsUnreadable(logger, read.Unreadable.Count, requester, read.FailedObjects.Count);
  }

  /// <summary>
  /// An ordinary request: select-and-publish in keyset pages so memory is bounded by ONE page of bodies no matter how
  /// wide the request is (materializing the whole cap at once has OOM-killed origins). An answer that stops at the bound
  /// with more selected is counted and logged (#2098): this request has no window to continue from.
  /// </summary>
  private async Task<(int Shipped, int Composites)> _serveOrdinaryAsync(
      RequestRedeliveryCommand message, Serve serve, List<string> notServed, CancellationToken cancellationToken) {
    // #2311: every selection publishes into one answer, whose last bundle says the answer ends with it.
    var tally = new OrdinaryTally {
      Answer = serve.Pump.BeginAnswer(message.Topic, message.RequesterService, _answersWholeType(message), serve.OriginServiceId, message.StateOnly),
    };
    var reached = new HashSet<Guid>();
    if (message.EventIds is { Count: > 0 } named) {
      // #2103: the requester named the one event each stream is missing. Ship exactly those; a named stream whose event
      // this store does not hold (the requester's id lanes named no event it wrote) is answered over the window instead.
      reached.UnionWith(await _shipSelectionAsync(message, serve, message.StreamIds, named, tally, cancellationToken)
        .ConfigureAwait(false));
      var unreached = message.StreamIds?.Where(s => !reached.Contains(s)).ToList();
      if (unreached is { Count: > 0 }) {
        reached.UnionWith(await _shipSelectionAsync(message, serve, unreached, null, tally, cancellationToken).ConfigureAwait(false));
      }
    } else {
      reached.UnionWith(await _shipSelectionAsync(message, serve, message.StreamIds, null, tally, cancellationToken).ConfigureAwait(false));
    }
    // #2703: the answer always ends with a bundle, an empty one when it carried nothing, and names the requested types
    // this origin does not serve, so the requester never waits on an answer that is not coming. #3052: and the requested
    // streams it reached none of that this origin purged, which no answer from it will ever bring.
    var purged = await _purgedAsync(message, serve, reached, cancellationToken).ConfigureAwait(false);
    // #2977: the answer says it left something behind, so the requester never gives up on a type from what it brought.
    tally.Answer.MoreRemains = tally.LeftSomethingOut || serve.Budget.Exhausted || serve.Pump.RefusedEventIds.Count > 0;
    tally.Composites += await tally.Answer.CompleteWholeAsync(
      new RedeliveryAnswerWindow(message.FromCommitSequence, message.ToCommitSequence), notServed, purged, cancellationToken)
      .ConfigureAwait(false);
    return (tally.Shipped, tally.Composites);
  }

  /// <summary>
  /// #3052: of the streams the request named that the answer reached none of, those this origin purged
  /// (<see cref="IWorkCoordinator.IntegrityPurgedStreamsAsync"/>). Null when the request named no stream or the answer
  /// reached them all. A read that fails is logged and names none: the requester then asks again, as before.
  /// </summary>
  private async Task<IReadOnlyList<Guid>?> _purgedAsync(
      RequestRedeliveryCommand message, Serve serve, HashSet<Guid> reached, CancellationToken cancellationToken) {
    List<Guid> unreached = [.. (message.StreamIds ?? []).Where(s => !reached.Contains(s)).Distinct()];
    if (unreached.Count == 0) {
      return null;
    }
    try {
      return await serve.Coordinator.IntegrityPurgedStreamsAsync(unreached, cancellationToken).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception ex) {
      LogPurgedStreamsUnread(logger, unreached.Count, message.RequesterService, ex);
      return null;
    }
  }

  /// <summary>What an ordinary request has selected and shipped so far, across its selections.</summary>
  private sealed class OrdinaryTally {
    /// <summary>The answer every selection publishes into (#2311).</summary>
    public required RedeliveryAnswerPublication Answer { get; init; }
    public int Selected { get; set; }
    public int Shipped { get; set; }
    public int Composites { get; set; }
    public bool Capped { get; set; }

    /// <summary>#2977: the answer left out an event it was asked for: past its cap, unreadable, or not yet selectable.</summary>
    public bool LeftSomethingOut { get; set; }

    /// <summary>#2970: the streams the answer selected archived events of; a live page carries each only in part.</summary>
    public HashSet<Guid> ArchivedStreams { get; } = [];
  }

  /// <summary>
  /// Selects and publishes one selection in keyset pages, within what is left of the request's bound, and returns the
  /// streams it reached. An answer that stops at the bound with more selected is counted and logged once (#2098).
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One selection of an ordinary request: the request, the serve, the selection's streams and named events, the running tally and cancellation.")]
  private async Task<HashSet<Guid>> _shipSelectionAsync(
      RequestRedeliveryCommand message, Serve serve, IReadOnlyList<Guid>? streams, IReadOnlyList<Guid>? eventIds,
      OrdinaryTally tally, CancellationToken cancellationToken) {
    var reached = new HashSet<Guid>();
    // #2970: what the origin archived of the selection first, the older history, then what it holds live.
    await _shipArchivedAsync(message, serve, streams, eventIds, tally, reached, cancellationToken).ConfigureAwait(false);
    Guid? afterStream = null;
    long? afterVersion = null;
    while (tally.Selected < serve.MaxEvents) {
      var want = Math.Min(serve.PageSize, serve.MaxEvents - tally.Selected);
      var page = await serve.Coordinator.SelectRedeliveryEventsAsync(
        _ordinaryRequest(message, serve, streams, eventIds, want, afterStream, afterVersion),
        cancellationToken).ConfigureAwait(false);
      if (page.Count == 0) {
        break;
      }
      var owned = _owned(page, serve);
      if (owned.Count > 0) {
        // #2143: every bundle says the window it answers, so the receiver marks only the buckets it covered. #2149: and the
        // streams this page carries only in part, which the receiver must not mark from it.
        var window = new RedeliveryAnswerWindow(message.FromCommitSequence, message.ToCommitSequence) {
          PartialStreamIds = _withArchived(_streamsRunningPastThePage(page, want, afterStream), owned, tally.ArchivedStreams),
        };
        tally.Composites += await tally.Answer.PublishAsync(owned, window, cancellationToken).ConfigureAwait(false);
      }
      tally.Shipped += owned.Count;
      tally.Selected += page.Count;
      reached.UnionWith(page.Select(e => e.StreamId));
      var last = page[page.Count - 1];
      afterStream = last.StreamId;
      afterVersion = last.Version;
    }
    if (tally.Selected >= serve.MaxEvents && !tally.Capped) {
      var beyond = await serve.Coordinator.SelectRedeliveryEventsAsync(
        _ordinaryRequest(message, serve, streams, eventIds, 1, afterStream, afterVersion), cancellationToken).ConfigureAwait(false);
      if (beyond.Count > 0) {
        tally.Capped = true;
        tally.LeftSomethingOut = true;
        serve.Metrics?.RedeliveryAnswersCapped.Add(1, new KeyValuePair<string, object?>("kind", "ordinary"));
        LogOrdinaryAnswerCapped(logger, serve.MaxEvents, message.RequesterService);
      }
    }
    return reached;
  }

  /// <summary>
  /// #2970: the archived part of one selection of an ordinary request, shipped before its live part, within what is left of
  /// the request's bound and the answer's archive budget. The positions are selected first, in commit order up to the
  /// bound (one past it shows whether more remain), then read and published in pages of whole archive objects in
  /// (stream, version) order. A stream is named partial on a page when the selection stopped at the bound, when it runs
  /// across pages, when part of it was left to the budget or could not be read, when its archive still awaits the
  /// read-back of its positions, or when this origin still holds events of it live, which ride the live part (#2977): a
  /// bundle that changed nothing then never marks its bucket.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One selection's archived part: the request, the serve, the selection's streams and named events, the running tally, the streams reached and cancellation.")]
  private async Task _shipArchivedAsync(
      RequestRedeliveryCommand message, Serve serve, IReadOnlyList<Guid>? streams, IReadOnlyList<Guid>? eventIds,
      OrdinaryTally tally, HashSet<Guid> reached, CancellationToken cancellationToken) {
    var room = serve.MaxEvents - tally.Selected;
    if (serve.Archive is not { } archive || room <= 0) {
      return;
    }
    var request = _ordinaryRequest(message, serve, streams, eventIds, room + 1, afterStream: null, afterVersion: null);
    var selection = await archive.SelectAsync(request, cancellationToken).ConfigureAwait(false);
    var capped = selection.Positions.Count > room;
    List<ArchivedRedeliveryPosition> ordered = [.. selection.Positions.Take(room)
      .OrderBy(p => p.StreamId).ThenBy(p => p.ObjectFirstVersion ?? p.Version.GetValueOrDefault()).ThenBy(p => p.CommitSequence)];
    var perStream = ordered.GroupBy(p => p.StreamId).ToDictionary(g => g.Key, g => g.Count());
    var incomplete = new HashSet<Guid>(selection.StreamsAwaitingPositions);
    tally.LeftSomethingOut |= incomplete.Count > 0 || selection.PositionsStillAwaited;
    foreach (var chunk in _wholeObjectPages(ordered, serve.PageSize)) {
      var read = await archive.ReadAsync(chunk, request, serve.Budget, cancellationToken).ConfigureAwait(false);
      incomplete.UnionWith(read.Deferred.Select(p => p.StreamId));
      incomplete.UnionWith(read.Unreadable.Select(p => p.StreamId));
      tally.LeftSomethingOut |= read.Unreadable.Count > 0;
      _reportUnreadable(serve, read, message.RequesterService);
      var owned = _owned(read.Events, serve);
      if (owned.Count > 0) {
        var inChunk = chunk.GroupBy(p => p.StreamId).ToDictionary(g => g.Key, g => g.Count());
        List<Guid> partial = [.. owned.Select(e => e.StreamId).Distinct()
          .Where(s => capped || incomplete.Contains(s) || inChunk[s] < perStream[s] || selection.StreamsWithLiveEvents.Contains(s))];
        tally.Composites += await tally.Answer.PublishAsync(owned, new RedeliveryAnswerWindow(message.FromCommitSequence, message.ToCommitSequence) {
          PartialStreamIds = partial.Count == 0 ? null : partial,
        }, cancellationToken).ConfigureAwait(false);
      }
      tally.Shipped += owned.Count;
    }
    tally.Selected += ordered.Count;
    tally.ArchivedStreams.UnionWith(perStream.Keys);
    reached.UnionWith(perStream.Keys);
    reached.UnionWith(selection.StreamsAwaitingPositions);
    // The bound was not reached before this selection: it starts only with room left.
    if (capped) {
      tally.Capped = true;
      tally.LeftSomethingOut = true;
      serve.Metrics?.RedeliveryAnswersCapped.Add(1, new KeyValuePair<string, object?>("kind", "ordinary"));
      LogOrdinaryAnswerCapped(logger, serve.MaxEvents, message.RequesterService);
    }
  }

  /// <summary>
  /// #2970: pages of at most <paramref name="pageSize"/> positions that never split an archive object, so each object is
  /// read once per answer; an object holding more selected events than a page is a page of its own.
  /// </summary>
  private static IEnumerable<List<ArchivedRedeliveryPosition>> _wholeObjectPages(List<ArchivedRedeliveryPosition> ordered, int pageSize) {
    var page = new List<ArchivedRedeliveryPosition>();
    var i = 0;
    while (i < ordered.Count) {
      var key = ordered[i].ObjectKey;
      var end = i + 1;
      while (key is not null && end < ordered.Count && Nullable.Equals(ordered[end].ObjectKey, key)) {
        end++;
      }
      if (page.Count > 0 && page.Count + (end - i) > pageSize) {
        yield return page;
        page = [];
      }
      page.AddRange(ordered.GetRange(i, end - i));
      i = end;
    }
    if (page.Count > 0) {
      yield return page;
    }
  }

  /// <summary>
  /// #2970: a live page's partial streams, with those of its streams the answer also selected archived events of: their
  /// archived part rides other bundles.
  /// </summary>
  private static List<Guid>? _withArchived(List<Guid>? partial, List<RedeliveryEvent> page, HashSet<Guid> archived) {
    List<Guid> all = [.. (partial ?? []).Concat(page.Select(e => e.StreamId).Where(archived.Contains)).Distinct()];
    return all.Count == 0 ? null : all;
  }

  /// <summary>
  /// #2149: the streams of one (stream, version)-ordered page whose answer continues past it: the first, when it is the
  /// stream the previous page ended on, and the last, when the page is full (the next page, or the request's bound, may
  /// hold more of it). A full page whose last stream happens to end there names it too; that only leaves its bucket
  /// repairable for another try. Null when the page carries every stream whole.
  /// </summary>
  private static List<Guid>? _streamsRunningPastThePage(IReadOnlyList<RedeliveryEvent> page, int want, Guid? previousStream) {
    var running = new List<Guid>(2);
    if (page[0].StreamId == previousStream) {
      running.Add(page[0].StreamId);
    }
    if (page.Count >= want) {
      running.Add(page[page.Count - 1].StreamId);
    }
    return running.Count == 0 ? null : [.. running.Distinct()];
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "Builds one page's selection: the request, the serve, the selection's streams and named events, the page bound and keyset position.")]
  private static RedeliveryRequest _ordinaryRequest(
      RequestRedeliveryCommand message, Serve serve, IReadOnlyList<Guid>? streams, IReadOnlyList<Guid>? eventIds, int maxEvents,
      Guid? afterStream, long? afterVersion) => new() {
        TenantScope = message.TenantScope,
        EventTypes = message.EventTypes,
        StreamIds = streams,
        EventIds = eventIds,
        FromCommitSequence = message.FromCommitSequence,
        ToCommitSequence = message.ToCommitSequence,
        MaxEvents = maxEvents,
        AfterStreamId = afterStream,
        AfterVersion = afterVersion,
        // #2032: the bundle names this service as origin, so it carries only events this service wrote.
        AuthoredBy = serve.OriginServiceName,
      };

  /// <summary>
  /// One window of a paced backfill (#2092): the type's events after the requester's position in commit-sequence order,
  /// up to the window's bound, in pages, each page shipped across streams in (stream, version) order; then the answer,
  /// saying where the window stopped and whether it stopped at its bound with more possibly left (#2098).
  /// </summary>
  private async Task _answerWindowAsync(
      RequestRedeliveryCommand message, Guid backfillId, Serve serve, CancellationToken cancellationToken) {
    if (message.EventTypes is not { Count: > 0 } eventTypes) {
      LogWindowWithoutTypes(logger, message.RequesterService);
      return;
    }
    var progress = new WindowProgress { Floor = message.FromCommitSequence };
    var exhausted = false;
    // #2311: the window's pages publish into one answer, whose last bundle says the answer ends with it.
    var answer = serve.Pump.BeginAnswer(message.Topic, message.RequesterService, _answersWholeType(message), serve.OriginServiceId, message.StateOnly);
    while (progress.Selected < serve.MaxEvents) {
      var selection = new RedeliveryRequest {
        TenantScope = message.TenantScope,
        EventTypes = eventTypes,
        StreamIds = message.StreamIds,
        FromCommitSequence = progress.Floor,
        ToCommitSequence = message.ToCommitSequence,
        MaxEvents = Math.Min(serve.PageSize, serve.MaxEvents - progress.Selected),
        OrderByCommitSequence = true,
        AuthoredBy = serve.OriginServiceName,
      };
      var page = await serve.Coordinator.SelectRedeliveryEventsAsync(selection, cancellationToken).ConfigureAwait(false);
      // #2970: the archived events of the same window, merged into the live page in commit order.
      var merged = await _mergeArchivedAsync(page, selection, serve, message.RequesterService, cancellationToken).ConfigureAwait(false);
      // #2977: the window passes what it could not read or select, so its answer says something was left behind.
      answer.MoreRemains |= merged.LeftSomethingOut;
      await _publishWindowPageAsync(merged, message, serve, answer, progress, cancellationToken).ConfigureAwait(false);
      // #2970: a page the archive budget stopped ends the window there; the next window goes on from it.
      if (merged.Stopped) {
        break;
      }
      if (!merged.Full) {
        exhausted = true;
        break;
      }
    }
    var (first, floor, selected, shipped) = (progress.First, progress.Floor, progress.Selected, progress.Shipped);
    var composites = progress.Composites;

    answer.MoreRemains |= serve.Pump.RefusedEventIds.Count > 0;
    composites += await answer.CompleteAsync(cancellationToken).ConfigureAwait(false);
    var head = await serve.Coordinator.GetRedeliveryHeadCommitSequenceAsync(eventTypes, cancellationToken).ConfigureAwait(false);
    await serve.Pump.PublishWindowAnswerAsync(new BackfillWindowAnswer {
      BackfillId = backfillId,
      Window = message.BackfillWindow,
      OriginServiceId = serve.OriginServiceId,
      OriginServiceName = serve.OriginServiceName,
      // #2703: what the window shipped; events of types this origin does not own are selected and never shipped.
      EventCount = shipped,
      FirstCommitSequence = first,
      StoppedAtCommitSequence = selected > 0 ? floor : null,
      HasMore = !exhausted,
      HeadCommitSequence = head,
    }, message.Topic, message.RequesterService, cancellationToken).ConfigureAwait(false);
    if (!exhausted) {
      serve.Metrics?.RedeliveryAnswersCapped.Add(1, new KeyValuePair<string, object?>("kind", "window"));
    }
    serve.Metrics?.RedeliveryEventsShipped.Add(shipped);
    LogWindowAnswered(logger, message.BackfillWindow, shipped, composites, message.RequesterService, !exhausted);
  }

  /// <summary>One page of a window, live and archived merged (#2970).</summary>
  /// <param name="Events">The events read: the live ones, and the archived ones read.</param>
  /// <param name="Taken">The commit sequence of each position the page took, in order, read or not.</param>
  /// <param name="Full">The page took as many positions as it asked for: more may follow.</param>
  /// <param name="Stopped">The archive budget stopped the page before its end.</param>
  /// <param name="Partial">The streams of archived events the page took and could not read.</param>
  /// <param name="LeftSomethingOut">An archived event of the window was not carried: unreadable, or its position not yet
  /// recorded (#2977).</param>
  private sealed record MergedPage(
    List<RedeliveryEvent> Events, List<long> Taken, bool Full, bool Stopped, List<Guid> Partial, bool LeftSomethingOut);

  /// <summary>
  /// #2970: merges a window page's live events with the archived events of the same window, in commit order. The archive is
  /// selected no further than the live page reached, so neither source runs past the other; the first <c>want</c> positions
  /// of the two are the page. The archived ones are read within the answer's budget; a position the budget leaves ends the
  /// page just below it, so the window stops at one point of commit order and the next window reads on from there. A
  /// position that cannot be read is taken all the same, and its stream named partial: it is reported, and the window
  /// passes it rather than stopping on it for good.
  /// </summary>
  private async Task<MergedPage> _mergeArchivedAsync(
      IReadOnlyList<RedeliveryEvent> page, RedeliveryRequest selection, Serve serve, string requester, CancellationToken cancellationToken) {
    var want = selection.MaxEvents;
    List<WindowSlot> live = [.. page.Select(e => new WindowSlot(e.CommitSequence.GetValueOrDefault(), e, null))];
    if (serve.Archive is not { } archive) {
      return new MergedPage([.. page], [.. live.Select(m => m.Seq)], page.Count >= want, false, [], false);
    }
    var archiveSelection = await archive.SelectAsync(selection with {
      ToCommitSequence = page.Count >= want ? page[^1].CommitSequence : selection.ToCommitSequence,
    }, cancellationToken).ConfigureAwait(false);
    var archived = archiveSelection.Positions;
    var liveIds = page.Select(e => e.EventId).ToHashSet();
    List<WindowSlot> merged = [.. live
      .Concat(archived.Where(p => !liveIds.Contains(p.EventId)).Select(p => new WindowSlot(p.CommitSequence, null, p)))
      .OrderBy(m => m.Seq).Take(want)];
    var full = merged.Count >= want;
    List<ArchivedRedeliveryPosition> toRead = [.. merged.Select(m => m.Archived).OfType<ArchivedRedeliveryPosition>()];
    var read = toRead.Count == 0
      ? new ArchivedRedeliveryRead([], [], [], [])
      : await archive.ReadAsync(toRead, selection, serve.Budget, cancellationToken).ConfigureAwait(false);
    _reportUnreadable(serve, read, requester);
    var stopped = read.Deferred.Count > 0;
    if (stopped) {
      var cut = read.Deferred.Min(p => p.CommitSequence);
      merged = [.. merged.Where(m => m.Seq < cut)];
    }
    var taken = merged.Select(m => m.Archived).OfType<ArchivedRedeliveryPosition>().Select(p => p.EventId).ToHashSet();
    List<RedeliveryEvent> events = [.. merged.Select(m => m.Live).OfType<RedeliveryEvent>(),
      .. read.Events.Where(e => taken.Contains(e.EventId))];
    List<Guid> partial = [.. read.Unreadable.Where(p => taken.Contains(p.EventId)).Select(p => p.StreamId).Distinct()];
    return new MergedPage(events, [.. merged.Select(m => m.Seq)], full, stopped, partial,
      partial.Count > 0 || archiveSelection.PositionsStillAwaited);
  }

  /// <summary>One position of a window page: a live event, or an archived position (#2970).</summary>
  private readonly record struct WindowSlot(long Seq, RedeliveryEvent? Live, ArchivedRedeliveryPosition? Archived);

  /// <summary>Where a window has got to (#2092): its floor and first position, and what it selected, shipped and published.</summary>
  private sealed class WindowProgress {
    public long? Floor { get; set; }
    public long? First { get; set; }
    public int Selected { get; set; }
    public int Shipped { get; set; }
    public int Composites { get; set; }
  }

  /// <summary>
  /// Publishes one page of a window: its events in (stream, version) order, the receiver's fan-out order, answering the
  /// commit sequences the page covered (#2143): after the previous floor through its last position, or through the
  /// window's ceiling when it ran out. #2970: an archived event the page could not read leaves its stream partial.
  /// </summary>
  private static async Task _publishWindowPageAsync(
      MergedPage merged, RequestRedeliveryCommand message, Serve serve, RedeliveryAnswerPublication answer, WindowProgress progress,
      CancellationToken cancellationToken) {
    if (merged.Taken.Count == 0) {
      return;
    }
    progress.First ??= merged.Taken[0];
    var covered = new RedeliveryAnswerWindow(progress.Floor, !merged.Full && !merged.Stopped ? message.ToCommitSequence : merged.Taken[^1]) {
      PartialStreamIds = merged.Partial.Count == 0 ? null : merged.Partial,
    };
    progress.Floor = merged.Taken[^1];
    var owned = _owned(merged.Events, serve).OrderBy(e => e.StreamId).ThenBy(e => e.Version).ToList();
    if (owned.Count > 0) {
      progress.Composites += await answer.PublishAsync(owned, covered, cancellationToken).ConfigureAwait(false);
    }
    progress.Shipped += owned.Count;
    progress.Selected += merged.Taken.Count;
  }

  /// <summary>
  /// #2341: the request named no streams and no events, so its answer covers the whole of each type it carries, and only
  /// such an answer may mark a type lane as one repair cannot change.
  /// </summary>
  private static bool _answersWholeType(RequestRedeliveryCommand message) =>
    message.StreamIds is not { Count: > 0 } && message.EventIds is not { Count: > 0 };

  /// <summary>
  /// #2703: the requested types this origin does not serve: outside its owned domains, so their events are never shipped
  /// (#2008), each named once. Empty when the request named no type, or only types it owns.
  /// </summary>
  private static List<string> _notServed(RequestRedeliveryCommand message, Serve serve) =>
    message.EventTypes is { Count: > 0 } requested
      ? [.. requested.Where(t => !Whizbang.Core.Routing.OwnedNamespaceMatcher.IsLocalEventType(t, serve.OwnedDomains))
          .Distinct(StringComparer.Ordinal)]
      : [];

  private static List<RedeliveryEvent> _owned(IReadOnlyList<RedeliveryEvent> page, Serve serve) =>
    [.. page.Where(e => Whizbang.Core.Routing.OwnedNamespaceMatcher.IsLocalEventType(e.EventType, serve.OwnedDomains))];

  [LoggerMessage(EventId = 47, Level = LogLevel.Warning,
    Message = "RequestRedeliveryCommand received but required infrastructure is missing " +
              "(coordinator={CoordinatorMissing}, transport={TransportMissing}, envelopeSerializer={EnvelopeSerializerMissing}); ignored")]
  static partial void LogMissingInfrastructure(ILogger logger, bool coordinatorMissing, bool transportMissing, bool envelopeSerializerMissing);

  [LoggerMessage(EventId = 48, Level = LogLevel.Information,
    Message = "Re-delivery request from {RequesterService} selected no events this service serves; answered with an empty answer naming {NotServedCount} requested type(s) it does not serve")]
  static partial void LogNothingSelected(ILogger logger, string requesterService, int notServedCount);

  [LoggerMessage(EventId = 49, Level = LogLevel.Information,
    Message = "Re-delivered {EventCount} events as {CompositeCount} composites to {RequesterService} on {Topic}")]
  static partial void LogRedeliveryPublished(ILogger logger, int eventCount, int compositeCount, string requesterService, string topic);

  [LoggerMessage(EventId = 51, Level = LogLevel.Debug,
    Message = "Re-delivery request from {RequesterService} ignored: it is this service's own request, come back on a shared topic")]
  static partial void LogOwnRequestIgnored(ILogger logger, string requesterService);

  [LoggerMessage(EventId = 52, Level = LogLevel.Warning,
    Message = "Re-delivery answer to {RequesterService} left out {Count} event(s) too large for the transport's message size limit, with no body store configured to offload them (first: {FirstEventId}); the rest of the answer shipped and their streams were named partial (#2704)")]
  static partial void LogEventsRefused(ILogger logger, int count, string requesterService, Guid firstEventId);

  [LoggerMessage(EventId = 50, Level = LogLevel.Information,
    Message = "Re-delivery request from {RequesterService} on {Topic} declined: RepairMode is ReportOnly, so this origin serves no repair (the request is discarded, not retried)")]
  static partial void LogRepairRequestDeclined(ILogger logger, string requesterService, string topic);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Re-delivery answer to {RequesterService} stopped at this origin's bound of {MaxEvents} events with more selected; an ordinary request is not continued, so the rest stays for the integrity audit (#2098)")]
  static partial void LogOrdinaryAnswerCapped(ILogger logger, int maxEvents, string requesterService);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Backfill window {Window} for {RequesterService} answered: {EventCount} events in {CompositeCount} bundles, more remaining: {HasMore}")]
  static partial void LogWindowAnswered(ILogger logger, long window, int eventCount, int compositeCount, string requesterService, bool hasMore);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Re-delivery answer to {RequesterService} stopped at this origin's archive read budget after {Objects} archive object(s), {Bytes} stored byte(s) ({Kind}); what it left is named partial and the next ask reads on (#2970)")]
  static partial void LogArchiveBudgetReached(ILogger logger, string requesterService, int objects, long bytes, string kind);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Re-delivery answer to {RequesterService} left out {Count} archived event(s) in {Objects} archive object(s) that could not be read, each logged by the archive; they stay a deficit at the requester and are never sealed over (#2970)")]
  static partial void LogArchivedEventsUnreadable(ILogger logger, int count, string requesterService, int objects);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Re-delivery answer to {RequesterService} could not read which of the {Count} requested stream(s) it reached none of this origin purged; it names none, and the requester asks again (#3052)")]
  static partial void LogPurgedStreamsUnread(ILogger logger, int count, string requesterService, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Backfill window from {RequesterService} names no event type; it is not answered")]
  static partial void LogWindowWithoutTypes(ILogger logger, string requesterService);
}
