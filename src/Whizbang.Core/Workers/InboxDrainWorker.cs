// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Workers;

/// <summary>
/// Per-stream-id inbox drainer. Reads stream_ids from <see cref="IInboxDrainChannel"/>, calls
/// <see cref="IWorkCoordinator.FetchInboxBatchAsync"/> to pull all leased rows for that stream,
/// reconstructs <see cref="InboxWork"/> per row, and writes each to the existing
/// <see cref="IInboxChannelWriter"/> in stream-FIFO order.
/// </summary>
/// <remarks>
/// <para>
/// Adapter design: the actual handler dispatch + lifecycle hooks live in
/// <see cref="InboxDispatchWorker"/>. This worker only does the payload fetch, then re-feeds
/// the existing inbox channel. That keeps the dispatch path unchanged and minimizes risk.
/// Once <c>claim_work</c> SQL drops the inbox body projection (analogous to the outbox step 5b),
/// this adapter becomes the only source of <see cref="InboxWork"/> records.
/// </para>
/// <para>
/// Per-stream FIFO is preserved: channel-reader semantics give one drainer task per stream_id;
/// within a stream the fetch returns rows in <c>received_at</c> order; we write them to the
/// inbox channel in that order. <see cref="InboxDispatchWorker"/> reads sequentially.
/// </para>
/// <para>
/// <strong>Enabled by default</strong> (<see cref="InboxDrainWorkerOptions.Enabled"/>). <c>claim_work</c>
/// returns only the inbox stream ids, so this drainer is the only source of inbox work for
/// <see cref="InboxDispatchWorker"/>; disabling it stops inbox dispatch.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
#pragma warning disable S107 // DI-injection constructor: every parameter is a registered service or an optional seam, and a parameter object would only move the list (same reasoning as Dispatcher)
public sealed partial class InboxDrainWorker(
  IServiceScopeFactory scopeFactory,
  IServiceInstanceProvider instanceProvider,
  IInboxDrainChannel drainChannel,
  IInboxChannelWriter inboxChannelWriter,
  IOptions<InboxDrainWorkerOptions> options,
  JsonSerializerOptions jsonOptions,
  ILogger<InboxDrainWorker> logger,
  ClaimChurnFeedback? churnFeedback = null,
  TimeProvider? timeProvider = null,
  DatabaseFailureEscalationOptions? databaseFailureEscalation = null) : BackgroundService {
#pragma warning restore S107
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly ClaimChurnFeedback? _churnFeedback = churnFeedback;
  private readonly PoisonAdmissionPolicy _poisonPolicy = new(new PoisonAdmissionPolicy.Settings());
  private readonly IServiceInstanceProvider _instanceProvider = ArgumentGuard.NotNull(instanceProvider);
  private readonly IInboxDrainChannel _drainChannel = ArgumentGuard.NotNull(drainChannel);
  private readonly IInboxChannelWriter _inboxChannelWriter = ArgumentGuard.NotNull(inboxChannelWriter);
  private readonly InboxDrainWorkerOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly JsonSerializerOptions _jsonOptions = ArgumentGuard.NotNull(jsonOptions);
  private readonly ILogger<InboxDrainWorker> _logger = ArgumentGuard.NotNull(logger);
  // #1986: a run of transient database failures logs one Error past the threshold, and one line when it ends.
  private readonly DatabaseFailureEscalation _databaseFailures = new(
    nameof(InboxDrainWorker), databaseFailureEscalation ?? new DatabaseFailureEscalationOptions(),
    timeProvider ?? TimeProvider.System, ArgumentGuard.NotNull(logger));

  /// <summary>The tracker this worker's transient database failures are reported to (#1986).</summary>
  internal DatabaseFailureEscalation DatabaseFailures => _databaseFailures;
  // Idle-state tracking for fixture cleanup-between-tests coordination. Mirrors the
  // sibling OutboxDrainWorker contract so fixtures can wait deterministically for the
  // inbox drain pipeline to quiesce before truncating tables.
  private volatile bool _isIdle = true;

  /// <summary>
  /// True when the worker is currently between batches with no pending stream_ids to drain.
  /// </summary>
  /// <docs>operations/workers/inbox-dispatch-worker</docs>
  public bool IsIdle => _isIdle;

  /// <summary>
  /// Fires on the idle → active transition (a non-empty batch starts processing).
  /// </summary>
  public event WorkProcessingStartedHandler? OnWorkProcessingStarted;

  /// <summary>
  /// Fires on the active → idle transition (a batch finishes). Use this in test
  /// fixtures to wait deterministically for the inbox drain pipeline to quiesce.
  /// </summary>
  /// <docs>operations/workers/inbox-dispatch-worker</docs>
  public event WorkProcessingIdleHandler? OnWorkProcessingIdle;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    LogStarted(_logger, _options.MaxPerStream);

    if (!_options.Enabled) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      LogStopped(_logger);
      return;
    }

    var batcher = new SlidingWindowBatcher<Guid>(_drainChannel.Reader, _options.Batcher);
    try {
      await foreach (var batch in batcher.ReadBatchesAsync(stoppingToken)) {
        _setIdleState(active: true);
        try {
          // Dedupe within the batch — multiple ClaimWorker ticks during the sliding window can
          // emit the same stream_id repeatedly. v0.685 — drain the whole deduped batch with a
          // SINGLE multi-stream FetchInboxBatchAsync call, then dispatch per-stream in C#.
          // A production measurement showed ~1.9 fetch calls per event with the prior
          // per-stream loop because each stream had only 1-2 rows; the fetch CTE's per-call
          // setup (parse + plan + window-sort) dominated. Batching streams amortizes that.
          var distinctStreams = new HashSet<Guid>(batch);
          if (distinctStreams.Count > 0) {
            await _drainStreamBatchAsync([.. distinctStreams], stoppingToken);
          }
          _databaseFailures.Succeeded();
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
          throw;
        } catch (Exception ex) {
          // A transient infrastructure failure (pool exhaustion, a DB blip) must never fault
          // this worker: the host default (StopHost) would turn it into a full service outage.
          // Inbox rows are durable and the claim backstop re-offers the streams — log and
          // continue loses nothing. The shared classifier decides which of the two lines it is, so
          // a deadlock that will pass and a defect that will not read differently in a log.
          WorkerLoopRecovery.Report(ex,
            (transient, cause) => {
              LogTransientBatchDrainFailed(_logger, transient.Reason, transient.SqlStateOrNone, cause);
              _databaseFailures.Failed(transient);
            },
            cause => LogBatchDrainFailed(_logger, cause));
        } finally {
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
  /// Idempotent transition helper. Fires the matching event only on actual state changes.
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
  /// v0.685 — batched-fetch drain for a set of stream_ids. One multi-stream
  /// <see cref="IWorkCoordinator.FetchInboxBatchAsync"/> call amortizes the
  /// CTE setup cost (parse + plan + window-sort) across the whole batch.
  /// Streams that filled their per-stream cap fall back to the existing
  /// per-stream loop-until-empty path so they don't get short-changed on the
  /// tail. Per-stream error isolation matches the prior foreach pattern.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  /// <summary>
  /// The configured byte budget, or null when disabled. Non-positive is treated as "off" so a
  /// misconfigured zero cannot silently starve every fetch down to one row per stream.
  /// </summary>
  private long? _byteBudget() =>
    _options.MaxBytesPerStream is > 0 ? _options.MaxBytesPerStream : null;

  // Sizes the per-stream page from observed depth. Lazily built so the options are read after
  // configuration has bound, and null when pinned so the previous fixed-cap path is untouched.
  private AdaptiveStreamBatch? _streamBatchGovernor;

  private AdaptiveStreamBatch? _streamBatch() {
    if (!_options.AdaptivePerStreamEnabled) {
      return null;
    }
    return _streamBatchGovernor ??= new AdaptiveStreamBatch(
      ceiling: Math.Max(_options.MaxPerStream, _options.MaxPerStreamCeiling),
      floor: _options.MaxPerStream,
      additiveStep: _options.MaxPerStream);
  }

  /// <summary>Rows to request per stream on the next fetch.</summary>
  private int _effectivePerStream() => _streamBatch()?.Current ?? _options.MaxPerStream;

  // What each stream was last seen holding. Bounded by pruning to the streams actually being
  // drained: an unbounded map keyed by stream id would grow for the life of the process on a
  // workload that keeps minting new streams.
  private readonly Dictionary<Guid, int> _observedDepth = [];
  private StreamFairShareAllocator? _allocator;

  private StreamFairShareAllocator _fairShare() =>
    _allocator ??= new StreamFairShareAllocator(new StreamFairShareAllocator.Settings {
      MinRowsPerStream = Math.Max(1, _options.MinRowsPerStream),
      MaxRowsPerStream = Math.Max(_options.MaxPerStream, _options.MaxPerStreamCeiling),
    });

  /// <summary>One fetch: a cap, and the streams that share it.</summary>
  /// <param name="Cap">Rows to request per stream in this call.</param>
  /// <param name="Streams">Streams travelling together at that cap.</param>
  internal readonly record struct FetchGroup(int Cap, IReadOnlyList<Guid> Streams);

  /// <summary>
  /// Turns a global row budget into the fetches that will actually be issued.
  /// </summary>
  /// <remarks>
  /// A fetch takes ONE cap for every stream in the call, so per-stream allocations cannot be issued
  /// directly. Each allocation is quantized DOWN to a multiple of the floor and streams sharing a
  /// quantized cap travel together: that bounds the call count to ceiling/floor however many
  /// streams are active, and rounding down keeps the total inside the budget instead of drifting
  /// over it every cycle.
  /// </remarks>
  private List<FetchGroup> _planFetches(IReadOnlyList<Guid> streamIds) {
    if (streamIds.Count == 0) {
      return [];
    }

    var floor = Math.Max(1, _options.MaxPerStream);
    var ceiling = Math.Max(floor, _options.MaxPerStreamCeiling);

    // Default budget is what the previous fixed cap implied, so redistribution never costs total
    // throughput -- it only changes WHERE the rows go.
    // The breadth pass reserves a floor for EVERY stream, so a budget of exactly streams x floor is
    // consumed before depth weighting runs — every stream, one row deep or ten thousand, then gets
    // the same page. That made the adaptation engage only at LOW stream counts, which is backwards:
    // a deep stream among many is precisely the case that serializes.
    //
    // DepthHeadroomFactor funds depth on top of breadth. The ceiling term additionally lets a
    // single deep stream reach full width when few streams are active. Growth stays bounded by the
    // per-stream ceiling and by what a lease window can drain.
    var headroom = Math.Max(1, _options.DepthHeadroomFactor);
    var budget = _options.MaxRowsPerCycle > 0
      ? _options.MaxRowsPerCycle
      : Math.Max(streamIds.Count * floor * headroom, ceiling);

    var demands = new List<StreamDemand>(streamIds.Count);
    for (var i = 0; i < streamIds.Count; i++) {
      // A stream nobody has measured is assumed floor-deep: enough to be admitted and produce the
      // observation that sizes it properly next cycle.
      var depth = _observedDepth.TryGetValue(streamIds[i], out var d) && d > 0 ? d : floor;
      demands.Add(new StreamDemand(streamIds[i], depth));
    }

    var groups = new Dictionary<int, List<Guid>>();
    foreach (var a in _fairShare().Allocate(budget, demands)) {
      // Quantize DOWN to a floor multiple, never below the floor: a thinner slice fetches a
      // uselessly small page and guarantees another round-trip.
      var quantized = Math.Clamp(a.Rows / floor * floor, floor, ceiling);
      if (!groups.TryGetValue(quantized, out var list)) {
        list = [];
        groups[quantized] = list;
      }
      list.Add(a.StreamId);
    }

    var plan = new List<FetchGroup>(groups.Count);
    foreach (var kv in groups) {
      plan.Add(new FetchGroup(kv.Key, kv.Value));
    }
    return plan;
  }

  private void _recordDepth(Guid streamId, int rowsReturned, int capRequested) {
    // A saturated fetch proves only a LOWER bound, so credit the stream with more than it returned
    // or the allocation can never climb past the cap that limited it.
    _observedDepth[streamId] = rowsReturned >= capRequested ? capRequested * 2 : rowsReturned;
  }

  private void _pruneDepth(IReadOnlyList<Guid> keep) {
    if (_observedDepth.Count <= 4096) {
      return;
    }
    var live = new HashSet<Guid>(keep);
    var stale = _observedDepth.Keys.Where(k => !live.Contains(k)).ToList();
    for (var i = 0; i < stale.Count; i++) {
      _observedDepth.Remove(stale[i]);
    }
  }

  /// <summary>Test seam: the fetches that would be issued for these streams.</summary>
  internal IReadOnlyList<FetchGroup> PlanFetchesForTest(IReadOnlyList<Guid> streamIds)
    => _planFetches(streamIds);

  /// <summary>Test seam: seeds what a stream was last seen holding.</summary>
  internal void RecordObservedDepthForTest(Guid streamId, int depth) => _observedDepth[streamId] = depth;

  /// <summary>Test seam for the depth-map prune. The prune only runs mid-cycle past a size
  /// threshold, so reaching it through a real drain would need a coordinator serving thousands
  /// of streams.</summary>
  internal void PruneDepthForTest(IReadOnlyList<Guid> keep) => _pruneDepth(keep);

  /// <summary>Test seam: how many streams the depth map is currently holding.</summary>
  internal int ObservedDepthCountForTest => _observedDepth.Count;

  /// <summary>Test seam: the page size the next fetch would request.</summary>
  internal int EffectivePerStreamForTest() => _effectivePerStream();

  /// <summary>Test seam: folds one fetch outcome in, exactly as the drain path does.</summary>
  internal void ObservePageForTest(int rowsReturned, int capRequested, IReadOnlyList<InboxBatchRow> rows)
    => _observePage(rowsReturned, capRequested, rows);

  /// <summary>
  /// Folds one stream's fetch outcome into the page size.
  /// </summary>
  /// <remarks>
  /// Growth is NOT gated on the outstanding budget's drain sample here, unlike the claim window.
  /// That gate exists because the window infers capacity indirectly and would otherwise ramp blind
  /// at cold start. This control's growth signal is direct evidence -- a page that came back full
  /// means the stream really held that much -- and it starts at the floor and adds one step per
  /// clean saturated cycle, so it cannot jump ahead of what it has actually observed.
  /// </remarks>
  private void _observePage(int rowsReturned, int capRequested, IReadOnlyList<InboxBatchRow> rows) {
    var governor = _streamBatch();
    if (governor is null) {
      return;
    }
    var reclaimed = 0;
    for (var i = 0; i < rows.Count; i++) {
      if (rows[i].Attempts > 1) {
        reclaimed++;
      }
    }
    governor.Observe(rowsReturned, capRequested, reclaimed);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S3776:Cognitive Complexity of methods should not be too high", Justification = "The drain loop's admission, dispatch and completion branches read as one sequence, and the drain worker tests cover them branch by branch.")]
  private async Task _drainStreamBatchAsync(List<Guid> streamIds, CancellationToken ct) {
    foreach (var sid in streamIds) {
      _drainChannel.MarkDraining(sid);
    }
    var batchScopeOk = false;
    try {
      using var scope = _scopeFactory.CreateScope();
      var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

      // One fetch takes a single cap, so the allocation is issued as one fetch per quantized cap:
      // deep streams travel together at a wide page, shallow ones at the floor. Bounded to
      // ceiling/floor calls however many streams are active.
      var plan = _planFetches(streamIds);
      // #1793: rows the working-set budget turned away this cycle, handed back once the streams are done.
      var deferred = new TurnedAwayRows();
      var capByStream = new Dictionary<Guid, int>(streamIds.Count);
      var collected = new List<InboxBatchRow>();
      using var fetch = new OpenFetch(_inboxChannelWriter);
      foreach (var group in plan) {
        if (ct.IsCancellationRequested) {
          break;
        }
        // #2958: the storing fetch: an event the claim left unstored is stored before it is fetched.
        var part = await coordinator.FetchInboxBatchStoredAsync(
          group.Streams, _instanceProvider.InstanceId, group.Cap, _byteBudget(), _partitionCount(scope.ServiceProvider), ct);
        collected.AddRange(part);
        for (var i = 0; i < group.Streams.Count; i++) {
          capByStream[group.Streams[i]] = group.Cap;
        }
      }
      IReadOnlyList<InboxBatchRow> rowsRaw = collected;
      ReportChurnForTest(rowsRaw);
      batchScopeOk = true;

      // Group rows by drain-key (stream_id when set, else message_id — matches the
      // fallback semantics in fetch_inbox_batch's WHERE clause for unscoped/null-stream
      // rows). The drain channel feeds the same key, so dispatch can look it up.
      var perStream = rowsRaw
        .GroupBy(r => DrainKey.For(r.StreamId, r.MessageId))
        // #2551: each stream by the position the fetch ranked its rows at, never by id.
        .ToDictionary(g => g.Key, g => StreamOrder.InStreamOrder(g));

      // Observe per STREAM against the cap THAT stream was actually fetched with — a stream in the
      // floor bucket and one in the ceiling bucket saturate at very different widths, so a single
      // shared cap would misreport both.
      foreach (var kv in perStream) {
        var cap = capByStream.TryGetValue(kv.Key, out var c) ? c : _effectivePerStream();
        _observePage(kv.Value.Count, cap, kv.Value);
        // Feeds the NEXT cycle's allocation. Only recorded for streams that returned rows: a stream
        // that came back empty may simply have been drained, and writing zero would drop it from
        // the next plan even though a notify had just said it had work.
        _recordDepth(kv.Key, kv.Value.Count, cap);
      }
      _pruneDepth(streamIds);

      foreach (var sid in streamIds) {
        if (ct.IsCancellationRequested) {
          break;
        }
        try {
          // A stream with rows has a grouped list of at least one (GroupBy yields no empty group).
          if (!perStream.TryGetValue(sid, out var rows)) {
            continue;
          }

          // Dispatch all rows from the batched fetch first — they're already in hand and
          // were consumed at the SQL level, so they won't reappear in the inner-loop fetch.
          var seen = new HashSet<Guid>();
          var hadAnyNew = false;
          var full = false;
          foreach (var row in rows) {
            if (!seen.Add(row.MessageId)) {
              continue;
            }
            var standing = fetch.Examine(row.MessageId);
            if (standing == InboxFetchedRow.Failed) {
              // #3421: the rest of the stream is passed over, as the fetch does once the failure is stored (#3346); the rows
              // stay leased, and a later claim offers them.
              full = true;
              break;
            }
            if (standing == InboxFetchedRow.Held) {
              continue;
            }
            InboxWork work;
            try {
              work = _toInboxWork(row);
            } catch (Exception ex) {
              await _failUnreadableRowAsync(scope.ServiceProvider, row, ex, ct);
              continue;
            }
            // Retried rows yield to fresh work when they already dominate the set. Deferred rows
            // stay unprocessed and are re-fetched later; that is how healthy work gets through a
            // working set otherwise monopolised by rows that cannot succeed.
            if (!_admitRow(row, rowsRaw)) {
              continue;
            }
            // #1793: once one row of a stream does not fit the working set, the rest of the stream waits too, so
            // the stream's order holds.
            if (full || !_fitsWorkingSet(work)) {
              full = true;
              deferred.Add(row.MessageId, work);
              continue;
            }
            await _inboxChannelWriter.WriteAsync(work, ct);
            hadAnyNew = true;
          }

          // Cap-filling streams may have more rows pending — fall back to the legacy
          // per-stream loop-until-empty path to drain the tail. The inner loop fetches
          // afresh from where we left off (the batched fetch consumed up to MaxPerStream
          // rows from this stream); its seen-set is independent but redundant fetches
          // can only happen on real races, dedupped downstream by wh_message_deduplication.
          if (!full && rows.Count >= capByStream.GetValueOrDefault(sid, _options.MaxPerStream)) {
            await _drainStreamInnerAsync(sid, deferred, ct);
          } else if (hadAnyNew) {
            _inboxChannelWriter.SignalNewInboxWorkAvailable();
          }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
          throw;
        } catch (Exception ex) {
          LogDrainError(_logger, sid, ex);
        }
      }
      if (deferred.Ids.Count > 0) {
        await _handBackAsync(coordinator, deferred, ct);
      }
    } finally {
      // Always release the draining marker, even if the batched fetch threw before
      // dispatch — otherwise the channel thinks these streams are stuck draining.
      _ = batchScopeOk;  // kept for future diagnostics; intentionally unused
      foreach (var sid in streamIds) {
        _drainChannel.MarkDrained(sid);
      }
    }
  }

  /// <summary>
  /// A fetch under way (#3421), from before the store is asked until its rows are examined: a row this process finished with
  /// in between comes back as if it were still to be done. Disposed however the fetch ends.
  /// </summary>
  private readonly struct OpenFetch(IInboxChannelWriter rows) : IDisposable {
    private readonly long _mark = rows.BeginFetch();

    /// <summary>What may be done with a row the fetch returned.</summary>
    public InboxFetchedRow Examine(Guid messageId) => rows.Examine(messageId, _mark);

    /// <inheritdoc />
    public void Dispose() => rows.EndFetch(_mark);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Per-stream drain loop coordinates fetch + sort + serialize + dispatch + completion enqueue; the loop's invariants depend on the branches staying inline (skip-empty short-circuit, FIFO ordering guarantee, scope lifetime).")]
  private async Task _drainStreamInnerAsync(Guid streamId, TurnedAwayRows deferred, CancellationToken ct) {
    using var scope = _scopeFactory.CreateScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();

    // Phase H step 6 slice 3: loop-until-empty with session-local seen-set dedup.
    // See OutboxDrainWorker._drainStreamInnerAsync for the rationale — same race shape.
    var seen = new HashSet<Guid>();
    var hadAnyNew = false;
    // Slice 31 PERF instrumentation: per-drain wall time + deserialize/enqueue split.
    var drainStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    var totalDeserMs = 0.0;
    var totalWriteMs = 0.0;
    var enqueued = 0;
    var fetchCount = 0;
    while (!ct.IsCancellationRequested) {
      fetchCount++;
      var singleCap = _effectivePerStream();
      using var fetch = new OpenFetch(_inboxChannelWriter);
      var rowsRaw = await coordinator.FetchInboxBatchStoredAsync(
        [streamId], _instanceProvider.InstanceId, singleCap, _byteBudget(), _partitionCount(scope.ServiceProvider), ct);
      ReportChurnForTest(rowsRaw);
      _observePage(rowsRaw.Count, singleCap, rowsRaw);

      if (rowsRaw.Count == 0) {
        if (hadAnyNew) {
          _inboxChannelWriter.SignalNewInboxWorkAvailable();
        }
        _logPerfIfInteresting(streamId, enqueued, fetchCount, totalDeserMs, totalWriteMs, drainStartTicks);
        return;
      }

      // #2551: the stream by the position the fetch ranked each row at (a received event's stored version, a command's
      // arrival), never by id.
      var rows = StreamOrder.InStreamOrder(rowsRaw);

      var newRows = 0;
      var full = false;
      foreach (var row in rows) {
        // A row this process already holds is not new (#1788): claim_work re-offers every stream whose rows this
        // instance holds on every poll, and the fetch returns every leased unprocessed row, so without this check a
        // row waiting in a dispatch queue is copied into it again.
        if (!seen.Add(row.MessageId)) {
          continue;
        }
        var standing = fetch.Examine(row.MessageId);
        if (standing == InboxFetchedRow.Failed) {
          // #3421: as in the batched pass.
          full = true;
          break;
        }
        if (standing == InboxFetchedRow.Held) {
          continue;
        }
        newRows++;
        InboxWork work;
        var deserStart = System.Diagnostics.Stopwatch.GetTimestamp();
        try {
          work = _toInboxWork(row);
        } catch (Exception ex) {
          await _failUnreadableRowAsync(scope.ServiceProvider, row, ex, ct);
          continue;
        }
        totalDeserMs += (System.Diagnostics.Stopwatch.GetTimestamp() - deserStart)
          * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (!_admitRow(row, rowsRaw)) {
          continue;
        }
        if (full || !_fitsWorkingSet(work)) {
          full = true;
          deferred.Add(row.MessageId, work);
          continue;
        }
        var writeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        await _inboxChannelWriter.WriteAsync(work, ct);
        totalWriteMs += (System.Diagnostics.Stopwatch.GetTimestamp() - writeStart)
          * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        enqueued++;
        hadAnyNew = true;
      }

      if (newRows == 0 || full) {
        if (hadAnyNew) {
          _inboxChannelWriter.SignalNewInboxWorkAvailable();
        }
        _logPerfIfInteresting(streamId, enqueued, fetchCount, totalDeserMs, totalWriteMs, drainStartTicks);
        return;
      }

      // Slice 32 — partial-batch early exit. See OutboxDrainWorker for rationale: run-24
      // measured 91% of inbox drain wall time on fetch+other, with fetches/drain = 2.0
      // (every drain pays for a confirmation fetch that almost always returns 0).
      if (rowsRaw.Count < _options.MaxPerStream) {
        if (hadAnyNew) {
          _inboxChannelWriter.SignalNewInboxWorkAvailable();
        }
        _logPerfIfInteresting(streamId, enqueued, fetchCount, totalDeserMs, totalWriteMs, drainStartTicks);
        return;
      }
    }
    _logPerfIfInteresting(streamId, enqueued, fetchCount, totalDeserMs, totalWriteMs, drainStartTicks);
  }

  /// <summary>
  /// The partition count the claim stores received events under (#2958): the storing fetch must store under the same one,
  /// or a perspective event the drain queues would carry another partition than the claim's.
  /// </summary>
  private static int _partitionCount(IServiceProvider services) =>
    services.GetService<IOptions<ClaimWorkerOptions>>()?.Value.PartitionCount ?? new ClaimWorkerOptions().PartitionCount;

  /// <summary>
  /// Whether queuing this row keeps the rows this process holds within the working-set byte budget (#1793). Always
  /// true when the budget is off, and when nothing is held, so one row, however large, always gets through.
  /// </summary>
  private bool _fitsWorkingSet(InboxWork work) {
    var budget = _options.MaxHeldPayloadBytes;
    if (budget <= 0) {
      return true;
    }
    var held = _inboxChannelWriter.HeldPayloadBytes;
    return held == 0 || held + InboxPayload.Bytes(work.Envelope.Payload) <= budget;
  }

  /// <summary>
  /// Hands back the rows the working-set budget turned away (#1793), refunding the attempt their claim took. They stay
  /// on streams this instance owns, so the next claim offers them again here once the working set has drained.
  /// </summary>
  /// <remarks>
  /// First it tells the writer where the working set must drain to before the smallest of them fits (#1853), and the
  /// claim leases no new inbox rows until then: each would be fetched, turned away and released on every poll. A row
  /// larger than the budget fits only when nothing is held, so the mark never goes below zero.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.cs:WorkingSetFull_DefersAcquisitionUntilTheSmallestTurnedAwayRowFitsAsync</tests>
  private async Task _handBackAsync(IWorkCoordinator coordinator, TurnedAwayRows deferred, CancellationToken ct) {
    LogWorkingSetFull(_logger, deferred.Ids.Count, _inboxChannelWriter.HeldPayloadBytes, _options.MaxHeldPayloadBytes);
    _inboxChannelWriter.DeferInboxAcquisitionUntilHeldAtMost(Math.Max(0L, _options.MaxHeldPayloadBytes - deferred.SmallestBytes));
    try {
      await coordinator.ReleaseUnprocessedInboxAsync(_instanceProvider.InstanceId, deferred.Ids, ct);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogHandBackFailed(_logger, deferred.Ids.Count, ex);
    }
  }

  /// <summary>
  /// The rows the working-set budget turned away in one drain cycle (#1793), and the payload bytes of the smallest of
  /// them, which is what the working set must make room for before acquiring more is worthwhile (#1853).
  /// </summary>
  private sealed class TurnedAwayRows {
    public List<Guid> Ids { get; } = [];
    public long SmallestBytes { get; private set; } = long.MaxValue;

    public void Add(Guid messageId, InboxWork work) {
      Ids.Add(messageId);
      SmallestBytes = Math.Min(SmallestBytes, InboxPayload.Bytes(work.Envelope.Payload));
    }
  }

  [LoggerMessage(EventId = 62, Level = LogLevel.Information,
    Message = "Inbox working set holds {HeldBytes} of its {BudgetBytes} payload byte budget; {Count} fetched row(s) were not "
            + "queued and are handed back uncharged, to be offered again once it drains")]
  static partial void LogWorkingSetFull(ILogger logger, int count, long heldBytes, long budgetBytes);

  [LoggerMessage(EventId = 63, Level = LogLevel.Warning,
    Message = "InboxDrainWorker could not hand back {Count} row(s) the working-set budget turned away; they stay leased until "
            + "their leases lapse, and the next claim charges each an attempt it did not use")]
  static partial void LogHandBackFailed(ILogger logger, int count, Exception ex);

  /// <summary>
  /// Whether a stream's drain is worth a debug perf line: five or more rows enqueued, or more than
  /// 100 ms spent. Internal so the rule can be asserted without real elapsed time.
  /// </summary>
  internal static bool IsInterestingDrain(int enqueued, double totalMs) => enqueued >= 5 || totalMs > 100;

  private void _logPerfIfInteresting(Guid streamId, int enqueued, int fetches, double deserMs, double writeMs, long startTicks) {
    if (!_logger.IsEnabled(LogLevel.Debug)) {
      return;
    }
    var totalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks)
      * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    if (IsInterestingDrain(enqueued, totalMs)) {
#pragma warning disable CA1848
      _logger.LogDebug(
        "PERF InboxDrain stream {StreamId}: enqueued={Enqueued} fetches={Fetches} total={TotalMs:F0}ms deser={DeserMs:F0}ms write={WriteMs:F0}ms other={OtherMs:F0}ms",
        streamId, enqueued, fetches, totalMs, deserMs, writeMs, totalMs - deserMs - writeMs);
#pragma warning restore CA1848
    }
  }

  /// <summary>
  /// Bounds a row whose envelope cannot be read (#1983). Past <see cref="InboxDispatchWorkerOptions.MaxInboxAttempts"/>
  /// it is moved to the dead-letter store and logged with the one dead-letter record; otherwise it is failed through
  /// the failure channel, so its retry is backed off, its lease released, and the next claim counts the attempt.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The attempt bound is otherwise applied by the dispatch worker, which a row that cannot be read never reaches.
  /// Before, the row was skipped with nothing recorded: it stayed leased, was fetched again on every poll, was claimed
  /// again with another attempt once its lease lapsed, and was never failed or dead-lettered.
  /// </para>
  /// <para>
  /// A move that fails, or a host with no dead-letter store, fails the row instead, so it is backed off and the move
  /// is tried again on its next attempt. A move that finds the row already gone logs nothing: the path that moved it
  /// logged its record. The collaborators come from the drain's scope, as the work coordinator does.
  /// </para>
  /// </remarks>
  /// <docs>operations/workers/inbox-dispatch-worker#unreadable-rows</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_BelowTheAttemptBound_IsFailedForBackoff_AndLoggedAtWarningAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_InTheTailOfAStreamThatFilledItsPage_IsFailedTooAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_PastTheAttemptBound_IsDeadLetteredWithOneRecord_AndNotFailedAgainAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_PastTheAttemptBound_LogsTheRecordAtTheConfiguredLevelAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_PastTheAttemptBound_AlreadyGone_LogsNoRecordAndFailsNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_PastTheAttemptBound_WhenTheMoveFails_IsFailedForAnotherTryAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_PastTheAttemptBound_WithNoDeadLetterStore_IsFailedAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.UnreadableRows.cs:UnreadableRow_WithNoAttemptBound_IsFailedAsync</tests>
  private async Task _failUnreadableRowAsync(IServiceProvider services, InboxBatchRow row, Exception exception, CancellationToken ct) {
    var maxAttempts = services.GetRequiredService<IOptions<InboxDispatchWorkerOptions>>().Value.MaxInboxAttempts;
    if (maxAttempts is int bound && row.Attempts > bound
        && await _tryDeadLetterUnreadableRowAsync(services, row, bound, exception, ct)) {
      return;
    }
    LogDeserializeFailed(_logger, row.MessageId, row.Attempts, exception);
    await services.GetRequiredService<IFailureChannel>().EnqueueAsync(WorkCategory.Inbox, new MessageFailure {
      MessageId = row.MessageId,
      CompletedStatus = (MessageProcessingStatus)row.Status,
      Error = exception.Message,
      Reason = MessageFailureReason.SerializationError,
    }, ct);
  }

  /// <summary>
  /// Moves an unreadable row past its attempt bound to the dead-letter store. True when the row is dealt with (moved,
  /// or already gone); false when there is no store or the move failed, and the row is to be failed instead.
  /// </summary>
  private async Task<bool> _tryDeadLetterUnreadableRowAsync(
      IServiceProvider services, InboxBatchRow row, int bound, Exception exception, CancellationToken ct) {
    var store = services.GetRequiredService<IDeadLetterStore>();
    if (!store.IsConfigured) {
      return false;
    }
    var errorText = $"InboxDrainWorker dead-lettered an inbox row whose envelope cannot be read: attempts={row.Attempts} > max={bound}: {exception.Message}";
    try {
      var movedId = await store.MoveAsync(
        deadLetterId: (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New(),
        sourceTable: DeadLetterSourceTable.INBOX,
        sourceId: row.MessageId,
        failureReason: MessageFailureReason.MaxAttemptsExceeded,
        errorText: errorText,
        instanceId: _instanceProvider.InstanceId,
        generation: services.GetRequiredService<IGenerationProvider>().GetGeneration(),
        ct: ct);
      if (movedId is not null) {
        var metrics = services.GetService<DeadLetterMetrics>();
        metrics?.Added.Add(1,
          new KeyValuePair<string, object?>(DeadLetterMetrics.SOURCE_TABLE_TAG, DeadLetterSourceTable.INBOX),
          new KeyValuePair<string, object?>(DeadLetterMetrics.REASON_TAG, nameof(MessageFailureReason.MaxAttemptsExceeded)));
        metrics?.RecordArrival(DeadLetterSourceTable.INBOX, (int)MessageFailureReason.MaxAttemptsExceeded, errorText);
        DeadLetterLog.MessageDeadLettered(_logger, DeadLetterLog.LevelFrom(services.GetService<DeadLetterLoggingOptions>()),
          exception, row.MessageId, row.MessageType, nameof(MessageFailureReason.MaxAttemptsExceeded), errorText);
      }
      return true;
    } catch (Exception moveFailure) {
      LogUnreadableRowDeadLetterFailed(_logger, row.MessageId, moveFailure);
      return false;
    }
  }

  [LoggerMessage(EventId = 64, Level = LogLevel.Warning,
    Message = "InboxDrainWorker could not dead-letter inbox row {MessageId}, whose envelope cannot be read; it is failed and "
            + "the move is tried again on its next attempt")]
  static partial void LogUnreadableRowDeadLetterFailed(ILogger logger, Guid messageId, Exception exception);

  private InboxWork _toInboxWork(InboxBatchRow row) {
    var typeInfo = _jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
    var envelope = JsonSerializer.Deserialize(row.EventData, typeInfo) as IMessageEnvelope<JsonElement>
      ?? throw new InvalidOperationException($"Failed to deserialize envelope for inbox message {row.MessageId}.");
    MessageParseDiagnostics.Record(row.MessageId, MessageParseSource.InboxRead, MessageParseKind.Envelope);
    // Priority step 1 on the wire: the row's number is the consumer's classification, and the envelope the handler
    // and the inheritance rule read carries the same number (a fan-out hands it to every child). A row fetched
    // before the column existed keeps what its envelope stored.
    var priority = Whizbang.Core.Priority.WorkPriority.FirstDeclared(row.Priority, envelope.Priority);
    if (envelope is MessageEnvelope<JsonElement> concrete) {
      concrete.Priority = priority;
    }
    return new InboxWork {
      MessageId = row.MessageId,
      Envelope = envelope,
      // Named after the payload even when the row names its envelope, as a broker dead letter
      // recovered before #934 does: dispatch resolves the payload by this name, and an envelope name
      // would deserialize the payload as an envelope and reach no receptor.
      MessageType = EventTypeMatchingHelper.ExtractInnerPayloadTypeName(row.MessageType),
      StreamId = row.StreamId,
      PartitionNumber = row.PartitionNumber,
      Attempts = row.Attempts,
      HandlerName = row.HandlerName,
      DerivationScheme = row.DerivationScheme,
      Status = (MessageProcessingStatus)row.Status,
      Flags = WorkBatchOptions.None,
      Error = row.Error,
      Priority = priority,
    };
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "InboxDrainWorker started: maxPerStream={MaxPerStream}")]
  static partial void LogStarted(ILogger logger, int maxPerStream);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "InboxDrainWorker stopped")]
  static partial void LogStopped(ILogger logger);

  [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "InboxDrainWorker disabled — idle")]
  static partial void LogDisabled(ILogger logger);

  [LoggerMessage(EventId = 4, Level = LogLevel.Error,
    Message = "InboxDrainWorker: drain failed for stream {StreamId}")]
  static partial void LogDrainError(ILogger logger, Guid streamId, Exception ex);

  [LoggerMessage(EventId = 6, Level = LogLevel.Error,
    Message = "Inbox drain batch failed; the streams re-offer via the claim backstop, but this failure "
            + "is not the database's and wants fixing")]
  static partial void LogBatchDrainFailed(ILogger logger, Exception exception);

  /// <summary>The event id of a drain batch lost to a database failure that passes of its own accord.</summary>
  internal const int TRANSIENT_BATCH_DRAIN_FAILURE_EVENT_ID = 7;

  [LoggerMessage(EventId = TRANSIENT_BATCH_DRAIN_FAILURE_EVENT_ID, Level = LogLevel.Warning,
    Message = "Inbox drain batch failed on a transient database failure ({Reason}, SQLSTATE {SqlState}); "
            + "the streams re-offer via the claim backstop")]
  static partial void LogTransientBatchDrainFailed(
    ILogger logger, string reason, string sqlState, Exception exception);

  [LoggerMessage(EventId = 61, Level = LogLevel.Warning,
    Message = "Poison admission gate would have deferred ALL {RowCount} fetched row(s); admitting "
            + "the least-retried (attempts={Attempts}) to keep the cycle moving. A fetch made "
            + "entirely of retried rows means the working set is saturated and healthy work is "
            + "waiting behind it.")]
  static partial void LogPoisonGateForcedProgress(ILogger logger, int rowCount, int attempts);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "InboxDrainWorker: failed to deserialize envelope for {MessageId} (attempt {Attempts}); the row is failed and "
            + "retried with backoff, and dead-lettered once its attempts pass MaxInboxAttempts")]
  static partial void LogDeserializeFailed(ILogger logger, Guid messageId, int attempts, Exception ex);

  /// <summary>
  /// Reports fetched rows' attempt counts to the claim window's feedback seam.
  /// </summary>
  /// <remarks>
  /// This worker is the only place the attempt counts exist on the stream-id path: the claim
  /// returns stream ids and never sees a row. Without this report the adaptive claim window
  /// observes zero churn for the life of the process and never adapts.
  /// </remarks>
  internal void ReportChurnForTest(IReadOnlyList<InboxBatchRow> rows) {
    if (_churnFeedback is null || rows.Count == 0) {
      return;
    }
    var attempts = new int[rows.Count];
    for (var i = 0; i < rows.Count; i++) {
      attempts[i] = rows[i].Attempts;
    }
    _churnFeedback.Report(attempts);
  }


  /// <summary>
  /// Decides which fetched rows may enter the dispatch working set this cycle.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Failing rows are re-claimed when their lease lapses, so they permanently occupy the working
  /// set and the claim never reaches rows behind them. Measured side by side on identical framework
  /// and configuration: a consumer whose set had been retried into the teens held ~10,000 leases
  /// and drained ~29 rows/min with 95% of its inbox never claimed, while a comparison consumer at
  /// first delivery drained the same backlog at ~8,000 rows/min.
  /// </para>
  /// <para>
  /// Deferred rows are simply not written this cycle. They stay unprocessed and are re-fetched
  /// later, which is the point: fresh work gets through while the retried population drains at its
  /// own pace.
  /// </para>
  /// <para>
  /// FORWARD PROGRESS OVERRIDES THE GATE. If every row in a fetch is high-attempt the share is 1.0
  /// and a naive gate would defer all of them, admit nothing, and livelock — turning a starvation
  /// problem into a full stop. At least one row is always admitted.
  /// </para>
  /// </remarks>

  private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, bool[]> _plans = [];

  /// <summary>Applies the admission plan for the row's containing fetch, computing it once.</summary>
  private bool _admitRow(InboxBatchRow row, IReadOnlyList<InboxBatchRow> fetch) {
    var plan = _plans.GetValue(fetch, f => AdmissionPlanForTest((IReadOnlyList<InboxBatchRow>)f));
    for (var i = 0; i < fetch.Count; i++) {
      if (fetch[i].MessageId == row.MessageId) {
        return plan[i];
      }
    }
    return true;
  }

  internal bool AdmitRowForTest(InboxBatchRow row, IReadOnlyList<InboxBatchRow> fetch) => _admitRow(row, fetch);

  internal bool[] AdmissionPlanForTest(IReadOnlyList<InboxBatchRow> rows) {
    var plan = new bool[rows.Count];
    if (rows.Count == 0) {
      return plan;
    }

    var settings = new PoisonAdmissionPolicy.Settings();
    // Attempts spent on expired leases are the framework's doing, not the message's: the acquisition SQL
    // stamps those rows, and they must neither raise the high-attempt share nor be deferred by it.
    static int effective(InboxBatchRow row) => PoisonAdmissionPolicy.IsLeaseExpiryCasualty(row.Error) ? 0 : row.Attempts;
    var high = 0;
    for (var i = 0; i < rows.Count; i++) {
      if (effective(rows[i]) >= settings.HighAttemptThreshold) {
        high++;
      }
    }
    var share = (double)high / rows.Count;

    var admitted = 0;
    for (var i = 0; i < rows.Count; i++) {
      // A row past its ceiling is handed on to be RETIRED, never deferred: the dispatcher is the only
      // place that dead-letters it. Deferring it here left it leased and unprocessed, so it lapsed, was
      // re-claimed with one more attempt, and was deferred again, for ever. Raw attempts, not
      // effective: a crash loop must converge on the ceiling as surely as a reported failure does.
      plan[i] = rows[i].Attempts > settings.MaxAttempts
        || _poisonPolicy.Evaluate(effective(rows[i]), rows.Count, share).Admit;
      if (plan[i]) {
        admitted++;
      }
    }

    if (admitted == 0) {
      // Everything was gated. Admit the least-retried row so the cycle still moves; a gate that can
      // stop all progress is worse than the starvation it prevents.
      var best = 0;
      for (var i = 1; i < rows.Count; i++) {
        if (effective(rows[i]) < effective(rows[best])) {
          best = i;
        }
      }
      plan[best] = true;
      LogPoisonGateForcedProgress(_logger, rows.Count, rows[best].Attempts);
    }
    return plan;
  }

}

