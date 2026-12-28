// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>What one origin-position fill cycle did.</summary>
/// <param name="Batches">The batches the walk took.</param>
/// <param name="Requested">Events named in the requests sent.</param>
/// <param name="Status"><c>caught-up</c> (no origin is due), <c>budget</c> (the cycle's batch budget ran out first), or
/// <c>skipped (...)</c>.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_AsksEachOriginInBoundedBatches_CountsAndLogsEachAsync</tests>
public readonly record struct OriginPositionFillCycle(int Batches, long Requested, string Status) {
  /// <summary>
  /// #2862: held events the cycle's batches passed without asking, because their origin answered them unknown within the
  /// recheck interval. A cycle that asked nothing and passed some found nothing it could ask yet, not nothing to fill.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public int PassedUnknown { get; init; }

  /// <summary>#2862: held events the cycle's batches passed without asking, because no integrity digest counts them.</summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public int PassedIneligible { get; init; }

  /// <summary>
  /// #2994: received events the cycle named in requests for their origin stream version. Zero while stream order rule 1
  /// is in force, and once every origin's history has been asked.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public long StreamVersionsRequested { get; init; }

  /// <summary>
  /// Round 11 (#3068): the ask sources that failed in the cycle (<see cref="StreamIntegrityMetrics.OriginPositionFillSources"/>),
  /// each logged with its exception and counted. A failed source cost that source the cycle; the others, and the
  /// stream-version asks, still ran. Empty when every source answered.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public IReadOnlyList<string> FailedSources { get; init; } = [];

  /// <summary>
  /// #3281: children of twinned composites the cycle made due at once, in the bounded batches of the pass an origin's first
  /// answer at the level that sets a legacy twin aside makes due (<see cref="OriginPositionStore.AskTwinnedChildrenAgainAsync"/>).
  /// Zero once every such pass has ended.
  /// </summary>
  /// <docs>resilience/legacy-composite-children#the-re-ask-runs-in-bounded-batches</docs>
  public int TwinnedChildrenAskedAgain { get; init; }
}

/// <summary>What one maintenance tick's position walk did (#3217).</summary>
/// <param name="Batches">The batches the walk took on the tick.</param>
/// <param name="Requested">Events named in the requests sent.</param>
/// <param name="Outstanding">Walk requests waiting for their answers to be filled after the tick.</param>
/// <param name="Status"><c>budget</c> (the tick's budget ran out first), <c>caught-up</c> (no origin is due), <c>held</c>
/// (the outstanding requests are at their bound), or <c>skipped (...)</c>.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EveryTick.cs</tests>
public readonly record struct OriginPositionWalkTick(int Batches, long Requested, int Outstanding, string Status);

/// <summary>
/// The maintenance step that asks origins for the commit sequences of the events this service received from them without
/// one (#2544). Such an event sits in no audit window, so the windows it belongs to stay undecided and the seal for the
/// origin cannot advance; only the origin knows the position.
/// </summary>
/// <remarks>
/// <para>
/// Each cycle publishes the per-origin count still waiting (<c>whizbang.stream_integrity.origin_positions_unfilled</c>),
/// then takes up to <see cref="OriginPositionFillOptions.MaxBatchesPerCycle"/> batches of
/// <see cref="OriginPositionFillOptions.BatchSize"/> held rows (<see cref="OriginPositionStore.AskAsync"/>), each one
/// origin's next rows after its durable cursor, and sends each as a <see cref="RequestOriginPositions"/> directed at that
/// origin's announced request address, the way the audit sends a manifest request. The re-ask sources (pending
/// exclusions, place checks, placed children, and #3266 the surplus checks of sealed epochs) send up to <see cref="OriginPositionFillOptions.MaxBatchesPerCycle"/>
/// batches of their own first; they never spend the walk's batches (#3217). A batch asks only about events an
/// integrity digest counts and not answered unknown within the recheck interval; it reads past the rest, up to
/// <see cref="OriginPositionFillOptions.MaxRowsReadPerBatch"/> rows, and the cycle logs what it passed (#2862). Once one
/// origin's count reaches <see cref="OriginPositionFillOptions.CatchUpBacklog"/>, the cycle sends what drains the whole
/// backlog within <see cref="OriginPositionFillOptions.CatchUpTarget"/> at the maintenance interval, at most
/// <see cref="OriginPositionFillOptions.CatchUpMaxBatchesPerCycle"/> batches of the same size (#2817, #2862). The origin answers with
/// <see cref="OriginPositionsAnswer"/>; the answer's receptor fills the positions. A batch whose origin this service does
/// not audit (no request address) is not sent: its rows are asked again on the walk's next lap.
/// </para>
/// <para>
/// It runs in the maintenance cycle, so it is idle-gated and runs only on the maintainer turn: under a bulk import the
/// cycle is deferred like the rest of maintenance, and once admitted its read is bounded by its batch budget. #3217: the
/// walk's asks also run on every maintenance tick, ahead of the idle gate, as a tick step (<see cref="WalkAsync"/>), up to
/// <see cref="OriginPositionFillOptions.WalkBatchesPerTick"/> requests a tick and none while
/// <see cref="OriginPositionFillOptions.MaxOutstandingWalkAsks"/> wait for their answers to be filled; applying the answers
/// stays on the idle-gated integrity drain. Off with <see cref="OriginPositionFillOptions.Enabled"/> set to
/// <see langword="false"/>.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillE2ETests.cs</tests>
public sealed partial class OriginPositionFillStep : IMaintenanceStep, IMaintenanceTickStep {
  private const string CAUGHT_UP = "caught-up";
  private const string BUDGET = "budget";

  private readonly ILogger _logger;

  // #3070, #3084: the notices given in this step's life, when the host registered no OriginNotices to share.
  private readonly OriginNotices _notices = new();

  // #3256: the fill's progress across cycles, when the host registered no OriginPositionFillProgress to share.
  private readonly OriginPositionFillProgress _progress = new();

  // #3256: each origin whose count of received events without a position has not moved is counted every cycle, and named in
  // a warning the cycle it is first judged stalled.
  private void _reportStalls(IServiceProvider services, IReadOnlyList<(Guid OriginServiceId, long Unfilled)> unfilled,
      StreamIntegrityMetrics? metrics, DateTimeOffset now) {
    foreach (var stall in (services.GetService<OriginPositionFillProgress>() ?? _progress).Observe(unfilled, now)) {
      metrics?.OriginPositionFillNoProgress.Add(1, new KeyValuePair<string, object?>("origin", stall.OriginServiceId.ToString()));
      if (stall.NewlyStalled) {
        LogNoProgress(_logger, stall.OriginServiceId, stall.Unfilled, stall.Cycles, stall.Since);
      }
    }
  }

