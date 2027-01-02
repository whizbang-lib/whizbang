// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// The paced repair drain: dispatches stream-integrity repair requests from the durable ledger
/// at a steady, token-bucket-paced rate — instead of the audit compare bursting its whole
/// budget at each tick. Discovery (audits, checkpoints) records deficits and their compared
/// windows; this worker CLAIMS eligible rows (past backoff, under the attempt cap,
/// least-recently-attempted first, only origins with a learned request topic) and sends one
/// directed, range-bounded <see cref="RequestRedeliveryCommand"/> per (origin, tenant, type, window)
/// group. It also asks again for a whole-type ask a comparison made (the type lane: a bulk backfill or a checkpoint
/// gap) whose answer never came or left the bucket short, as that ask was made: no stream list, state only, over the
/// window its row records, or the whole history when it records none (#2658), asked as one window of a walk that continues
/// where the last answer stopped (#2664). Each group's buckets are recorded as awaiting their answer before the request is sent, so they are not claimed
/// again while the answer is on its way (#2029) and an answer that outruns the send finds them waiting; a send that fails
/// takes the record back and returns the claim's attempt (#2223). Inert without a drain-capable coordinator, a transport, or learned origins. Runs on the instance holding the
/// maintainer duty, and only once the housekeeping idle gate admits integrity work (forced through after
/// <c>Whizbang:Housekeeping:MaxDeferral</c>); tokens keep accruing, up to the burst cap, while it waits (#2001). It claims
/// nothing while <see cref="StreamIntegrityOptions.MaxOutstandingRepairAnswers"/> buckets await their answer, and never
/// more than the room left under that cap (#2184).
/// </summary>
/// <docs>proposals/paced-repair-drain</docs>
/// <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
/// <docs>resilience/stream-integrity#outstanding-repair-answers-are-capped</docs>
/// <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
/// <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/RepairDrainWorkerTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceTypeLaneWalkTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RepairDrainRecordsBeforeSendingTests.cs</tests>
public sealed partial class RepairDrainWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<StreamIntegrityOptions> options,
    ILogger<RepairDrainWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService {
  private readonly IServiceScopeFactory _scopeFactory = ArgumentGuard.NotNull(scopeFactory);
  private readonly StreamIntegrityOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
  private readonly ILogger<RepairDrainWorker> _logger = ArgumentGuard.NotNull(logger);
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private double _tokens;
  private bool _heldByAnswerCap;

  /// <inheritdoc />
  protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
    if (!_options.RepairDrainEnabled || _options.RepairDrainRatePerSecond <= 0) {
      LogDisabled(_logger);
      try { await Task.Delay(Timeout.InfiniteTimeSpan, _time, stoppingToken); } catch (OperationCanceledException) { /* stopping is the normal way out of this wait */ }
      return;
    }
    LogStarted(_logger, _options.RepairDrainRatePerSecond);
    var last = _time.GetUtcNow();
    // #2346: one second while there is work, doubling on each idle tick up to the ceiling.
    var backoff = IdlePollBackoff.For(_options);
    ProbeCadenceMetrics? probes;
    using (var scope = _scopeFactory.CreateScope()) {
      probes = scope.ServiceProvider.GetService<ProbeCadenceMetrics>();
    }
    while (!stoppingToken.IsCancellationRequested) {
      try {
        await Task.Delay(backoff.Current, _time, stoppingToken);
      } catch (OperationCanceledException) {
        break;
      }
      var now = _time.GetUtcNow();
      var elapsed = (now - last).TotalSeconds;
      last = now;
      try {
        var foundWork = await DrainTickAsync(elapsed, now, stoppingToken);
        backoff.Next(foundWork);
        probes?.RecordTick(ProbeCadenceMetrics.PROBE_REPAIR_DRAIN, foundWork);
      } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
        break;
      } catch (Exception ex) {
        // A failing tick keeps the one-second step: it is not known to be idle.
        backoff.Reset();
        LogTickFailed(_logger, ex);
      }
    }
  }

  /// <summary>
  /// One drain pass now (#2365): a tick with its token bucket full, so it claims and sends up to the burst cap without
  /// waiting for tokens to accrue. For an operator's manual pass and for tests that drive the drain between other steps.
  /// </summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether the pass found work.</returns>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/RepairDrainWorkerTests.cs:DrainOnce_RunsOneTickWithAFullBucket_NowAsync</tests>
  public Task<bool> DrainOnceAsync(CancellationToken cancellationToken) =>
    // Two seconds of accrual fills the bucket from empty to its cap of twice the rate.
    DrainTickAsync(2.0, _time.GetUtcNow(), cancellationToken);

  /// <summary>
  /// One pacing tick: refill tokens at the configured rate (burst cap 2×), then — if at least
  /// one whole token is available — claim up to min(⌊tokens⌋, batch size) eligible ledger rows
  /// and dispatch them grouped per (origin, tenant, type, window). Each claimed ROW costs one token
  /// (grouping only ever sends fewer wire requests than rows paid for). Internal for
  /// deterministic tests; the loop above supplies real elapsed time.
  /// </summary>
  /// <returns>
  /// Whether the tick found work (#2346): it claimed a row, buckets still await their answer, or it was held only by
  /// pacing. An idle tick lets the loop wait longer before the next.
  /// </returns>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "One pacing tick refills the token bucket and then, only if a whole token is available and every collaborator is wired, claims ledger rows, records each group as awaiting its answer and dispatches it, grouped per origin, tenant, type and window, taking the record back when its send fails. The early exits are the pacing.")]
  internal async Task<bool> DrainTickAsync(double elapsedSeconds, DateTimeOffset now, CancellationToken cancellationToken) {
    if (_options.RepairMode != IntegrityRepairMode.AutoRepairCapped) {
      // ReportOnly is the operator's explicit opt-DOWN from auto-repair, and the drain is a
      // repair dispatcher — it must not claim (a claim stamps an attempt) or send anything.
      return false;
    }
    var rate = _options.RepairDrainRatePerSecond;
    _tokens = Math.Min(_tokens + (rate * Math.Max(0, elapsedSeconds)), rate * 2);
    if (_tokens < 1) {
      return true;   // held by pacing, not idle
    }

    // #2910: on the maintainer, the drain runs on the reserved light slot, so a heavy step never delays it.
    await using var scope = await MaintenanceLaneScope.CreateAsync(_scopeFactory, MaintenanceLaneSlot.Light, nameof(RepairDrainWorker), cancellationToken).ConfigureAwait(false);
    var services = scope.ServiceProvider;
    if (!MaintainerDuty.IsThisInstancesTurn(services)) {
      return false;   // #2001: another instance holds the maintainer duty and drains the ledger.
    }
    var coordinator = services.GetService<IWorkCoordinator>();
    var transport = services.GetService<ITransport>();
    var serializer = services.GetService<IEnvelopeSerializer>();
    var tracker = services.GetService<IntegrityGapTracker>();
    var instanceProvider = services.GetService<IServiceInstanceProvider>();
    var requester = instanceProvider?.ServiceName;
    var replyTopic = RepairTopicResolver.Resolve(_options.RepairTopic, services);
    if (coordinator is null || transport is null || serializer is null || tracker is null
        || string.IsNullOrEmpty(requester) || string.IsNullOrEmpty(replyTopic)) {
      return false;   // no dispatch infrastructure; the ledger keeps the backlog durable.
    }

    // Directed or not at all — the same rule as every other integrity send: only origins whose
    // request topic a checkpoint has taught. Unlearned origins are not CLAIMED, so no attempt
    // budget is ever burned on a request that could not leave the process.
    // #2104: the origins the store kept count from the first tick after a restart.
    await tracker.EnsureHydratedAsync(coordinator, cancellationToken).ConfigureAwait(false);
    var origins = tracker.GetOrigins().Where(o => !string.IsNullOrEmpty(o.RequestTopic)).ToList();
    if (origins.Count == 0) {
      return false;
    }
    // #2001: asked only once there is something to send, so an idle drain does not measure the backlog every second.
    await using var admission = await IntegrityAdmission.TryAdmitAsync(
      services, coordinator, nameof(RepairDrainWorker), _logger, cancellationToken).ConfigureAwait(false);
    if (!admission.Granted) {
      return false;
    }

    var budget = (int)Math.Min(Math.Floor(_tokens), _options.RepairDrainBatchSize);
    // #2184: answers land up to the answer timeout after their requests, so the rate alone does not bound the load they
    // put on this store. While the cap's worth of buckets await an answer, nothing new is claimed.
    var cap = _options.MaxOutstandingRepairAnswers;
    var metrics = services.GetService<StreamIntegrityMetrics>();
    // #3215: every request is bounded by the transport's message size limit, as every integrity message is.
    var wire = IntegrityWire.From(services, transport, serializer, _options, _time);
    var pending = 0;
    if (cap > 0) {
      pending = await coordinator.IntegrityCountAnswerPendingAsync(now, cap, cancellationToken).ConfigureAwait(false);
      if (pending >= cap) {
        if (!_heldByAnswerCap) {
          _heldByAnswerCap = true;
          metrics?.RepairDrainHolds.Add(1);
          LogHeldByAnswerCap(_logger, pending, cap);
        }
        return true;   // buckets await their answer
      }
      if (_heldByAnswerCap) {
        _heldByAnswerCap = false;
        LogResumedUnderAnswerCap(_logger, pending, cap);
      }
      budget = Math.Min(budget, cap - pending);
    }
    var claimed = await coordinator.IntegrityClaimRepairDrainAsync(
      [.. origins.Select(o => o.OriginServiceId)], now,
      TimeSpan.FromSeconds(_options.RepairRequestBackoffSeconds), _options.MaxRepairAttemptsPerBucket,
      budget, cancellationToken).ConfigureAwait(false);
    if (claimed.Count == 0) {
      return pending > 0;
    }
    _tokens -= claimed.Count;

    var byOrigin = origins.ToDictionary(o => o.OriginServiceId, o => (o.OriginServiceName, o.RequestTopic));
    var answerTimeout = TimeSpan.FromMinutes(_options.RepairAnswerTimeoutMinutes);
    // #2034: grouped by window too, so no stream is re-shipped over a wider range than its own divergence. Rows a
    // comparison stamped together share their window, so this costs few extra requests.
    // #2103: rows that name their one missing event ask for those events, apart from rows that ask for their streams:
    // an id list narrows a request to its ids.
    // #2658: a type lane (the empty stream) is the whole-type ask a comparison made and the drain asks again; it goes alone.
    foreach (var group in claimed.GroupBy(c => (c.OriginServiceId, c.TenantScope, c.EventType, c.WindowFrom, c.WindowUntil,
                                                Named: c.MissingEventId is not null, TypeLane: c.StreamId == Guid.Empty))) {
      if (!byOrigin.TryGetValue(group.Key.OriginServiceId, out var origin)) {
        continue;   // learned set changed mid-pass; the attempt re-offers after backoff.
      }
      var items = group.ToList();
      // A pre-stamp row (null window) asks for whole history, the legacy semantics, correct just coarser. Otherwise
      // the window converts exactly as the burst path converted the manifest window: exclusive floor, inclusive ceiling.
      long? fromSeq = null, toSeq = null;
      if (group.Key.WindowFrom is long from && group.Key.WindowUntil is long until) {
        fromSeq = from > 0 ? from - 1 : null;
        toSeq = until - 1;
      }
      // #2365: each request is a span of its own; the origin's answer and the repair join its trace.
      var requestId = (Guid)TrackedGuid.New();
      // #2365: in the trace of the comparison that recorded the group's first traced row, when one did.
      using var span = IntegrityTracing.StartRepairRequest(IntegrityTracing.KIND_DRAIN, origin.OriginServiceName, requestId,
        items.Find(i => i.TraceParent is not null).TraceParent);
      IntegrityTracing.SetCount(span, IntegrityTracing.ATTR_STREAMS, items.Count);
      var link = IntegrityTracing.LinkFrom(span, requestId);
      var typeLane = group.Key.TypeLane;
      // #2664: a whole-history type lane (no window) is one window of a walk over the type's history. The origin answers
      // at most its cap of it; asked as an ordinary request it answered the same first events every time. As a backfill
      // window it selects in commit order after the row's walk position and says where it stopped, which the row keeps
      // (IntegrityRecordTypeLaneWalkAsync), so the next attempt continues from there.
      var walk = typeLane && fromSeq is null;
      if (walk) {
        fromSeq = items[0].WalkAfter;
      }
      var command = new RequestRedeliveryCommand {
        TenantScope = string.IsNullOrEmpty(group.Key.TenantScope) ? null : group.Key.TenantScope,
        EventTypes = [group.Key.EventType],
        // #2658: a whole-type ask names no stream and re-ships the type state only, as the comparison's bulk ask did.
        StreamIds = typeLane ? null : items.ConvertAll(i => i.StreamId),
        EventIds = group.Key.Named ? items.ConvertAll(i => i.MissingEventId!.Value) : null,
        StateOnly = typeLane,
        RequesterService = requester,
        Topic = replyTopic,
        FromCommitSequence = fromSeq,
        ToCommitSequence = toSeq,
        AcceptsStreamSpanningBundles = true,
        // #2362: the origin refuses a repair while the pair's rules differ.
        RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(origin.OriginServiceName, IntegrityPairSide.Consumer, [group.Key.EventType]),
        RequestId = link.RequestId,
        TraceParent = link.TraceParent,
        BackfillId = walk ? requestId : null,
        BackfillWindow = walk ? 1 : 0,
      };
      // #2029, #2223: recorded as awaiting its answer before it is sent. An answer clears the wait, and the origin can
      // answer before the publish call returns (a fast origin, or this host's continuation delayed under load); recorded
      // after, the late record put the wait back over that answer and the bucket counted against the cap until the
      // answer timeout.
      var keys = items.ConvertAll(i => new IntegrityRepairLedger.DivergenceKey(i.OriginServiceId, i.TenantScope, i.EventType, i.StreamId));
      // #2658: a whole-type ask is recorded over the window it asks for, which the type lane keeps and which covers the
      // per-stream rows of its type inside it; a whole-history one (no window) covers every row of the type.
      // #2664: a walk step is recorded on its row, so the step's window answer moves the walk.
      await coordinator.IntegrityMarkAnswerPendingAsync(group.Key.OriginServiceId, keys,
          typeLane ? group.Key.WindowFrom : null, typeLane ? group.Key.WindowUntil : null, walk ? requestId : null,
          now, answerTimeout, cancellationToken)
        .ConfigureAwait(false);
      try {
        await wire.PublishAsync(command,
          new IntegrityWireAddress(origin.OriginServiceName, origin.RequestTopic!, typeLane ? requestId : items[0].StreamId),
          cancellationToken).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        throw;
      } catch (Exception ex) {
        // A transient broker failure never kills the remaining groups in the tick: their rows were claimed too and
        // deserve their shot at the wire. This group's request never left, so its record is taken back and the claim's
        // attempt returned (#2223); the ladder re-offers it after backoff.
        LogGroupDispatchFailed(_logger, group.Key.EventType, origin.OriginServiceName, ex);
        await coordinator.IntegrityWithdrawAnswerPendingAsync(group.Key.OriginServiceId, keys, now, answerTimeout, cancellationToken)
          .ConfigureAwait(false);
        continue;
      }
      metrics?.RepairsRequested.Add(items.Count,
        new KeyValuePair<string, object?>("source", "drain"),
        new KeyValuePair<string, object?>("origin", origin.OriginServiceName));
      LogDispatched(_logger, items.Count, group.Key.EventType, origin.OriginServiceName);
    }
    return true;
  }

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Paced repair drain holding: {Pending} repair-ledger bucket(s) await their answer, at the cap of {Cap} "
            + "(Whizbang:StreamIntegrity:MaxOutstandingRepairAnswers); no new repair is requested until answers land or time out")]
  private static partial void LogHeldByAnswerCap(ILogger logger, int pending, int cap);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Paced repair drain resumed: {Pending} repair-ledger bucket(s) await their answer, under the cap of {Cap}")]
  private static partial void LogResumedUnderAnswerCap(ILogger logger, int pending, int cap);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Paced repair drain disabled — repair dispatch falls to whatever discovery-side path remains")]
  private static partial void LogDisabled(ILogger logger);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Paced repair drain started at {RatePerSecond} row(s)/s")]
  private static partial void LogStarted(ILogger logger, double ratePerSecond);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Repair drain tick failed; the ledger keeps the backlog and the next tick retries")]
  private static partial void LogTickFailed(ILogger logger, Exception exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "DRAIN dispatch of {EventType} to '{OriginServiceName}' failed; the request is withdrawn, its attempt returned, and the ladder re-offers it after backoff")]
  private static partial void LogGroupDispatchFailed(ILogger logger, string eventType, string originServiceName, Exception exception);

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "DRAIN dispatched {Count} bucket(s) of {EventType} to '{OriginServiceName}'")]
  private static partial void LogDispatched(ILogger logger, int count, string eventType, string originServiceName);
}