/// <summary>Configuration for <see cref="InboxDrainWorker"/>.</summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
public sealed class InboxDrainWorkerOptions {
  /// <summary>
  /// Killswitch.
  /// <para>
  /// <strong>Default: <c>true</c></strong> as of Phase H step 5d-flip. <c>claim_work</c>
  /// projects stream_ids only for inbox; this drainer is the only source of <see cref="InboxWork"/>
  /// for <c>InboxDispatchWorker</c>. Disabling it stops inbox dispatch entirely.
  /// </para>
  /// </summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Cap on how many leased inbox rows to drain per stream per iteration. Default 100.</summary>
  public int MaxPerStream { get; set; } = 100;

  /// <summary>
  /// Upper bound the adaptive per-stream page may grow to (default 1000). <see cref="MaxPerStream"/>
  /// becomes the FLOOR it starts from, so existing behavior is the starting point rather than the
  /// fixed value.
  /// </summary>
  /// <remarks>
  /// A fixed page is right for the shape this drain was tuned on -- many streams holding a row or
  /// two -- and pathological for the inverse. A stream holding thousands is otherwise walked one
  /// capped page at a time by a single drainer, each page its own round-trip, so effective
  /// parallelism becomes the stream COUNT and extra replicas idle.
  /// </remarks>
  public int MaxPerStreamCeiling { get; set; } = 1000;

