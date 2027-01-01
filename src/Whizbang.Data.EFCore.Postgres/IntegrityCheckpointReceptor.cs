// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Stream-integrity Phase B, consumer side — the built-in bridge that verifies a received
/// <see cref="IntegrityCheckpoint"/> against this service's own persisted receipts. Deficits found
/// in a window become PENDING; a deficit still present when the origin's NEXT checkpoint arrives, or one checkpoint
/// interval later when none does (#3497, <see cref="IIntegrityGapRecheck"/>), is CONFIRMED (two-cycle confirmation,
/// absorbing in-flight stragglers) — a typed
/// <see cref="IntegrityGapDetected"/> report publishes, and at
/// <see cref="IntegrityRepairMode.AutoRepairCapped"/> a scoped
/// <see cref="RequestRedeliveryCommand"/> goes back to the origin WIRE-ONLY, directed via the R0
/// target (a lost request simply re-fires on the next confirmation cycle). Only types this
/// consumer keeps at the receive boundary (#2058: what it consumes, or a namespace it absorbs) are verified; a service's own checkpoints are ignored (locally
/// originated events carry no origin stamp to count against).
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointReceptorTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointReceptorTests.Recheck.cs</tests>
public sealed partial class IntegrityCheckpointReceptor(
    IServiceScopeFactory scopeFactory,
    ILogger<IntegrityCheckpointReceptor> logger) : IReceptor<IntegrityCheckpoint>, IIntegrityGapRecheck {

  /// <inheritdoc />
  public async ValueTask HandleAsync(IntegrityCheckpoint message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    // #2365: the checkpoint's comparison; a gap repair it requests runs under it.
    using var span = IntegrityTracing.StartAudit(IntegrityTracing.KIND_CHECKPOINT, message.OriginServiceName, default);
    await using var scope = scopeFactory.CreateAsyncScope();
    var services = scope.ServiceProvider;
    // #2847: the addressed-delivery drift net (C18) reads the origin's keep-set hash whatever integrity's own settings
    // say; the fleet ignores this service's own checkpoint and a hash it already holds.
    if (services.GetService<Whizbang.Core.Addressing.IAddressedDeliveryFleet>() is { } fleet) {
      await fleet.ObservePeerHashAsync(message.OriginServiceName, message.DirectoryHash, cancellationToken).ConfigureAwait(false);
    }
    if (_collaborators(services) is not { } on) {
      return;
    }
    var (coordinator, tracker) = (on.Coordinator, on.Tracker);

    // Announce this cycle so the cleanup sweep defers to it. Held for the whole handler: the two
    // walk the same tables, and overlapping them adds housekeeping-versus-housekeeping contention
    // on top of whatever live work already competes for those locks. A refused scope (another
    // cycle already running) is a no-op hold rather than a skip -- checkpoints arrive per origin
    // and dropping one would trade a lock collision for a missed gap.
    using var integrityHold =
      services.GetService<HousekeepingCoordinator>()?.BeginIntegrityScope()
      ?? default;

    var self = await coordinator.GetLocalServiceIdAsync(cancellationToken).ConfigureAwait(false);
    if (message.OriginServiceId == self) {
      // Own checkpoint: locally-originated events persist NO origin stamp, so a self-count would
      // always read zero and every bucket would false-alarm.
      return;
    }

    // #3497: the recheck of pending gaps waits for this checkpoint, and this checkpoint for it, so no gap is worked on twice
    // at once and neither keeps a pending set the other changed.
    using var turn = await tracker.BeginConfirmationAsync(cancellationToken).ConfigureAwait(false);
    // #2104: the kept state first, so a gap seen before a restart is confirmed by this checkpoint.
    await tracker.EnsureHydratedAsync(coordinator, cancellationToken).ConfigureAwait(false);
    var checkpointAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
    tracker.RecordCheckpoint(message.OriginServiceId, message.OriginServiceName, checkpointAt, message.RequestTopic);
    await coordinator.IntegrityRecordOriginCheckpointAsync(
      message.OriginServiceId, message.OriginServiceName, message.RequestTopic, checkpointAt, message.ToCommitSequence,
      cancellationToken).ConfigureAwait(false);
    var pendingBefore = tracker.PeekPending(message.OriginServiceId);
    var metrics = services.GetService<Whizbang.Core.Observability.StreamIntegrityMetrics>();
    metrics?.CheckpointsReceived.Add(1, new KeyValuePair<string, object?>("origin", message.OriginServiceName));
    // #2008: the origin's announced domains replace its claims; the map built from every claim decides which buckets
    // this origin is authoritative for (#2032).
    await _recordOwnershipAsync(services, coordinator, metrics, message, cancellationToken).ConfigureAwait(false);
    var authority = await _authorityAsync(on, cancellationToken).ConfigureAwait(false);
    // #2362: the origin stays known and its address and ownership are kept, but its counts are verified only while the
    // two apply the same rules to the types it counted. A halted pair keeps its pending gaps as they were.
    if (!(await IntegrityPairGuard.Resolve(services)
        .AdmitAsync(coordinator, message.OriginServiceName, IntegrityPairSide.Consumer, message.RuleFingerprint, cancellationToken)
        .ConfigureAwait(false)).IsAgreed) {
      return;
    }

    // 1) Two-cycle confirmation: deficits recorded on the PREVIOUS checkpoint, recounted now.
    var taken = tracker.TakePending(message.OriginServiceId);
    if (taken.Count > 0) {
      await _confirmAsync(on, message.OriginServiceName, taken, authority,
        tracker.GetConfirmationBudget(message.OriginServiceId, checkpointAt, on.CheckpointInterval, fromCheckpoint: true),
        checkpointAt, cancellationToken).ConfigureAwait(false);
    }

    // 2) Evaluate THIS window: deficits become pendings the NEXT checkpoint confirms or clears.
    // #2058: only what the receive boundary keeps is this service's contract (what it consumes, or a namespace it
    // absorbs). A type it only knows is never stored here, so a count against it is a deficit that cannot heal.
    // #2032: and a type another service owns (or this service owns, #2186) is asked of its owner, not counted against an
    // older origin still counting it.
    var keeps = ConsumedMessageTypes.Keeps(services);
    var verified = message.Buckets
      .Where(b => keeps(b.EventType) && !authority.Lacks(message.OriginServiceId, b.EventType))
      .ToList();
    if (verified.Count == 0) {
      await _keepPendingAsync(coordinator, tracker, message.OriginServiceId, pendingBefore, cancellationToken).ConfigureAwait(false);
      return;
    }
    var actualBuckets = await coordinator
      .CountReceivedFromOriginAsync(message.OriginServiceId, message.FromCommitSequence, message.ToCommitSequence, cancellationToken)
      .ConfigureAwait(false);
    // #2102: a window counts the events it can place by origin sequence. Events held from the origin without that
    // sequence may belong to it, so a short bucket counts them too; the read is paid only when a bucket reads short.
    var shortTypes = verified
      .Where(b => _bucketCount(actualBuckets, b.TenantScope, b.EventType) < b.Count)
      .Select(b => b.EventType).Distinct(StringComparer.Ordinal).ToList();
    var held = shortTypes.Count == 0
      ? []
      : await _unsequencedAsync(coordinator, message.OriginServiceId, shortTypes, cancellationToken).ConfigureAwait(false);
    // #2588: the events this side excluded that the origin counts in the window are not missing; read only when a bucket
    // reads short.
    var excluded = shortTypes.Count == 0
      ? new Dictionary<(string?, string), int>()
      : await IntegrityExclusionAdjustment.CheckpointCountsAsync(services, message.OriginServiceId, message.FromCommitSequence,
          message.ToCommitSequence, cancellationToken).ConfigureAwait(false);
    foreach (var bucket in verified) {
      var actual = _bucketCount(actualBuckets, bucket.TenantScope, bucket.EventType)
        + _heldCount(held, bucket.TenantScope, bucket.EventType)
        + excluded.GetValueOrDefault((bucket.TenantScope, bucket.EventType));
      if (actual < bucket.Count) {
        // #3045: the held events the checkpoint counts that the held fold leaves out, read only for a bucket still short.
        actual += await UnsequencedCountedOutsideDigests.CountAsync(services, message.OriginServiceId, bucket.TenantScope,
          bucket.EventType, bucket.Count - actual, cancellationToken).ConfigureAwait(false);
      }
      if (actual < bucket.Count) {
        tracker.AddPending(new IntegrityGapTracker.PendingGap {
          OriginServiceId = message.OriginServiceId,
          OriginServiceName = message.OriginServiceName,
          TenantScope = bucket.TenantScope,
          EventType = bucket.EventType,
          FromCommitSequence = message.FromCommitSequence,
          ToCommitSequence = message.ToCommitSequence,
          ExpectedCount = bucket.Count,
        });
      }
    }
    await _keepPendingAsync(coordinator, tracker, message.OriginServiceId, pendingBefore, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// #2104: keeps the origin's pending gaps in the store when a confirmation changed them (a gap confirmed, healed or
  /// first seen), so a restarted process still confirms them. A checkpoint or a recheck (#3497) that changed
  /// nothing writes nothing.
  /// </summary>
  private static async Task _keepPendingAsync(
      IWorkCoordinator coordinator, IntegrityGapTracker tracker, Guid originServiceId,
      IReadOnlyList<IntegrityGapTracker.PendingGap> before, CancellationToken cancellationToken) {
    var after = tracker.PeekPending(originServiceId);
    if (after.SequenceEqual(before)) {
      return;
    }
    await coordinator.IntegrityReplacePendingGapsAsync(originServiceId, after, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Wire-only, directed at the origin — the pump's own publish pattern. A lost request
  /// re-fires on the next confirmation cycle, so no outbox durability is needed.</summary>
  // Per-process fallback for hosts that did not register the policy. Static so its window state
  // survives across checkpoints, which is the entire point; a per-call instance would evaluate
  // every checkpoint against an empty table and never exhaust anything.
  private static readonly IntegrityRepairPolicy _processFallbackPolicy = new(new IntegrityRepairPolicy.Settings());

  // Whether a repair request for the gap can leave: this service's own transport, serializer, name and reply topic, and
  // the origin's carried request address. Directed or not at all: without the origin-carried request address the ONLY
  // other topic on hand is the requester's own, and publishing there fanned the request out to every service on the
  // shared topic (and back to the requester itself). The origin's next checkpoint carries the address, and an unhealed
  // deficit re-confirms then. Each missing piece is logged by name.
  private bool _canAddressRepair(
      IServiceProvider services, IntegrityGapTracker tracker, StreamIntegrityOptions options, IntegrityGapTracker.PendingGap pending) {
    var transportMissing = services.GetService<ITransport>() is null;
    var serializerMissing = services.GetService<IEnvelopeSerializer>() is null;
    var requesterMissing = string.IsNullOrEmpty(services.GetService<IServiceInstanceProvider>()?.ServiceName);
    var topicMissing = string.IsNullOrEmpty(IntegrityRepairSupport.ResolveRepairTopic(options, services));
    if (transportMissing || serializerMissing || requesterMissing || topicMissing) {
      LogRepairSkipped(logger, pending.OriginServiceName, transportMissing, serializerMissing, requesterMissing, topicMissing);
      return false;
    }
    // The tracker that held this pending gap, so it is there; it is what recorded the origin's address.
    if (string.IsNullOrEmpty(tracker.GetRequestTopic(pending.OriginServiceId))) {
      LogRepairSkippedNoOriginTopic(logger, pending.OriginServiceName, pending.EventType);
      return false;
    }
    return true;
  }

  // Sent only once _canAddressRepair said it can leave, so every piece it checked is there.
  private static async Task _sendRepairRequestAsync(
      IServiceProvider services, IIntegrityRepairLedger ledger, IntegrityGapTracker tracker, StreamIntegrityOptions options,
      IntegrityGapTracker.PendingGap pending, DateTimeOffset now, CancellationToken cancellationToken) {
    var transport = services.GetRequiredService<ITransport>();
    var serializer = services.GetRequiredService<IEnvelopeSerializer>();
    var requester = services.GetRequiredService<IServiceInstanceProvider>().ServiceName;
    var topic = IntegrityRepairSupport.ResolveRepairTopic(options, services)!;

    var requestId = (Guid)TrackedGuid.New();
    using var span = IntegrityTracing.StartRepairRequest(IntegrityTracing.KIND_INLINE, pending.OriginServiceName, requestId);
    var link = IntegrityTracing.LinkFrom(span, requestId);
    var command = new RequestRedeliveryCommand {
      TenantScope = pending.TenantScope,
      EventTypes = [pending.EventType],
      FromCommitSequence = pending.FromCommitSequence,
      ToCommitSequence = pending.ToCommitSequence,
      RequesterService = requester,
      Topic = topic,
      AcceptsStreamSpanningBundles = true,
      RuleFingerprint = IntegrityPairGuard.Resolve(services).StampFor(pending.OriginServiceName, IntegrityPairSide.Consumer, [pending.EventType]),
      RequestId = link.RequestId,
      TraceParent = link.TraceParent,
    };
    var originRequestTopic = tracker.GetRequestTopic(pending.OriginServiceId)!;
    // #2034: the whole-window request answers the type lane and the per-stream drain rows of the type inside it. The
    // ledger's window is the request's range shifted by one (an exclusive floor and an inclusive ceiling), as the drain
    // converts it the other way. #2658: recorded before it is sent, as the drain records (#2223): an answer can outrun
    // the publish, and a send that fails leaves the type lane its window and a wait that lapses.
    _ = await ledger.MarkAnswerPendingAsync(
      [new IntegrityRepairLedger.DivergenceKey(pending.OriginServiceId, pending.TenantScope, pending.EventType, Guid.Empty)],
      pending.FromCommitSequence + 1, pending.ToCommitSequence + 1, now,
      TimeSpan.FromMinutes(options.RepairAnswerTimeoutMinutes), cancellationToken).ConfigureAwait(false);
    // #3215: bounded by the transport's message size limit, as every integrity message is.
    await IntegrityWire.From(services, transport, serializer, options).PublishAsync(command,
      new IntegrityWireAddress(pending.OriginServiceName, originRequestTopic, null), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Records the origin's announced domains as its claim set, and warns and counts each newly seen contested domain once
  /// per pair.
  /// </summary>
  private async Task _recordOwnershipAsync(
      IServiceProvider services, IWorkCoordinator coordinator, Whizbang.Core.Observability.StreamIntegrityMetrics? metrics,
      IntegrityCheckpoint message, CancellationToken cancellationToken) {
    var conflicts = await coordinator.RecordIntegrityDomainClaimsAsync(
      message.OriginServiceId, message.OriginServiceName, message.RequestTopic, message.OwnedDomains, cancellationToken)
      .ConfigureAwait(false);
    var seen = services.GetService<IntegrityOwnershipConflicts>() ?? _processConflicts;
    foreach (var conflict in conflicts.Where(c => seen.FirstSighting(c.Domain, message.OriginServiceId, c.OwnerServiceId))) {
      metrics?.OwnershipConflicts.Add(1, new KeyValuePair<string, object?>("domain", conflict.Domain));
      LogOwnershipConflict(logger, conflict.Domain, message.OriginServiceName, message.OriginServiceId,
        conflict.OwnerServiceName, conflict.OwnerServiceId);
    }
  }

  // Per-process warn-once memory for hosts that did not register one; static so it survives across checkpoints.
  private static readonly IntegrityOwnershipConflicts _processConflicts = new();

  private static int _bucketCount(IReadOnlyList<CheckpointBucket> buckets, string? tenantScope, string eventType) =>
    buckets.Where(b => b.EventType == eventType && b.TenantScope == tenantScope).Sum(b => b.Count);

  /// <summary>#2102: the (tenant, type) folds of the events held from the origin without its commit sequence. No
  /// settle horizon: the checkpoint's own count has none.</summary>
  private static Task<IReadOnlyList<StreamDigest>> _unsequencedAsync(
      IWorkCoordinator coordinator, Guid originServiceId, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken) =>
    coordinator.ComputeUnsequencedReceivedDigestsAsync(originServiceId, eventTypes, streamIds: null, TimeSpan.Zero, cancellationToken);

  private static int _heldCount(IReadOnlyList<StreamDigest> held, string? tenantScope, string eventType) =>
    held.Where(d => d.EventType == eventType && d.TenantScope == tenantScope).Sum(d => d.EventCount);

  [LoggerMessage(EventId = 58, Level = LogLevel.Warning,
    Message = "CONFIRMED integrity gap reports capped for origin '{OriginServiceName}': {ConfirmedGaps} confirmed, " +
              "{Reported} reported. The remainder is re-detected on the next checkpoint.")]
  static partial void LogGapReportsCapped(ILogger logger, string originServiceName, int confirmedGaps, int reported);

  [LoggerMessage(EventId = 50, Level = LogLevel.Warning,
    Message = "CONFIRMED integrity gap: {EventType} (tenant {TenantScope}) from origin '{OriginServiceName}' " +
              "window ({FromCommitSequence}, {ToCommitSequence}] — expected {ExpectedCount}, have {ActualCount} " +
              "(autoRepair={AutoRepairRequested})")]
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "LoggerMessage source-generated method: the parameter list mirrors the structured log template's placeholders and cannot be grouped without losing structured-logging semantics.")]
  static partial void LogGapConfirmed(ILogger logger, string eventType, string? tenantScope, string originServiceName,
    long fromCommitSequence, long toCommitSequence, int expectedCount, int actualCount, bool autoRepairRequested);

  [LoggerMessage(EventId = 60, Level = LogLevel.Warning,
    Message = "Cannot measure whether this service has settled (the store does not implement "
            + "CountServiceBacklogAsync), so auto-repair for origin '{OriginServiceName}' proceeds "
            + "UNGATED. A consumer that is merely behind may confirm false gaps and re-deliver work "
            + "that is already queued. Implement the count, or set RepairMode=ReportOnly.")]
  static partial void LogSettlednessUnmeasurable(ILogger logger, string originServiceName);

  // EventId 59 (auto-repair withheld while the consumer is behind) is retired: the deferral guard
  // returns before a confirmation, so that line could never fire (issue #708). Its content, that a
  // service deliberately withholding repair while it drains is not one with repair disabled, is
  // carried by the deferral line (62) instead. Do not reuse the id.

  [LoggerMessage(EventId = 62, Level = LogLevel.Debug,
    Message = "Integrity deficit for {EventType} (tenant {TenantScope}) from origin '{OriginServiceName}' deferred: "
            + "consumer visibly behind (unprocessed={UnprocessedRows}, leased={LeasedRows}) — in-flight lag, not loss; "
            + "repair is withheld until this service settles (repairing now would re-deliver work already in flight); "
            + "re-evaluated when settled. A value of -1 means the backend could not report, which is treated as NOT settled")]
  static partial void LogGapDeferredConsumerBehind(ILogger logger, string eventType, string? tenantScope,
    string originServiceName, long unprocessedRows, long leasedRows);

  [LoggerMessage(EventId = 63, Level = LogLevel.Debug,
    Message = "Integrity gap re-confirmed (already warned): {EventType} (tenant {TenantScope}) from origin '{OriginServiceName}' "
            + "window ({FromCommitSequence}, {ToCommitSequence}] — expected {ExpectedCount}, have {ActualCount}")]
#pragma warning disable S107 // the log line names every fact of the gap; a parameter object would hide them from the message template
  static partial void LogGapReconfirmed(ILogger logger, string eventType, string? tenantScope,
    string originServiceName, long fromCommitSequence, long toCommitSequence, int expectedCount, int actualCount);
#pragma warning restore S107

  [LoggerMessage(EventId = 51, Level = LogLevel.Warning,
    Message = "Auto-repair request to '{OriginServiceName}' skipped — missing infrastructure " +
              "(transport={TransportMissing}, serializer={SerializerMissing}, requester={RequesterMissing}, topic={TopicMissing})")]
  static partial void LogRepairSkipped(ILogger logger, string originServiceName,
    bool transportMissing, bool serializerMissing, bool requesterMissing, bool topicMissing);

  [LoggerMessage(EventId = 64, Level = LogLevel.Information,
    Message = "Repair request to '{OriginServiceName}' withheld ({EventType}) — no origin-carried " +
              "request address yet; the origin's next checkpoint teaches it")]
  static partial void LogRepairSkippedNoOriginTopic(ILogger logger, string originServiceName, string eventType);

  [LoggerMessage(EventId = 65, Level = LogLevel.Warning,
    Message = "Domain '{Domain}' is claimed by two services, '{OriginServiceName}' ({OriginServiceId}) and " +
              "'{RivalServiceName}' ({RivalServiceId}); neither is used as its owner until one gives it up. Check both " +
              "services' owned-domain registrations")]
  static partial void LogOwnershipConflict(ILogger logger, string domain, string originServiceName, Guid originServiceId,
    string rivalServiceName, Guid rivalServiceId);

  [LoggerMessage(EventId = 61, Level = LogLevel.Warning,
    Message = "Recount cooldown armed for {EventType} (tenant {TenantScope}) from origin {OriginServiceName}: the count has not moved ({Actual}/{Expected}) across the configured threshold. The gap stays reported; one recount runs per cooldown period, and any improvement lifts it immediately")]
  static partial void LogRecountCooldownArmed(
    ILogger logger, string eventType, string? tenantScope, string originServiceName, int actual, int expected);
}
