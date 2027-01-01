// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Priority;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The confirmation of pending gaps, one implementation for its two callers: a received checkpoint confirms what the
/// previous one left pending, and the recheck (#3497) confirms what has been pending for a checkpoint interval when no
/// checkpoint came. Every gate is here, so neither caller can skip one: ownership, the recount governor, the settledness
/// deferral, the repair policy and ledger, and the repair and report budgets, which the two share.
/// </summary>
public sealed partial class IntegrityCheckpointReceptor {
  /// <summary>What a confirmation works with: the scope's services and the integrity parts every step needs.</summary>
  private sealed record Collaborators(
    IServiceProvider Services, IWorkCoordinator Coordinator, IntegrityGapTracker Tracker, IDispatcher Dispatcher,
    StreamIntegrityOptions Options) {
    public TimeSpan CheckpointInterval => TimeSpan.FromSeconds(Options.CheckpointIntervalSeconds);
  }

  /// <summary>Whose count of a type stands: the claims on record, and this service's own owned domains (#2032, #2186).</summary>
  private sealed record Authority(IntegrityDomainOwnership Ownership, IReadOnlyCollection<string> OwnDomains) {
    public bool Lacks(Guid originServiceId, string eventType) => Ownership.IsNotAuthoritative(eventType, originServiceId, OwnDomains);
  }

  /// <summary>What one confirmation of an origin's gaps shares between them, and its tally.</summary>
  private sealed record Confirmation(
    Authority Authority, ServiceBacklog? Backlog, IntegrityRepairPolicy Policy, IIntegrityRepairLedger Ledger,
    StreamIntegrityMetrics? Metrics, IntegrityGapTracker.ConfirmationBudget Budget, DateTimeOffset Now) {
    public int Confirmed { get; set; }
    public int Reported { get; set; }
  }

  /// <summary>The collaborators a confirmation needs, or null on a host without them or with gap detection off.</summary>
  private static Collaborators? _collaborators(IServiceProvider services) {
    var options = services.GetService<IOptions<StreamIntegrityOptions>>()?.Value ?? new StreamIntegrityOptions();
    return options.GapDetectionEnabled
        && services.GetService<IWorkCoordinator>() is { } coordinator
        && services.GetService<IntegrityGapTracker>() is { } tracker
        && services.GetService<IDispatcher>() is { } dispatcher
      ? new Collaborators(services, coordinator, tracker, dispatcher, options)
      : null;
  }

  // #2186: judged by the one rule the manifest comparison and the ledger sweep use, so a type in this service's own owned
  // domains is no other origin's to count, even when the map is silent about it.
  private static async Task<Authority> _authorityAsync(Collaborators on, CancellationToken cancellationToken) =>
    new(new IntegrityDomainOwnership(await on.Coordinator.GetIntegrityDomainClaimsAsync(cancellationToken).ConfigureAwait(false)),
      on.Services.GetService<IOptions<Whizbang.Core.Routing.RoutingOptions>>()?.Value.OwnedDomains ?? (IReadOnlyCollection<string>)[]);

  /// <inheritdoc />
  public async Task RecheckPendingGapsAsync(IServiceProvider services, DateTimeOffset now, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(services);
    if (_collaborators(services) is not { } on) {
      return;
    }
    using var turn = await on.Tracker.BeginConfirmationAsync(cancellationToken).ConfigureAwait(false);
    // #2104: a new process learns here what the last one left pending; an origin gone quiet sends it nothing to learn from.
    await on.Tracker.EnsureHydratedAsync(on.Coordinator, cancellationToken).ConfigureAwait(false);
    try {
      await _recheckDueAsync(on, now, cancellationToken).ConfigureAwait(false);
    } finally {
      // What is pending now and was not timed yet (first seen by this pass, deferred, kept from before a restart, or put
      // back by a failure) is due one interval from here, never sooner.
      on.Tracker.StampPending(now);
    }
  }