  /// <summary>
  /// Whether the per-stream page adapts to observed stream depth (default true). Set false to pin
  /// it at <see cref="MaxPerStream"/> exactly as before.
  /// </summary>
  public bool AdaptivePerStreamEnabled { get; set; } = true;

  /// <summary>
  /// Rows this drain cycle may fetch in TOTAL across all streams. Zero (default) derives it from
  /// the stream count times <see cref="MaxPerStream"/> -- the same total the previous fixed-cap
  /// behavior implied, so nothing shrinks on upgrade and the allocator only REDISTRIBUTES it.
  /// </summary>
  /// <remarks>
  /// Throughput is a property of total rows moved, so the budget is denominated globally. A
  /// per-stream cap fixes the wrong quantity: the total then swings with however many streams
  /// happen to be active, and no single value suits both a thousand one-row streams and one stream
  /// holding thousands.
  /// </remarks>
  public int MaxRowsPerCycle { get; set; }

  /// <summary>
  /// Rows guaranteed to each admitted stream when the budget is divided (default 100, matching
  /// <see cref="MaxPerStream"/>).
  /// </summary>
  /// <remarks>
  /// This must not sit below the quantization floor. An allocation smaller than the floor cannot be
  /// issued -- a fetch page thinner than the floor is a uselessly small slice -- so it would be
  /// rounded back UP, spending more rows than the budget granted. Keeping the guarantee equal to
  /// the floor means the budget instead seats FEWER streams this cycle, which is the honest
  /// response, and the allocator's rotation gives the rest their turn next cycle.
  /// </remarks>
  public int MinRowsPerStream { get; set; } = 100;