  [LoggerMessage(EventId = 18, Level = LogLevel.Warning,
    Message = "Origin position fill is making no progress for origin {OriginServiceId}: it still holds {Unfilled} received " +
              "event(s) without a position, the same count for {Cycles} cycles in a row, since {Since}. The fill keeps asking and " +
              "nothing is filled; the per-cycle line says how many it passed as answered unknown or as read by no integrity " +
              "comparison. Stream-version answers (\"Gave N received event(s) the origin stream version\") do not move this count (#3256)")]
  private static partial void LogNoProgress(ILogger logger, Guid originServiceId, long unfilled, int cycles, DateTimeOffset since);

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs each batch.</param>
  public OriginPositionFillStep(ILogger logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_IsSkipped_WhenOffOrWithoutTheWire_AndItsArgumentsAreCheckedAsync</tests>
  public static OriginPositionFillStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new OriginPositionFillStep(services.GetService<ILogger<OriginPositionFillStep>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public string Name => "origin-position-fill";

  /// <inheritdoc />
  string IMaintenanceTickStep.Name => "origin-position-walk";

  /// <inheritdoc />
  /// <remarks>#3217: the walk's asks of the tick (<see cref="WalkAsync"/>), on every tick, ahead of the idle gate.</remarks>
  async Task IMaintenanceTickStep.RunTickAsync(MaintenanceTickContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await WalkAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #3217: the position walk's asks of one maintenance tick. Runs on every tick, also while the housekeeping idle gate
  /// defers the pass: up to <see cref="OriginPositionFillOptions.WalkBatchesPerTick"/> requests of at most
  /// <see cref="OriginPositionFillOptions.BatchSize"/> events each, and none while
  /// <see cref="OriginPositionFillOptions.MaxOutstandingWalkAsks"/> walk requests wait for their answers to be filled. It only
  /// asks: the answers are applied, and the rewinds they cause flagged, on the idle-gated integrity drain.
  /// </summary>
  /// <param name="services">The tick's services, as for <see cref="FillAsync(IServiceProvider, TimeSpan, CancellationToken)"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the tick's walk did.</returns>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EveryTick.cs:Ticks_WhileTheGateDefers_AskEveryTick_UpToTheOutstandingBound_AndAgainAsTheDrainFillsAnswersAsync</tests>
  public async Task<OriginPositionWalkTick> WalkAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var integrity = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var options = integrity.OriginPositionFill;
    if (!options.Enabled) {
      return _skippedTick("skipped (Whizbang:StreamIntegrity:OriginPositionFill:Enabled=false)");
    }
    if (options.WalkBatchesPerTick <= 0) {
      return _skippedTick("skipped (Whizbang:StreamIntegrity:OriginPositionFill:WalkBatchesPerTick=0)");
    }
    var store = new OriginPositionStore(PostgresArchiveConnection.For(services));
    if (await _wireAsync(services, integrity, store, cancellationToken).ConfigureAwait(false) is not { } wire) {
      return _skippedTick(NO_WIRE);
    }
    var window = services.GetService<OriginPositionAskWindow>() ?? _window;
    var outstanding = window.Outstanding(wire.Clock.GetUtcNow(), options.OutstandingWalkAskExpiry);
    var budget = Math.Min(options.WalkBatchesPerTick, options.MaxOutstandingWalkAsks - outstanding);
    if (budget <= 0) {
      LogWalkHeld(_logger, outstanding, options.MaxOutstandingWalkAsks);
      return new OriginPositionWalkTick(0, 0, outstanding, HELD);
    }
    var metrics = services.GetService<StreamIntegrityMetrics>();
    var failures = new SourceFailures(_logger, metrics);
    var sources = new AskSources(new IntegrityExclusionStore(PostgresArchiveConnection.For(services)), store, options, wire.Clock, failures);
    var walk = new WalkTally();
    // #3086: an origin that answers unknown for nearly everything keeps to the ordinary budget here too.
    var takes = new Takes(wire, walk, await _unanswerableAsync(store, wire.Origins, cancellationToken).ConfigureAwait(false),
      [], options.MaxBatchesPerCycle, metrics, window);
    var spent = await _askWithinAsync(budget, () => sources.NextWalkAsync(_overOrdinary(takes), cancellationToken), takes, walk: true,
      cancellationToken).ConfigureAwait(false);
    _reportRepeats(sources, metrics);
    var tick = new OriginPositionWalkTick(walk.WalkBatches, walk.WalkRequested,
      window.Outstanding(wire.Clock.GetUtcNow(), options.OutstandingWalkAskExpiry), spent ? BUDGET : CAUGHT_UP);
    if (tick.Batches == 0) {
      LogWalkNothingToAsk(_logger, tick.Status);
    } else {
      LogWalkTick(_logger, tick.Status, tick.Requested, tick.Batches, tick.Outstanding, options.MaxOutstandingWalkAsks);
    }
    return tick;
  }

  private OriginPositionWalkTick _skippedTick(string status) {
    LogSkipped(_logger, status);
    return new OriginPositionWalkTick(0, 0, 0, status);
  }

  private const string HELD = "held";

  private const string NO_WIRE =
    "skipped (no integrity wire: an origin tracker, transport, serializer, service name and reply address are all needed)";

  // #3217: the walk requests outstanding when the host registered no OriginPositionAskWindow to share.
  private readonly OriginPositionAskWindow _window = new();

  /// <inheritdoc />
  /// <remarks>
  /// Round 11 (#3068): a cycle in which an ask source failed throws once the cycle has run, naming the sources, so the
  /// maintenance cycle counts a step that keeps failing and reports it (<c>whizbang.maintenance.task_failures</c>); the
  /// other sources and the stream-version asks have already run.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_ASourceThatFailed_FailsTheStepAfterTheCycleRan_SoTheMaintenanceCycleCountsItAsync</tests>
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    var cycle = await FillAsync(context.Services, context.Interval, context.CancellationToken).ConfigureAwait(false);
    if (cycle.FailedSources.Count > 0) {
      throw new InvalidOperationException(
        $"Origin-position fill: the {string.Join(", ", cycle.FailedSources)} ask(s) failed this cycle and are tried again "
        + "next cycle; the other sources and the stream-version asks still ran (each failure is logged with its exception)");
    }
  }

  /// <summary>Runs one cycle, sized as for a single cycle in the catch-up target, and says what it did.</summary>
  /// <param name="services">The maintenance cycle's services: the database through <see cref="PostgresArchiveConnection"/>,
  /// the options, the origins this service audits (<see cref="IntegrityGapTracker"/>), and the wire.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the cycle did.</returns>
  public Task<OriginPositionFillCycle> FillAsync(IServiceProvider services, CancellationToken cancellationToken) =>
    FillAsync(services, TimeSpan.Zero, cancellationToken);

  /// <summary>
  /// Runs one cycle and says what it did. #2862: a catching-up cycle sends the requests that drain the whole backlog within
  /// <see cref="OriginPositionFillOptions.CatchUpTarget"/> at <paramref name="interval"/>, the maintenance cycle's interval.
  /// </summary>
  /// <param name="services">The maintenance cycle's services: the database through <see cref="PostgresArchiveConnection"/>,
  /// the options, the origins this service audits (<see cref="IntegrityGapTracker"/>), and the wire.</param>
  /// <param name="interval">The maintenance cycle's interval; zero or less sizes a catching-up cycle as the only one in the
  /// target.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the cycle did.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Step_ACatchingUpCycle_SendsWhatDrainsTheBacklogWithinTheTarget_BetweenTheBaseAndTheCapAsync</tests>
  public async Task<OriginPositionFillCycle> FillAsync(IServiceProvider services, TimeSpan interval, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var integrity = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    var options = integrity.OriginPositionFill;
    if (!options.Enabled) {
      return _skipped("skipped (Whizbang:StreamIntegrity:OriginPositionFill:Enabled=false)");
    }
    var store = new OriginPositionStore(PostgresArchiveConnection.For(services));
    var metrics = services.GetService<StreamIntegrityMetrics>();
    var unfilled = await store.UnfilledAsync(cancellationToken).ConfigureAwait(false);
    metrics?.UpdateUnfilledOriginPositions(unfilled);
    // The cycle reads the clock once before its sources; the stall report and the unannounced-origin check share it.
    var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    // #3256: a count that does not move is reported as no progress, not left to read as work under way.
    _reportStalls(services, unfilled, metrics, now);
    // #3015: the operator's view of what was escalated to them and is still unsettled; read only when it is published.
    metrics?.UpdateOriginPositionsAwaitingOperator(await store.AwaitingOperatorAsync(cancellationToken).ConfigureAwait(false));
    // #3070: the unresolved identity rows per origin, and an origin that never announced it names ids, named once.
    var unresolved = await store.IdentityUnresolvedAsync(cancellationToken).ConfigureAwait(false);
    metrics?.UpdateIdentityUnresolved(unresolved);
    _nameUnannouncedOrigins(unresolved, options.UnannouncedOriginWarnAfter, now, services.GetService<OriginNotices>() ?? _notices);

    // Round 11: one source's failure costs that source the cycle, never the walk or the version asks after it.
    var failures = new SourceFailures(_logger, metrics);
    // #3281: an origin's first answer at the twin level records only that its twinned composites' children are to be
    // asked again; the cycle asks them here, in batches of a bounded size, each its own statement, before the walk, so the
    // walk asks the children they made due. It needs no wire: it is this service's own bookkeeping.
    var twinnedChildrenAskedAgain = await failures.TryAsync(TWINNED_CHILDREN,
      () => _askTwinnedChildrenAgainAsync(store, options, cancellationToken)).ConfigureAwait(false);
    if (await _wireAsync(services, integrity, store, cancellationToken).ConfigureAwait(false) is not { } wire) {
      return _withFailures(_skipped(NO_WIRE) with { TwinnedChildrenAskedAgain = twinnedChildrenAskedAgain }, failures);
    }
    var origins = wire.Origins;
    var clock = wire.Clock;

    // #3086: an origin that answers unknown for nearly everything is named once, and is not caught up with: its backlog
    // does not size the catch-up, and its asks keep to the ordinary budget even while another origin's backlog is.
    var unanswerable = await _unanswerableAsync(store, origins, cancellationToken).ConfigureAwait(false);
    var budget = await _heldForRewindsAsync(store, options,
      _budget(options, [.. unfilled.Where(u => !unanswerable.Contains(u.OriginServiceId))], interval), cancellationToken).ConfigureAwait(false);
    var unanswerableBatches = new Dictionary<Guid, int>();
    var walk = new WalkTally();
    // #2588: the pending exclusions are asked first, through the same exchange: until its origin says where it holds an
    // excluded event, the event's buckets are undecided. Then the held rows the walk reaches.
    var exclusions = new IntegrityExclusionStore(PostgresArchiveConnection.For(services));
    var sources = new AskSources(exclusions, store, options, clock, failures);
    // #3217: the re-ask sources (exclusions, places, placed children) take their batches from a budget of their own,
    // MaxBatchesPerCycle, and the position walk from `budget`. They shared one budget, re-asks first, so a large re-ask
    // backlog spent every batch of the cycle and the walk, the only source that fills a missing position, asked nothing.
    // #3217: the walk's requests are counted as outstanding until the drain fills their answers, so the ticks' asks wait
    // for a pass's too.
    var takes = new Takes(wire, walk, unanswerable, unanswerableBatches, options.MaxBatchesPerCycle, metrics,
      services.GetService<OriginPositionAskWindow>() ?? _window);
    var reasksSpent = await _askWithinAsync(options.MaxBatchesPerCycle, () => sources.NextReaskAsync(cancellationToken), takes,
      walk: false, cancellationToken).ConfigureAwait(false);
    var walkSpent = await _askWithinAsync(budget, () => sources.NextWalkAsync(_overOrdinary(takes), cancellationToken), takes,
      walk: true, cancellationToken).ConfigureAwait(false);
    var status = reasksSpent || walkSpent ? BUDGET : CAUGHT_UP;
    _reportRepeats(sources, metrics);
    var versionsRequested = await _askStreamVersionsAsync(wire, options, sources.PlacementReasked, metrics, failures,
      services.GetService<OriginNotices>() ?? _notices, cancellationToken).ConfigureAwait(false);
    var cycle = _ended(walk, status) with {
      StreamVersionsRequested = versionsRequested,
      TwinnedChildrenAskedAgain = twinnedChildrenAskedAgain,
    };
    return _withFailures(cycle, failures);
  }

  // A clean cycle keeps the default empty list, so it equals one described without failures.
  private static OriginPositionFillCycle _withFailures(OriginPositionFillCycle cycle, SourceFailures failures) =>
    failures.Failed.Count == 0 ? cycle : cycle with { FailedSources = failures.Failed };

  // #3281: the batches of the twin re-ask one cycle runs: at most MaxBatchesPerCycle of MaxRowsReadPerBatch rows each,
  // until no origin's pass is due. Returns the children they made due.
  private static async Task<int> _askTwinnedChildrenAgainAsync(OriginPositionStore store, OriginPositionFillOptions options,
      CancellationToken cancellationToken) {
    var madeDue = 0;
    for (var batch = 0; batch < options.MaxBatchesPerCycle; batch++) {
      if (await store.AskTwinnedChildrenAgainAsync(options.MaxRowsReadPerBatch, cancellationToken).ConfigureAwait(false) is not { } done) {
        break;
      }
      madeDue += done.MadeDue;
    }
    return madeDue;
  }

  // What one cycle's batches are taken with (#3217): the wire, the tally, the ordinary budget of an origin that answers
  // unknown for nearly everything (#3086), and the walk requests outstanding.
  private sealed record Takes(Wire Wire, WalkTally Walk, HashSet<Guid> Unanswerable, Dictionary<Guid, int> UnanswerableBatches,
    int Ordinary, StreamIntegrityMetrics? Metrics, OriginPositionAskWindow Window);

  // #3217: the wire a cycle or a tick sends with, or null when a part of it is not registered.
  private static async Task<Wire?> _wireAsync(IServiceProvider services, StreamIntegrityOptions integrity, OriginPositionStore store,
      CancellationToken cancellationToken) {
    var tracker = services.GetService<IntegrityGapTracker>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var topic = RepairTopicResolver.Resolve(integrity.RepairTopic, services);
    if (tracker is null || transport is null || serializer is null || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(topic)) {
      return null;
    }
    var coordinator = services.GetService<IWorkCoordinator>();
    if (coordinator is not null) {
      await tracker.EnsureHydratedAsync(coordinator, cancellationToken).ConfigureAwait(false);
    }
    var origins = tracker.GetOrigins()
      .Where(o => !string.IsNullOrEmpty(o.RequestTopic))
      .ToDictionary(o => o.OriginServiceId, o => (Name: o.OriginServiceName, Topic: o.RequestTopic!));
    var clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    // #2868: the asker's own rendering of the asked events' types rides each ask, for an origin on another build.
    // #3215: every ask is bounded by the transport's message size limit, as every integrity message is.
    return new Wire(store, IntegrityWire.From(services, transport, serializer, integrity, clock), clock,
      services.GetService<IMessageTypeCatalog>(), integrity, requester, topic, origins);
  }

  // #3086: the unanswerable origins already at their ordinary budget this cycle, whose passed rows' recheck is not stamped.
  private static Guid[]? _overOrdinary(Takes takes) => takes.Unanswerable.Count == 0
    ? null
    : [.. takes.Unanswerable.Where(o => takes.UnanswerableBatches.GetValueOrDefault(o) >= takes.Ordinary)];

  // #3217: takes the batches `next` gives, at most `budget` of them; true when the budget ran out before `next` was done.
  // `walk` says whether `next` is the position walk's, counted apart from the re-asks'.
  private async Task<bool> _askWithinAsync(int budget, Func<Task<OriginPositionAsk?>> next, Takes takes, bool walk,
      CancellationToken cancellationToken) {
    for (var taken = 0; taken < budget; taken++) {
      if (await next().ConfigureAwait(false) is not { } ask) {
        return false;
      }
      await _takeAsync(takes, ask, walk, cancellationToken).ConfigureAwait(false);
    }
    return true;
  }

  // One batch a source took: counted, and sent unless it names nothing or its origin is past its ordinary budget (#3086).
  // #3217: a walk request goes under a request id of its own, outstanding until the drain fills its answer; the requested
  // counter's source tag tells the walk's asks from the re-asks'.
  private async Task _takeAsync(Takes takes, OriginPositionAsk ask, bool walk, CancellationToken cancellationToken) {
    takes.Walk.Count(ask, walk);
    if (ask.EventIds.Count == 0 || _overOrdinaryBudget(takes.Unanswerable, takes.UnanswerableBatches, ask.OriginServiceId, takes.Ordinary)) {
      return;
    }
    var requestId = ask.RequestId ?? TrackedGuid.New();
    if (await _sendAsync(takes.Wire, ask with { RequestId = requestId }, cancellationToken).ConfigureAwait(false) is { } origin) {
      takes.Walk.Asked(ask.EventIds.Count, walk);
      if (walk) {
        takes.Window.Sent(requestId, takes.Wire.Clock.GetUtcNow());
      }
      takes.Metrics?.OriginPositionsRequested.Add(ask.EventIds.Count, new KeyValuePair<string, object?>("origin", origin),
        new KeyValuePair<string, object?>("source", walk ? WALK : REASK));
      LogAsked(_logger, ask.EventIds.Count, origin, ask.OriginServiceId, ask.LapEnded);
    }
  }

  /// <summary>
  /// #2994: asks origins for the stream versions of received events that hold a commit sequence and none, in batches of
  /// their own budget (<see cref="OriginPositionFillOptions.StreamVersionBatchesPerCycle"/>), so a backlog of positions
  /// never starves them and they never spend the positions' budget. The store asks nothing while stream order rule 1 is in
  /// force; the cycle stops at the first origin with nothing left to ask, and the next cycle starts with the next origin.
  /// </summary>
  private async Task<long> _askStreamVersionsAsync(Wire wire, OriginPositionFillOptions options, HashSet<Guid> reasked,
      StreamIntegrityMetrics? metrics, SourceFailures failures, OriginNotices notices, CancellationToken cancellationToken) {
    long requested = 0;
    for (var batch = 0; batch < options.StreamVersionBatchesPerCycle; batch++) {
      // #3084: only the origins this service can send to, so one it cannot reach is never counted as asked.
      var ask = await failures.TryAsync(STREAM_VERSIONS, () =>
          wire.Store.AskVersionsAsync(options.BatchSize, options.MaxRowsReadPerBatch, wire.Clock.GetUtcNow(), wire.Origins.Keys, cancellationToken))
        .ConfigureAwait(false);
      if (ask is null) {
        break;
      }
      // #3010: a placed child this cycle already asked again carries its version on that answer; an origin that answers
      // without one has it asked again later (OriginPositionsAnswerReceptor), so it is not asked twice in one cycle.
      // #3084: a batch that read only versioned rows asks nothing, and the pass goes on.
      ask = ask with { EventIds = [.. ask.EventIds.Where(id => !reasked.Contains(id))] };
      if (ask.EventIds.Count == 0) {
        continue;
      }
      if (await _sendAsync(wire, ask, cancellationToken).ConfigureAwait(false) is { } origin) {
        requested += ask.EventIds.Count;
        metrics?.OriginStreamVersionsRequested.Add(ask.EventIds.Count, new KeyValuePair<string, object?>("origin", origin));
        LogAskedVersions(_logger, ask.EventIds.Count, origin, ask.OriginServiceId);
      }
    }
    // #3084: after the asks, whose walk records every origin held events wait on a version from.
    if (options.StreamVersionBatchesPerCycle > 0) {
      await _nameUnaskableAsync(wire, notices, failures, cancellationToken).ConfigureAwait(false);
    }
    return requested;
  }

  // #3084: an origin events wait on a version from that this service has no request address for is named once, not asked.
  private async Task _nameUnaskableAsync(Wire wire, OriginNotices notices, SourceFailures failures, CancellationToken cancellationToken) {
    IReadOnlyList<Guid> unaskable = [];
    _ = await failures.TryAsync(STREAM_VERSIONS, async () => {
      unaskable = await wire.Store.UnaskableVersionOriginsAsync(wire.Origins.Keys, cancellationToken).ConfigureAwait(false);
      return null;
    }).ConfigureAwait(false);
    foreach (var origin in unaskable.Where(o => notices.First(UNREACHABLE, o))) {
      LogUnaskableVersions(_logger, origin);
    }
  }

  // The notices given about an origin once (OriginNotices).
  private const string UNANNOUNCED = "unannounced";
  private const string UNREACHABLE = "unreachable-for-versions";

  [LoggerMessage(EventId = 14, Level = LogLevel.Warning,
    Message = "This service holds received events from origin {OriginServiceId} that wait for their origin stream version, but " +
              "it has no request address for that origin (no checkpoint with one), so their versions are not asked for and " +
              "they keep the order they were stored in. They are asked once the origin's checkpoint names its request topic (#3084)")]
  private static partial void LogUnaskableVersions(ILogger logger, Guid originServiceId);

  // What one cycle sends its requests with.
  private sealed record Wire(
    OriginPositionStore Store, IntegrityWire Bounded, TimeProvider Clock, IMessageTypeCatalog? Catalog, StreamIntegrityOptions Integrity, string Requester, string Topic,
    Dictionary<Guid, (string Name, string Topic)> Origins);

  /// <summary>
  /// Sends one batch to its origin as a <see cref="RequestOriginPositions"/>. Returns the origin's name, or null when this
  /// service does not audit the origin, which is logged and not sent.
  /// </summary>
  private async Task<string?> _sendAsync(Wire wire, OriginPositionAsk ask, CancellationToken cancellationToken) {
    if (!wire.Origins.TryGetValue(ask.OriginServiceId, out var origin)) {
      LogNotAudited(_logger, ask.EventIds.Count, ask.OriginServiceId);
      return null;
    }
    // #2962: and, for the asked events it answered unknown before, all that is held from it under their composites.
    // #3010: a re-ask of children held already placed sends the held set of the asked ids' own prefixes.
    var held = ask.PlacementReask
      ? await wire.Store.HeldUnderPrefixesOfAsync(ask.OriginServiceId, ask.EventIds, cancellationToken).ConfigureAwait(false)
      : await wire.Store.HeldUnderAskedPrefixesAsync(ask.OriginServiceId, ask.EventIds, cancellationToken).ConfigureAwait(false);
    if (held.PrefixesLeftOut > 0) {
      LogHeldPrefixesLeftOut(_logger, held.PrefixesLeftOut, origin.Name, ask.OriginServiceId, OriginPositionStore.MAX_HELD_PER_PREFIX);
    }
    // #3215: an ask that does not fit the transport is asked in halves, each with the held events under its own prefixes.
    await wire.Bounded.PublishAsync(new RequestOriginPositions {
      RequesterService = wire.Requester,
      Topic = wire.Topic,
      EventIds = ask.EventIds,
      // #3087: a placed-child re-ask goes under the request its rows recorded; any other ask under one of its own.
      RequestId = ask.RequestId ?? TrackedGuid.New(),
      TypeRenderings = wire.Catalog is null
        ? null
        : await wire.Store.TypeRenderingsAsync(ask.EventIds, wire.Catalog, cancellationToken).ConfigureAwait(false),
      HeldUnderAskedPrefixes = held.Held,
      // #3345: a surplus ask says where each event is held, so the origin can tell what a purge of its stream covered.
      HeldPositions = ask.HeldPositions,
    }, new IntegrityWireAddress(origin.Name, origin.Topic, ask.OriginServiceId), cancellationToken)
      .ConfigureAwait(false);
    return origin.Name;
  }

  /// <summary>
  /// #3070: an origin that never announced that it names its composite children's ids is never asked, so its unresolved
  /// identity rows hold its seal for good. Once its oldest is <paramref name="after"/> old, it is named in one warning with
  /// its row count, once, so an operator upgrades it. Nothing times the rows out: the seal never passes unverified data.
  /// </summary>
  private void _nameUnannouncedOrigins(IReadOnlyList<IdentityUnresolvedReading> unresolved, TimeSpan after, DateTimeOffset now,
      OriginNotices notices) {
    foreach (var reading in unresolved) {
      if (!reading.NamesIds && now - reading.OldestLostAt >= after && notices.First(UNANNOUNCED, reading.OriginServiceId)) {
        LogUnannouncedOrigin(_logger, reading.OriginServiceName, reading.OriginServiceId, reading.Buckets, after);
      }
    }
  }

  // #3016: what a cycle dropped as a repeat of an ask it had already sent, counted and logged once per cycle.
  private void _reportRepeats(AskSources sources, StreamIntegrityMetrics? metrics) {
    if (sources.Repeats == 0) {
      return;
    }
    metrics?.DuplicateRequestsDropped.Add(sources.Repeats, new KeyValuePair<string, object?>("kind", "origin_positions"));
    LogRepeatsDropped(_logger, sources.Repeats);
  }

  // What the cycle's batches took and passed (#2862); #3217: the position walk's apart from the re-asks'.
  private sealed class WalkTally {
    public int Batches { get; private set; }
    public long Requested { get; private set; }
    public int WalkBatches { get; private set; }
    public long WalkRequested { get; private set; }
    public int PassedUnknown { get; private set; }
    public int PassedIneligible { get; private set; }

    public void Count(OriginPositionAsk ask, bool walk) {
      Batches++;
      WalkBatches += walk ? 1 : 0;
      PassedUnknown += ask.PassedUnknown;
      PassedIneligible += ask.PassedIneligible;
    }

    public void Asked(int events, bool walk) {
      Requested += events;
      WalkRequested += walk ? events : 0;
    }
  }

  // #2862: one line per cycle saying what it asked and what it passed, so a cycle that asked nothing because every held
  // event was answered unknown reads apart from one with nothing to fill.
  private OriginPositionFillCycle _ended(WalkTally walk, string status) {
    if (walk.Requested == 0 && walk.PassedUnknown == 0 && walk.PassedIneligible == 0) {
      LogNothingToFill(_logger, status);
    } else {
      LogCycle(_logger, status, walk.WalkRequested, walk.WalkBatches, walk.Requested - walk.WalkRequested, walk.Batches - walk.WalkBatches,
        walk.PassedUnknown, walk.PassedIneligible);
    }
    return new OriginPositionFillCycle(walk.Batches, walk.Requested, status) {
      PassedUnknown = walk.PassedUnknown,
      PassedIneligible = walk.PassedIneligible,
    };
  }

  /// <summary>
  /// The batches one cycle asks for, in order: the pending exclusions first (#2588), then the copies counted at an
  /// inherited place their origin has not confirmed (#2865, whose answer carries the place), then the children placed
  /// under their legacy ids without the origin's id (#3010), then the held rows the walk reaches. A source that answers nothing is not asked again in the cycle.
  /// #3217: the first three are the re-ask sources, which share a budget of their own; the walk has its own, so a re-ask
  /// backlog never takes the batches of the only source that fills a missing position. #3016: a batch naming the same events of the
  /// same origin as one the cycle already took (a walk whose lap pause passed inside the cycle starts over before the
  /// origin's answer to its first ask has arrived) comes back empty, so it is not sent, and is counted.
  /// </summary>
  private sealed class AskSources(
      IntegrityExclusionStore exclusions, OriginPositionStore store, OriginPositionFillOptions options, TimeProvider clock,
      SourceFailures failures) {
    private bool _exclusionsCaughtUp;
    private bool _placesCaughtUp;
    private bool _placedChildrenCaughtUp;
    private bool _surplusCaughtUp;
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);

    /// <summary>The batches this cycle dropped as repeats of one it had already taken.</summary>
    public int Repeats { get; private set; }

    /// <summary>#3010: the placed children this cycle asked again, which its stream-version asks leave out.</summary>
    public HashSet<Guid> PlacementReasked { get; } = [];

    /// <summary>#3217: the next batch of the re-ask sources, in their order; null once every one is caught up.</summary>
    public async Task<OriginPositionAsk?> NextReaskAsync(CancellationToken cancellationToken) =>
      _unrepeated(await _nextReaskAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>#3217: the position walk's next batch; null once no origin is due.</summary>
    public async Task<OriginPositionAsk?> NextWalkAsync(IReadOnlyCollection<Guid>? suppressRecheckStampOrigins, CancellationToken cancellationToken) =>
      _unrepeated(await _nextWalkAsync(suppressRecheckStampOrigins, cancellationToken).ConfigureAwait(false));

    private OriginPositionAsk? _unrepeated(OriginPositionAsk? ask) {
      if (ask is null || ask.EventIds.Count == 0
          || _taken.Add(ask.OriginServiceId.ToString("N") + ":" + string.Join(",", ask.EventIds.Select(id => id.ToString("N")).Order(StringComparer.Ordinal)))) {
        return ask;
      }
      Repeats++;
      return ask with { EventIds = [] };
    }

    // Round 11: each source asks through the cycle's isolation; one that fails answers nothing, so it is passed for the
    // rest of the cycle as one caught up is, and the next source is asked.
    private async Task<OriginPositionAsk?> _nextReaskAsync(CancellationToken cancellationToken) {
      if (!_exclusionsCaughtUp) {
        var exclusion = await failures.TryAsync(EXCLUSIONS, () =>
            exclusions.AskAsync(options.BatchSize, options.LapPause, clock.GetUtcNow(), cancellationToken))
          .ConfigureAwait(false);
        if (exclusion is not null) {
          return exclusion;
        }
        _exclusionsCaughtUp = true;
      }
      if (!_placesCaughtUp) {
        var places = await failures.TryAsync(PLACES, () =>
            store.AskPlacesAsync(options.BatchSize, options.UnknownRecheckAfter, clock.GetUtcNow(), cancellationToken))
          .ConfigureAwait(false);
        if (places is not null) {
          return places;
        }
        _placesCaughtUp = true;
      }
      if (!_placedChildrenCaughtUp) {
        // #3010: children placed under their legacy ids without the origin's id, in a stream recorded as a settled
        // identity difference, asked for the id again, at most three times. 1308: each ask reads a bounded part of the
        // identity streams, through the stream index.
        var placed = await failures.TryAsync(PLACED_CHILDREN, () =>
            store.AskPlacedChildrenAsync(options.BatchSize, options.PlacedChildReaskMaxRowsRead, options.UnknownRecheckAfter,
              clock.GetUtcNow(), cancellationToken))
          .ConfigureAwait(false);
        if (placed is not null) {
          PlacementReasked.UnionWith(placed.EventIds);
          return placed;
        }
        _placedChildrenCaughtUp = true;
      }
      if (!_surplusCaughtUp) {
        // #3266: positioned events of a sealed epoch this service holds more of than the origin folded, asked by id.
        var surplus = await failures.TryAsync(SURPLUS, () =>
            store.AskSurplusAsync(options.BatchSize, options.UnknownRecheckAfter, clock.GetUtcNow(), cancellationToken))
          .ConfigureAwait(false);
        if (surplus is not null) {
          return surplus;
        }
        _surplusCaughtUp = true;
      }
      return null;
    }

    private Task<OriginPositionAsk?> _nextWalkAsync(IReadOnlyCollection<Guid>? suppressRecheckStampOrigins, CancellationToken cancellationToken) {
      // #2862: a batch reads past the held rows it does not ask about, up to MaxRowsReadPerBatch. #3015: an event its origin
      // keeps answering unknown is asked on a backoff from the resolution bound on.
      return failures.TryAsync(WALK, () =>
          store.AskAsync(options.BatchSize, options.MaxRowsReadPerBatch, options.LapPause, options.UnknownRecheckAfter,
            options.UnknownAnswersBeforeResolution, options.UnknownRecheckBackoffFactor, clock.GetUtcNow(),
            suppressRecheckStampOrigins, cancellationToken));
    }
  }

  // The ask sources' names: the source tag of StreamIntegrityMetrics.OriginPositionFillSourceFailures, in the cycle's order.
  private const string TWINNED_CHILDREN = "twinned-children";
  private const string EXCLUSIONS = "exclusions";
  private const string PLACES = "places";
  private const string PLACED_CHILDREN = "placed-children";
  private const string SURPLUS = "surplus";
  private const string WALK = "walk";
  private const string REASK = "reask";
  private const string STREAM_VERSIONS = "stream-versions";

  /// <summary>
  /// Round 11 (#3068): the cycle's isolation of its ask sources. The placed-child re-ask timed out every cycle on a consumer
  /// holding a large lane of its origin, and the exception left the fill before the position walk and the stream-version
  /// asks ran, so neither moved while it kept failing. A source that throws is logged by name with its exception, counted,
  /// and answers nothing; cancellation is shutdown and propagates.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_APlacedChildAskThatFails_StillSendsTheWalksAndTheVersionAsks_AndCountsTheFailureAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_ShutdownDuringAnAsk_EndsTheCycle_AndIsNoSourceFailureAsync</tests>
  private sealed class SourceFailures(ILogger logger, StreamIntegrityMetrics? metrics) {
    /// <summary>The sources that failed this cycle, in the order they failed.</summary>
    public List<string> Failed { get; } = [];

    public Task<OriginPositionAsk?> TryAsync(string source, Func<Task<OriginPositionAsk?>> ask) => _tryAsync(source, ask, null);

    // #3281: a source that counts what it did rather than taking an ask; zero when it failed.
    public Task<int> TryAsync(string source, Func<Task<int>> work) => _tryAsync(source, work, 0);

    private async Task<T> _tryAsync<T>(string source, Func<Task<T>> work, T failed) {
      try {
        return await work().ConfigureAwait(false);
      } catch (OperationCanceledException) {
        throw;
      } catch (Exception ex) {
        Failed.Add(source);
        metrics?.OriginPositionFillSourceFailures.Add(1, new KeyValuePair<string, object?>("source", source));
        LogSourceFailed(logger, source, ex);
        return failed;
      }
    }
  }

  // #3086: the origins that answer unknown for nearly everything, each named once (fleet-wide) when first judged so.
  private async Task<HashSet<Guid>> _unanswerableAsync(
      OriginPositionStore store, Dictionary<Guid, (string Name, string Topic)> origins, CancellationToken cancellationToken) {
    var heavy = await store.UnknownHeavyAsync(cancellationToken).ConfigureAwait(false);
    foreach (var origin in heavy.Where(h => h.FirstReport)) {
      var name = origins.TryGetValue(origin.OriginServiceId, out var known) ? known.Name : origin.OriginServiceId.ToString();
      LogUnanswerable(_logger, name, origin.OriginServiceId, origin.Unknown, origin.Answered, origin.Since);
    }
    return [.. heavy.Select(h => h.OriginServiceId)];
  }

  // #3086: an ask of an origin that answers unknown for nearly everything, past the ordinary budget this cycle, is not
  // sent; the walk has passed its events, which wait for the next lap.
  private static bool _overOrdinaryBudget(HashSet<Guid> unanswerable, Dictionary<Guid, int> sent, Guid origin, int ordinary) {
    if (!unanswerable.Contains(origin)) {
      return false;
    }
    var batches = sent.GetValueOrDefault(origin) + 1;
    sent[origin] = batches;
    return batches > ordinary;
  }

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
    Message = "Origin '{OriginServiceName}' ({OriginServiceId}) answers unknown for nearly everything: {Unknown} of {Answered} " +
              "recent answers, since {Since}. It is not caught up with (its asks keep to the ordinary per-cycle budget), and the " +
              "events it answers unknown are not escalated one by one; an origin that rewrote its event ids would answer so. " +
              "The throttle clears on its own once its unknown share falls below the threshold " +
              "(Whizbang:StreamIntegrity:OriginPositionFill:UnknownHeavyRatio, #3086)")]
  private static partial void LogUnanswerable(ILogger logger, string originServiceName, Guid originServiceId, long unknown, long answered,
    DateTimeOffset since);

  // #3008 (F1): the rewinds the catch-up's fills flag land on the perspective drain; while too many wait, the cycle keeps
  // to the base budget. Read only when catching up.
  private async Task<int> _heldForRewindsAsync(
      OriginPositionStore store, OriginPositionFillOptions options, int budget, CancellationToken cancellationToken) {
    if (budget <= options.MaxBatchesPerCycle) {
      return budget;
    }
    var pendingRewinds = await store.PendingRewindsAsync(options.CatchUpMaxPendingRewinds, cancellationToken).ConfigureAwait(false);
    if (pendingRewinds < options.CatchUpMaxPendingRewinds) {
      return budget;
    }
    LogCatchUpHeldForRewinds(_logger, options.MaxBatchesPerCycle, budget, pendingRewinds);
    return options.MaxBatchesPerCycle;
  }

  // #2817: the base budget, or a catch-up budget once one origin's backlog reaches the mark. #2862: the catch-up budget is
  // what drains the whole backlog within CatchUpTarget at the cycle's interval, never below the base and never above
  // CatchUpMaxBatchesPerCycle. The batch size is the same either way, so each answer's fill stays as small as a normal one;
  // only the requests per cycle grow.
  private int _budget(OriginPositionFillOptions options, IReadOnlyList<(Guid OriginServiceId, long Unfilled)> unfilled, TimeSpan interval) {
    var (largestOrigin, largestUnfilled) = unfilled.OrderByDescending(u => u.Unfilled).FirstOrDefault();
    if (largestUnfilled < options.CatchUpBacklog) {
      return options.MaxBatchesPerCycle;
    }
    var cycles = interval > TimeSpan.Zero ? Math.Max(1, (long)(options.CatchUpTarget / interval)) : 1;
    var backlog = unfilled.Sum(u => u.Unfilled);
    var needed = (backlog + ((long)options.BatchSize * cycles) - 1) / ((long)options.BatchSize * cycles);
    var budget = (int)Math.Clamp(needed, options.MaxBatchesPerCycle, Math.Max(options.MaxBatchesPerCycle, options.CatchUpMaxBatchesPerCycle));
    LogCatchingUp(_logger, budget, largestOrigin, largestUnfilled, options.CatchUpBacklog, backlog, options.CatchUpTarget);
    return budget;
  }

  private OriginPositionFillCycle _skipped(string status) {
    LogSkipped(_logger, status);
    return new OriginPositionFillCycle(0, 0, status);
  }

  [LoggerMessage(EventId = 10, Level = LogLevel.Information,
    Message = "Origin-position fill keeps to its base budget of {Budget} request(s) instead of catching up with {CatchUpBudget}: " +
              "at least {PendingRewinds} perspective rewind(s) its fills flagged still wait for the perspective drain " +
              "(Whizbang:StreamIntegrity:OriginPositionFill:CatchUpMaxPendingRewinds, #3008)")]
  private static partial void LogCatchUpHeldForRewinds(ILogger logger, int budget, int catchUpBudget, long pendingRewinds);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Asked origin '{OriginServiceName}' ({OriginServiceId}) for the commit sequences of {Count} received event(s) " +
              "stored without one; lap ended: {LapEnded} (#2544)")]
  static partial void LogAsked(ILogger logger, int count, string originServiceName, Guid originServiceId, bool lapEnded);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "{Count} received event(s) from origin {OriginServiceId} are stored without its commit sequence, but this " +
              "service does not audit that origin (no checkpoint with a request address), so they are not asked for (#2544)")]
  static partial void LogNotAudited(ILogger logger, int count, Guid originServiceId);

  [LoggerMessage(EventId = 8, Level = LogLevel.Information,
    Message = "Asked origin '{OriginServiceName}' ({OriginServiceId}) for the stream versions of {Count} received event(s) " +
              "stored without one (#2994)")]
  static partial void LogAskedVersions(ILogger logger, int count, string originServiceName, Guid originServiceId);

  [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Origin position fill {Status}")]
  static partial void LogSkipped(ILogger logger, string status);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property.")]
  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Origin position fill catching up: this cycle sends up to {Budget} request(s), as origin {OriginServiceId} " +
              "holds {Unfilled} received event(s) without a position, at or above the catch-up mark of {CatchUpBacklog}; " +
              "{Backlog} in all, sized to drain within {CatchUpTarget} (#2817, #2862)")]
  static partial void LogCatchingUp(ILogger logger, int budget, Guid originServiceId, long unfilled, long catchUpBacklog, long backlog,
    TimeSpan catchUpTarget);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "A generated structured log message: each value is its own searchable property.")]
  [LoggerMessage(EventId = 5, Level = LogLevel.Information,
    Message = "Origin position fill {Status}: the walk asked about {WalkRequested} received event(s) in {WalkBatches} batch(es), " +
              "the re-asks about {ReaskRequested} in {ReaskBatches} batch(es); passed " +
              "{PassedUnknown} already answered unknown (asked again after the recheck interval, which grows past the " +
              "resolution bound) and {PassedIneligible} " +
              "that no integrity comparison reads (never asked) (#2862, #3217)")]
  static partial void LogCycle(ILogger logger, string status, long walkRequested, int walkBatches, long reaskRequested, int reaskBatches,
    int passedUnknown, int passedIneligible);

  [LoggerMessage(EventId = 15, Level = LogLevel.Information,
    Message = "Origin position walk tick {Status}: the walk asked about {Requested} received event(s) in {Batches} batch(es); " +
              "{Outstanding} walk request(s) wait for their answers to be filled, of at most {MaxOutstanding} (#3217)")]
  static partial void LogWalkTick(ILogger logger, string status, long requested, int batches, int outstanding, int maxOutstanding);

  [LoggerMessage(EventId = 16, Level = LogLevel.Information,
    Message = "Origin position walk asked nothing this tick: {Outstanding} walk request(s) wait for their answers to be filled, " +
              "at the bound of {MaxOutstanding} (Whizbang:StreamIntegrity:OriginPositionFill:MaxOutstandingWalkAsks); it asks " +
              "again as the integrity drain fills them (#3217)")]
  static partial void LogWalkHeld(ILogger logger, int outstanding, int maxOutstanding);

  [LoggerMessage(EventId = 17, Level = LogLevel.Debug, Message = "Origin position walk tick {Status}: nothing to ask (#3217)")]
  static partial void LogWalkNothingToAsk(ILogger logger, string status);

  [LoggerMessage(EventId = 6, Level = LogLevel.Debug,
    Message = "Origin position fill {Status}: nothing to fill (#2862)")]
  static partial void LogNothingToFill(ILogger logger, string status);

  [LoggerMessage(EventId = 9, Level = LogLevel.Information,
    Message = "Origin position fill dropped {Repeats} batch(es) that named the same events of the same origin as an ask " +
              "already sent this cycle: one request per origin, events and kind per cycle (#3016)")]
  static partial void LogRepeatsDropped(ILogger logger, int repeats);

  [LoggerMessage(EventId = 12, Level = LogLevel.Warning,
    Message = "Origin '{OriginServiceName}' ({OriginServiceId}) never announced that it names its composite children's ids, " +
              "so it is never asked for them: {Buckets} unresolved identity row(s) of its have held its seal here for longer " +
              "than {After}. Upgrade that origin to a release that announces it in its addressed-delivery hello; nothing times " +
              "these rows out (#3070)")]
  static partial void LogUnannouncedOrigin(ILogger logger, string originServiceName, Guid originServiceId, long buckets, TimeSpan after);

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "Origin position fill: its {Source} ask failed, so this cycle asks nothing more of it; the other sources and " +
              "the stream-version asks still run, and it is asked again next cycle (#3068)")]
  static partial void LogSourceFailed(ILogger logger, string source, Exception exception);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "{Count} composite prefix(es) of events origin '{OriginServiceName}' ({OriginServiceId}) answered unknown hold " +
              "{Bound} or more events from it, so what is held under them is not sent and the children there stay unknown: " +
              "the origin places a composite's children only by an exact correspondence with all of them (#2962)")]
  static partial void LogHeldPrefixesLeftOut(ILogger logger, int count, string originServiceName, Guid originServiceId, int bound);
}
