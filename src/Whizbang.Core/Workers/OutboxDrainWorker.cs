// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;

namespace Whizbang.Core.Workers;

/// <summary>
/// Per-stream-id outbox drainer. Reads a stream_id from <see cref="IOutboxDrainChannel"/>,
/// calls <see cref="IWorkCoordinator.FetchOutboxBatchAsync"/> to pull all leased messages for
/// that stream, publishes each in stream-FIFO order via <see cref="IMessagePublishStrategy"/>,
/// and enqueues completion (or failure) via the per-category channels.
/// </summary>
/// <remarks>
/// <para>
/// Restores the archive-specified poller-vs-drainer split. The poller (<c>ClaimWorker</c>)
/// emits stream_ids only — small payload, cheap empty polls. This drainer fetches the actual
/// message bodies on demand and enforces per-stream FIFO automatically via channel-reader
/// semantics (one drainer task per stream_id at a time).
/// </para>
/// <para>
/// The only outbox publish path: the channel-based publisher it replaced is removed (#3397). Lifecycle hooks
/// (PreOutboxDetached/Inline, PostOutboxDetached/Inline) and security context propagation are
/// fired around each publish, as the sibling <see cref="InboxDispatchWorker"/> does for the inbox.
/// Optional dependencies (deserializer + receptor registry):
/// when absent, lifecycle invocation no-ops and the worker degrades to publish-and-complete.
/// Skipped entirely for event-store-only messages (null destination) — those rows exist for
/// event store persistence and don't transit transport.
/// </para>
/// <para>
/// On a host with no transport (the registered <see cref="IMessagePublishStrategy"/> reports
/// <see cref="IMessagePublishStrategy.IsConfigured"/> false) the worker still runs (#3408): it delivers the schedule
/// occurrences that have no destination, whose only delivery is here, and leaves every other row as it found it.
/// <see cref="OutboxDrainWorkerOptions.Enabled"/> set to false is what turns the worker off.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PoisonOutboxLoopSqlTests.cs</tests>
public sealed partial class OutboxDrainWorker : BackgroundService {
  /// <summary>
  /// The detached lifecycle stages this worker started and that are still running. Its stop waits for them, so they finish,
  /// and report a failure, while the services they resolve are still alive (#1721).
  /// </summary>
  internal DetachedLifecycleWork DetachedWork { get; } = new();

  private readonly IServiceScopeFactory _scopeFactory;
  private readonly IServiceInstanceProvider _instanceProvider;
  private readonly IOutboxDrainChannel _drainChannel;
  private readonly IOutboxCompletionChannel _completionChannel;
  // #3018: the pre-fire hook's gate, asked about each schedule occurrence before anything of it runs. Resolved from
  // the host's services when the first occurrence arrives (every host registers one; the default proceeds), so the
  // worker's constructor is unchanged.
  private IOccurrencePublishGate? _occurrenceGate;

  /// <summary>The gate a test hands the worker in place of the host's.</summary>
  internal IOccurrencePublishGate? OccurrenceGate { get; init; }
  private readonly IFailureChannel _failureChannel;
  private readonly IMessagePublishStrategy _publishStrategy;
  private readonly OutboxDrainWorkerOptions _options;
  private readonly Whizbang.Core.Execution.IConcurrencyGovernor _governor;
  // Cross-stream publish accumulator. Streams drain concurrently at up to the governor's width,
  // so this is shared and guarded: a stream's rows are appended contiguously under the lock,
  // which keeps each stream's order intact within and across batch boundaries (batches publish
  // in the order they are taken).
  private readonly Lock _publishBatchLock = new();
  private readonly List<OutboxBatchRow> _publishAccumulator = [];

  /// <summary>
  /// Per drain cycle (#917): the last message published on each routable stream, the cursor a stream
  /// is continued from. Cleared at the start of each cycle and taken by each continuation round.
  /// </summary>
  private readonly ConcurrentDictionary<Guid, OutboxStreamCursor> _publishedThrough = new();

  /// <summary>
  /// Per drain cycle (#917): the drain keys of streams on which a row failed to publish. A stream in
  /// here publishes nothing more this cycle and is never continued: the rows behind the failure stay
  /// where they are, and the failure's report releases them to be retried after it, in order.
  /// A schedule occurrence that is waiting stops its stream the same way (#3394): one whose only delivery
  /// failed, and one the pre-fire gate deferred to a later time. Nothing reads this set but the three
  /// places that stop a stream (a batch being built, a stream's drain loop, the continuation), so a
  /// deferral recorded here reports no failure.
  /// </summary>
  private readonly ConcurrentDictionary<Guid, byte> _failedStreams = new();
  private readonly JsonSerializerOptions _jsonOptions;
  private readonly ILogger<OutboxDrainWorker> _logger;
  private readonly DatabaseFailureEscalation _databaseFailures;

  /// <summary>The tracker this worker's transient database failures are reported to (#1986).</summary>
  internal DatabaseFailureEscalation DatabaseFailures => _databaseFailures;
  private readonly ILifecycleMessageDeserializer _lifecycleMessageDeserializer;
  private readonly IReceptorRegistryQuery _receptorRegistry;
  private readonly IReceptorRegistry _runtimeReceptorRegistry;
  // v0.502 slice C.4b — optional DLQ persistence + generation tag. When both wired, rows
  // whose Attempts exceed OutboxDrainWorkerOptions.MaxOutboxAttempts get moved into
  // wh_dead_letters via IDeadLetterStore.MoveAsync before any publish attempt.
  private readonly IDeadLetterStore _deadLetterStore;
  private readonly LogLevel _deadLetterLevel;
  private readonly IGenerationProvider _generationProvider;
  private readonly Whizbang.Core.Observability.DeadLetterMetrics? _dlqMetrics;
  // #1558: the lease a held row's renewal extends it by, while the transport reports not ready.
  private readonly int _holdLeaseSeconds;
  // #3408: no transport is registered. The drain then delivers only what needs none, a schedule occurrence with no
  // destination, and leaves every other row as it found it (_leftForATransport).
  private readonly bool _noTransport;
  // Slice 26.6b: cached local service identity from wh_service_config; resolved once
  // on first drain and reused for envelope publish-time
  // injection. Guid.Empty until resolved.
  private Guid _localServiceId;
  // Idle-state tracking for fixture cleanup-between-tests coordination. Mirrors the
  // PerspectiveWorker contract so fixtures can wait deterministically
  // for the drain pipeline to quiesce before truncating tables.
  private volatile bool _isIdle = true;

  /// <summary>
  /// True when the worker is currently between batches with no pending stream_ids to drain.
  /// Fixtures read it to know the outbox publish path has quiesced.
  /// </summary>
  /// <docs>operations/workers/publisher-worker</docs>
  public bool IsIdle => _isIdle;

  /// <summary>
  /// Fires on the idle → active transition (a non-empty batch starts processing).
  /// </summary>
  public event WorkProcessingStartedHandler? OnWorkProcessingStarted;

  /// <summary>
  /// Fires on the active → idle transition (a batch finishes and no more stream_ids are
  /// immediately pending in the drain channel). Use this in test fixtures to wait
  /// deterministically for the drain pipeline to quiesce.
  /// </summary>
  /// <docs>operations/workers/publisher-worker</docs>
  public event WorkProcessingIdleHandler? OnWorkProcessingIdle;

  /// <summary>
  /// Fired once per successful transport publish (after <see cref="IMessagePublishStrategy.PublishAsync"/>
  /// returns <c>Success = true</c>, before the completion is enqueued). Public hook by design:
  /// production code can wire post-publish observability or test fixtures can wire deterministic
  /// completion signals.
  /// </summary>
  /// <docs>operations/workers/publisher-worker</docs>
  public event OutboxMessagePublishedHandler? OnOutboxMessagePublished;

  /// <summary>
  /// Fired after each pass the worker holds because the transport reported not ready (#1558): nothing was
  /// published, the rows this instance holds on the offered streams kept their leases (renewed by
  /// <see cref="LeaseRenewalWorkerOptions.LeaseSeconds"/>), and no attempt was charged. The streams are offered
  /// again by the next claim poll and publish once <see cref="IMessagePublishStrategy.IsReadyAsync"/> reports ready.
  /// Public by design: a monitor can count held passes, and a test can wait on the hold itself.
  /// </summary>
  /// <docs>extending/extensibility/custom-health-checks#whizbang-extension-point-itransportreadinesscheck</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTransportReadinessTests.cs:NotReady_HoldsTheRowsWithLeasesRenewed_ThenPublishesThemOnceReadyAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTransportReadinessTests.cs:NotReady_WithDefaultRenewalOptions_RenewsForTheDefaultLeaseAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTransportReadinessTests.cs:NotReady_StreamWithNothingHeldHere_RenewsNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTransportReadinessTests.cs:NotReady_WithNoHeldSubscriber_StillRenewsTheLeasesAndCompletesThePassAsync</tests>
  public event OutboxPublishHeldHandler? OnOutboxPublishHeld;

  /// <summary>Keyed-service key under which this worker's concurrency governor is registered. A host
  /// that registers its own governor under this key before AddWhizbang wins; the framework default
  /// is added with TryAdd and built by <see cref="CreateDefaultGovernor"/>.</summary>
  public const string GOVERNOR_KEY = "outbox-drain";

  /// <summary>
  /// The governor a host gets when it supplies none: self-tuning, starting at the configured width.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The band is derived from <see cref="OutboxDrainWorkerOptions.MaxConcurrentStreams"/>:
  /// </para>
  /// <list type="bullet">
  ///   <item><description><b>Ceiling = the configured value.</b> The option is named MAXIMUM, and an
  ///   adaptive default that grows past an explicit operator bound is how a slow drain becomes
  ///   someone else's connection-pool exhaustion. Operators who want more headroom raise the
  ///   option — the governor does not get to overrule them.</description></item>
  ///   <item><description><b>Start = the configured value.</b> Cycle one behaves exactly like the
  ///   constant this replaces. Starting lower would narrow every deployment on the restart that
  ///   picks up the upgrade — a throughput regression arriving disguised as an improvement.</description></item>
  ///   <item><description><b>Floor = a quarter of it.</b> Enough room to yield meaningfully when the
  ///   shared resource pushes back, without collapsing to serial and taking hours to climb out.</description></item>
  /// </list>
  /// <para>
  /// So adaptation is downward-first and earned in both directions: it gives width back under
  /// sustained throughput decline and takes it back as throughput recovers. That asymmetry is
  /// deliberate — overshoot costs a shared resource everyone depends on, while undershoot costs
  /// only this worker's own latency.
  /// </para>
  /// </remarks>
  public static Whizbang.Core.Execution.IConcurrencyGovernor CreateDefaultGovernor(OutboxDrainWorkerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var configured = Math.Max(1, options.MaxConcurrentStreams);
    return new Whizbang.Core.Execution.ThroughputGovernor(
      floor: Math.Max(1, configured / 4),
      ceiling: configured,
      start: configured);
  }


  /// <summary>Constructor.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Worker has many cooperating DI-injected dependencies by design; bundling them into a container type would add indirection without reducing coupling.")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0290:Use primary constructor", Justification = "Explicit constructor required because dotnet format's IDE0290 rewrite collided with the leading [SuppressMessage] attribute + multi-paragraph XML doc, producing CS1587. Keeping explicit form.")]
  public OutboxDrainWorker(
    IServiceScopeFactory scopeFactory,
    IServiceInstanceProvider instanceProvider,
    IOutboxDrainChannel drainChannel,
    IOutboxCompletionChannel completionChannel,
    IFailureChannel failureChannel,
    IOptions<OutboxDrainWorkerOptions> options,
    JsonSerializerOptions jsonOptions,
    ILogger<OutboxDrainWorker> logger,
    IMessagePublishStrategy publishStrategy,
    ILifecycleMessageDeserializer lifecycleMessageDeserializer,
    IReceptorRegistryQuery receptorRegistry,
    IReceptorRegistry runtimeReceptorRegistry,
    IDeadLetterStore deadLetterStore,
    IGenerationProvider generationProvider,
    [FromKeyedServices(GOVERNOR_KEY)] Whizbang.Core.Execution.IConcurrencyGovernor governor,
    IOptions<LeaseRenewalWorkerOptions> leaseRenewalOptions,
    Whizbang.Core.Observability.DeadLetterMetrics? dlqMetrics = null,
    Whizbang.Core.Observability.GovernorMetrics? governorMetrics = null,
    DeadLetterLoggingOptions? deadLetterLogging = null,
    TimeProvider? timeProvider = null,
    DatabaseFailureEscalationOptions? databaseFailureEscalation = null) {
    _deadLetterLevel = DeadLetterLog.LevelFrom(deadLetterLogging);
    ArgumentNullException.ThrowIfNull(scopeFactory);
    _scopeFactory = scopeFactory;
    ArgumentNullException.ThrowIfNull(instanceProvider);
    _instanceProvider = instanceProvider;
    ArgumentNullException.ThrowIfNull(drainChannel);
    _drainChannel = drainChannel;
    ArgumentNullException.ThrowIfNull(completionChannel);
    _completionChannel = completionChannel;
    ArgumentNullException.ThrowIfNull(failureChannel);
    _failureChannel = failureChannel;
    _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    // Turn-key observability: whatever governor is in play — the keyed adaptive default or a host
    // supplied strategy under the same key — is wrapped so its decisions and their inputs reach OpenTelemetry with no
    // consumer wiring. A concurrency controller nobody can see is one nobody can debug.
    _governor = governorMetrics is null
      ? governor
      : new Whizbang.Core.Execution.ObservedConcurrencyGovernor("outbox-drain", governor, governorMetrics);
    ArgumentNullException.ThrowIfNull(jsonOptions);
    _jsonOptions = jsonOptions;
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
    // #1986: a run of transient database failures logs one Error past the threshold, and one line when it ends.
    _databaseFailures = new DatabaseFailureEscalation(
      nameof(OutboxDrainWorker), databaseFailureEscalation ?? new DatabaseFailureEscalationOptions(),
      timeProvider ?? TimeProvider.System, logger);
    _publishStrategy = publishStrategy;
    _noTransport = !publishStrategy.IsConfigured;
    _lifecycleMessageDeserializer = lifecycleMessageDeserializer;
    _receptorRegistry = receptorRegistry;
    _runtimeReceptorRegistry = runtimeReceptorRegistry;
    _deadLetterStore = deadLetterStore;
    _generationProvider = generationProvider;
    _dlqMetrics = dlqMetrics;
    ArgumentNullException.ThrowIfNull(leaseRenewalOptions);
    _holdLeaseSeconds = leaseRenewalOptions.Value.LeaseSeconds;
  }