  /// <summary>
  /// Multiplier applied to the derived per-cycle budget so depth weighting has headroom above the
  /// breadth guarantee (default 4). Ignored when <see cref="MaxRowsPerCycle"/> is set explicitly.
  /// </summary>
  /// <remarks>
  /// The breadth pass reserves <see cref="MinRowsPerStream"/> for every admitted stream. Without
  /// headroom above that, the budget is exhausted before depth is weighted and every stream
  /// receives the floor regardless of how much it holds — so a stream holding thousands drains in
  /// ceiling/floor sequential round-trips, by one worker, while the rest of the fleet is idle.
  /// Raising this funds depth; the per-stream ceiling still bounds any single fetch.
  /// </remarks>
  public int DepthHeadroomFactor { get; set; } = 4;

  /// <summary>
  /// Cap on the PAYLOAD BYTES a single fetch may return per stream. Default 4 MB;
  /// <c>null</c> or non-positive disables it, restoring the count-only bound.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="MaxPerStream"/> assumes rows are roughly the same size. Control-plane traffic
  /// breaks that badly: an integrity manifest carries up to MaxDigestsPerManifest digests, so one
  /// row can dwarf an ordinary command by orders of magnitude. Fetching 100 of those is tens of
  /// megabytes of JSON in one round trip, several times that once deserialized, per concurrent
  /// drain consumer — enough to OOM a service whose ordinary working set is comfortable.
  /// </para>
  /// <para>
  /// Observed live before this existed: services holding 540-700 queued manifests (83-105 MB)
  /// were OOMKilled on every start and never drained the backlog, because the fetch meant to make
  /// progress was what killed the process. The redelivery pump already had the equivalent bound
  /// (<c>MaxBytesPerComposite</c>); the drain fetch did not.
  /// </para>
  /// <para>
  /// The budget trims the TAIL of a slice: at least one row per stream is always returned, so an
  /// oversized message is still delivered rather than stalling its stream forever. Ordinary
  /// traffic never reaches the budget, so this changes nothing for it — 100 rows at 2 KB is
  /// 200 KB against a 4 MB ceiling.
  /// </para>
  /// </remarks>
  public long? MaxBytesPerStream { get; set; } = 4L * 1024 * 1024;