  // Why the consumer looks again itself rather than the origin sending more: ai-docs/quiet-when-idle.md, "When a checkpoint
  // goes out". Without this, a gap in the last window of an origin gone quiet waits for its heartbeat.
  private async Task _recheckDueAsync(Collaborators on, DateTimeOffset now, CancellationToken cancellationToken) {
    // #2362: no message of the origin is at hand to compare rules with, so the pair's last verdict stands. A halted pair
    // keeps its gaps, as a checkpoint leaves them.
    var guard = IntegrityPairGuard.Resolve(on.Services);
    var origins = new List<(Guid Id, string Name)>();
    foreach (var (id, name) in on.Tracker.GetOriginsWithDuePending(now, on.CheckpointInterval)) {
      if (!await guard.IsHaltedAsync(on.Coordinator, name, IntegrityPairSide.Consumer, cancellationToken).ConfigureAwait(false)) {
        origins.Add((id, name));
      }
    }
    if (origins.Count == 0) {
      return;
    }
    using var priority = PriorityContext.Enter(WorkPriority.BACKGROUND);   // system work nobody waits on
    var authority = await _authorityAsync(on, cancellationToken).ConfigureAwait(false);
    foreach (var (id, name) in origins) {
      // #2365: the comparison a repair requested here runs under, as a checkpoint's.
      using var span = IntegrityTracing.StartAudit(IntegrityTracing.KIND_CHECKPOINT, name, default);
      var before = on.Tracker.PeekPending(id);
      await _confirmAsync(on, name, on.Tracker.TakeDuePending(id, now, on.CheckpointInterval), authority,
        on.Tracker.GetConfirmationBudget(id, now, on.CheckpointInterval, fromCheckpoint: false), now, cancellationToken).ConfigureAwait(false);
      await _keepPendingAsync(on.Coordinator, on.Tracker, id, before, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Recounts gaps taken from the tracker: each is healed, deferred, or confirmed (reported, and repaired when the ladder
  /// allows). A failure puts back the ones not settled.
  /// </summary>
  private async Task _confirmAsync(
      Collaborators on, string originServiceName, IReadOnlyList<IntegrityGapTracker.PendingGap> taken, Authority authority,
      IntegrityGapTracker.ConfirmationBudget budget, DateTimeOffset now, CancellationToken cancellationToken) {
    var settled = 0;
    try {
      // Settledness is measured ONCE per confirmation, service-wide. A consumer that is merely BEHIND
      // reports the same deficit on both confirmation cycles and confirms a gap while nothing has
      // been lost — the events are queued, not missing. Repairing then re-delivers work that is
      // already coming, which lengthens the queue that produced the false gap.
      //
      // null means the backend cannot answer. That is UNMEASURED, never settled: "nothing
      // outstanding" and "nobody looked" are the same value and opposite facts.
      var backlog = await on.Coordinator.CountServiceBacklogAsync(cancellationToken).ConfigureAwait(false);

      // UNMEASURED falls back to the previous behavior rather than gating. A backend that has not
      // implemented the count would otherwise have self-healing silently switched off by a package
      // upgrade — the same silent-disable this codebase refuses elsewhere ("the 0s are precisely the
      // silent-disable this method exists to make impossible"). Stores that CAN report get the gate —
      // stores that cannot get a loud one-line warning and the old behavior.
      if (backlog is null) {
        LogSettlednessUnmeasurable(logger, originServiceName);
      }

      var confirmation = new Confirmation(
        authority,
        backlog,
        // The full repair-decision policy for issue #582: three service-wide settledness signals
        // (depth, lag, live leases — any one vetoes, because each alone is fooled), a per-window
        // attempt budget that resets while the window is healing, and a global bound on how many
        // windows may be under repair at once. It existed, fully tested, with no caller; the storm it
        // was written to prevent happened anyway. The fallback keeps state per process so an unwired
        // host still gets bounded behavior rather than none.
        on.Services.GetService<IntegrityRepairPolicy>() ?? _processFallbackPolicy,
        // MaxAutoRepairRequestsPerCheckpoint caps ONE checkpoint's batch. Checkpoints fire every
        // CheckpointIntervalSeconds, so on its own that bounds the storm's RATE and not its size: a
        // bucket whose events are genuinely gone never heals, is re-confirmed on every checkpoint, and
        // is re-requested for as long as the service runs. The repair ledger is what bounds the repeat,
        // through RepairRequestBackoffSeconds and MaxRepairAttemptsPerBucket, and the manifest path has
        // always consulted it. Same guard here, so both rungs are bounded in both dimensions.
        IntegrityRepairSupport.ResolveLedger(on.Services),
        on.Services.GetService<StreamIntegrityMetrics>(),
        budget,
        now);

      for (; settled < taken.Count; settled++) {
        await _confirmOneAsync(on, confirmation, taken[settled], cancellationToken).ConfigureAwait(false);
      }

      // Only a CAP warrants the warning — with publishing disabled (the production default) the
      // published count is always 0 and every confirmed gap would trigger it. Same rationale as
      // the manifest receptor's divergence-cap warning.
      if (on.Options.PublishReportEvents && confirmation.Confirmed > confirmation.Reported) {
        LogGapReportsCapped(logger, originServiceName, confirmation.Confirmed, confirmation.Reported);
      }
    } catch {
      // #3497: no later checkpoint finds a gap this one took and did not settle, so it stays pending.
      foreach (var unsettled in taken.Skip(settled)) {
        on.Tracker.AddPending(unsettled);
      }
      throw;
    }
  }

  private async Task _confirmOneAsync(
      Collaborators on, Confirmation confirmation, IntegrityGapTracker.PendingGap pending, CancellationToken cancellationToken) {
    if (confirmation.Authority.Lacks(pending.OriginServiceId, pending.EventType)) {
      return;   // #2032, #2186: this origin does not own the type, so its count is not authoritative for it.
    }
    // Recount governor (#634). Repair is bounded per window; the recount that CONFIRMS the gap
    // was not, so an unhealable gap paid a full event-store scan on every checkpoint forever.
    // Inside the cooldown the gap stays known and reported from its last confirmation; only the
    // repeated scan is skipped.
    if (!confirmation.Policy.ShouldRecount(
          pending.OriginServiceId, pending.EventType, pending.TenantScope,
          pending.FromCommitSequence, pending.ToCommitSequence, confirmation.Now)) {
      return;
    }
    var actual = await _recountAsync(on, pending, cancellationToken).ConfigureAwait(false);
    var backlog = confirmation.Backlog;
    var observation = new IntegrityRepairPolicy.GapObservation(
      pending.OriginServiceId, pending.EventType, pending.TenantScope,
      pending.FromCommitSequence, pending.ToCommitSequence,
      pending.ExpectedCount, actual,
      ServiceBacklogDepth: (int)Math.Min(backlog?.UnprocessedInboxRows ?? 0, int.MaxValue),
      ConsumerLag: backlog?.OldestUnprocessedAge ?? TimeSpan.Zero,
      ActiveLeaseCount: (int)Math.Min(backlog?.ActiveLeasedRows ?? 0, int.MaxValue));
    if (actual >= pending.ExpectedCount) {
      // Healed in flight — the straggler arrived between checkpoints. Releasing the window's
      // repair slot is what lets the global budget breathe: a slot held by a healed window would
      // starve a genuinely stuck one. Confirmation memory clears too, so a genuine
      // regression of the same window warns afresh.
      confirmation.Policy.RecordHealed(observation);
      on.Tracker.ClearConfirmed(pending);
      // #2034: the type lane's ledger entry heals with its window, so a later gap of the type starts a fresh ladder
      // instead of inheriting spent attempts.
      await confirmation.Ledger.MarkHealedAsync(_laneOf(pending), cancellationToken).ConfigureAwait(false);
      return;
    }

    // #667: a deficit measured while the service is VISIBLY behind is expected
    // back-pressure, not loss — during a bulk ingest the producer runs ahead by design
    // and every in-flight window would read "expected N, have 0". CONFIRMED must mean
    // the pipeline is drained and the events are genuinely absent, so an unsettled
    // service defers: no confirmation, no warning, the pending carries to a later
    // cycle. UNMEASURED (backlog null) keeps the old behavior — same rationale as the
    // repair gate above: a store that cannot report must not have detection silently
    // switched off by an upgrade.
    //
    // Measured and not settled, in one test: the pattern only matches a backlog that was
    // measured, so the log below reads its counts without a second null check. IsQuiescent, not
    // IsSettled: since 167 the latter ignores the idle band, and a gap check that ran while idle
    // work was still queued could call a row missing that is merely not yet run. IsQuiescent is
    // the pre-167 meaning of IsSettled, so this gate is unchanged.
    if (backlog is { IsQuiescent: false }) {
      on.Tracker.AddPending(pending);
      LogGapDeferredConsumerBehind(logger, pending.EventType, pending.TenantScope,
        pending.OriginServiceName, backlog.UnprocessedInboxRows, backlog.ActiveLeasedRows);
      return;
    }

    if (confirmation.Policy.RecordRecount(observation, confirmation.Now)) {
      LogRecountCooldownArmed(
        logger, pending.EventType, pending.TenantScope, pending.OriginServiceName, actual, pending.ExpectedCount);
    }
    confirmation.Metrics?.GapsDetected.Add(1,
      new KeyValuePair<string, object?>("origin", pending.OriginServiceName),
      new KeyValuePair<string, object?>("event_type", pending.EventType));
    var autoRepair = await _tryRepairAsync(on, confirmation, pending, observation, cancellationToken).ConfigureAwait(false);
    await _reportAsync(on, confirmation, pending, actual, autoRepair).ConfigureAwait(false);
  }

  /// <summary>What this service holds of the gap's window now: counted by position, held without one, or excluded here.</summary>
  private static async Task<int> _recountAsync(
      Collaborators on, IntegrityGapTracker.PendingGap pending, CancellationToken cancellationToken) {
    var recount = await on.Coordinator
      .CountReceivedFromOriginAsync(pending.OriginServiceId, pending.FromCommitSequence, pending.ToCommitSequence, cancellationToken)
      .ConfigureAwait(false);
    var actual = _bucketCount(recount, pending.TenantScope, pending.EventType);
    if (actual < pending.ExpectedCount) {
      actual += _heldCount(await _unsequencedAsync(on.Coordinator, pending.OriginServiceId, [pending.EventType], cancellationToken)
        .ConfigureAwait(false), pending.TenantScope, pending.EventType);
    }
    if (actual < pending.ExpectedCount) {
      // #3045: and the held events the checkpoint counts that the held fold, a digest, leaves out (ephemeral events).
      actual += await UnsequencedCountedOutsideDigests.CountAsync(on.Services, pending.OriginServiceId, pending.TenantScope,
        pending.EventType, pending.ExpectedCount - actual, cancellationToken).ConfigureAwait(false);
    }
    if (actual < pending.ExpectedCount) {
      // #2588: the events this side excluded that the origin counts in the window are not missing.
      actual += (await IntegrityExclusionAdjustment.CheckpointCountsAsync(on.Services, pending.OriginServiceId,
        pending.FromCommitSequence, pending.ToCommitSequence, cancellationToken).ConfigureAwait(false))
        .GetValueOrDefault((pending.TenantScope, pending.EventType));
    }
    return actual;
  }

  /// <summary>Asks the origin for the confirmed gap's window when the ladder, the policy, the budget and the ledger all
  /// allow it; whether the request left.</summary>
  private async Task<bool> _tryRepairAsync(
      Collaborators on, Confirmation confirmation, IntegrityGapTracker.PendingGap pending,
      IntegrityRepairPolicy.GapObservation observation, CancellationToken cancellationToken) {
    // The policy decides from the SERVICE's settledness, never this instance's. Any of depth,
    // lag or live leases vetoes; a window that stopped healing exhausts its attempt budget; and
    // the global budget bounds how many windows may be under repair at once — the only cap that
    // limits the RATE at which repair adds load, since per-checkpoint caps reset every cadence.
    // #2658: granted only once it can leave. A grant whose send was then skipped spent an attempt on an ask that never
    // left and recorded neither a wait nor a window for it.
    if (on.Options.RepairMode != IntegrityRepairMode.AutoRepairCapped
        || confirmation.Budget.RepairsRequested >= on.Options.MaxAutoRepairRequestsPerCheckpoint
        || !confirmation.Policy.Evaluate(observation).ShouldRequestRepair
        || !_canAddressRepair(on.Services, on.Tracker, on.Options, pending)) {
      return false;
    }
    // Burns an attempt against this bucket, returning false once it has spent
    // MaxRepairAttemptsPerBucket or is still inside its backoff window. Consulted only after the
    // cheaper gates: a grant records an attempt, so a grant we then discard would spend the
    // bucket's budget on a request that was never sent.
    if (!await confirmation.Ledger.TryBeginRepairAsync(_laneOf(pending), confirmation.Now,
          TimeSpan.FromSeconds(on.Options.RepairRequestBackoffSeconds), on.Options.MaxRepairAttemptsPerBucket, cancellationToken)
          .ConfigureAwait(false)) {
      return false;
    }
    confirmation.Budget.RepairsRequested++;
    confirmation.Metrics?.RepairsRequested.Add(1,
      new KeyValuePair<string, object?>("source", "checkpoint"),
      new KeyValuePair<string, object?>("origin", pending.OriginServiceName));
    await _sendRepairRequestAsync(on.Services, confirmation.Ledger, on.Tracker, on.Options, pending, confirmation.Now, cancellationToken)
      .ConfigureAwait(false);
    // Charged only for a request that was actually sent, so the per-checkpoint budget and the
    // ledger cannot burn this window's attempt budget on requests that never left.
    confirmation.Policy.RecordRequested(observation);
    return true;
  }

  private async Task _reportAsync(
      Collaborators on, Confirmation confirmation, IntegrityGapTracker.PendingGap pending, int actual, bool autoRepair) {
    // Each report is a durable outbox write and pendings are keyed by (tenant, event type), so
    // their number grows with the deployment rather than with any batch size. Past the cap we
    // count instead of publishing.
    confirmation.Confirmed++;

    // Log the confirmation before the publish gate (a capped report must not lose its log
    // line) — but WARN only on the window's FIRST confirmation (#667). An origin that
    // keeps checkpointing the same watermark re-registers the same deficit every cycle —
    // per-cycle repeats of an identical warning bury the log precisely when there is most
    // to read. Re-confirmations stay visible at Debug and countable on the meter.
    if (on.Tracker.MarkConfirmed(pending)) {
      LogGapConfirmed(logger, pending.EventType, pending.TenantScope, pending.OriginServiceName,
        pending.FromCommitSequence, pending.ToCommitSequence, pending.ExpectedCount, actual, autoRepair);
    } else {
      LogGapReconfirmed(logger, pending.EventType, pending.TenantScope, pending.OriginServiceName,
        pending.FromCommitSequence, pending.ToCommitSequence, pending.ExpectedCount, actual);
    }

    // Opt-in: nothing consumes these and each mints its own stream. See
    // StreamIntegrityOptions.PublishReportEvents.
    if (!on.Options.PublishReportEvents
        || confirmation.Budget.ReportsPublished >= Math.Max(1, on.Options.MaxGapReportsPerCheckpoint)) {
      return;
    }
    confirmation.Budget.ReportsPublished++;
    confirmation.Reported++;
    await on.Dispatcher.PublishAsync(new IntegrityGapDetected {
      ReportStreamId = TrackedGuid.New().Value,
      OriginServiceId = pending.OriginServiceId,
      OriginServiceName = pending.OriginServiceName,
      TenantScope = pending.TenantScope,
      EventType = pending.EventType,
      FromCommitSequence = pending.FromCommitSequence,
      ToCommitSequence = pending.ToCommitSequence,
      ExpectedCount = pending.ExpectedCount,
      ActualCount = actual,
      AutoRepairRequested = autoRepair,
    }).ConfigureAwait(false);
  }

  /// <summary>The repair ledger's entry for a checkpoint gap: the type lane of its origin and tenant.</summary>
  private static IntegrityRepairLedger.DivergenceKey _laneOf(IntegrityGapTracker.PendingGap pending) =>
    new(pending.OriginServiceId, pending.TenantScope, pending.EventType, Guid.Empty);
}