  /// <inheritdoc />
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Worker ExecuteAsync orchestrates drain channel polling, per-stream dispatch, and shutdown propagation; the branches are tightly coupled and inlining them keeps the lease/in-flight invariants visible at one site.")]
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _options.MaxPerStream);

    if (!_options.Enabled) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      LogStopped(_logger);
      return;
    }
    if (_noTransport) {
      // #3408: the worker still runs. A schedule occurrence with no destination is delivered here and needs no
      // transport; every row that needs one is left as it is.
      LogNoTransportRegistered(_logger);
    }

    // Slice 26.6b: resolve local service identity once for the worker lifetime. Used
    // when injecting envelope SourceServiceId at publish-time; falls back to Guid.Empty
    // for legacy coordinators that don't track service identity.
    var startupLookupFailed = false;
    try {
      await using var initScope = _scopeFactory.CreateAsyncScope();
      var initCoordinator = initScope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      _localServiceId = await initCoordinator.GetLocalServiceIdAsync(stoppingToken);
    } catch (OperationCanceledException) {
      return;
    } catch (Exception ex) {
      // Best-effort: leave _localServiceId at Guid.Empty if the lookup fails. Downstream
      // consumers' SQL trigger then COALESCEs to their own local service. But say so: a swallowed
      // failure here is indistinguishable from the legacy path this fallback was written for, and
      // the consequence — every envelope this instance publishes carries an empty SourceServiceId —
      // is invisible everywhere else (issue #630).
      _localServiceId = Guid.Empty;
      startupLookupFailed = true;
      LogLocalServiceIdLookupFailed(_logger, ex);
    }
    if (!startupLookupFailed && _localServiceId == Guid.Empty) {
      // A lookup that returned nothing is as invisible as one that threw, and until now it was also
      // permanent: the worker never asked again, so an empty answer at startup stamped an empty
      // source id on every envelope for the life of the process (issue #727). Say so here; the
      // batch loop retries. The throwing case above already warned, so it is not repeated.
      LogLocalServiceIdEmptyAtStartup(_logger);
    }

    var batcher = new SlidingWindowBatcher<Guid>(_drainChannel.Reader, _options.Batcher);
    try {
      await foreach (var batch in batcher.ReadBatchesAsync(stoppingToken)) {
        // Idle → active: each non-empty batch represents work.
        _setIdleState(active: true);
        try {
          await _ensureLocalServiceIdAsync(stoppingToken);
          // Dedupe within the batch — ClaimWorker may emit the same stream_id multiple times in
          // one window (rapid heartbeats during burst load). Each unique stream is drained once.
          //
          // The whole deduped batch is fetched with a SINGLE multi-stream FetchOutboxBatchAsync
          // call, then published per-stream in C#. Cross-stream publishing stays parallel
          // (see _drainStreamBatchAsync) — that concurrency is a separate, still-required fix.
          var distinctStreams = new HashSet<Guid>(batch);
          if (distinctStreams.Count > 0) {
            // #3408: with no transport there is no readiness to wait on; the pass sends nothing.
            if (_noTransport || await _publishStrategy.IsReadyAsync(stoppingToken)) {
              _publishedThrough.Clear();
              _failedStreams.Clear();
              await _drainStreamBatchAsync([.. distinctStreams], stoppingToken);
              // #917: move the streams on from the lease they already hold rather than waiting a claim
              // cycle per run.
              await _continueStreamsAsync(stoppingToken);
            } else {
              // #1558: a transport that reported not ready is handed nothing; the rows wait, leased.
              await _holdForTransportAsync([.. distinctStreams], stoppingToken);
            }
          }
          _databaseFailures.Succeeded();
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
          throw;
        } catch (Exception ex) {
          // The mirror of InboxDrainWorker's batch guard, which this worker never had: the per-stream
          // path isolates its own failures, but the batch envelope around it — the identity lookup,
          // the fetch, the publish flush in its own finally — did not, and anything from there left
          // ExecuteAsync and stopped the host under the default StopHost behavior. Outbox rows are
          // durable and the claim backstop re-offers the streams, so reporting and continuing loses
          // nothing; the classifier decides whether the line names the database or a defect. A
          // continuation that lost a deadlock does not get here until its own retries are spent
          // (_continueRoundAsync, #936): the claim backstop is the last resort, not the first.
          WorkerLoopRecovery.Report(ex,
            (transient, cause) => {
              LogTransientBatchDrainFailed(_logger, transient.Reason, transient.SqlStateOrNone, cause);
              _databaseFailures.Failed(transient);
            },
            cause => LogBatchDrainFailed(_logger, cause));
        } finally {
          // Active → idle: batch done. If more stream_ids arrived during processing the
          // next batcher iteration will rapidly flip us back to active — the fixture's
          // race-aware idle-handler subscribe pattern handles that.
          _setIdleState(active: false);
        }
      }
    } catch (OperationCanceledException) {
      // expected on shutdown
    } finally {
      _setIdleState(active: false);
    }

    LogStopped(_logger);
  }

  /// <summary>
  /// Holds a batch's streams while the transport reports not ready (#1558). Nothing is published and no
  /// failure is reported, so no attempt is charged: an attempt is charged when a row is claimed again,
  /// which happens after a failure's report releases it or its lease lapses. The rows this instance
  /// holds on the streams keep their leases, renewed here, and the claim offers the streams again on its
  /// next poll (it re-emits every stream whose rows this instance holds), when they publish if the
  /// transport is ready by then.
  /// </summary>
  /// <remarks>
  /// Every held row is renewed, not one page of each stream: the claim can lease more of a stream than the
  /// drain's per-stream page, and a row left out would lapse and be charged on its re-claim.
  /// </remarks>
  private async Task _holdForTransportAsync(IReadOnlyList<Guid> streamIds, CancellationToken ct) {
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var rows = await coordinator.FetchOutboxBatchAsync(
      streamIds, _instanceProvider.InstanceId, int.MaxValue, maxBytes: null, ct);
    Guid[] held = [.. rows.Select(r => r.MessageId)];
    if (held.Length > 0) {
      // #1852: renewed as this instance. A row another instance claimed between the fetch and the renewal is not
      // renewed, and is not held here.
      var notHeld = await coordinator.RenewHeldLeasesAsync(
        WorkCategory.Outbox, _instanceProvider.InstanceId, held, _holdLeaseSeconds, ct);
      held = [.. held.Except(notHeld)];
    }
    LogPublishHeldTransportNotReady(_logger, streamIds.Count, held.Length);
    OnOutboxPublishHeld?.Invoke(new OutboxPublishHeldEvent { StreamIds = streamIds, HeldMessageIds = held });
  }

  /// <summary>
  /// Idempotent transition helper. Fires the matching event ONLY on the actual
  /// transition, not on repeated same-state calls — so a test fixture's handler is
  /// invoked exactly once per state change.
  /// </summary>
  private void _setIdleState(bool active) {
    var nextIdle = !active;
    if (_isIdle == nextIdle) {
      return;
    }
    _isIdle = nextIdle;
    if (nextIdle) {
      OnWorkProcessingIdle?.Invoke();
    } else {
      OnWorkProcessingStarted?.Invoke();
    }
  }

  /// <summary>
  /// The configured byte budget, or null when disabled. Non-positive is treated as "off" so a
  /// misconfigured zero cannot silently starve every fetch down to one row per stream.
  /// </summary>
  private long? _byteBudget() =>
    _options.MaxBytesPerStream is > 0 ? _options.MaxBytesPerStream : null;

  /// <summary>
  /// Drains a whole batch of stream_ids with ONE multi-stream fetch, then publishes each
  /// stream's rows concurrently.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <c>fetch_outbox_batch</c> is built for this: it takes <c>p_stream_ids UUID[]</c>, ranks with
  /// <c>ROW_NUMBER() OVER (PARTITION BY o.stream_id ...)</c>, and caps <c>p_max_per_stream</c>
  /// per stream. Issuing it once per stream wastes far more than N round-trips — there is no
  /// index on <c>wh_outbox(stream_id)</c>, so each call scans every unpublished row and discards
  /// the ones belonging to other streams. Draining N streams that way costs N full scans of the
  /// same working set to return N rows, plus N query plans. A deployment measurement showed this
  /// dominating database time during startup while the queue was effectively empty.
  /// <see cref="InboxDrainWorker"/> already batches its mirror call for the same reason.
  /// </para>
  /// <para>
  /// Cross-stream publishing stays parallel (capped by
  /// <c>MaxConcurrentStreams</c>): a serial foreach previously collapsed throughput on an import
  /// with many pending streams. Per-stream FIFO is preserved inside each task; different streams
  /// have no ordering relationship. Batching the FETCH and parallelizing the PUBLISH are
  /// independent — this keeps both.
  /// </para>
  /// <para>
  /// Streams that filled their per-stream cap continue into the normal loop-until-empty path to
  /// drain the tail, so a large stream is never short-changed by the shared batch page.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  private async Task _drainStreamBatchAsync(IReadOnlyList<Guid> streamIds, CancellationToken ct) {
    foreach (var sid in streamIds) {
      _drainChannel.MarkDraining(sid);
    }
    try {
      IReadOnlyList<OutboxBatchRow> rowsRaw;
      try {
        using var scope = _scopeFactory.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
        rowsRaw = await coordinator.FetchOutboxBatchAsync(
          streamIds, _instanceProvider.InstanceId, _options.MaxPerStream, _byteBudget(), ct);
      } catch (Exception ex) when (!ct.IsCancellationRequested) {
        // One batched fetch means one shared failure: a single poisoned stream would take its
        // siblings down with it, losing the per-stream fault isolation the old fan-out gave for
        // free. Degrade to per-stream fetches for this batch so the bad stream is contained and
        // every healthy sibling still drains. Rare path — the fast path stays batched.
        LogBatchFetchFellBackToPerStream(_logger, streamIds.Count, ex);
        await _drainStreamsIndividuallyAsync(streamIds, ct);
        return;
      }

      if (rowsRaw.Count == 0) {
        return;
      }

      // Group by the same drain key the SQL matches on: stream_id when routable, else
      // message_id (fetch_outbox_batch treats both NULL and Guid.Empty stream_ids as
      // "look me up by message_id" — the documented singleton-stream sentinel).
      var perStream = rowsRaw
        .GroupBy(_drainKey)
        .ToDictionary(g => g.Key, g => (IReadOnlyList<OutboxBatchRow>?)[.. g]);

      await _drainEachAsync(perStream, ct);
    } finally {
      // Always release the markers, even if the batched fetch threw before any dispatch —
      // otherwise the channel believes these streams are permanently mid-drain and
      // ClaimWorker's IsInFlight check stops re-offering them.
      foreach (var sid in streamIds) {
        _drainChannel.MarkDrained(sid);
      }
    }
  }

  /// <summary>
  /// Fallback for a failed batched fetch: drain each stream with its own fetch so a single
  /// failing stream is isolated from its siblings. This is the pre-batching behaviour, kept as
  /// the error path only.
  /// </summary>
  private Task _drainStreamsIndividuallyAsync(IReadOnlyList<Guid> streamIds, CancellationToken ct) =>
    // No prefetched page for any stream — each drains with its own fetch.
    _drainEachAsync(streamIds.Select(id => KeyValuePair.Create(id, (IReadOnlyList<OutboxBatchRow>?)null)), ct);

  /// <summary>
  /// Drains each entry concurrently — capped by <c>MaxConcurrentStreams</c>, with per-stream
  /// error isolation so one stream's failure never stops its siblings. The batched and fallback
  /// paths differ only in whether an entry carries a prefetched page, so both route through here.
  /// </summary>
  private async Task _drainEachAsync(
      IEnumerable<KeyValuePair<Guid, IReadOnlyList<OutboxBatchRow>?>> work, CancellationToken ct, bool fetchTail = true) {
    // Materialized so the governor learns how much was actually waiting — a count it cannot get
    // from a lazily-enumerated sequence.
    var batch = work as IReadOnlyCollection<KeyValuePair<Guid, IReadOnlyList<OutboxBatchRow>?>>
                ?? [.. work];

    // Width is read PER CYCLE, never captured once: that is the granularity an adaptive strategy
    // acts on, so a burst arriving between cycles can widen the next one.
    var parallelOpts = new ParallelOptions {
      MaxDegreeOfParallelism = Math.Max(1, _governor.CurrentWidth),
      CancellationToken = ct,
    };

    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    var completed = 0;
    try {
      await _drainBatchAsync(batch, parallelOpts, () => Interlocked.Increment(ref completed), fetchTail)
        .ConfigureAwait(false);
    } finally {
      // Ship the remainder even when the cycle threw. Rows already accumulated have been claimed
      // and leased; stranding them in memory would let their leases lapse and spend a retry attempt
      // they never used.
      //
      // Deliberately NOT wrapped in a catch. PublishBulkAsync routes every failure to the failure
      // channel itself and propagates only OperationCanceledException on cancellation — which must
      // keep propagating so a stopping host unwinds promptly. A catch here would be unreachable
      // for anything else and would swallow the one exception that should escape.
      await _flushPublishBatchAsync(ct).ConfigureAwait(false);
      // Reported even when the cycle threw: a governor that only learns from successful cycles is
      // blind to exactly the conditions it exists to back away from.
      _governor.Observe(new Whizbang.Core.Execution.GovernorSignal(
        QueuedItems: batch.Count,
        Contended: false,
        Elapsed: System.Diagnostics.Stopwatch.GetElapsedTime(started),
        // Completions, not depth. Depth is what was WAITING and says nothing about what got done —
        // a governor tuning on depth/time would be acting on a number that is not throughput.
        CompletedItems: Volatile.Read(ref completed)));
    }
  }

  /// <summary>The drain proper, split out so the governor bookkeeping reads as one unit.</summary>
  private Task _drainBatchAsync(
      IEnumerable<KeyValuePair<Guid, IReadOnlyList<OutboxBatchRow>?>> work,
      ParallelOptions parallelOpts,
      Action onStreamCompleted,
      bool fetchTail) {
    return Parallel.ForEachAsync(work, parallelOpts, async (entry, innerCt) => {
      try {
        await _drainStreamInnerAsync(entry.Key, innerCt, prefetched: entry.Value, fetchTail: fetchTail);
        // Counted only on success: a failed stream accomplished nothing, and counting it would
        // report healthy throughput while the drain was actually failing.
        onStreamCompleted();
      } catch (OperationCanceledException) when (innerCt.IsCancellationRequested) {
        throw;
      } catch (Exception ex) {
        LogDrainError(_logger, entry.Key, ex);
      }
    });
  }

  /// <summary>
  /// The key a row is drained under — mirrors <c>fetch_outbox_batch</c>'s WHERE clause, which
  /// matches non-routable rows (NULL or <see cref="Guid.Empty"/> stream_id) by message_id.
  /// </summary>
  private static Guid _drainKey(OutboxBatchRow row) =>
    DrainKey.For(row.StreamId, row.MessageId);

  /// <summary>
  /// Drains one stream to empty: publish the rows in hand, then keep fetching that stream until
  /// a fetch comes back short of the per-stream cap (Slice 32) or yields nothing new.
  /// </summary>
  /// <param name="streamId">The stream (or singleton-row sentinel) being drained.</param>
  /// <param name="ct">Cancellation for the drain.</param>
  /// <param name="prefetched">
  /// Rows already fetched for this stream by the batched multi-stream fetch. When supplied they
  /// satisfy the FIRST loop iteration without a round-trip; every later iteration fetches
  /// normally, so a cap-filling stream still drains its tail. Null on the standalone path.
  /// </param>
  /// <param name="fetchTail">
  /// False for a continuation's rows (#917): those are exactly the rows after the stream's cursor,
  /// and a tail fetch would return the rows just published, whose completion has not landed, to a
  /// session that has not seen them. The next continuation round is the stream's tail instead.
  /// </param>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Draining one stream to empty interleaves four concerns in a single loop: the prefetched first page, per-row deduplication, the attempt ladder that drops or dead-letters, and the choice between bulk and singular publish. The loop ends on a short page, which is only knowable after all four have run.")]
  private async Task _drainStreamInnerAsync(
      Guid streamId, CancellationToken ct, IReadOnlyList<OutboxBatchRow>? prefetched = null, bool fetchTail = true) {
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

    // Phase H step 6 slice 3: loop-until-empty. Drainer keeps fetching for this stream until
    // there are no more new rows. The session-local seen-set dedups against rows whose
    // completion is still in flight (OutboxCompletionFlushWorker coalesces ~10ms — between
    // the drainer's publish and the row's processed_at landing in DB, fetch_outbox_batch
    // would return the same row again because its filter is processed_at IS NULL). Without
    // the set, we'd re-publish the row multiple times — exactly the multi-fire we eliminated.
    // The set is bounded by drain-session size and GC'd on return.
    var seen = new HashSet<Guid>();
    // Slice 31 PERF instrumentation: per-drain wall time + publish breakdown, mirroring
    // the perspective worker pattern. A production analysis identified outbox/inbox as the
    // next hot path to characterize.
    var drainStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    var totalPublishMs = 0.0;
    var publishedCount = 0;
    var fetchCount = 0;
    LogDrainStreamEntered(_logger, streamId);
    while (!ct.IsCancellationRequested) {
      fetchCount++;
      IReadOnlyList<OutboxBatchRow> rowsRaw;
      if (prefetched is not null) {
        // First iteration of a batched drain: the rows are already in hand from the single
        // multi-stream fetch. Consume them once, then fall through to normal fetching so a
        // cap-filling stream still drains its tail.
        rowsRaw = prefetched;
        prefetched = null;
      } else {
        LogFetchBatchStart(_logger, streamId, fetchCount);
        rowsRaw = await coordinator.FetchOutboxBatchAsync(
          [streamId], _instanceProvider.InstanceId, _options.MaxPerStream, _byteBudget(), ct);
        LogFetchBatchReturned(_logger, streamId, fetchCount, rowsRaw.Count);
      }

      if (rowsRaw.Count == 0) {
        _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
        return;
      }

      // #917: a row of this stream failed earlier in the cycle. Nothing behind it may publish before
      // its retry; the failure's report releases these rows to be claimed again after it.
      if (_failedStreams.ContainsKey(streamId)) {
        LogStreamHeldBehindFailure(_logger, streamId, rowsRaw.Count);
        _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
        return;
      }

      // #2551: published in emission order, never by id. _markPublished keeps the last position published, and the
      // continuation returns the rows after it, so a row emitted earlier is never left behind the cursor.
      List<OutboxBatchRow> rows = StreamOrder.InStreamOrder(rowsRaw);

      var newRowList = new List<OutboxBatchRow>(rows.Count);
      foreach (var row in rows) {
        if (_leftForATransport(row)) {
          // #3408: before the attempt ladder, so the row is neither dropped nor dead-lettered here. Order within the
          // stream is kept: nothing behind this row is delivered ahead of it.
          break;
        }
        if (!seen.Add(row.MessageId)) {
          // Already published this session — completion flush lagging. Skip.
          continue;
        }
        // v0.502 slice C.4b — per-row dead-letter check BEFORE adding to the publish set.
        // Uses strict greater-than to match InboxDispatchWorker semantics: value of 10 means
        // "10 total attempts allowed; the 11th claim drops the row." When the DLQ store +
        // generation provider are wired, an atomic move into wh_dead_letters happens here
        // (the SQL function DELETEs from wh_outbox in the same tx so the row never reaches
        // the publish path). When unwired, this slice is a no-op.
        LogPrePublishGateEval(
          _logger,
          row.MessageId,
          row.Attempts,
          _options.MaxOutboxAttempts ?? -1,
          _deadLetterStore.IsConfigured);
        // Control-plane traffic is DROPPED, never stored (see DeadLetterDropPolicy): the audit
        // re-issues these on its own cadence, and a stored copy is re-emitted into the inbox by
        // the recovery worker on a later boot — turning a burst of failures into a backlog that
        // every restart replays.
        if (_options.MaxOutboxAttempts is int dropAttempts
            && row.Attempts > dropAttempts
            && DeadLetterDropPolicy.ShouldDropInsteadOfStore(row.MessageType)) {
          LogOutboxControlPlaneDropped(_logger, row.MessageId, row.MessageType, row.Attempts);
          _dlqMetrics?.Added.Add(1,
            new KeyValuePair<string, object?>("source_table", DeadLetterSourceTable.OUTBOX),
            new KeyValuePair<string, object?>("reason", "ControlPlaneDropped"));
          // The drop is a terminal disposal, so the row completes like a published one and the
          // flush removes it. Without this the same row is re-fetched and re-"dropped" every
          // drain cycle forever (observed live: attempts past 470 on rows "dropped" for weeks).
          await _completionChannel.EnqueueAsync(row.MessageId, ct);
          _markPublished(row);  // disposed of for good, so the stream's cursor moves past it
          continue;   // not published, not stored — the emitter re-issues on its own cadence
        }
        if (_options.MaxOutboxAttempts is int maxAttempts
            && row.Attempts > maxAttempts
            && _deadLetterStore.IsConfigured) {
          try {
            LogPrePublishGateFiring(_logger, row.MessageId, row.Attempts, maxAttempts);
            // Slice 1 of release/v0.648.0-alpha.1 — prefer the row's existing
            // wh_outbox.error column (the real exception text from the last
            // process_outbox_failures cycle) over the synthetic meta-message.
            // The meta-message collapses every DLQ row to one fingerprint cluster
            // regardless of root cause (observed in production: tens of thousands of
            // rows in a single cluster). Using row.Error restores forensic diversity — Slice 2's
            // fingerprint algorithm extracts the real exception type + frames,
            // operators see distinct clusters per failure mode.
            var promotionErrorText = !string.IsNullOrWhiteSpace(row.Error)
              ? row.Error
              : $"OutboxDrainWorker dead-lettered: attempts={row.Attempts} > max={maxAttempts}";
            await _deadLetterStore.MoveAsync(
              deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
              sourceTable: DeadLetterSourceTable.OUTBOX,
              sourceId: row.MessageId,
              failureReason: Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded,
              errorText: promotionErrorText,
              instanceId: _instanceProvider.InstanceId,
              generation: _generationProvider.GetGeneration(),
              ct: ct).ConfigureAwait(false);
            DeadLetterLog.MessageDeadLettered(_logger, _deadLetterLevel, exception: null, row.MessageId, row.MessageType,
              nameof(Whizbang.Core.Messaging.MessageFailureReason.MaxAttemptsExceeded), promotionErrorText);
            _dlqMetrics?.Added.Add(1,
              new KeyValuePair<string, object?>("source_table", DeadLetterSourceTable.OUTBOX),
              new KeyValuePair<string, object?>("reason", "MaxAttemptsExceeded"));
            continue;  // skip publishing — row no longer exists
          } catch (Exception ex) {
            // Move failed (transient DB issue). Drop through to publish — better to attempt
            // delivery than to leave the row stuck in claim_orphaned_outbox forever. Next
            // failure cycle will retry the DLQ move.
            LogOutboxDlqMoveFailed(_logger, row.MessageId, ex);
          }
        }
        newRowList.Add(row);
      }
      var newRows = newRowList.Count;

      // A production throughput fix: bulk publish path. When the transport reports
      // SupportsBulkPublish, ship the stream's newly-claimed rows as one PublishBatchAsync
      // round-trip instead of looping PublishAsync per row. Azure Service Bus's
      // SenderClient.SendMessagesAsync packs up to ~1 MB / ~100 messages per network call,
      // so a 49-message stream becomes 1 round-trip instead of 49. Per-stream FIFO is
      // preserved by the within-stream ordering above; per-row lifecycle hooks fire inside
      // the bulk helper around the batched publish call.
      if (_publishStrategy.SupportsBulkPublish && newRowList.Count > 0) {
        var publishStart = System.Diagnostics.Stopwatch.GetTimestamp();
        // Accumulate ACROSS streams rather than publishing this stream's rows alone. With work
        // spread thin — the measured shape was ~1.4 rows per stream across ~18,000 streams — a
        // per-stream batch is a batch of one, and the drain degenerates into one broker round trip
        // per row no matter how wide the stream concurrency is.
        await _enqueueForPublishAsync(newRowList, ct);
        totalPublishMs += (System.Diagnostics.Stopwatch.GetTimestamp() - publishStart)
          * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        publishedCount += newRowList.Count;
      } else {
        for (var i = 0; i < newRowList.Count; i++) {
          var publishStart = System.Diagnostics.Stopwatch.GetTimestamp();
          var published = await PublishOneAsync(newRowList[i], ct);
          totalPublishMs += (System.Diagnostics.Stopwatch.GetTimestamp() - publishStart)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
          if (!published) {
            // #917: stop the stream at its first failure. Publishing the rows behind it would put them
            // on the wire ahead of its retry; they stay leased until the failure's report releases them.
            LogStreamHeldBehindFailure(_logger, streamId, newRowList.Count - i - 1);
            _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
            return;
          }
          publishedCount++;
        }
      }

      // If every row in this fetch was a dup of what we already published, completion flush
      // hasn't landed — exit so the next claim_work tick can re-issue the stream once the
      // pending rows clear.
      if (newRows == 0) {
        _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
        return;
      }

      // #917: a continuation's rows are the stream's next run exactly; its tail is the next round.
      if (!fetchTail) {
        _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
        return;
      }

      // Slice 32 — skip the confirmation fetch when the previous fetch returned a partial
      // batch (fewer rows than MaxPerStream). Run-24 PERF measured 84% of outbox drain wall
      // time spent on fetch+other vs 16% on actual publish; fetches/drain = 2.0 means EVERY
      // drain pays for a confirmation fetch that almost always returns 0 rows. If a row
      // arrives between the partial fetch and the drain finishing, ClaimWorker's next tick
      // (or LISTEN/NOTIFY signal) re-issues the stream — same recovery path used everywhere.
      if (rowsRaw.Count < _options.MaxPerStream) {
        _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
        return;
      }
    }
    _logPerfIfInteresting(streamId, publishedCount, fetchCount, totalPublishMs, drainStartTicks);
  }

  private void _logPerfIfInteresting(Guid streamId, int published, int fetches, double publishMs, long startTicks) {
    if (!_logger.IsEnabled(LogLevel.Debug)) {
      return;
    }
    var totalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks)
      * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    if (published >= 5 || totalMs > 100) {
#pragma warning disable CA1848
      _logger.LogDebug(
        "PERF OutboxDrain stream {StreamId}: published={Published} fetches={Fetches} total={TotalMs:F0}ms publish={PublishMs:F0}ms fetch+other={OtherMs:F0}ms",
        streamId, published, fetches, totalMs, publishMs, totalMs - publishMs);
#pragma warning restore CA1848
    }
  }

  /// <summary>
  /// A production throughput fix: bulk publish path. Serializes each row's <see cref="OutboxWork"/>
  /// up front (deserialization failures are routed to the failure channel and excluded from
  /// the batch), fires Pre-Outbox lifecycle per row, sends the surviving works as one
  /// <see cref="IMessagePublishStrategy.PublishBatchAsync"/> call, then fans the per-row
  /// results out to Post-Outbox lifecycle + the completion / failure channels.
  /// </summary>

  /// <summary>
  /// Adds a stream's rows to the shared publish batch, shipping it when it fills.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Per-stream ORDERING is preserved because a stream's rows are appended contiguously under the
  /// lock and batches are published in the order they are taken — so a stream split across two
  /// batches still arrives in sequence.
  /// </para>
  /// <para>
  /// The publish itself happens OUTSIDE the lock. Holding it across a broker round trip would
  /// serialise every concurrent stream drain behind one network call, trading the batching win for
  /// a worse bottleneck than the one being fixed.
  /// </para>
  /// </remarks>
  private async Task _enqueueForPublishAsync(List<OutboxBatchRow> rows, CancellationToken ct) {
    var cap = _options.MaxPublishBatchSize;
    if (cap <= 0) {
      // Legacy behavior, retained as an escape hatch.
      await PublishBulkAsync(rows, ct);
      return;
    }

    List<OutboxBatchRow>? ready = null;
    lock (_publishBatchLock) {
      _publishAccumulator.AddRange(rows);
      if (_publishAccumulator.Count >= cap) {
        ready = [.. _publishAccumulator];
        _publishAccumulator.Clear();
      }
    }
    if (ready is not null) {
      await PublishBulkAsync(ready, ct);
    }
  }

  /// <summary>
  /// Ships whatever is left in the shared batch at the end of a drain cycle.
  /// </summary>
  /// <remarks>
  /// A partial remainder MUST ship. Holding it for a batch that may never fill would strand the
  /// last message of every quiet stream indefinitely — the opposite failure from the one this
  /// batching fixes, and a worse one.
  /// </remarks>
  private async Task _flushPublishBatchAsync(CancellationToken ct) {
    List<OutboxBatchRow>? ready = null;
    lock (_publishBatchLock) {
      if (_publishAccumulator.Count > 0) {
        ready = [.. _publishAccumulator];
        _publishAccumulator.Clear();
      }
    }
    if (ready is not null) {
      await PublishBulkAsync(ready, ct);
    }
  }

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "A bulk publish builds a work item per row, each of which can fail to deserialize, carry no destination, or fail to establish a security context, then makes one transport call whose outcome has to be mapped back per row. The per-row branches on both sides of the single call are that mapping.")]
  internal async Task PublishBulkAsync(List<OutboxBatchRow> rows, CancellationToken ct) {
    var works = new List<OutboxWork>(rows.Count);
    var rowsByMessageId = new Dictionary<Guid, OutboxBatchRow>(rows.Count);
    var typedEnvelopes = new Dictionary<Guid, IMessageEnvelope?>(rows.Count);
    var receptorInvokers = new Dictionary<Guid, IReceptorInvoker?>(rows.Count);
    var lifecycleScopes = new List<IAsyncDisposable>(rows.Count);
    LogPublishBulkEntered(_logger, rows.Count);
    try {
      foreach (var row in rows) {
        // #917: a stream stops at its first failure, including one a moment ago in this same batch.
        // The rows behind it stay leased and unpublished; the failure's report releases them.
        var rowStream = _drainKey(row);
        if (_failedStreams.ContainsKey(rowStream)) {
          LogStreamHeldBehindFailure(_logger, rowStream, 1);
          continue;
        }
        if (_leftForATransport(row)) {
          continue;
        }
        OutboxWork work;
        try {
          work = _toOutboxWork(row);
        } catch (Exception ex) {
          LogDeserializeFailed(_logger, row.MessageId, ex);
          _markStreamFailed(row);
          await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
            MessageId = row.MessageId,
            CompletedStatus = (MessageProcessingStatus)row.Status,
            Error = ex.Message,
            StackTrace = ex.StackTrace,
            Reason = MessageFailureReason.Unknown,
          }, ct);
          continue;
        }

        if (await _gateOccurrenceAsync(work, row, ct) is not OccurrencePublishDecision.Proceed) {
          // A dropped occurrence is done. A deferred one stopped its stream in the gate (#3394), so the rows behind it
          // are passed over at the top of this loop.
          continue;
        }

        var scope = _scopeFactory.CreateAsyncScope();
        lifecycleScopes.Add(scope);
        var typedEnvelope = _tryResolveTypedEnvelope(work);
        LogTypedEnvelopeResolved(_logger, row.MessageId, typedEnvelope is not null, work.Destination ?? "<null>");
        await _stampChildPositionsAsync(work, typedEnvelope, scope.ServiceProvider, ct);
        IReceptorInvoker? receptorInvoker = null;
        if (typedEnvelope is not null && OutboxLifecycleReach.Reaches(work)) {
          LogSecurityContextStart(_logger, row.MessageId);
          if (!await _trySecurityContextOrEnqueueTimeoutAsync(work, row, scope.ServiceProvider, ct)) {
            LogSecurityContextTimedOutSkipRow(_logger, row.MessageId);
            continue;  // skip this row; lifecycle scope is disposed in finally
          }
          LogSecurityContextOk(_logger, row.MessageId);
          receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
        }

        LogPreOutboxLifecycleStart(_logger, row.MessageId);
        var delivered = await InvokeOutboxLifecycleStageAsync(
          work, typedEnvelope, receptorInvoker,
          LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline,
          "PreOutbox", ct);
        LogPreOutboxLifecycleEnd(_logger, row.MessageId);
        if (!delivered && OutboxLifecycleReach.IsLocalOccurrence(work)) {
          // #3009: this is the occurrence's only delivery, and it failed (the failure is already reported): the row is
          // not completed, so it is tried again. #3394: the rows behind it on its stream wait for that.
          _markStreamFailed(row);
          continue;
        }

        works.Add(work);
        rowsByMessageId[work.MessageId] = row;
        typedEnvelopes[work.MessageId] = typedEnvelope;
        receptorInvokers[work.MessageId] = receptorInvoker;
      }

      if (works.Count == 0) {
        LogPublishBulkNoWork(_logger);
        return;
      }

      IReadOnlyList<MessagePublishResult> results;
      // Slice 4 of release/v0.648.0-alpha.1, hardened in v0.651: wrap PublishBatchAsync
      // in a per-call timeout that fires GUARANTEED — not cooperatively. The v0.648
      // version used CancellationTokenSource.CancelAfter + cooperative catch, which only
      // worked if the transport SDK observed the token. A production forensic investigation
      // confirmed the SDK can hang without observing cancellation: the timer fired but
      // the await sat there forever, no OCE thrown, no failure captured, attempts only
      // ticked up via claim_orphaned_outbox at the DB level. WaitAsync(TimeSpan, ct)
      // throws TimeoutException after the deadline regardless of inner cooperation; the
      // still-running publish task is abandoned with an observe-only continuation so any
      // late exception doesn't escape as UnobservedTaskException.
      var publishTimeoutSeconds = _options.PublishTimeoutSeconds;
      Task<IReadOnlyList<MessagePublishResult>>? publishTask = null;
      LogPublishBatchStart(_logger, works.Count, publishTimeoutSeconds);
      try {
        // Capture the Task inside the try so a SYNCHRONOUS throw from PublishBatchAsync —
        // e.g., a strategy that validates inputs and throws before returning — flows into
        // the existing generic-exception failure path instead of escaping uncaught.
        publishTask = _sendBatchAsync(works, ct);
        results = publishTimeoutSeconds > 0
          ? await publishTask.WaitAsync(TimeSpan.FromSeconds(publishTimeoutSeconds), ct)
          : await publishTask;
        LogPublishBatchReturned(_logger, results.Count);
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        throw;
      } catch (TimeoutException) {
        // Publish-specific timeout (not shutdown). Observe the abandoned publish task so
        // a later exception on it surfaces to UnobservedExceptionDiagnostics rather than
        // disappearing at GC time.
        if (publishTask is not null) {
          _ = publishTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        }
        LogPublishTimedOut(_logger, works.Count, publishTimeoutSeconds);
        foreach (var (messageId, destination) in works.Select(w => (w.MessageId, w.Destination))) {
          var row = rowsByMessageId[messageId];
          _markStreamFailed(row);
          await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
            MessageId = messageId,
            CompletedStatus = (MessageProcessingStatus)row.Status,
            Error = $"Publish timed out after {publishTimeoutSeconds}s — SDK call did not return for destination={destination}",
            Reason = MessageFailureReason.TransportException,
          }, ct);
        }
        return;
      } catch (Exception ex) {
        // Whole-batch failure: route every row to the failure channel so the next
        // claim_orphaned_* cycle re-leases them. Lifecycle scopes are disposed in finally.
        foreach (var messageId in works.Select(work => work.MessageId)) {
          LogPublishFailed(_logger, messageId, ex);
          var row = rowsByMessageId[messageId];
          _markStreamFailed(row);
          await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
            MessageId = messageId,
            CompletedStatus = (MessageProcessingStatus)row.Status,
            Error = ex.Message,
            StackTrace = ex.StackTrace,
            Reason = MessageFailureReason.Unknown,
          }, ct);
        }
        return;
      }

      foreach (var result in results) {
        var row = rowsByMessageId[result.MessageId];
        if (result.Success) {
          await InvokeOutboxLifecycleStageAsync(
            works.First(w => w.MessageId == result.MessageId),
            typedEnvelopes[result.MessageId],
            receptorInvokers[result.MessageId],
            LifecycleStage.PostOutboxDetached, LifecycleStage.PostOutboxInline,
            "PostOutbox", ct);

          OnOutboxMessagePublished?.Invoke(new OutboxMessagePublishedEvent {
            MessageId = result.MessageId,
            Destination = row.Destination
          });
          await _completionChannel.EnqueueAsync(result.MessageId, _sentWithoutPosition(row), ct);
          _markPublished(row);
        } else {
          _markStreamFailed(row);
          await _failureChannel.EnqueueAsync(WorkCategory.Outbox, result.ToFailure(result.MessageId), ct);
        }
      }
    } finally {
      foreach (var scope in lifecycleScopes) {
        try { await scope.DisposeAsync(); } catch { /* best-effort scope cleanup */ }
      }
    }
  }

  /// <summary>Publishes one row; true when it reached the transport and its completion was enqueued.</summary>
  /// <remarks>
  /// The answer is what stops a stream at its first failure (#917): a row that did not publish is
  /// reported to the failure channel, and the rows behind it on its stream must not go out ahead of
  /// its retry.
  /// </remarks>
  internal Task<bool> PublishOneAsync(OutboxBatchRow row, CancellationToken ct) =>
    // #3408: a row that needs a transport this host does not have is left before anything of it is read.
    _leftForATransport(row) ? Task.FromResult(false) : _publishRowAsync(row, ct);

  private async Task<bool> _publishRowAsync(OutboxBatchRow row, CancellationToken ct) {
    OutboxWork work;
    try {
      work = _toOutboxWork(row);
    } catch (Exception ex) {
      LogDeserializeFailed(_logger, row.MessageId, ex);
      _markStreamFailed(row);
      await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
        MessageId = row.MessageId,
        CompletedStatus = (MessageProcessingStatus)row.Status,
        Error = ex.Message,
        StackTrace = ex.StackTrace,
        Reason = MessageFailureReason.Unknown,
      }, ct);
      return false;
    }
    LogPublishOneEntered(_logger, row.MessageId, work.Destination ?? "<null>");
    var gate = await _gateOccurrenceAsync(work, row, ct);
    if (gate is not OccurrencePublishDecision.Proceed) {
      // A dropped occurrence is done. A deferred one stays for its new time, and the rows behind it on its stream wait.
      return gate is OccurrencePublishDecision.Drop;
    }

    // Lifecycle scope: shared across PreOutbox + PostOutbox so the security context is
    // established once and the typed envelope (payload-deserialized) is reused. Skipped
    // for event-store-only messages (null/empty destination) — those rows exist only
    // for event store persistence and shouldn't fire transport-side lifecycle stages.
    await using var scope = _scopeFactory.CreateAsyncScope();
    var typedEnvelope = _tryResolveTypedEnvelope(work);
    await _stampChildPositionsAsync(work, typedEnvelope, scope.ServiceProvider, ct);
    IReceptorInvoker? receptorInvoker = null;
    if (typedEnvelope is not null && OutboxLifecycleReach.Reaches(work)) {
      if (!await _trySecurityContextOrEnqueueTimeoutAsync(work, row, scope.ServiceProvider, ct)) {
        return false;
      }
      receptorInvoker = scope.ServiceProvider.GetService<IReceptorInvoker>();
    }

    var delivered = await InvokeOutboxLifecycleStageAsync(
      work, typedEnvelope, receptorInvoker,
      LifecycleStage.PreOutboxDetached, LifecycleStage.PreOutboxInline,
      "PreOutbox", ct);
    if (!delivered && OutboxLifecycleReach.IsLocalOccurrence(work)) {
      // #3009: this is the occurrence's only delivery, and it failed (the failure is already reported): the row is not
      // completed, so it is tried again. #3394: the stream is stopped for the cycle, not only for this loop.
      _markStreamFailed(row);
      return false;
    }

    MessagePublishResult result;
    // Singular-path Slice 4: same hardening pattern as the bulk path. WaitAsync(TimeSpan, ct)
    // guarantees the timeout fires regardless of whether the transport observes ct, and the
    // abandoned publish task gets an observe-only continuation. Capture the Task inside the
    // try so a synchronous throw from PublishAsync flows into the existing catch path.
    var publishTimeoutSeconds = _options.PublishTimeoutSeconds;
    Task<MessagePublishResult>? publishTask = null;
    LogPublishOneStart(_logger, row.MessageId, publishTimeoutSeconds);
    try {
      publishTask = _sendAsync(work, ct);
      result = publishTimeoutSeconds > 0
        ? await publishTask.WaitAsync(TimeSpan.FromSeconds(publishTimeoutSeconds), ct)
        : await publishTask;
      LogPublishOneReturned(_logger, row.MessageId, result.Success);
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      throw;
    } catch (TimeoutException) {
      if (publishTask is not null) {
        _ = publishTask.ContinueWith(
          static t => _ = t.Exception,
          CancellationToken.None,
          TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
          TaskScheduler.Default);
      }
      LogPublishTimedOut(_logger, 1, publishTimeoutSeconds);
      _markStreamFailed(row);
      await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
        MessageId = row.MessageId,
        CompletedStatus = (MessageProcessingStatus)row.Status,
        Error = $"Publish timed out after {publishTimeoutSeconds}s — SDK call did not return for destination={work.Destination}",
        Reason = MessageFailureReason.TransportException,
      }, ct);
      return false;
    } catch (Exception ex) {
      LogPublishFailed(_logger, row.MessageId, ex);
      _markStreamFailed(row);
      await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
        MessageId = row.MessageId,
        CompletedStatus = (MessageProcessingStatus)row.Status,
        Error = ex.Message,
        StackTrace = ex.StackTrace,
        Reason = MessageFailureReason.Unknown,
      }, ct);
      return false;
    }

    if (result.Success) {
      // Fire PostOutbox lifecycle BEFORE the publish hook + completion enqueue so
      // receptors registered at PostOutbox* observe the published message before any
      // test-side completion signal advances.
      await InvokeOutboxLifecycleStageAsync(
        work, typedEnvelope, receptorInvoker,
        LifecycleStage.PostOutboxDetached, LifecycleStage.PostOutboxInline,
        "PostOutbox", ct);

      // Fire publish hook BEFORE enqueuing the completion. Test fixtures rely on the
      // signal firing per-row; ordering it before completion enqueue means the next
      // observed completion-flush always reflects the published row.
      OnOutboxMessagePublished?.Invoke(new OutboxMessagePublishedEvent {
        MessageId = row.MessageId,
        Destination = row.Destination
      });
      await _completionChannel.EnqueueAsync(row.MessageId, _sentWithoutPosition(row), ct);
      _markPublished(row);
      return true;
    }
    _markStreamFailed(row);
    await _failureChannel.EnqueueAsync(WorkCategory.Outbox, result.ToFailure(row.MessageId), ct);
    return false;
  }

  /// <summary>
  /// Records that this stream is stopped for the cycle: a row of it failed (#917), is a schedule occurrence that is
  /// waiting (#3394), or needs a transport this host does not have (#3408); see <see cref="_failedStreams"/>.
  /// </summary>
  private void _markStreamFailed(OutboxBatchRow row) => _failedStreams[_drainKey(row)] = 0;

  /// <summary>
  /// Whether <paramref name="row"/> is left alone because it needs a transport and none is registered (#3408). With no
  /// transport the drain delivers only a schedule occurrence that has no destination, whose one delivery is here, to
  /// this service's receptors. Every other row is left exactly as it was found: not handed to the publish strategy,
  /// not completed, not reported as failed (a failure's report releases the row and its re-claim charges an attempt),
  /// not dropped or dead-lettered, its lease not renewed. Its stream is stopped for the cycle, so a row behind it is
  /// not delivered ahead of it and the stream is not continued. Asked before anything of the row is read, at each of
  /// the three places a row can enter a publish: the stream's drain loop and the two publish paths. Always false on a
  /// host with a transport.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#a-host-with-no-transport</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_ARowThatNeedsATransport_IsLeftExactlyAsItWas_HoweverOftenItIsOfferedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_AnOccurrenceWaitsBehindARowThatNeedsATransport_AndOneAheadOfItIsDeliveredAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_EitherPublishPath_HandedARowThatNeedsATransport_LeavesItAndStopsItsStreamAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithATransport_TheStrategyIsAskedAndHandedEveryRow_AsBeforeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HostedScheduleOccurrenceTests.cs:AHostWithNoTransport_LeavesARowThatNeedsOne_Pending_HoweverOftenItIsClaimed_AndDeliversItsOccurrencesAsync</tests>
  private bool _leftForATransport(OutboxBatchRow row) {
    if (!_noTransport || OutboxLifecycleReach.IsLocalOccurrence(row)) {
      return false;
    }
    var stream = _drainKey(row);
    _failedStreams[stream] = 0;
    LogLeftForATransport(_logger, row.MessageId, stream);
    return true;
  }

  /// <summary>
  /// Hands one row to the transport, or, with no transport (#3408), reports the occurrence as delivered: its receptors
  /// have run by now, and that was its delivery. The strategy registered when there is no transport is asked nothing.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_AnOccurrenceReachesItsReceptor_AndIsCompleted_OnTheSingleRowPathAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_AnUnconfiguredSingleRowStrategy_IsNeverAskedAsync</tests>
  private Task<MessagePublishResult> _sendAsync(OutboxWork work, CancellationToken ct) =>
    _noTransport ? Task.FromResult(_deliveredHere(work)) : _publishStrategy.PublishAsync(work, ct);

  /// <summary>The bulk form of <see cref="_sendAsync"/>.</summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.NoTransport.cs:WithNoTransport_AnOccurrenceReachesItsReceptor_AndIsCompleted_OnTheBulkPath_AndTheStrategyIsNeverAskedAsync</tests>
  private Task<IReadOnlyList<MessagePublishResult>> _sendBatchAsync(List<OutboxWork> works, CancellationToken ct) =>
    _noTransport
      ? Task.FromResult<IReadOnlyList<MessagePublishResult>>([.. works.Select(_deliveredHere)])
      : _publishStrategy.PublishBatchAsync(works, ct);

  // What a transport's strategy answers for a row with no destination: done, with nothing sent.
  private static MessagePublishResult _deliveredHere(OutboxWork work) => new() {
    MessageId = work.MessageId,
    Success = true,
    CompletedStatus = MessageProcessingStatus.Published,
  };

  /// <summary>
  /// Moves a routable stream's cursor to this row (#917). Rows of a stream publish in emission order (#2551), so the
  /// last position published is the cursor; a singleton row has no stream to continue.
  /// </summary>
  private void _markPublished(OutboxBatchRow row) {
    if (row.StreamId is not Guid streamId || streamId == Guid.Empty) {
      return;
    }
    var cursor = new OutboxStreamCursor(streamId, row.MessageId) { LastPublishedPosition = row.StreamPosition };
    _publishedThrough.AddOrUpdate(streamId, cursor,
      (_, prior) => cursor.LastPublishedPosition > prior.LastPublishedPosition ? cursor : prior);
  }

  /// <summary>
  /// Continues the streams this cycle published without a failure, from the leases they already hold
  /// (#917), round after round until none has more or the round limit is reached.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Without this a stream moved one run per claim cycle: the claim leased a run, the drain published
  /// it, and the stream then waited for the next claim, which on a backlog of a few long streams set the
  /// drain rate at a run per stream per cycle. Here the drain asks the store for each stream's next run
  /// as soon as the previous one is published. The store only continues a stream whose lease this
  /// instance holds, so a stream stays on one instance, and it returns only the rows after the
  /// stream's cursor, so a row whose completion has not landed is never published twice.
  /// </para>
  /// <para>
  /// A stream with a failure is never continued: the rows behind the failure must wait for its retry.
  /// The round limit keeps a few long streams from holding the drain while other streams wait in the
  /// channel; past it the claim cycle carries them on as before.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerStreamRunTests.cs:ALongStream_IsContinuedFromItsCursorWithoutAClaimCycleAsync</tests>
  private async Task _continueStreamsAsync(CancellationToken ct) {
    if (!_options.ContinueStreamRuns) {
      return;
    }
    for (var round = 0; round < _options.MaxContinuationRounds; round++) {
      var cursors = _publishedThrough
        .Where(kv => !_failedStreams.ContainsKey(kv.Key))
        .Select(kv => kv.Value)
        .ToList();
      _publishedThrough.Clear();
      if (cursors.Count == 0) {
        return;
      }

      var rows = await _continueRoundAsync(cursors, ct);
      if (rows.Count == 0) {
        return;
      }
      LogStreamsContinued(_logger, cursors.Count, rows.Count, round + 1);

      var perStream = rows
        .GroupBy(_drainKey)
        .ToDictionary(g => g.Key, g => (IReadOnlyList<OutboxBatchRow>?)[.. g]);
      foreach (var sid in perStream.Keys) {
        _drainChannel.MarkDraining(sid);
      }
      try {
        await _drainEachAsync(perStream, ct, fetchTail: false);
      } finally {
        foreach (var sid in perStream.Keys) {
          _drainChannel.MarkDrained(sid);
        }
      }
    }
  }

  /// <summary>
  /// One continuation round, retried at once when the store ends it on a conflict with another
  /// transaction (#936).
  /// </summary>
  /// <remarks>
  /// <para>
  /// A deadlock or a serialization failure rolls the continuation back whole: nothing was leased and
  /// nothing returned, so the same cursors are still exactly right, and the transaction it lost to
  /// has already gone on. Before this the failure left the batch, the batch guard reported it, and
  /// the streams waited for the claim loop to offer them again, which on a loop backed off for want of
  /// work took tens of seconds while the rows sat leased to this instance.
  /// </para>
  /// <para>
  /// Only those two conflicts are retried, and at most <see cref="CONTINUATION_TRANSIENT_ATTEMPTS"/>
  /// times: a lost connection or an exhausted server does not clear by asking again at once, and a
  /// defect only repeats. Anything else, or the last attempt's failure, goes to the batch guard as
  /// before, and the claim loop carries the streams on.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerStreamRunTests.cs:ADeadlockedContinuation_IsRetriedAtOnce_NotLeftToTheClaimBackstopAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerStreamRunTests.cs:AContinuationThatKeepsDeadlocking_GivesUpAfterItsRetriesAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerStreamRunTests.cs:AContinuationFailureThatIsNotTransient_IsNotRetriedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerStreamRunTests.cs:AContinuationThatLostItsConnection_IsNotRetriedAtOnceAsync</tests>
  private async Task<IReadOnlyList<OutboxBatchRow>> _continueRoundAsync(List<OutboxStreamCursor> cursors, CancellationToken ct) {
    var attempt = 1;
    while (true) {
      try {
        using var scope = _scopeFactory.CreateScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
        return await coordinator.ContinueOutboxStreamsAsync(
          cursors, _instanceProvider.InstanceId, _options.MaxPerStream, _byteBudget(), ct);
      } catch (Exception ex) when (attempt < CONTINUATION_TRANSIENT_ATTEMPTS
                                   && TransientDatabaseFailure.TryClassify(ex, out var transient)
                                   && transient.Reason is TransientDatabaseFailure.DEADLOCK or TransientDatabaseFailure.SERIALIZATION_FAILURE) {
        LogContinuationRetried(_logger, transient.Reason, transient.SqlState, cursors.Count, attempt, ex);
        attempt++;
      }
    }
  }

  /// <summary>
  /// Deserialize the envelope payload once (Pre and Post stages reuse). Returns null when
  /// the deserializer is absent or deserialize fails — both lifecycle helpers no-op cleanly
  /// in that case so a missing deserializer never blocks the publish path.
  /// </summary>
  private IMessageEnvelope? _tryResolveTypedEnvelope(OutboxWork work) {
    try {
      var message = _lifecycleMessageDeserializer.DeserializeFromJsonElement(work.Envelope.Payload, work.MessageType);
      MessageParseDiagnostics.Record(work.MessageId, MessageParseSource.LifecycleStage, MessageParseKind.Payload);
      return work.Envelope.ReconstructWithPayload(message);
    } catch (Exception ex) {
      LogLifecycleDeserializeError(_logger, work.MessageId, ex);
      return null;
    }
  }

  /// <summary>
  /// Stops the worker, then waits for the detached lifecycle stages it started: the host stops the services registered
  /// before this one (the failure flush among them) and disposes the container only after this returns (#1721).
  /// </summary>
  /// <param name="cancellationToken">The host's stop deadline.</param>
  public override async Task StopAsync(CancellationToken cancellationToken) {
    await base.StopAsync(cancellationToken).ConfigureAwait(false);
    await DetachedWork.DrainAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// What becomes of a row before anything of it runs (#3018). A schedule occurrence is put to the pre-fire hook's gate
  /// (<see cref="IScheduleFireHook"/>): dropped, it is completed without being delivered; deferred, the gate has already
  /// rescheduled it and it is left alone, with its stream stopped for the cycle so the rows behind it wait (#3394);
  /// otherwise it proceeds under the principal its schedule names (<see cref="OccurrenceRunAs"/>). Every other row
  /// proceeds untouched, and its metadata is not parsed.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.Occurrence.cs:ADeferredOccurrence_HoldsTheRowsBehindItOnItsStream_WhileAnotherStreamIsPublished_OnTheBulkPathAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.Occurrence.cs:ADroppedOccurrence_HoldsNothing_AndTheRowBehindItOnItsStreamIsPublished_OnTheBulkPathAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceTakeUp.cs:AnOccurrenceCanceledUnderTheDrain_IsNotDelivered_AndNothingIsReportedForIt_OnTheSingleRowPathAsync</tests>
  private async ValueTask<OccurrencePublishDecision> _gateOccurrenceAsync(OutboxWork work, OutboxBatchRow row, CancellationToken ct) {
    if (!OutboxLifecycleReach.IsOccurrence(work)) {
      return OccurrencePublishDecision.Proceed;
    }
    if (!await _takeUpOccurrenceAsync(work, row, ct)) {
      // Not this drain's to deliver. Nothing of it runs, and nothing is reported or completed for it. Its stream stops
      // for the cycle, as for a deferred occurrence: when the row is still there (another instance took it, or the lease
      // ran out) the rows behind it must not go out ahead of it.
      _markStreamFailed(row);
      return OccurrencePublishDecision.Deferred;
    }
    if (_occurrenceGate is null) {
      await using var services = _scopeFactory.CreateAsyncScope();
      // A host built with AddWhizbang registers one; services put together by hand may not, and then nothing gates.
      _occurrenceGate = OccurrenceGate ?? services.ServiceProvider.GetService<IOccurrencePublishGate>() ?? new NoOpOccurrencePublishGate();
    }
    var decision = await _occurrenceGate.EvaluateAsync(work, ct);
    if (decision is OccurrencePublishDecision.Drop) {
      await _completionChannel.EnqueueAsync(work.MessageId, ct);
    } else if (decision is OccurrencePublishDecision.Proceed) {
      OccurrenceRunAs.Apply(work, row.Scope);
    } else {
      // Deferred: the row stays for its new time, and on either publish path nothing behind it on its stream goes
      // out ahead of it this cycle.
      _markStreamFailed(row);
    }
    return decision;
  }

  /// <summary>
  /// Takes a schedule occurrence up before its first delivery (#3410). A fire stores its occurrence leased to the
  /// instance that fired it, with no counted claim, and until the drain takes it up a cancel of its schedule removes it
  /// (<see cref="IWorkCoordinator.TakeUpOccurrenceAsync"/>). The store answers whether the row is still this instance's:
  /// when it is not, or the store cannot be asked, the occurrence is not delivered here. An occurrence a claim leased
  /// (a retry) asks nothing: a cancel leaves a claimed row to finish.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceTakeUp.cs:AnOccurrenceCanceledUnderTheDrain_IsNotDelivered_AndNothingIsReportedForIt_OnTheSingleRowPathAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceTakeUp.cs:AnOccurrenceCanceledUnderTheDrain_IsLeftOutOfTheBatch_AndHoldsItsStreamForTheCycle_OnTheBulkPathAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceTakeUp.cs:AnOccurrenceTheDrainTookUp_IsDelivered_AfterTheStoreWasAskedOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceTakeUp.cs:AnOccurrenceAClaimLeased_AndARowThatIsNoOccurrence_AskNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceTakeUp.cs:WhenTheStoreCannotBeAsked_TheOccurrenceIsNotDelivered_AndTheFaultIsLoggedAsync</tests>
  private async ValueTask<bool> _takeUpOccurrenceAsync(OutboxWork work, OutboxBatchRow row, CancellationToken ct) {
    if (row.Attempts != 0) {
      return true;
    }
    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      // A worker driven without a store (a host put together by hand, with nothing fetched from one) has no cancel to meet.
      var coordinator = scope.ServiceProvider.GetService<IWorkCoordinator>();
      if (coordinator is null || await coordinator.TakeUpOccurrenceAsync(work.MessageId, _instanceProvider.InstanceId, ct)) {
        return true;
      }
      LogOccurrenceNotTakenUp(_logger, work.MessageId);
      return false;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // Delivering without the take-up could run an occurrence a cancel has recorded as canceled. The row keeps its
      // lease, and the next claim offers its stream again.
      LogOccurrenceTakeUpFailed(_logger, work.MessageId, ex);
      return false;
    }
  }

  /// <summary>
  /// Fire a Pre/PostOutbox lifecycle stage pair (Detached fire-and-forget + Inline awaited).
  /// Mirrors <see cref="InboxDispatchWorker.InvokeInboxLifecycleStageAsync"/>. Wrapped in
  /// try/catch so a misbehaving receptor cannot block publish or completion. A destination-less schedule occurrence's
  /// PreOutboxInline hand-off is its one delivery, so it also runs the receptors that hold the default registration
  /// (#3398, <see cref="OutboxLifecycleReach.ReachesDefaultReceptors"/>).
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#how-an-occurrence-reaches-its-receptor</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerCoverageTests.OccurrenceDefaultReceptors.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Lifecycle invocation handles the detached-vs-inline branch matrix + receptor resolution + envelope reuse fallback inline so the receptor-isolation try/catch stays at one site.")]
  internal async Task<bool> InvokeOutboxLifecycleStageAsync(
      OutboxWork work,
      IMessageEnvelope? typedEnvelope,
      IReceptorInvoker? receptorInvoker,
      LifecycleStage detachedStage,
      LifecycleStage inlineStage,
      string stageName,
      CancellationToken ct) {
    if (typedEnvelope is null || receptorInvoker is null) {
      return true;
    }
    // Skip for event-store-only messages (no transport publish); an occurrence the temporal engine fired is received
    // here instead (#3009, OutboxLifecycleReach).
    if (!OutboxLifecycleReach.Reaches(work)) {
      return true;
    }

    var runtimeMessageType = typedEnvelope.Payload?.GetType();
    var hasDetached = !_isGatedOutboxStage(detachedStage)
      || _receptorRegistry.HasReceptors(detachedStage, work.MessageType)
      || RuntimeHasReceptors(runtimeMessageType, detachedStage);
    var hasInline = !_isGatedOutboxStage(inlineStage)
      || _receptorRegistry.HasReceptors(inlineStage, work.MessageType)
      || RuntimeHasReceptors(runtimeMessageType, inlineStage)
      // #3398: an occurrence's one delivery also reaches a receptor that has no [FireAt]
      || OutboxLifecycleReach.ReachesDefaultReceptors(work, inlineStage, _runtimeReceptorRegistry, runtimeMessageType);
    if (!hasDetached && !hasInline) {
      return true;
    }

    try {
      var lifecycleContext = new LifecycleExecutionContext {
        CurrentStage = detachedStage,
        EventId = null,
        StreamId = work.StreamId,
        LastProcessedEventId = null,
        MessageSource = MessageSource.Outbox,
        AttemptNumber = work.Attempts,
        // #3398: the invoker runs the default-registration receptors too, each once, at PreOutboxInline only
        IsOccurrenceDelivery = OutboxLifecycleReach.IsLocalOccurrence(work),
      };

      if (hasDetached) {
        // The stage outlives this pass, so it never runs on the pass's token; only the host stopping ends it, and the
        // task is started without a token so a stage the stop ends is still logged (#2661)
        DetachedWork.Track(Task.Run(async () => {
          var detachedCt = CancellationToken.None;
          try {
            await using var detachedScope = _scopeFactory.CreateAsyncScope();
            detachedCt = DetachedStageCancellation.HostStopping(detachedScope.ServiceProvider);
            await SecurityContextHelper.EstablishFullContextAsync(typedEnvelope, detachedScope.ServiceProvider, detachedCt);
            var detachedInvoker = detachedScope.ServiceProvider.GetService<IReceptorInvoker>();
            if (detachedInvoker is null) {
              return;
            }
            var ctx = lifecycleContext with { CurrentStage = detachedStage };
            await detachedInvoker.InvokeAsync(typedEnvelope, detachedStage, ctx, detachedCt);
          } catch (OperationCanceledException) when (detachedCt.IsCancellationRequested) {
            LogDetachedStageStopped(_logger, stageName + "Detached", work.MessageId);
          } catch (Exception ex) {
            LogLifecycleStageError(_logger, work.MessageId, stageName + "Detached", ex);
            // Slice 1 of release/v0.645.0-alpha.1 (outbox-DLQ + dual-hash analysis):
            // route the lifecycle exception through IFailureChannel so
            // process_outbox_failures populates wh_outbox.error with the full
            // ex.ToString(). Without this, this class of fault retried forever with
            // an empty error column and operators had no triage signal.
            await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
              MessageId = work.MessageId,
              CompletedStatus = work.Status,
              Error = $"Lifecycle stage {stageName}Detached failed: {ex}",
              StackTrace = ex.StackTrace,
              Reason = MessageFailureReason.Unknown,
            }, detachedCt);
          }
        }, CancellationToken.None));
      }

      if (hasInline) {
        var inlineCtx = lifecycleContext with { CurrentStage = inlineStage };
        await receptorInvoker.InvokeAsync(typedEnvelope, inlineStage, inlineCtx, ct);
      }
    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
      // A stage interrupted by shutdown is not a message that failed — it never finished being
      // tried. Routing it below would stamp wh_outbox.error with a TaskCanceledException and burn
      // an attempt on a message nothing rejected. The drain loop's own cancellation handling ends
      // the pass cleanly and the row stays leased for the next claim cycle.
      throw;
    } catch (Exception ex) {
      LogLifecycleStageError(_logger, work.MessageId, stageName, ex);
      // Slice 1 of release/v0.645.0-alpha.1 (outbox-DLQ + dual-hash analysis):
      // route the lifecycle exception through IFailureChannel so
      // process_outbox_failures populates wh_outbox.error with the full
      // ex.ToString(). Without this, this class of fault retried forever with
      // an empty error column and operators had no triage signal.
      await _failureChannel.EnqueueAsync(WorkCategory.Outbox, new MessageFailure {
        MessageId = work.MessageId,
        CompletedStatus = work.Status,
        Error = $"Lifecycle stage {stageName} failed: {ex}",
        // A schedule occurrence with no destination is delivered here, so this is where its receptor's failure is seen.
        StackTrace = ex.StackTrace,
        Reason = MessageFailureReason.Unknown,
      }, ct);
      return false;
    }
    return true;
  }

  /// <summary>
  /// True when the lifecycle stage is one the source-generated WhizbangReceptorRegistryQuery
  /// actually emits entries for. Stages outside this set return false unconditionally from
  /// HasReceptors, so we fall back to invoking unconditionally for them.
  /// </summary>
  private static bool _isGatedOutboxStage(LifecycleStage stage) =>
    stage is LifecycleStage.PreOutboxDetached
          or LifecycleStage.PreOutboxInline
          or LifecycleStage.PostOutboxDetached
          or LifecycleStage.PostOutboxInline;

  /// <summary>
  /// Whether any receptor was registered at runtime for this message type at this stage. Internal
  /// so the unresolved-type answer can be asserted directly; the callers pass a type that a wire
  /// name may not have resolved to.
  /// </summary>
  internal bool RuntimeHasReceptors(Type? messageType, LifecycleStage stage) {
    if (messageType is null) {
      return false;
    }
    return _runtimeReceptorRegistry.GetReceptorsFor(messageType, stage).Count > 0;
  }

  /// <summary>
  /// Slice 5a (release/v0.647.0-alpha.1) — single point of truth for the
  /// SecurityContext-establishment-with-timeout pattern across both publish paths
  /// (bulk + singular). Returns true on success (caller continues to lifecycle hooks
  /// and publish), false on timeout (caller's row has already been routed through
  /// the failure channel as SecurityContextEstablishmentFailure; caller should skip
  /// this row via continue/return).
  /// </summary>
  private async ValueTask<bool> _trySecurityContextOrEnqueueTimeoutAsync(
      OutboxWork work, OutboxBatchRow row, IServiceProvider scopedProvider, CancellationToken ct) {
    var timeoutSeconds = _options.SecurityContextTimeoutSeconds;
    var outcome = await SecurityContextHelper.TryEstablishFullContextWithTimeoutAsync(
      work.Envelope, scopedProvider, timeoutSeconds, ct);
    if (outcome == SecurityContextEstablishmentOutcome.TimedOut) {
      LogSecurityContextTimedOut(_logger, work.MessageId, timeoutSeconds);
      _markStreamFailed(row);
      await SecurityContextHelper.EnqueueSecurityContextTimeoutFailureAsync(
        _failureChannel, WorkCategory.Outbox, work.MessageId,
        (MessageProcessingStatus)row.Status, timeoutSeconds, ct);
      return false;
    }
    return true;
  }

  /// <summary>
  /// #3216: an ordinary composite goes out with each child's origin position. The composite has no row in this service's
  /// event store, but this service's own fan-out stored each child under the id every receiver derives
  /// (<see cref="CompositeChildIdentity.IdsOf"/>), so the store answers their commit sequences and stream versions and the
  /// wire envelope carries them by ordinal (zero where a child has none). A composite that carries its children's ids
  /// carries their positions itself (#1628) and is left alone, as is any other message. The positions improve what a
  /// receiver can work out alone and are never a condition of sending: a lookup that fails is logged and the composite goes
  /// out as an older producer sends it. One read per composite, by primary key.
  /// </summary>
  private async ValueTask _stampChildPositionsAsync(OutboxWork work, IMessageEnvelope? typedEnvelope, IServiceProvider services,
      CancellationToken ct) {
    if (typedEnvelope?.Payload is not ICompositeEvent composite
        || composite is IIdentityPreservingComposite or IRawInnerComposite
        || services.GetService<ICompositeChildPositions>() is not { } lookup) {
      return;
    }
    var ids = CompositeChildIdentity.IdsOf(composite, work.MessageId);
    IReadOnlyDictionary<Guid, CompositeChildPosition> positions;
    try {
      positions = await lookup.PositionsOfAsync([.. ids.OfType<Guid>()], ct).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogChildPositionsLookupFailed(_logger, ex, work.MessageId, ids.Count);
      return;
    }
    if (positions.Count == 0) {
      return;
    }
    var sequences = new List<long>(ids.Count);
    var versions = new List<long>(ids.Count);
    foreach (var id in ids) {
      var position = id is { } childId && positions.TryGetValue(childId, out var found) ? found : default;
      sequences.Add(position.CommitSequence);
      versions.Add(position.StreamVersion);
    }
    // The envelope _toOutboxWork rebuilt for the wire: always a MessageEnvelope<JsonElement> of its own.
    var wire = (MessageEnvelope<JsonElement>)work.Envelope;
    wire.InnerSourceCommitSequences = sequences;
    wire.InnerSourceStreamVersions = versions;
  }

  // #2825: whether the envelope _toOutboxWork built for this row carries no commit sequence: an event whose row was
  // fetched before the stamper reached it (and not received with its origin's). The completion records it, so a stamp
  // that lands before the completion does not leave the event marked as published with its sequence.
  private static bool _sentWithoutPosition(OutboxBatchRow row) =>
    row.IsEvent && (row.OriginCommitSequence ?? row.CommitSequence) is null;

  private OutboxWork _toOutboxWork(OutboxBatchRow row) {
    var typeInfo = _jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
    var envelope = JsonSerializer.Deserialize(row.EventData, typeInfo) as IMessageEnvelope<JsonElement>
      ?? throw new InvalidOperationException($"Failed to deserialize envelope for message {row.MessageId}.");
    MessageParseDiagnostics.Record(row.MessageId, MessageParseSource.OutboxRead, MessageParseKind.Envelope);

    // Slice 26.6b: inject source identity into the envelope before publish. The wire
    // version of this envelope must carry SourceServiceId + SourceCommitSequence so
    // the consumer can compare cursors per-source and apply events in the same order
    // the source committed them — deterministic across live and replay paths.
    //
    // COALESCE: when wh_event_store.origin_service_id is non-null this event was 1:1
    // forwarded from another service — preserve the original identity. Otherwise the
    // event was originated locally; populate from the local wh_service_config.service_id.
    // Priority step 1 on the wire: the row's number is authoritative; a row fetched before the column existed
    // falls back to the number stored inside its envelope. The rebuilt wire envelope carries it, or every
    // consumer receives the message undeclared and the producer's declaration never leaves this process.
    var priority = row.Priority;
    if (envelope is MessageEnvelope<JsonElement> concrete) {
      priority = Whizbang.Core.Priority.WorkPriority.FirstDeclared(row.Priority, concrete.Priority);
      var effectiveSourceId = row.OriginServiceId ?? _localServiceId;
      var effectiveCommitSeq = row.OriginCommitSequence ?? row.CommitSequence ?? 0L;
      envelope = new MessageEnvelope<JsonElement> {
        MessageId = concrete.MessageId,
        Payload = concrete.Payload,
        Hops = concrete.Hops,
        DispatchContext = concrete.DispatchContext,
        Version = concrete.Version,
        ReceptorInvocations = concrete.ReceptorInvocations,
        SourceServiceId = effectiveSourceId,
        SourceCommitSequence = effectiveCommitSeq,
        CausedByServiceId = concrete.CausedByServiceId,
        CausedByCommitSequence = concrete.CausedByCommitSequence,
        // #1627: an order-critical event's published predecessor, as the stamper recorded it; the fetch returns it only
        // for an event held until stamped, so the normal flow puts nothing new on the wire.
        PredecessorCommitSequence = row.PredecessorCommitSequence,
        PredecessorType = row.PredecessorEventType,
        // #2800: the version the origin appended the event at, stamped or not, so an event published before its stamp
        // still goes out with a position.
        SourceStreamVersion = row.OriginStreamVersion,
        Priority = priority,
        // A directed or state-only envelope stays so through the publish rebuild; dropping Target here
        // would broadcast a point-to-point message, and dropping StateOnly would re-fire triggers.
        Target = concrete.Target,
        StateOnly = concrete.StateOnly,
      };
    }

    return new OutboxWork {
      MessageId = row.MessageId,
      Priority = priority,
      IsEvent = row.IsEvent,
      Destination = row.Destination,
      Envelope = envelope,
      EnvelopeType = row.EnvelopeType ?? string.Empty,
      MessageType = row.MessageType,
      StreamId = row.StreamId,
      PartitionNumber = row.PartitionNumber,
      Attempts = row.Attempts,
      Status = (MessageProcessingStatus)row.Status,
      Flags = WorkBatchOptions.None,
      // Carry the raw metadata through: the typed envelope metadata is a closed shape, so the temporal
      // engine's occurrence keys (scheduleId / authority / delivery guarantee) only survive here.
      MetadataJson = row.Metadata,
    };
  }


  [LoggerMessage(EventId = 62, Level = LogLevel.Warning,
    Message = "Could not read the positions of composite {CompositeId}'s {Children} children; it is sent without them, and each receiver places them itself (#3216)")]
  static partial void LogChildPositionsLookupFailed(ILogger logger, Exception ex, Guid compositeId, int children);

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "OutboxDrainWorker started: maxPerStream={MaxPerStream}")]
  static partial void LogStarted(ILogger logger, int maxPerStream);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "OutboxDrainWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "OutboxDrainWorker disabled — idle")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: no transport is registered (no IMessagePublishStrategy registered). Only a schedule occurrence with no destination is delivered, to this service's receptors; every other outbox message stays in the outbox, unpublished")]
  static partial void LogNoTransportRegistered(ILogger logger);

  [LoggerMessage(EventId = 63, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: message {MessageId} needs a transport and none is registered; it is left in the outbox, and stream {StreamId} waits behind it")]
  static partial void LogLeftForATransport(ILogger logger, Guid messageId, Guid streamId);

  [LoggerMessage(EventId = 5, Level = LogLevel.Error,
    Message = "OutboxDrainWorker: drain failed for stream {StreamId}")]
  static partial void LogDrainError(ILogger logger, Guid streamId, Exception ex);

  [LoggerMessage(EventId = 48, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: batched fetch failed for {StreamCount} streams; " +
              "falling back to per-stream fetches to isolate the failure")]
  static partial void LogBatchFetchFellBackToPerStream(ILogger logger, int streamCount, Exception ex);

  /// <summary>
  /// Resolves the local service identity again when the startup lookup left it empty. A transient
  /// failure at startup (the schema not yet reachable, the database saturated) used to stamp an empty
  /// <c>SourceServiceId</c> on every envelope for the life of the process, which downstream consumers
  /// record as-is: the producing service becomes unattributable. Retried before each batch until it
  /// resolves; failures stay at Debug because the startup warning already named the consequence. A
  /// cancellation surfaces here as a logged failure too: the batch drain that follows observes the same
  /// token and stops the loop, so nothing is lost by not rethrowing.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTests.cs:OutboxDrainWorker_LocalServiceIdLookupFailsOnceAtStartup_ResolvesBeforeTheNextBatchAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTests.cs:OutboxDrainWorker_LocalServiceIdResolvedAtStartup_DoesNotLookItUpAgainAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTests.cs:OutboxDrainWorker_LocalServiceIdEmptyAtStartup_WarnsAndRetriesBeforeEachBatchAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTests.cs:OutboxDrainWorker_LocalServiceIdLookupKeepsFailing_RecordsEachRetryAtDebugAsync</tests>
  private async Task _ensureLocalServiceIdAsync(CancellationToken ct) {
    if (_localServiceId != Guid.Empty) {
      return;
    }
    try {
      await using var scope = _scopeFactory.CreateAsyncScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
      var resolved = await coordinator.GetLocalServiceIdAsync(ct);
      if (resolved != Guid.Empty) {
        _localServiceId = resolved;
        LogLocalServiceIdResolvedLate(_logger, resolved);
      }
    } catch (Exception ex) {
      LogLocalServiceIdRetryFailed(_logger, ex);
    }
  }

  [LoggerMessage(EventId = 50, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: local service identity is empty after startup; envelopes publish with an empty " +
              "SourceServiceId until a later batch resolves it (retried before each batch)")]
  static partial void LogLocalServiceIdEmptyAtStartup(ILogger logger);

  [LoggerMessage(EventId = 51, Level = LogLevel.Information,
    Message = "OutboxDrainWorker: local service identity resolved to {ServiceId}; envelopes from here on carry it")]
  static partial void LogLocalServiceIdResolvedLate(ILogger logger, Guid serviceId);

  [LoggerMessage(EventId = 52, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: local service identity lookup failed again; will retry before the next batch")]
  static partial void LogLocalServiceIdRetryFailed(ILogger logger, Exception ex);

  /// <summary>Issue #630: the lookup is best-effort, but its failure must not be silent.</summary>
  /// <docs>messaging/work-coordinator#local-service-identity</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerTests.cs:OutboxDrainWorker_LocalServiceIdLookupFails_LogsTheConsequenceAndKeepsDrainingAsync</tests>
  [LoggerMessage(EventId = 49, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: local service identity lookup failed; publishing continues, but every " +
              "envelope this instance publishes will carry an empty SourceServiceId, so downstream consumers " +
              "will attribute those messages to themselves. Check that wh_service_config is reachable in the " +
              "DbContext's schema.")]
  static partial void LogLocalServiceIdLookupFailed(ILogger logger, Exception ex);

  // #1976: the row is failed, so the attempts bound governs it and the pre-publish gate dead-letters it at the bound,
  // which logs the dead-letter record. The attempt itself is a Warning.
  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: failed to deserialize envelope for {MessageId}")]
  static partial void LogDeserializeFailed(ILogger logger, Guid messageId, Exception ex);

  // #1976: a failed publish is retried and dead-lettered at the bound, which logs the dead-letter record (EventId
  // 1901); each attempt is a Warning carrying its exception.
  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: publish threw for {MessageId}")]
  static partial void LogPublishFailed(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 8, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: lifecycle deserialize failed for {MessageId} — Pre/Post Outbox lifecycle skipped for this message")]
  static partial void LogLifecycleDeserializeError(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: lifecycle stage {Stage} failed for {MessageId}; publish path continues")]
  static partial void LogLifecycleStageError(ILogger logger, Guid messageId, string stage, Exception ex);

  [LoggerMessage(EventId = 61, Level = LogLevel.Information,
    Message = "Detached lifecycle stage {Stage} for message {MessageId} did not finish: the host is stopping")]
  static partial void LogDetachedStageStopped(ILogger logger, string stage, Guid messageId);

  // EventId 10 (a dead letter, at Warning) is retired: every dead letter is the DeadLetterLog record (#1901).

  [LoggerMessage(EventId = 11, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker IDeadLetterStore.MoveAsync failed for {MessageId} — falling through to publish")]
  static partial void LogOutboxDlqMoveFailed(ILogger logger, Guid messageId, Exception ex);

  [LoggerMessage(EventId = 12, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker DROPPED control-plane message {MessageId} ({MessageType}) after {Attempts} attempt(s) — " +
              "control-plane traffic is re-emitted on its own cadence and is never durably dead-lettered")]
  static partial void LogOutboxControlPlaneDropped(ILogger logger, Guid messageId, string messageType, int attempts);

  [LoggerMessage(EventId = 55, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker EstablishFullContextAsync timed out for {MessageId} after {TimeoutSeconds}s — IMessageSecurityContextProvider implementation hung; routing to failure channel with Reason=SecurityContextEstablishmentFailure")]
  static partial void LogSecurityContextTimedOut(ILogger logger, Guid messageId, int timeoutSeconds);

  [LoggerMessage(EventId = 13, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker transport publish timed out for batch of {RowCount} row(s) after {TimeoutSeconds}s — SDK call did not return; routing each row to failure channel with Reason=TransportException")]
  static partial void LogPublishTimedOut(ILogger logger, int rowCount, int timeoutSeconds);

  // v0.656 forensic Debug instrumentation: stuck-row diagnosis.
  // Operators override `Whizbang.Core.Workers.OutboxDrainWorker` to Debug
  // to surface which silent path is consumed between two-minute claim cycles. Keep at Debug
  // level so production logs aren't flooded; the Whizbang.Core.Workers default stays Information.

  [LoggerMessage(EventId = 30, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: drain stream {StreamId} entered")]
  static partial void LogDrainStreamEntered(ILogger logger, Guid streamId);

  [LoggerMessage(EventId = 31, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: stream {StreamId} fetch batch #{FetchCount} starting")]
  static partial void LogFetchBatchStart(ILogger logger, Guid streamId, int fetchCount);

  [LoggerMessage(EventId = 32, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: stream {StreamId} fetch batch #{FetchCount} returned {RowCount} row(s)")]
  static partial void LogFetchBatchReturned(ILogger logger, Guid streamId, int fetchCount, int rowCount);

  [LoggerMessage(EventId = 33, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: pre-publish DLQ gate eval msg={MessageId} attempts={Attempts} max={MaxAttempts} dlqStore={HasDlqStore}")]
  static partial void LogPrePublishGateEval(ILogger logger, Guid messageId, int attempts, int maxAttempts, bool hasDlqStore);

  [LoggerMessage(EventId = 34, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: pre-publish DLQ gate FIRING for {MessageId} (attempts={Attempts} > max={MaxAttempts}) — moving to wh_dead_letters")]
  static partial void LogPrePublishGateFiring(ILogger logger, Guid messageId, int attempts, int maxAttempts);

  [LoggerMessage(EventId = 35, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync entered with {RowCount} row(s)")]
  static partial void LogPublishBulkEntered(ILogger logger, int rowCount);

  [LoggerMessage(EventId = 36, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: msg={MessageId} typedEnvelope={HasEnvelope} destination={Destination}")]
  static partial void LogTypedEnvelopeResolved(ILogger logger, Guid messageId, bool hasEnvelope, string destination);

  [LoggerMessage(EventId = 37, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: SecurityContext START msg={MessageId}")]
  static partial void LogSecurityContextStart(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 38, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: SecurityContext OK msg={MessageId}")]
  static partial void LogSecurityContextOk(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 39, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: SecurityContext TIMED OUT msg={MessageId} — skipping row this iteration")]
  static partial void LogSecurityContextTimedOutSkipRow(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 40, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: PreOutbox lifecycle START msg={MessageId}")]
  static partial void LogPreOutboxLifecycleStart(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 41, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: PreOutbox lifecycle END msg={MessageId}")]
  static partial void LogPreOutboxLifecycleEnd(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 42, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: no eligible works after deserialize/lifecycle — returning")]
  static partial void LogPublishBulkNoWork(ILogger logger);

  [LoggerMessage(EventId = 43, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: PublishBatchAsync STARTING with {WorkCount} work(s), timeoutSec={TimeoutSeconds}")]
  static partial void LogPublishBatchStart(ILogger logger, int workCount, int timeoutSeconds);

  [LoggerMessage(EventId = 44, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker.PublishBulkAsync: PublishBatchAsync RETURNED with {ResultCount} result(s)")]
  static partial void LogPublishBatchReturned(ILogger logger, int resultCount);

  [LoggerMessage(EventId = 45, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker._publishOneAsync entered msg={MessageId} dest={Destination}")]
  static partial void LogPublishOneEntered(ILogger logger, Guid messageId, string destination);

  [LoggerMessage(EventId = 46, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker._publishOneAsync: PublishOneAsync STARTING msg={MessageId} timeoutSec={TimeoutSeconds}")]
  static partial void LogPublishOneStart(ILogger logger, Guid messageId, int timeoutSeconds);

  [LoggerMessage(EventId = 47, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker._publishOneAsync: PublishOneAsync RETURNED msg={MessageId} success={Success}")]
  static partial void LogPublishOneReturned(ILogger logger, Guid messageId, bool success);

  /// <summary>
  /// How many times one continuation round is attempted when the store ends it on a conflict with
  /// another transaction (a deadlock or a serialization failure) before the round is given up (#936).
  /// </summary>
  internal const int CONTINUATION_TRANSIENT_ATTEMPTS = 3;

  /// <summary>The event id of a drain batch lost to a database failure that passes of its own accord.</summary>
  internal const int TRANSIENT_BATCH_DRAIN_FAILURE_EVENT_ID = 53;

  /// <summary>The event id of a drain batch lost to a failure that is this framework's own defect.</summary>
  internal const int BATCH_DRAIN_FAILURE_EVENT_ID = 54;

  [LoggerMessage(EventId = TRANSIENT_BATCH_DRAIN_FAILURE_EVENT_ID, Level = LogLevel.Warning,
    Message = "Outbox drain batch failed on a transient database failure ({Reason}, SQLSTATE {SqlState}); "
            + "the streams re-offer via the claim backstop")]
  static partial void LogTransientBatchDrainFailed(
    ILogger logger, string reason, string sqlState, Exception exception);

  [LoggerMessage(EventId = 57, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker: stream {StreamId} holds {Rows} row(s) behind a failed publish this cycle; they wait for its retry")]
  static partial void LogStreamHeldBehindFailure(ILogger logger, Guid streamId, int rows);

  [LoggerMessage(EventId = 64, Level = LogLevel.Information,
    Message = "OutboxDrainWorker: schedule occurrence {MessageId} is no longer this instance's to deliver (its schedule was canceled, another instance took it, or its lease ran out); it is not delivered here")]
  static partial void LogOccurrenceNotTakenUp(ILogger logger, Guid messageId);

  [LoggerMessage(EventId = 65, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: could not take up schedule occurrence {MessageId} before its first delivery; it is not delivered this cycle and its stream waits")]
  static partial void LogOccurrenceTakeUpFailed(ILogger logger, Guid messageId, Exception exception);

  [LoggerMessage(EventId = 58, Level = LogLevel.Debug,
    Message = "OutboxDrainWorker continued {Streams} stream(s) from their leases: {Rows} row(s) in round {Round}")]
  static partial void LogStreamsContinued(ILogger logger, int streams, int rows, int round);

  [LoggerMessage(EventId = 59, Level = LogLevel.Warning,
    Message = "OutboxDrainWorker: continuing {Streams} stream(s) lost a {Reason} (SQLSTATE {SqlState}) on attempt {Attempt}; "
            + "retrying at once from the same cursors")]
  static partial void LogContinuationRetried(
    ILogger logger, string reason, string? sqlState, int streams, int attempt, Exception exception);

  [LoggerMessage(EventId = 60, Level = LogLevel.Information,
    Message = "OutboxDrainWorker: transport not ready; held {Streams} stream(s) and renewed the leases of {Rows} row(s) without publishing")]
  static partial void LogPublishHeldTransportNotReady(ILogger logger, int streams, int rows);

  [LoggerMessage(EventId = BATCH_DRAIN_FAILURE_EVENT_ID, Level = LogLevel.Error,
    Message = "Outbox drain batch failed; the streams re-offer via the claim backstop, but this failure "
            + "is not the database's and wants fixing")]
  static partial void LogBatchDrainFailed(ILogger logger, Exception exception);
}

/// <summary>Configuration for <see cref="OutboxDrainWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
public sealed class OutboxDrainWorkerOptions {
  /// <summary>
  /// Killswitch.
  /// <para>
  /// <strong>Default: <c>true</c></strong>. This is the only outbox publish path: with it off, a host
  /// stores outbox rows and publishes none of them.
  /// </para>
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Cap on how many leased outbox rows to drain per stream per iteration. Default 100.</summary>
  public int MaxPerStream { get; set; } = 100;

  /// <summary>
  /// Continue a stream from the lease it already holds once its rows are published, instead of waiting
  /// for the next claim cycle (#917). Default <c>true</c>. Each round leases up to
  /// <see cref="MaxPerStream"/> of the stream's next rows. A stream with a failed publish is never
  /// continued; its remaining rows wait for the retry.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  public bool ContinueStreamRuns { get; set; } = true;

  /// <summary>
  /// How many continuation rounds one drain cycle may run before handing back to the claim cycle.
  /// Default 10. Bounds how long a few long streams can hold the drain while other streams wait.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  public int MaxContinuationRounds { get; set; } = 10;

  /// <summary>
  /// Largest cross-stream publish batch (default 25). Zero keeps the legacy per-stream behavior.
  /// </summary>
  /// <remarks>
  /// The drain used to assemble its batch from ONE stream's rows. Measured on a producer
  /// mid-import: 88% of "bulk" publishes carried a single message, because 98% of streams held
  /// exactly one pending row. Per-stream ORDERING is a real invariant; per-stream BATCHING is
  /// not implied by it.
  /// </remarks>
  public int MaxPublishBatchSize { get; set; } = 25;

  /// <summary>
  /// Cap on the total PAYLOAD BYTES fetched per stream per iteration. Default 4 MB.
  /// <c>null</c> or non-positive disables it, restoring the count-only bound.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The outbox sibling of <see cref="InboxDrainWorkerOptions.MaxBytesPerStream"/>.
  /// <see cref="MaxPerStream"/> assumes rows are roughly the same size; control-plane traffic
  /// breaks that badly — a redelivery composite carries a whole page of event history, so one
  /// row can dwarf an ordinary command by orders of magnitude. An origin serving a backlog of
  /// queued redelivery requests turns "fetch 100 rows" into tens of megabytes per round trip,
  /// several times that on the managed heap, per concurrent drain consumer. Observed live as an
  /// origin service OOM-looping through a raised memory limit while productively serving
  /// backfill: each restart re-fetched the same oversized slice and died on it.
  /// </para>
  /// <para>
  /// The budget trims the TAIL of a slice in publish order: at least one row per stream is
  /// always returned, so an oversized message is still published rather than stalling its
  /// stream forever. Ordinary traffic never reaches the budget — 100 rows at 2 KB is 200 KB
  /// against a 4 MB ceiling.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  public long? MaxBytesPerStream { get; set; } = 4L * 1024 * 1024;

  /// <summary>
  /// Dead-letter threshold for wh_outbox rows. Total number of publish attempts permitted
  /// before the row is moved into wh_dead_letters (via IDeadLetterStore.MoveAsync).
  /// </summary>
  /// <remarks>
  /// <para>
  /// Default <c>10</c> (v0.502). Prior versions had no max — failed outbox rows accumulated
  /// in wh_outbox indefinitely. Set to <c>null</c> explicitly to restore the prior
  /// no-limit behavior. The check fires per-row before publishing; the same
  /// strict-greater-than semantics as <see cref="InboxDispatchWorkerOptions.MaxInboxAttempts"/>
  /// — value of <c>10</c> permits 10 total attempts; the 11th claim's drain dead-letters.
  /// </para>
  /// </remarks>
  public int? MaxOutboxAttempts { get; set; } = 10;

  /// <summary>
  /// Cap on how many distinct streams to drain concurrently within a single batch from the
  /// drain channel. Per-stream FIFO is preserved (rows within a stream still publish in
  /// order); ONLY cross-stream draining parallelizes. Default 16 — tuned for a single
  /// publisher pod against Azure Service Bus where round-trips dominate per-message cost.
  /// Set to 1 to restore the serial (pre-fix) behavior.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#cross-stream-parallelism</docs>
  public int MaxConcurrentStreams { get; set; } = 16;

  /// <summary>
  /// Sliding-window batching policy for stream_id signals from <see cref="IOutboxDrainChannel"/>.
  /// When the channel emits a stream_id, the drainer waits up to <see cref="SlidingWindowBatcherOptions.SlidingWindow"/>
  /// for additional signals before processing — letting more outbox messages accumulate before
  /// the fetch. Bounded by <see cref="SlidingWindowBatcherOptions.MaxWait"/> and
  /// <see cref="SlidingWindowBatcherOptions.MaxSize"/>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#sliding-window</docs>
  public SlidingWindowBatcherOptions Batcher { get; set; } = new();

  /// <summary>
  /// Timeout for the per-message <c>SecurityContextHelper.EstablishFullContextAsync</c>
  /// call. When the consumer-side <see cref="Whizbang.Core.Security.IMessageSecurityContextProvider"/>
  /// hangs longer than this, the worker cancels the call, enqueues a
  /// <see cref="MessageFailure"/> with
  /// <see cref="MessageFailureReason.SecurityContextEstablishmentFailure"/>, and
  /// proceeds to the next row. Default 10 s.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Introduced in Slice 5a of release/v0.647.0-alpha.1 after a consumer's production
  /// stuck-row pattern was traced to the consumer's IMessageSecurityContextProvider
  /// hanging on the tenant id carried by the envelope.
  /// Without this timeout, the publish path waits on the security context
  /// establishment indefinitely; <c>claim_orphaned_outbox</c> keeps re-leasing
  /// the row, attempts increments forever, and no forensic signal surfaces.
  /// </para>
  /// </remarks>
  /// <docs>operations/dead-letter-queue/internal-dlq</docs>
  public int SecurityContextTimeoutSeconds { get; set; } = 10;

  /// <summary>
  /// Timeout for the per-batch (or per-row) transport publish call
  /// (<see cref="IMessagePublishStrategy.PublishBatchAsync"/> or
  /// <see cref="IMessagePublishStrategy.PublishAsync"/>). When the transport SDK
  /// hangs longer than this — i.e. doesn't return AND doesn't throw — the worker
  /// cancels the call, enqueues a <see cref="MessageFailure"/> per row with
  /// <see cref="MessageFailureReason.TransportException"/>, and proceeds. Default
  /// 60 s — matches the Azure Service Bus client's request-timeout convention.
  /// Set to 0 to disable (legacy hang-until-shutdown behavior).
  /// </summary>
  /// <remarks>
  /// <para>
  /// Introduced in Slice 4 of release/v0.648.0-alpha.1 (initially default 120 s,
  /// then briefly default 0 / opt-in). Slice 5a (v0.647) wrapped the
  /// SecurityContext establishment in a timeout; the same class of stuck row
  /// still spun because the hang was one stack frame later — the transport
  /// SDK <c>PublishBatchAsync</c> call never returns AND never throws. Without
  /// this timeout, the worker waits for the SDK indefinitely;
  /// <c>claim_orphaned_outbox</c> re-leases the row, attempts increments
  /// forever, the topic's last-access timestamp stays stale, and no forensic
  /// signal surfaces.
  /// </para>
  /// <para>
  /// Default 60 s is on out-of-box because every consumer needs the protection,
  /// not just the one that hit the issue first. The threshold matches the
  /// Azure SDK request-timeout convention — long enough to absorb a normal
  /// publish + worst-case slowdowns under load, short enough to break the
  /// claim-orphan retry cycle within a single operator pager-window. If a
  /// deployment legitimately needs longer publishes, set this option higher
  /// per environment rather than disabling it.
  /// </para>
  /// </remarks>
  /// <docs>operations/dead-letter-queue/internal-dlq</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PublishTimeoutTests.cs:OutboxDrainWorker_PublishBatchHangs_TimesOutAndEnqueuesFailurePerRowAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PublishTimeoutTests.cs:OutboxDrainWorker_PublishSingularHangs_TimesOutAndEnqueuesFailureAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PublishTimeoutTests.cs:OutboxDrainWorker_PublishStrategyIgnoresCt_StillTimesOutAndEnqueuesFailureAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerGapTests.cs:OutboxDrainWorker_PublishTimeoutZero_SingularPath_PublishesAndCompletesAsync</tests>
  public int PublishTimeoutSeconds { get; set; } = 60;
}