  /// <summary>
  /// Byte budget for the inbox rows this process holds in memory: queued for dispatch, dispatching, or waiting for
  /// their commit, measured as each payload's UTF-8 JSON. Default 128 MiB; zero or negative disables it.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The dispatch queues are bounded only by what the drain writes into them, and the claim and fetch bounds count
  /// rows. One storm of large rows (re-delivery bundles carry up to 192 KB each) could therefore fill a pod with
  /// payloads waiting for a dispatch consumer (#1793).
  /// </para>
  /// <para>
  /// A row that would take the held total past the budget is not queued. It and the rest of its stream in that fetch
  /// are handed back with the attempt their claim took refunded, and offered again once the working set has drained;
  /// the stream stays owned by this instance, so its order holds. When nothing is held, one row is always admitted,
  /// however large, so an oversized message cannot stall its stream.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#working-set-budget</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainWorkerGapTests.cs</tests>
  public long MaxHeldPayloadBytes { get; set; } = 128L * 1024 * 1024;

  /// <summary>
  /// Sliding-window batching policy for stream_id signals from <see cref="IInboxDrainChannel"/>.
  /// When the channel emits a stream_id, the drainer waits up to <see cref="SlidingWindowBatcherOptions.SlidingWindow"/>
  /// for additional signals before processing — letting more inbox messages accumulate before
  /// the fetch. Bounded by <see cref="SlidingWindowBatcherOptions.MaxWait"/> and
  /// <see cref="SlidingWindowBatcherOptions.MaxSize"/>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#sliding-window</docs>
  public SlidingWindowBatcherOptions Batcher { get; set; } = new();

}
