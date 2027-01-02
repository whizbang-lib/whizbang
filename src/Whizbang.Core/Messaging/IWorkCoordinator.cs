// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using Whizbang.Core.Lenses;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Per-table count of rows whose <c>partition_number</c> was recomputed by
/// <see cref="IWorkCoordinator.RecomputePartitionNumbersAsync"/>.
/// </summary>
public sealed record PartitionRecomputeResult {
  /// <summary>Rows in <c>wh_inbox</c> whose <c>partition_number</c> was updated.</summary>
  public long InboxRowsRecomputed { get; init; }
  /// <summary>Rows in <c>wh_outbox</c> whose <c>partition_number</c> was updated.</summary>
  public long OutboxRowsRecomputed { get; init; }
  /// <summary>Rows in <c>wh_active_streams</c> whose <c>partition_number</c> was updated.</summary>
  public long ActiveStreamsRowsRecomputed { get; init; }

  /// <summary>True if any row in any table was recomputed (i.e. the database was previously inconsistent with the supplied PartitionCount).</summary>
  public bool AnyRecomputed => InboxRowsRecomputed > 0 || OutboxRowsRecomputed > 0 || ActiveStreamsRowsRecomputed > 0;
}
/// <summary>
/// Work outstanding across an entire service, used to decide whether the service has SETTLED.
/// </summary>
/// <remarks>
/// Distinct from <see cref="OutstandingWork"/>, which is scoped to one instance. An instance that
/// finished its own claimed streams reads zero locally while peers are still draining, so an
/// instance-scoped count cannot answer "has this service settled".
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
public sealed record ServiceBacklog {
  /// <summary>Unprocessed inbox rows across the whole service.</summary>
  public long UnprocessedInboxRows { get; init; }

  /// <summary>
  /// Rows currently leased by ANY instance. Non-zero means a peer is mid-dispatch, so rows counted
  /// as missing may simply be in that peer's hands.
  /// </summary>
  public long ActiveLeasedRows { get; init; }

  /// <summary>
  /// Age of the oldest unprocessed inbox row, or <see cref="TimeSpan.Zero"/> when nothing is queued.
  /// </summary>
  /// <remarks>
  /// The lag signal <see cref="IntegrityRepairPolicy"/> needs alongside depth and leases. Depth is a
  /// bounded count and a snapshot; an operator who raises the settled-depth threshold to tolerate a
  /// small queue still needs to see that something in that small queue has been sitting for an hour.
  /// </remarks>
  public TimeSpan OldestUnprocessedAge { get; init; }

  /// <summary>
  /// Outbox rows not yet published and claimable now, across the whole service (bounded count).
  /// </summary>
  /// <remarks>
  /// A producer under a bulk load holds its work here, not in its inbox. A gate that read only the
  /// inbox and the leases took such a service for idle and ran its maintenance sweep at the peak,
  /// where the purges and the epoch closure occupied backends for the length of the load.
  /// </remarks>
  public long PendingOutboxRows { get; init; }

  /// <summary>
  /// Perspective events not yet applied, across the whole service (bounded count).
  /// </summary>
  /// <remarks>
  /// A consumer mid-drain has stored its inbox rows and queued everything as perspective events,
  /// so this is where its backlog shows once the inbox reads empty.
  /// </remarks>
  public long PendingPerspectiveRows { get; init; }

  /// <summary>
  /// Idle-band rows queued across the work tables (bounded count), counted apart from the three
  /// figures above rather than included in them.
  /// </summary>
  /// <remarks>
  /// The idle band is drained when the service reads settled, so idle work cannot be allowed to
  /// make the service read unsettled: a band counted as backlog would hold the gate that exists to
  /// release it closed, and the work it withheld would never run. Counting it apart is what keeps
  /// that from being a deadlock. The three counts above therefore mean "work someone is waiting
  /// for", which is the question every caller of <see cref="IsSettled"/> was already asking.
  /// </remarks>
  public long PendingIdleRows { get; init; }

  /// <summary>
  /// True when no work anyone waits for is queued and no instance holds a live lease. Idle-band
  /// rows are deliberately not counted; see <see cref="PendingIdleRows"/>.
  /// </summary>
  public bool IsSettled =>
    UnprocessedInboxRows == 0 && ActiveLeasedRows == 0 && PendingOutboxRows == 0 && PendingPerspectiveRows == 0;

  /// <summary>
  /// True when the service is settled AND its idle band is empty: nothing is left to run at all.
  /// </summary>
  /// <remarks>
  /// This, not <see cref="IsSettled"/>, is what a maintenance sweep waits for. Settled is the
  /// signal that admits the idle drain, so a sweep admitted on the same signal would compete with
  /// the drain it just released for the same backends -- and maintenance is the one caller that
  /// can afford to wait, because its own deferral budget already bounds how long it will.
  /// </remarks>
  public bool IsQuiescent => IsSettled && PendingIdleRows == 0;

  /// <summary>
  /// Rows of the inbox, lease and outbox figures above that are NOT the framework's steady-state integrity traffic
  /// (<see cref="SteadyIntegrityTraffic"/>): answered only as zero or not (a bound of one), or null when the backend
  /// does not measure it.
  /// </summary>
  /// <remarks>
  /// Every peer publishes an integrity checkpoint on its own cadence, and the redelivery requests and answers it sets off
  /// arrive as background-band rows, so a service with no application work at all still reads a row or two every half
  /// minute. Those are work for the figures above, and stay so: the integrity receptors read them to tell a row in flight
  /// from a row missing. The housekeeping dwell reads this one instead (<see cref="IsQuiescentApartFromIntegrity"/>), so
  /// the framework's own chatter never keeps an idle service from reading idle (#2253).
  /// </remarks>
  /// <docs>operations/workers/housekeeping-arbitration#what-counts-as-work</docs>
  public long? NonIntegrityWorkRows { get; init; }

  /// <summary>
  /// <see cref="IsQuiescent"/> with the framework's steady-state integrity traffic not counted as work: what the
  /// housekeeping dwell waits for. Falls back to <see cref="IsQuiescent"/> when <see cref="NonIntegrityWorkRows"/> was not
  /// measured.
  /// </summary>
  /// <docs>operations/workers/housekeeping-arbitration#what-counts-as-work</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SteadyIntegrityTrafficTests.cs:OnlyIntegrityTraffic_IsQuiescentApartFromIntegrity_ButNotQuiescentAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SteadyIntegrityTrafficTests.cs:AnUnmeasuredFigure_FallsBackToQuiescentAsync</tests>
  public bool IsQuiescentApartFromIntegrity => IsSettledApartFromIntegrity && PendingIdleRows == 0;

  /// <summary>
  /// <see cref="IsSettled"/> with the framework's steady-state integrity traffic not counted as work: what admits the idle
  /// drain (#2263). Falls back to <see cref="IsSettled"/> when <see cref="NonIntegrityWorkRows"/> was not measured.
  /// </summary>
  /// <remarks>Settled, not quiescent: the idle band is admitted BECAUSE it still holds rows, so its rows are not counted
  /// (see <see cref="PendingIdleRows"/>).</remarks>
  /// <docs>operations/workers/housekeeping-arbitration#what-counts-as-work</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SteadyIntegrityTrafficTests.cs:OnlyIntegrityTraffic_IsSettledApartFromIntegrity_ButNotSettledAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SteadyIntegrityTrafficTests.cs:ApplicationWork_OrPerspectiveRows_AreNotSettled_ButTheIdleBandIsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SteadyIntegrityTrafficTests.cs:AnUnmeasuredFigure_FallsBackToSettledAsync</tests>
  public bool IsSettledApartFromIntegrity => NonIntegrityWorkRows is { } work
    ? work == 0 && PendingPerspectiveRows == 0
    : IsSettled;

  /// <summary>
  /// When each housekeeping deferral budget being spent was first deferred, as the service's store holds it, keyed by
  /// budget (<c>maintenance</c>, <c>dead-letter-recovery</c>, <c>integrity:&lt;requester&gt;</c>); null when the backend
  /// does not hold the figure (#2288).
  /// </summary>
  /// <remarks>
  /// Read in the same statement as the counts above, so the forced-pass ceiling
  /// (<see cref="Whizbang.Core.Workers.HousekeepingCoordinator.Settings.MaxDeferral"/>) is measured from the first
  /// deferral across process restarts, and shared by every instance of the service. Empty means the store holds the
  /// figure and no budget is being spent; null means it cannot hold it, and the ceiling is measured in memory as before.
  /// </remarks>
  /// <docs>operations/workers/housekeeping-arbitration#the-ceiling-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/HousekeepingPersistedDeferralTests.cs:AfterARestart_TheCeilingRunsFromTheStoredFirstDeferralAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HousekeepingDeferralSqlTests.cs:TheFirstDeferral_IsReadWithTheBacklog_AndTheFirstWriterWinsAsync</tests>
  public IReadOnlyDictionary<string, DateTimeOffset>? HousekeepingDeferrals { get; init; }
}


/// <summary>
/// Work this instance currently holds a live lease on and has not finished, counted in the store
/// independently of any claim limit.
/// </summary>
/// <remarks>
/// <para>
/// The independence is the entire point. A claim response cannot report this figure, because the
/// claim applies <c>LIMIT p_max_streams</c> to its eligible set — so counting the rows it returns
/// measures the limit, not the backlog. A worker that sized its claim from its own last batch would
/// observe at most what it just asked for, conclude it had headroom, and claim again, holding more
/// and more work while the number it watched sat pinned at the limit.
/// </para>
/// <para>
/// It is also read from the store rather than accumulated in memory. A counter the worker maintains
/// itself can be stranded by a hung or canceled task and then never recovers without a restart —
/// a failure mode this claim path has already produced in production once.
/// </para>
/// </remarks>
/// <docs>operations/workers/claim-backpressure</docs>
public sealed record OutstandingWork {
  /// <summary>Leased, unprocessed rows in <c>wh_inbox</c>.</summary>
  public long InboxRows { get; init; }
  /// <summary>Leased, unprocessed rows in <c>wh_outbox</c>.</summary>
  public long OutboxRows { get; init; }
  /// <summary>Leased, unapplied rows in the perspective work table.</summary>
  public long PerspectiveRows { get; init; }

  /// <summary>
  /// Every leased row this instance holds. All three kinds count: each is leased and each charges
  /// an attempt, so bounding one column would leave the same arithmetic free to recur in another.
  /// </summary>
  public long Total => InboxRows + OutboxRows + PerspectiveRows;
}

/// <summary>
/// Result of <see cref="IWorkCoordinator.ReleaseUnstartedLeasesAsync"/>: rows released per kind.
/// </summary>
/// <param name="InboxReleased">Inbox rows returned to unassigned.</param>
/// <param name="PerspectiveReleased">Perspective rows returned to unassigned.</param>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
public sealed record UnstartedLeaseRelease(int InboxReleased, int PerspectiveReleased);

/// <summary>
/// Coordinates work processing across multiple service instances using virtual partition assignment with consistent hashing.
/// Provides atomic operations for heartbeat updates, message completion tracking,
/// event store integration, and orphaned work recovery.
/// Uses hash-based distribution on UUIDv7 identifiers - no partition assignments table required.
/// </summary>
/// <docs>messaging/work-coordination</docs>
/// <remarks>
/// Virtual Partition Architecture:
/// - Partition numbers computed via: abs(hashtext(stream_id::TEXT)) % partition_count
/// - Instance ownership calculated via: hashtext(stream_id::TEXT) % active_instance_count = hashtext(instance_id::TEXT) % active_instance_count
/// - Self-contained: depends only on UUID properties, not database state
/// - Automatic rebalancing when instances join/leave
/// - Strong stream ordering guarantees via NOT EXISTS clauses
/// </remarks>
public interface IWorkCoordinator {

  /// <summary>
  /// Deregisters this instance on graceful shutdown.
  /// Releases all leases (outbox, inbox, perspective events, receptors, active streams),
  /// logs shutdown to wh_log, and removes the instance from wh_service_instances.
  /// Called by WhizbangShutdownService.StopAsync on SIGTERM.
  /// </summary>
  Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Counts the work this instance holds a live lease on and has not finished — the figure the
  /// claim-outstanding budget is sized against.
  /// </summary>
  /// <param name="instanceId">The instance whose held work is being counted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// The current counts, or <see langword="null"/> when this backend cannot measure them.
  /// </returns>
  /// <remarks>
  /// <para>
  /// Defaulted to <see langword="null"/> rather than <c>0</c>, and the distinction is load-bearing.
  /// Zero is a measurement meaning "this instance holds nothing", which would license a full-size
  /// claim; <see langword="null"/> means "unmeasured", and the budget declines to engage rather
  /// than bound against a number it did not read. Returning zero from a backend that cannot count
  /// would disable the bound while looking exactly like a healthy idle worker.
  /// </para>
  /// <para>
  /// Defaulted at all — rather than added to the interface outright — because implementations are
  /// numerous and mostly test doubles that have no store to count. Forcing each to supply a body
  /// would produce a wave of <c>0</c> and <c>throw</c> stubs, and the <c>0</c>s are precisely the
  /// silent-disable this method exists to make impossible.
  /// </para>
  /// </remarks>
  ValueTask<OutstandingWork?> CountOutstandingWorkAsync(
      Guid instanceId, CancellationToken cancellationToken = default)
    => ValueTask.FromResult<OutstandingWork?>(null);

  /// <summary>
  /// Counts work outstanding across the WHOLE service, not just the calling instance.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Settledness is a service property. A service runs many instances against one shared store, and
  /// an instance that has finished its own claimed streams looks completely idle from the inside
  /// while peers are still draining. A control deciding from its LOCAL view acts on events its own
  /// siblings are actively processing.
  /// </para>
  /// <para>
  /// Returns null when the backend cannot answer. Callers must treat null as UNMEASURED — never as
  /// settled — because "nothing outstanding" and "nobody looked" are the same value and opposite
  /// facts, and defaulting to settled re-enables exactly the behavior the caller is gating.
  /// </para>
  /// </remarks>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Service-wide outstanding work, or null when unmeasurable.</returns>
  ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default)
    => ValueTask.FromResult<ServiceBacklog?>(null);

  /// <summary>
  /// Records in the service's store when a housekeeping deferral budget was first deferred, unless the store already
  /// holds a moment for it (the first writer wins), so the forced-pass ceiling survives a restart (#2288).
  /// </summary>
  /// <remarks>
  /// Called with <see cref="Whizbang.Core.Workers.HousekeepingCoordinator.Decision.DeferralToRecord"/>, which a decision
  /// reports only when the backlog it was given carried <see cref="ServiceBacklog.HousekeepingDeferrals"/> without the
  /// budget. Default is a no-op, for a backend that does not report the figure.
  /// </remarks>
  /// <param name="budgetKey">The budget, as <see cref="ServiceBacklog.HousekeepingDeferrals"/> keys it.</param>
  /// <param name="firstDeferredAt">When the budget was first deferred.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the moment is recorded.</returns>
  /// <docs>operations/workers/housekeeping-arbitration#the-ceiling-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HousekeepingDeferralSqlTests.cs:TheFirstDeferral_IsReadWithTheBacklog_AndTheFirstWriterWinsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ServiceBacklogTests.cs:TheDefaultCoordinator_HoldsNoHousekeepingDeferralsAsync</tests>
  ValueTask RecordHousekeepingDeferralAsync(string budgetKey, DateTimeOffset firstDeferredAt, CancellationToken cancellationToken = default)
    => ValueTask.CompletedTask;

  /// <summary>
  /// Clears the stored first deferral of a housekeeping budget, once a pass of its activity has ended (#2288).
  /// </summary>
  /// <remarks>
  /// Called with <see cref="Whizbang.Core.Workers.HousekeepingCoordinator.Decision.DeferralToClear"/>. Any instance of the
  /// service completing a pass re-arms the budget for all of them. Default is a no-op.
  /// </remarks>
  /// <param name="budgetKey">The budget, as <see cref="ServiceBacklog.HousekeepingDeferrals"/> keys it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the record is cleared.</returns>
  /// <docs>operations/workers/housekeeping-arbitration#the-ceiling-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HousekeepingDeferralSqlTests.cs:AClear_RemovesOnlyItsOwnBudgetAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ServiceBacklogTests.cs:TheDefaultCoordinator_HoldsNoHousekeepingDeferralsAsync</tests>
  ValueTask ClearHousekeepingDeferralAsync(string budgetKey, CancellationToken cancellationToken = default)
    => ValueTask.CompletedTask;

  /// <summary>
  /// Publishes the host's debug-retention setting to the store, where the maintenance sweep reads it.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Debug retention is decided in two places. The completion path honors
  /// <c>WorkCoordinatorOptions.DebugMode</c> in process; the maintenance sweep reads a stored
  /// setting instead. Nothing wrote that setting, so enabling the documented option produced
  /// retention that the sweep silently undid within one interval — the counts it exists to enable
  /// fell while being read.
  /// </para>
  /// <para>
  /// Default is a no-op so engines without a settings table are unaffected. Implementations must
  /// write BOTH values: leaving a stale true behind would disable the purge permanently and grow
  /// the inbox without bound.
  /// </para>
  /// </remarks>
  /// <param name="debugMode">Whether completed rows should be retained.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes when the setting is stored.</returns>
  Task SyncDebugRetentionSettingAsync(bool debugMode, CancellationToken cancellationToken = default)
    => Task.CompletedTask;

  /// <summary>
  /// Publishes the host's database-side settings (debug retention and every configured retention window) to the
  /// store in one write, where the maintenance sweep reads them.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Called once per maintenance cycle, before the sweep, with what
  /// <see cref="Whizbang.Core.Workers.RetentionSettingsBridge.SettingsFor"/> returns: <c>debug_mode</c> always, and
  /// each retention option that is set. An option left unset is absent, so the stored value stands.
  /// </para>
  /// <para>
  /// The default hands the <c>debug_mode</c> entry to <see cref="SyncDebugRetentionSettingAsync"/> and ignores the
  /// rest, so an engine that implements only that method keeps its debug retention. Engines with a settings table
  /// override this to write every entry.
  /// </para>
  /// </remarks>
  /// <param name="settings">The settings to write, each key at most once.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes when the settings are stored.</returns>
  /// <docs>operations/configuration/configuration-reference#database-side-settings</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerRetentionSyncTests.cs:AnEngineThatOnlySyncsDebugMode_StillReceivesItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerRetentionSyncTests.cs:TheDefaultSync_WithNoDebugEntry_DoesNothingAsync</tests>
  Task SyncRetentionSettingsAsync(IReadOnlyList<Whizbang.Core.Workers.RetentionSetting> settings, CancellationToken cancellationToken = default)
    => Whizbang.Core.Workers.RetentionSettingsBridge.DebugModeIn(settings) is bool debugMode
      ? SyncDebugRetentionSettingAsync(debugMode, cancellationToken)
      : Task.CompletedTask;

  /// <summary>
  /// Replaces the stored append-to-archived policy of every stream type with <paramref name="policies"/> (#1738): a type
  /// not listed loses its row and refuses again. The write paths read the stored policy, because a background write is
  /// refused inside the store, where this process's options cannot reach. The maintenance worker calls this on every
  /// tick, before the sweep's idle gate, so a policy is in force soon after a start even on a busy service.
  /// </summary>
  /// <param name="policies">Every configured stream type and its policy, each type at most once.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>A task that completes when the policies are stored. The default stores nothing: an engine without an
  /// archive has no archived streams to apply them to.</returns>
  /// <docs>fundamentals/events/archive-store#the-policy-per-stream-type</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:SyncPolicies_ThroughTheCoordinator_StoresTheConfiguredSetAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerStreamTypePolicySyncTests.cs</tests>
  Task SyncStreamTypePoliciesAsync(IReadOnlyList<Whizbang.Core.Archival.StreamTypePolicy> policies, CancellationToken cancellationToken = default)
    => Task.CompletedTask;

  /// <summary>
  /// The safety sweep (#2958): releases every lease that ran out more than <paramref name="grace"/> ago on a partition its
  /// holder does not own, which a release (the reap, a deregistration, a handover) missed, and records that it ran, so a
  /// claim may leave other holders' lapsed leases to it. The maintenance worker calls this on every tick of the
  /// maintainer, before the sweep's idle gate, with the maintenance interval as the grace: a lapsed lease matters most
  /// while the service is busy, which is when the gated sweep waits.
  /// </summary>
  /// <param name="grace">How long a lease must have been over before it is released.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>How many work rows were released. The default releases nothing and records nothing: an engine without
  /// leases has none to recover, and a claim on it never relies on the sweep.</returns>
  /// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerLapsedLeaseSweepTests.cs</tests>
  Task<int> ReleaseLapsedLeasesAsync(TimeSpan grace, CancellationToken cancellationToken = default)
    => Task.FromResult(0);

  /// <summary>
  /// Records a heartbeat for this instance. Fired on its own cadence by the C# HeartbeatWorker can fire on its own cadence (5 s default) independent of polling.
  /// Sub-millisecond UPSERT against <c>wh_service_instances</c>. Default impl throws so existing
  /// non-Postgres backends (test fakes, in-memory) only opt in when ready.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="request">Instance identity + optional metadata.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// <see langword="true"/> if the heartbeat was recorded; <see langword="false"/> if this
  /// instance has been evicted (reaped as stale, then tombstoned) and must not consider itself
  /// part of the fleet — callers must stop heartbeating rather than retry, since a tombstoned
  /// instance id never becomes valid again.
  /// </returns>
  /// <docs>fundamentals/work-coordinator/configuration-reference</docs>
  /// <docs>fundamentals/workers/instance-liveness#eviction-reaping-is-a-fence-not-just-a-deletion</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreRecordHeartbeatTests.cs:RecordHeartbeatAsync_NewInstance_InsertsRowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceEvictionFencingSqlTests.cs</tests>
  Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement RecordHeartbeatAsync. Override in your IWorkCoordinator implementation.");

  /// <summary>
  /// Records the beat of an instance that is still starting: from its registration at the end of Preflight until its
  /// schema is ready (#2126). The heartbeat starts at registration, so a peer's reap judges a starting instance by a
  /// heartbeat it really sends, through Elect, Migrate, Converge and Coordinate.
  /// </summary>
  /// <remarks>
  /// A driver with staged startup overrides this with a beat that needs only what Preflight creates: it refreshes the
  /// heartbeat, the connection mode and the liveness window of the instance's existing row, never inserts a row, never
  /// writes the stage or the lifecycle phase (the stage record is their one writer), and reaps no peer. The default is
  /// the full heartbeat, for a coordinator with no schema to wait for.
  /// </remarks>
  /// <param name="request">The instance and what it declares: its connection mode and liveness window.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// <see langword="false"/> when this instance has been evicted and must stop heartbeating, as for
  /// <see cref="RecordHeartbeatAsync"/>; <see langword="true"/> otherwise.
  /// </returns>
  /// <docs>fundamentals/workers/instance-liveness</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:RecordStartupHeartbeatAsync_DefaultImplementation_IsTheHeartbeatAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StartingInstanceHeartbeatE2ETests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStartupHeartbeatTests.cs</tests>
  Task<bool> RecordStartupHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default)
    => RecordHeartbeatAsync(request, cancellationToken);

  /// <summary>
  /// Wakes the appropriate per-instance NOTIFY channels for any wh_outbox or wh_inbox rows
  /// whose <c>scheduled_for</c> retry timestamp has elapsed. Called periodically by
  /// <c>ScheduledRetryWorker</c> on a low-cadence (default 10 s) cycle so retry latency stays
  /// bounded without the 250 ms ClaimWorker baseline tax. Default impl throws — Postgres
  /// implementations override; in-memory fakes opt in when ready.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Total number of distinct streams woken across outbox + inbox. Zero when no
  /// scheduled retries are due.</returns>
  /// <docs>fundamentals/work-coordinator/failure-and-recovery#scheduled-retries</docs>
  Task<int> NotifyScheduledRetryDueAsync(CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement NotifyScheduledRetryDueAsync. Override in your IWorkCoordinator implementation.");

  /// <summary>
  /// Marks the supplied outbox messages as processed (transport publish succeeded).
  /// Coalesced flush from the C# OutboxCompletionFlushWorker. Idempotent: unknown ids ignored.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="ids">Outbox message ids to mark as processed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows actually updated.</returns>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task<int> CompleteOutboxPublishedAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    => CompleteOutboxPublishedAsync(ids, debugMode: false, cancellationToken);

  /// <summary>
  /// Marks outbox rows complete after successful transport publish.
  /// Production (<paramref name="debugMode"/>=false): DELETEs the rows so claim_work cannot re-issue them.
  /// Debug (<paramref name="debugMode"/>=true): retains rows with <c>published_at</c> + <c>processed_at</c>
  /// stamped — eligible_outbox filters <c>published_at IS NULL</c> so claim_work treats them as deleted.
  /// </summary>
  /// <param name="ids">Outbox message ids whose transport publish succeeded.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows actually affected.</returns>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task<int> CompleteOutboxPublishedAsync(
    IReadOnlyList<Guid> ids,
    bool debugMode,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement CompleteOutboxPublishedAsync.");

  /// <summary>
  /// Marks outbox rows complete after a successful publish, each under the partition epoch it was claimed under (#2556).
  /// In map mode an id whose epoch is no longer its partition's is not marked: it is reported fenced and stays for the
  /// current owner. A store that does not fence ignores <paramref name="epochs"/>.
  /// </summary>
  /// <param name="ids">Outbox message ids whose transport publish succeeded.</param>
  /// <param name="epochs">The epoch each id was claimed under, by position; null (or a null entry) names none.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows actually affected.</returns>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AFencedWrite_IsCountedByKind_AndLoggedAsync</tests>
  Task<int> CompleteOutboxPublishedAsync(
    IReadOnlyList<Guid> ids,
    IReadOnlyList<long?>? epochs,
    bool debugMode,
    CancellationToken cancellationToken = default)
    => CompleteOutboxPublishedAsync(ids, debugMode, cancellationToken);

  /// <summary>
  /// Marks outbox rows complete after a successful publish, as the epoch overload does, and records on each event in
  /// <paramref name="sentWithoutPosition"/> that it was published without its commit sequence (#2825). The commit-order
  /// stamper marks an event "published with its sequence" when its outbox row is still waiting, but the drain read the
  /// sequence when it fetched the row; a stamp landing in between would otherwise leave the mark on an event no consumer
  /// received a position for. Recorded even for an id the completion does not mark (fenced, or completed earlier): the
  /// message left all the same. A store that keeps no such record completes the rows alone.
  /// </summary>
  /// <param name="ids">Outbox message ids whose transport publish succeeded.</param>
  /// <param name="epochs">The epoch each id was claimed under, by position; null (or a null entry) names none.</param>
  /// <param name="sentWithoutPosition">The published events whose envelope carried no commit sequence; null or empty names none.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows actually affected.</returns>
  /// <docs>fundamentals/messaging/sequence-integrity#released-by-the-stamp</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs</tests>
  Task<int> CompleteOutboxPublishedAsync(
    IReadOnlyList<Guid> ids,
    IReadOnlyList<long?>? epochs,
    IReadOnlyList<Guid>? sentWithoutPosition,
    bool debugMode,
    CancellationToken cancellationToken = default)
    => CompleteOutboxPublishedAsync(ids, epochs, debugMode, cancellationToken);

  /// <summary>
  /// Marks outbox rows complete after a successful publish, as the overload above does, and records what became of each
  /// schedule occurrence among them on its run row, in the same statement (#3406). Only the occurrences are named, so a
  /// batch with none costs nothing more. A store that keeps no run history completes the rows alone.
  /// </summary>
  /// <param name="ids">Outbox message ids whose transport publish succeeded.</param>
  /// <param name="epochs">The epoch each id was claimed under, by position; null (or a null entry) names none.</param>
  /// <param name="sentWithoutPosition">The published events whose envelope carried no commit sequence; null or empty names none.</param>
  /// <param name="occurrenceOutcomes">The outcome of each schedule occurrence among <paramref name="ids"/>; null or empty names none.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows actually affected.</returns>
  /// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:TheCoordinator_CompletesWithTheOutcomes_AndReportsAFailureWithItsStackTraceAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OccurrenceOutcomeFlushTests.cs:ACoordinatorThatKeepsNoRunHistory_CompletesTheRowsAloneAsync</tests>
#pragma warning disable S107 // one more optional list beside the two the completion already carries; a parameter object would change every implementation
  Task<int> CompleteOutboxPublishedAsync(
    IReadOnlyList<Guid> ids,
    IReadOnlyList<long?>? epochs,
    IReadOnlyList<Guid>? sentWithoutPosition,
    IReadOnlyList<Whizbang.Core.Temporal.OccurrenceOutcome>? occurrenceOutcomes,
    bool debugMode,
    CancellationToken cancellationToken = default)
    => CompleteOutboxPublishedAsync(ids, epochs, sentWithoutPosition, debugMode, cancellationToken);
#pragma warning restore S107

  /// <summary>
  /// Advances perspective cursors and deletes processed perspective_event rows in one round-trip.
  /// Coalesced flush from the C# PerspectiveCompletionFlushWorker.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="cursors">Cursor advancement specs (StreamId + PerspectiveName per entry).</param>
  /// <param name="eventWorkIds">wh_perspective_events.event_work_id rows to mark processed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task CompletePerspectiveAsync(
    IReadOnlyList<PerspectiveCursorCompletion> cursors,
    IReadOnlyList<Guid> eventWorkIds,
    CancellationToken cancellationToken = default)
    => CompletePerspectiveAsync(cursors, eventWorkIds, debugMode: false, cancellationToken);

  /// <summary>
  /// Same as the simpler <see cref="CompletePerspectiveAsync(IReadOnlyList{PerspectiveCursorCompletion}, IReadOnlyList{Guid}, CancellationToken)"/>
  /// but propagates <paramref name="debugMode"/> to SQL. Production: DELETEs perspective_event rows.
  /// Debug: retains rows with <c>processed_at</c> stamped.
  /// </summary>
  /// <param name="cursors">Cursor advancement specs.</param>
  /// <param name="eventWorkIds">Event-work ids to mark processed.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task CompletePerspectiveAsync(
    IReadOnlyList<PerspectiveCursorCompletion> cursors,
    IReadOnlyList<Guid> eventWorkIds,
    bool debugMode,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement CompletePerspectiveAsync.");

  /// <summary>
  /// Advances cursors and retires perspective work, each work id under the partition epoch it was claimed under and each
  /// cursor under the epoch it names (#2556). In map mode one whose epoch is no longer its partition's lands nowhere and
  /// is reported fenced. A store that does not fence ignores the epochs.
  /// </summary>
  /// <param name="cursors">Cursor advancement specs, each naming its partition and epoch.</param>
  /// <param name="eventWorkIds">Event-work ids to mark processed.</param>
  /// <param name="eventWorkEpochs">The epoch each work id was claimed under, by position; null names none.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AFencedPerspectiveCompletion_IsCountedAsync</tests>
  Task CompletePerspectiveAsync(
    IReadOnlyList<PerspectiveCursorCompletion> cursors,
    IReadOnlyList<Guid> eventWorkIds,
    IReadOnlyList<long?>? eventWorkEpochs,
    bool debugMode,
    CancellationToken cancellationToken = default)
    => CompletePerspectiveAsync(cursors, eventWorkIds, debugMode, cancellationToken);

  /// <summary>
  /// The partitions <paramref name="instanceId"/> owns and is handing over (#2557), with the epoch each is handed over at.
  /// Empty for a store that does not own partitions by map.
  /// </summary>
  /// <param name="instanceId">The old owner.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The partitions it hands over.</returns>
  /// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorNamesTheClaimedEpochTests.cs:TheCoordinator_ListsWhatThisInstanceHandsOver_AndAcknowledgesItAsync</tests>
  Task<IReadOnlyList<PartitionHandover>> GetPartitionsHandingOverAsync(Guid instanceId, CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<PartitionHandover>>([]);

  /// <summary>
  /// The old owner acknowledges the handovers it has finished (#2557): what it has not started there is released, and
  /// each partition flips to its next owner at a raised epoch, fenced on the epoch named. A partition a write holds at
  /// that moment is skipped rather than waited for, so the call may flip part of what it names (#2577); the rest stays
  /// handing over, and the caller asks again later. Nothing for a store that does not own partitions by map.
  /// </summary>
  /// <param name="instanceId">The old owner.</param>
  /// <param name="handovers">The handovers it has finished.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The partitions flipped, which can be fewer than were named.</returns>
  /// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
  /// <docs>fundamentals/work-coordinator/partition-assignment#write-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorNamesTheClaimedEpochTests.cs:TheCoordinator_ListsWhatThisInstanceHandsOver_AndAcknowledgesItAsync</tests>
  Task<IReadOnlyList<int>> AcknowledgeHandoverAsync(
    Guid instanceId, IReadOnlyList<PartitionHandover> handovers, CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<int>>([]);

  /// <summary>
  /// What a leaving instance still owns, and whether another live instance could take it (#2557, graceful leave).
  /// Nothing owned for a store that does not own partitions by map.
  /// </summary>
  /// <param name="instanceId">The leaving instance.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Its partitions owned and the other live candidates.</returns>
  /// <docs>fundamentals/work-coordinator/partition-assignment#graceful-leave</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorNamesTheClaimedEpochTests.cs:TheLeaveStatus_CountsWhatThisInstanceOwns_AndWhoElseCouldTakeItAsync</tests>
  Task<PartitionLeaveStatus> GetLeaveStatusAsync(Guid instanceId, CancellationToken cancellationToken = default)
    => Task.FromResult(default(PartitionLeaveStatus));

  /// <summary>
  /// Extends <c>lease_expiry</c> for the supplied ids in the chosen category that <paramref name="instanceId"/> still
  /// holds, with the stream leases of their streams, and reports the ids it did not renew (#1852).
  /// </summary>
  /// <remarks>
  /// A row is renewed only while the renewing instance holds it. An instance whose lease lapsed, and whose row another
  /// instance then claimed, gets the row back in the result instead of extending the new holder's lease; the caller
  /// stops holding every id returned. A completed row and a row the store no longer has are returned too.
  /// </remarks>
  /// <param name="category">Which category table to update.</param>
  /// <param name="instanceId">The instance renewing, which must be the one holding each row.</param>
  /// <param name="ids">Message / work ids to renew.</param>
  /// <param name="leaseSeconds">New lease duration from now (default 300).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ids whose leases were not renewed because <paramref name="instanceId"/> does not hold them.</returns>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task<IReadOnlyList<Guid>> RenewHeldLeasesAsync(
    WorkCategory category,
    Guid instanceId,
    IReadOnlyList<Guid> ids,
    int leaseSeconds = 300,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement RenewHeldLeasesAsync.");

  /// <summary>
  /// Hands back inbox rows this instance claimed but never dispatched, refunding the attempt the
  /// claim optimistically charged and clearing the lease.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <c>claim_orphaned_inbox</c> charges an attempt on every claim, which must stay: it is the only
  /// fail-safe that survives a process vanishing mid-dispatch, because a dead process reports
  /// nothing. The cost is that a worker claiming more rows than it can dispatch inside the lease
  /// window pays an attempt for every untouched row, every cycle — so a backlog larger than one
  /// worker's throughput burns its own retry budget and dead-letters healthy messages as
  /// <see cref="MessageFailureReason.MaxAttemptsExceeded"/> having never reached a receptor, with no
  /// failure recorded anywhere because none occurred.
  /// </para>
  /// <para>
  /// The resolution is a refund rather than a smaller charge. A worker that ends a cycle still
  /// holding rows it never touched calls this; an UNGRACEFUL exit calls nothing, so its charge
  /// correctly stands. The store cannot distinguish "never dispatched" from "dispatched and died" —
  /// only the worker can, which is why this is an explicit call rather than store-side inference.
  /// </para>
  /// <para>
  /// Idempotent, and scoped to the caller's own claim: releasing a row held by another instance is a
  /// no-op, so a late or duplicated release can neither refund twice nor unlock work another worker
  /// is actively dispatching.
  /// </para>
  /// </remarks>
  /// <param name="instanceId">The instance that holds the claim. Rows held by anyone else are skipped.</param>
  /// <param name="messageIds">Inbox message ids being handed back undispatched.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows actually released.</returns>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxGracefulReleaseSqlTests.cs</tests>
  Task<int> ReleaseUnprocessedInboxAsync(
    Guid instanceId,
    IReadOnlyList<Guid> messageIds,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement ReleaseUnprocessedInboxAsync.");

  /// <summary>
  /// Releases the rows this instance has leased but NOT started in the given streams, and ends the
  /// instance's ownership of those streams, so a sibling may acquire them.
  /// </summary>
  /// <remarks>
  /// <para>
  /// This is the stuck instance's own act, never a sibling's: work is never taken from a heartbeating
  /// instance by anyone else. The claim loop calls it when it has re-offered the same work set for a
  /// sustained streak while its dispatch consumers sit idle, naming only streams whose drain has not
  /// begun. Rows are returned to unassigned with the optimistic attempt refunded (they never reached a
  /// receptor), and the instance's stream ownership is ended so the unowned path opens to siblings.
  /// </para>
  /// <para>
  /// Idempotent and scoped to the caller's own leases: rows held by anyone else are untouched. Stores
  /// that do not implement it throw <see cref="NotImplementedException"/>; the caller treats that as
  /// "leases lapse on their own", which is the previous behavior.
  /// </para>
  /// </remarks>
  /// <param name="instanceId">The instance releasing its own leases.</param>
  /// <param name="inboxStreamIds">Inbox streams whose leased, unstarted rows are released.</param>
  /// <param name="perspectiveStreamIds">Perspective streams whose leased, unstarted rows are released.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many rows of each kind were released.</returns>
  /// <docs>fundamentals/work-coordinator/claim-loop</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BoundedAcquisitionRewriteSqlTests.cs</tests>
  Task<UnstartedLeaseRelease> ReleaseUnstartedLeasesAsync(
    Guid instanceId,
    IReadOnlyList<Guid> inboxStreamIds,
    IReadOnlyList<Guid> perspectiveStreamIds,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement ReleaseUnstartedLeasesAsync.");

  /// <summary>
  /// Reports failures for the supplied category. Increments retry counters and sets
  /// error/failure_reason on the affected rows. Coalesced flush from C# FailureFlushWorker.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="category">Which category these failures belong to.</param>
  /// <param name="failures">Failure records (MessageId/EventWorkId + CompletedStatus + Error + FailureReason).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task ReportFailuresAsync(
    WorkCategory category,
    IReadOnlyList<MessageFailure> failures,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement ReportFailuresAsync.");

  /// <summary>
  /// Atomic transactional bundle for one handler's commit. Marks the inbox completion
  /// AND stores any new outbox/inbox messages emitted by the handler in one transaction.
  /// If any step fails the whole bundle rolls back. Emits pg_notify per category that
  /// received new rows. Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="request">The handler's complete result bundle.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/work-coordinator/handler-commit</docs>
  Task CommitHandlerResultAsync(
    HandlerCommitRequest request,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement CommitHandlerResultAsync.");

  /// <summary>
  /// SAVEPOINT-per-handler batched commit. The throughput multiplier: N handler results
  /// in one round-trip, single fsync at outer commit, with per-handler success/failure
  /// isolation. A failing handler rolls back only its own effects; siblings unaffected.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="requests">Handler bundles to commit.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Per-handler success/failure status, one row per request.</returns>
  /// <docs>fundamentals/work-coordinator/handler-commit</docs>
  Task<IReadOnlyList<HandlerBatchResult>> CommitHandlerBatchAsync(
    IReadOnlyList<HandlerCommitRequest> requests,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement CommitHandlerBatchAsync.");

  /// <summary>
  /// Polls for work to claim. The only function the new ClaimWorker polls.
  /// Empty-call short-circuit drops the legacy ~17 ms idle floor toward ≤ 1 ms.
  /// Returns claimed outbox/inbox/perspective work; the C# layer distributes to channels.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="request">Claim parameters.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>WorkBatch with claimed work; empty if none available.</returns>
  /// <docs>fundamentals/work-coordinator/claim-loop</docs>
  Task<WorkBatch> ClaimWorkAsync(
    ClaimWorkRequest request,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement ClaimWorkAsync.");

  /// <summary>
  /// Composite single-round-trip flusher. Combines outbox completes, perspective completes,
  /// and per-category failures into one call. Single fsync at outer commit.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="request">Composite flush payload.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/work-coordinator/batched-flushers</docs>
  Task FlushCompletionsAsync(
    FlushCompletionsRequest request,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement FlushCompletionsAsync.");

  /// <summary>
  /// PerspectiveSyncAwaiter read-only path. Returns pending vs processed event counts
  /// per (stream, perspective) inquiry.
  /// Phase B of work-pump decomposition.
  /// </summary>
  /// <param name="inquiries">Inquiry list.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/sync</docs>
  Task<IReadOnlyList<SyncInquiryResult>> ResolveSyncInquiriesAsync(
    IReadOnlyList<Perspectives.Sync.SyncInquiry> inquiries,
    CancellationToken cancellationToken = default)
    => throw new NotImplementedException(
      $"{TypeNameFormatter.ForLog(GetType())} does not implement ResolveSyncInquiriesAsync.");

  /// <summary>
  /// Reads the applied-event ledger: whether a perspective has applied an event, named by its id or by its
  /// stream and position in the local event store. A collective event counts as applied for any perspective
  /// once the collective sink has applied it. Read-only.
  /// </summary>
  /// <param name="inquiry">The perspective and the event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// Where the event stands, or <see langword="null"/> when this coordinator cannot read the ledger (the
  /// default), in which case a waiter falls back to the in-process applied signal.
  /// </returns>
  /// <docs>fundamentals/perspectives/perspective-sync#applied-ledger</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Perspectives/Sync/PerspectiveSyncAwaiterAppliedTests.cs:DefaultCoordinatorMember_CannotReadTheLedgerAsync</tests>
  ValueTask<Perspectives.Sync.AppliedEventStatus?> GetAppliedEventStatusAsync(
    Perspectives.Sync.AppliedEventInquiry inquiry,
    CancellationToken cancellationToken = default)
    => ValueTask.FromResult<Perspectives.Sync.AppliedEventStatus?>(null);

  /// <summary>
  /// Gathers expensive statistics (COUNT queries) for observability gauges.
  /// Called periodically (~every 60 ticks), NOT on every tick. Single source of truth
  /// for queue depth metrics that are too expensive for the hot path.
  /// </summary>
  Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Stores inbox messages directly via the <c>store_inbox_messages</c> SQL function.
  /// This lightweight method ONLY inserts messages into wh_inbox with deduplication;
  /// it records no completions or failures and claims nothing.
  /// Event storage and perspective work for inbox events happen when <c>ClaimWorker</c>'s
  /// <c>claim_work</c> call claims the messages (its <c>_emit_event_store_chain_for_inbox</c> step).
  /// </summary>
  /// <param name="messages">Inbox messages to store</param>
  /// <param name="partitionCount">Number of partitions for load balancing. Must match the PartitionCount used by the publisher worker
  /// in this service — otherwise wh_inbox.partition_number and wh_active_streams.partition_number
  /// disagree for the same stream and claim_orphaned_inbox deadlocks.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <docs>messaging/transports/transport-consumer</docs>
  Task StoreInboxMessagesAsync(
    InboxMessage[] messages,
    int partitionCount,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Stores inbox messages exactly as <see cref="StoreInboxMessagesAsync"/> does and additionally
  /// reports the store's durable REDELIVERY OBSERVATIONS — message ids the store had already seen,
  /// with the post-write count (topology arc phase 8.5, poison detection layer 2).
  /// <para>
  /// This is not a second query: the store-side idempotency record is written on every delivery
  /// anyway, so the count comes back as a by-product of work already paid for. It is the only
  /// bound available when the broker's own delivery counter cannot rise — a lock lost to
  /// connection death on a SESSION-enabled entity leaves that counter at 1, which is what makes
  /// MaxDeliveryCount structurally unreachable there.
  /// </para>
  /// Default implementation stores and reports NOTHING, so a coordinator that cannot supply the
  /// count (test fakes, non-Postgres backends) degrades to layer 1 rather than breaking.
  /// </summary>
  /// <param name="messages">Inbox messages to store.</param>
  /// <param name="partitionCount">Partition count; see <see cref="StoreInboxMessagesAsync"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One entry per message the store had already recorded, newest count first written.</returns>
  async Task<IReadOnlyList<InboxRedeliveryObservation>> StoreInboxMessagesWithObservationsAsync(
      InboxMessage[] messages,
      int partitionCount,
      CancellationToken cancellationToken = default) {
    await StoreInboxMessagesAsync(messages, partitionCount, cancellationToken).ConfigureAwait(false);
    return [];
  }

  /// <summary>
  /// Stores inbox messages exactly as <see cref="StoreInboxMessagesAsync"/> does, reads the redelivery observations
  /// when <paramref name="readObservations"/> asks for them (as <see cref="StoreInboxMessagesWithObservationsAsync"/>
  /// does), and reports how many of the stored messages became work <paramref name="instanceId"/> could claim now
  /// (#2958).
  /// </summary>
  /// <remarks>
  /// The transport consumer wakes its claim loop after a delivery only when the delivery made such work. A delivery
  /// settled on receive (no local consumer), made of duplicates, or, with ownership by map, stored in another
  /// instance's partitions makes none: the store rings the partition's owner for a new stream itself, and a claim on
  /// the receiver finds nothing to take. Default implementation: stores as before and reports that it cannot say
  /// (<see cref="InboxStoreReport.WorkForInstance"/> null), which the caller treats as work, so a coordinator that does
  /// not count wakes the claim loop as before.
  /// </remarks>
  /// <param name="messages">Inbox messages to store.</param>
  /// <param name="partitionCount">Partition count; see <see cref="StoreInboxMessagesAsync"/>.</param>
  /// <param name="instanceId">The receiving instance, whose claimable work is counted.</param>
  /// <param name="readObservations">Whether to read the redelivery observations (a poison detector is wired).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The observations, when read, and the work the receiving instance could claim, when known.</returns>
  /// <docs>fundamentals/work-coordinator/claim-loop#what-wakes-the-claim-loop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerWakeTests.cs</tests>
  async Task<InboxStoreReport> StoreInboxMessagesForInstanceAsync(
      InboxMessage[] messages,
      int partitionCount,
      Guid instanceId,
      bool readObservations,
      CancellationToken cancellationToken = default) {
    if (readObservations) {
      return new InboxStoreReport(
        await StoreInboxMessagesWithObservationsAsync(messages, partitionCount, cancellationToken).ConfigureAwait(false), null);
    }
    await StoreInboxMessagesAsync(messages, partitionCount, cancellationToken).ConfigureAwait(false);
    return new InboxStoreReport([], null);
  }

  /// <summary>
  /// Stores new outbox messages directly via the <c>store_outbox_messages</c> SQL function,
  /// which also copies event rows into the event store (<c>_emit_event_store_chain</c>). Used by Dispatcher's
  /// <see cref="IWorkCoordinatorStrategy"/> implementations to insert queued outbox messages
  /// during flush. Default impl throws so non-Postgres backends opt in when ready.
  /// </summary>
  /// <param name="messages">Outbox messages to store.</param>
  /// <param name="partitionCount">Number of partitions for load balancing. Must match the
  /// service's configured <see cref="ClaimWorkerOptions.PartitionCount"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  Task StoreOutboxMessagesAsync(
    OutboxMessage[] messages,
    int partitionCount,
    CancellationToken cancellationToken = default)
    // Default no-op for test fakes. Production coordinators (EFCoreWorkCoordinator,
    // DapperWorkCoordinator) override this with the real INSERT. Tests that don't exercise
    // the store path silently no-op; tests that DO exercise it use a fake that overrides.
    => Task.CompletedTask;

  /// <summary>
  /// Writes outbox messages that were never stored to the dead-letter table, through the
  /// <c>wh_store_outbox_dead_letters</c> SQL function, as <c>wh_outbox</c> dead letters in the shape a stored row's
  /// dead letter takes, so dead-letter recovery stores them through <c>store_outbox_messages</c> (#1871). The same
  /// call records the loss in <c>wh_log</c> with the message ids. A message already stored (its store committed and
  /// only the reply was lost) is skipped rather than dead-lettered a second time.
  /// </summary>
  /// <param name="messages">The messages that were not stored.</param>
  /// <param name="request">Why, how many attempts were made, and who is recording it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the messages are recorded; false from a coordinator with no dead-letter table (the default).</returns>
  /// <docs>extending/internals/outbox-batch-strategy#when-a-flush-fails</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxFlushPoolExhaustionTests.cs</tests>
  Task<bool> StoreOutboxDeadLettersAsync(
    OutboxMessage[] messages,
    OutboxDeadLetterRequest request,
    CancellationToken cancellationToken = default)
    => Task.FromResult(false);

  /// <summary>
  /// The arrival time of the oldest outbox event <paramref name="instanceId"/> holds for its commit-order stamp
  /// (sequence integrity, #2542), read through <c>wh_oldest_sequence_held_outbox</c> from at most
  /// <paramref name="maxRows"/> of the instance's oldest pending rows. Null when it holds none there, and from a
  /// coordinator with no outbox (the default).
  /// </summary>
  /// <param name="instanceId">The instance whose holdings are read.</param>
  /// <param name="maxRows">The most pending rows the reading walks.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/messaging/sequence-integrity#watching-held-messages</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Coordinator_ReadsTheOldestHeldThroughTheFunctionAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSequenceHoldTests.cs</tests>
  Task<DateTimeOffset?> GetOldestSequenceHeldOutboxAsync(
    Guid instanceId,
    int maxRows,
    CancellationToken cancellationToken = default)
    => Task.FromResult<DateTimeOffset?>(null);

  /// <summary>
  /// Writes inbox messages the inbox batcher accepted and never stored to the dead-letter table, through the
  /// <c>wh_store_inbox_dead_letters</c> SQL function, as <c>wh_inbox</c> dead letters in the shape a stored inbox
  /// row's dead letter takes, so dead-letter recovery re-enters them through <c>store_inbox_messages</c> (#1885). The
  /// same call records the loss in <c>wh_log</c> with the message ids. A message already stored (its store committed
  /// and only the reply was lost) is skipped rather than dead-lettered.
  /// </summary>
  /// <param name="messages">The messages that were not stored.</param>
  /// <param name="request">Why, how many attempts were made, and who is recording it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the messages are recorded; false from a coordinator with no dead-letter table (the default).</returns>
  /// <docs>extending/internals/inbox-batch-strategy#when-a-flush-fails</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxFlushDeadLetterTests.cs</tests>
  Task<bool> StoreInboxDeadLettersAsync(
    InboxMessage[] messages,
    InboxDeadLetterRequest request,
    CancellationToken cancellationToken = default)
    => Task.FromResult(false);

  /// <summary>
  /// Evicts streams from <c>wh_active_streams</c> when their pending-work tables are empty,
  /// so the next event for an evicted stream rebinds via the
  /// <c>store_outbox_messages</c> / <c>store_inbox_messages</c> UPSERT path. Called from
  /// completion-flush workers after a batch lands.
  /// </summary>
  /// <remarks>
  /// Default no-op so non-Postgres backends and test fakes don't need to override.
  /// </remarks>
  /// <param name="streamIds">Stream IDs that just had work completed; candidates for eviction.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Count of streams evicted.</returns>
  Task<int> CleanupCompletedStreamsAsync(
    IReadOnlyList<Guid> streamIds,
    CancellationToken cancellationToken = default)
    => Task.FromResult(0);

  /// <summary>
  /// Recomputes <c>partition_number</c> on <c>wh_inbox</c>, <c>wh_outbox</c>, and
  /// <c>wh_active_streams</c> using the supplied <paramref name="partitionCount"/>,
  /// fixing any rows whose stored value disagrees with
  /// <c>compute_partition(stream_id, partition_count)</c>. Idempotent.
  /// </summary>
  /// <remarks>
  /// Called by the database initializer on startup so a service that comes
  /// up under a new (or first-time-correct) <c>PartitionCount</c> immediately self-heals
  /// rows wedged by a partition-mismatch (observed in production). Returns
  /// the number of rows recomputed per table, which the worker logs at WARN if any are
  /// non-zero.
  /// </remarks>
  /// <param name="partitionCount">PartitionCount the service is currently configured to use</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <remarks>
  /// Has a default no-op implementation so test fakes/in-memory coordinators that don't
  /// own a real database don't need to override it. Production Postgres implementations
  /// override with the real recompute, a bounded batch of rows a transaction (<c>wh_recompute_partition_batch</c>).
  /// </remarks>
  Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(
    int partitionCount,
    CancellationToken cancellationToken = default)
    => Task.FromResult(new PartitionRecomputeResult());

  /// <summary>
  /// Reports perspective cursor completion or failure directly (out-of-band).
  /// This lightweight method ONLY updates the perspective cursor without affecting
  /// heartbeats, work claiming, or other coordination operations.
  /// </summary>
  /// <param name="completion">Perspective checkpoint completion to report</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Task representing the async operation</returns>
  /// <remarks>
  /// Use this method for instant perspective reporting strategies where completions
  /// should be persisted immediately without waiting for the next work batch cycle.
  /// This calls the complete_perspective_checkpoint_work SQL function directly.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCompletionStrategyTests.cs:InstantStrategy_ReportCompletionAsync_CallsCoordinatorImmediately_Async</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStrategyTests.cs:PerspectiveWorker_WithInstantStrategy_ReportsImmediately_Async</tests>
  Task ReportPerspectiveCompletionAsync(
    PerspectiveCursorCompletion completion,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Reports perspective cursor failure directly (out-of-band).
  /// This lightweight method ONLY updates the perspective cursor without affecting
  /// heartbeats, work claiming, or other coordination operations.
  /// </summary>
  /// <param name="failure">Perspective checkpoint failure to report</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Task representing the async operation</returns>
  /// <remarks>
  /// Use this method for instant perspective reporting strategies where failures
  /// should be persisted immediately without waiting for the next work batch cycle.
  /// This calls the complete_perspective_checkpoint_work SQL function directly.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCompletionStrategyTests.cs:InstantStrategy_ReportFailureAsync_CallsCoordinatorImmediately_Async</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStrategyTests.cs:PerspectiveWorker_OnFailure_UsesStrategyToReportFailure_Async</tests>
  Task ReportPerspectiveFailureAsync(
    PerspectiveCursorFailure failure,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Gets the current checkpoint for a perspective stream.
  /// Returns the last processed event ID for the perspective, or null if no checkpoint exists.
  /// </summary>
  /// <param name="streamId">Stream ID to query</param>
  /// <param name="perspectiveName">Perspective name to query</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Perspective checkpoint info, or null if no checkpoint exists</returns>
  /// <remarks>
  /// Used by PerspectiveWorker to determine where to start reading events when processing
  /// grouped work items for a stream/perspective pair.
  /// </remarks>
  Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(
    Guid streamId,
    string perspectiveName,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Batch-fetches perspective cursors for multiple streams in a single SQL call.
  /// Used by drain mode to prefetch all cursors before parallel processing starts,
  /// eliminating N individual GetPerspectiveCursorAsync calls during the hot loop.
  /// </summary>
  /// <param name="streamIds">Stream IDs to fetch cursors for</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>List of cursor info for all streams that have checkpoints</returns>
  /// <docs>fundamentals/perspectives/write-modes#batch-formation</docs>
  Task<List<PerspectiveCursorInfo>> GetPerspectiveCursorsBatchAsync(
    Guid[] streamIds,
    CancellationToken cancellationToken = default) => Task.FromResult(new List<PerspectiveCursorInfo>());

  /// <summary>
  /// Whether <see cref="GetPerspectiveCursorsBatchAsync"/> reads the cursors (#2246). Only then does a pair the read left
  /// out have no cursor, so a batch may skip that pair's own cursor read. False (the default) is a coordinator whose
  /// batched read is the interface default, which returns nothing: a batch then reads each pair's cursor itself, since
  /// taking "nothing" for "no cursor" would apply every pair's stream again from its start.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#the-batch</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ReadsCursorsInBatches_WithoutProviderSupport_IsFalseAsync</tests>
  bool ReadsCursorsInBatches => false;

  /// <summary>
  /// Records that PostLifecycle completed for an event.
  /// Used as a durable marker for crash recovery reconciliation.
  /// Idempotent — duplicate event IDs are silently ignored.
  /// </summary>
  /// <param name="eventId">The event ID that completed PostLifecycle.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
  Task RecordLifecycleCompletionAsync(
    Guid eventId,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Whether the event has the completion marker <see cref="RecordLifecycleCompletionAsync"/> writes. The replay asks right
  /// before it runs an event's stages, because the event may have finished since its page was read. A coordinator that
  /// keeps no markers answers false.
  /// </summary>
  /// <param name="eventId">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the event's lifecycle is recorded as completed.</returns>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:IsLifecycleCompleted_IsTrueOnceTheMarkerIsRecordedAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:OrphanedLifecycles_AreFoundUntilTheirCompletionIsRecordedAsync</tests>
  Task<bool> IsLifecycleCompletedAsync(Guid eventId, CancellationToken cancellationToken = default) => Task.FromResult(false);

  /// <summary>
  /// The time on the clock that stamps stored events: the database's, for a coordinator with a database. A window over
  /// stored times starts from it, not from the host's clock.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The current time.</returns>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:DatabaseTime_IsTheDatabasesClockAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:OrphanedLifecycles_AreFoundUntilTheirCompletionIsRecordedAsync</tests>
  Task<DateTimeOffset> GetDatabaseTimeAsync(CancellationToken cancellationToken = default) => Task.FromResult(DateTimeOffset.UtcNow);

  /// <summary>
  /// One page of the events in <paramref name="window"/> that every expected perspective has applied and that have no
  /// lifecycle completion marker, oldest first: what a crash left without its terminal stages.
  /// </summary>
  /// <remarks>
  /// Read page by page from <see cref="OrphanedLifecyclePage.Next"/> until it is null, and every event of the window has been
  /// returned once, whether or not it gained a marker on the way. An event whose stored form cannot be read is logged and
  /// left out of its page, so a page can hold fewer events than asked for, or none, with more pages to come.
  /// </remarks>
  /// <param name="perspectivesPerEventType">Registry map: event type key → expected perspective names.</param>
  /// <param name="window">When the events were stored.</param>
  /// <param name="after">Where the page before this one ended; null for the first page.</param>
  /// <param name="maxOrphans">The most events one page holds, over all types.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The page, and where the next one starts.</returns>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:Pages_ReturnEveryEventOfTheWindowOnce_OldestFirstAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:OrphanedLifecycles_AreFoundUntilTheirCompletionIsRecordedAsync</tests>
  Task<OrphanedLifecyclePage> GetOrphanedLifecycleEventsAsync(
    Dictionary<string, IReadOnlyList<string>> perspectivesPerEventType,
    OrphanedLifecycleWindow window,
    OrphanedLifecyclePosition? after = null,
    int maxOrphans = 100,
    CancellationToken cancellationToken = default) => Task.FromResult(OrphanedLifecyclePage.Empty);

  /// <summary>
  /// How many events stored before a moment every expected perspective has applied and have no lifecycle completion marker.
  /// With no <paramref name="from"/> it counts from the oldest marker held, and nothing when there is no marker: before
  /// that, a finished event cannot be told from an unfinished one.
  /// </summary>
  /// <param name="perspectivesPerEventType">Registry map: event type key → expected perspective names.</param>
  /// <param name="from">The first moment to count from, or null for the oldest marker held.</param>
  /// <param name="before">The first moment not to count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of events.</returns>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:Count_IsOfTheUnfinishedEventsInTheSpanAloneAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:Count_WithNoStart_BeginsAtTheOldestMarkerAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperLifecycleAndCatalogTests.cs:OrphanedLifecycles_AreFoundUntilTheirCompletionIsRecordedAsync</tests>
  Task<long> CountOrphanedLifecycleEventsAsync(
    Dictionary<string, IReadOnlyList<string>> perspectivesPerEventType,
    DateTimeOffset? from,
    DateTimeOffset before,
    CancellationToken cancellationToken = default) => Task.FromResult(0L);

  /// <summary>
  /// Deletes lifecycle completion markers older than the specified retention period.
  /// Called periodically to keep the table small.
  /// </summary>
  /// <param name="retentionPeriod">How long to keep completion markers.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of entries deleted.</returns>
  /// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
  Task<int> CleanupLifecycleCompletionsAsync(
    TimeSpan retentionPeriod,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// Gets all perspective cursors that have the RewindRequired flag set.
  /// Used by startup scan to identify streams needing rewind repair.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>List of cursors requiring rewind.</returns>
  /// <docs>fundamentals/perspectives/rewind#startup-scan</docs>
  Task<IReadOnlyList<RewindCursorInfo>> GetCursorsRequiringRewindAsync(
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RewindCursorInfo>>([]);

  /// <summary>
  /// Queues the work that carries a rewind flag no queued work carries (#2811). A rewind runs from a drain pair, and a pair
  /// forms only from a queued row, so a cursor flagged RewindRequired on a settled stream (an operator's or a maintenance
  /// declaration) was never rewound. For at most <paramref name="maxCursors"/> flagged cursors with no pending row, not
  /// carried within <paramref name="retryAfter"/>, the rewind is declared again from the cursor's own trigger the way
  /// every writer declares one: the trigger floored to an event that can be replayed, the snapshots from it dropped, the
  /// replay frontier cleared and the trigger queued. A flag with nothing replayable is cleared. Cursors another
  /// transaction holds are skipped, so two instances never carry the same one.
  /// </summary>
  /// <param name="maxCursors">The most cursors one call carries; zero or less carries none.</param>
  /// <param name="retryAfter">How long a carried flag waits before it is carried again, should its row go without a rewind.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many flags were carried and how many were cleared.</returns>
  /// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:CarryFlaggedRewindsAsync_DefaultImplementation_CarriesNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs</tests>
  Task<FlaggedRewindCarry> CarryFlaggedRewindsAsync(
    int maxCursors, TimeSpan retryAfter, CancellationToken cancellationToken = default) => Task.FromResult(default(FlaggedRewindCarry));

  /// <summary>
  /// Finishes a flagged rewind whose replay found nothing to apply (#3464): in one transaction, clears the cursor's rewind
  /// flag and completes the queued rows the rewind ran for. The row and the cursor's position are left as they are.
  /// </summary>
  /// <remarks>
  /// Nothing is written, and false is returned, when the store holds something for the perspective after all: the cursor's
  /// generation moved on (a writer asked for a rewind again while the replay ran), or an event at or after the trigger or a
  /// queued row has a body and is of a type the perspective's association rows name. That is an event stored while the
  /// replay ran, or, during a rolling deploy, one a newer instance reads and this one does not. The flag and the rows then
  /// stay for the next lease.
  /// </remarks>
  /// <param name="rewind">The rewind, and the rows it ran for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the flag was cleared and the rows completed; false when nothing was written.</returns>
  /// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:SettleEmptyRewindAsync_DefaultImplementation_SettlesNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs</tests>
  Task<bool> SettleEmptyRewindAsync(EmptyRewind rewind, CancellationToken cancellationToken = default) => Task.FromResult(false);

  /// <summary>
  /// Finishes a flagged rewind that was refused because the history it needs is gone (#3478): in one transaction, clears
  /// the cursor's rewind flag and completes the queued rows the rewind ran for. The row and the cursor's position are left
  /// as they are.
  /// </summary>
  /// <remarks>
  /// Unlike <see cref="SettleEmptyRewindAsync"/>, what else the stream holds does not matter: a refused rewind did not read
  /// it, and no later one can. A queued row, other than the dropped event's, that a newer instance reads during a rolling
  /// deploy stays queued for it. Nothing is written, and false is returned, when a writer asked for a rewind again meanwhile:
  /// the cursor's generation moved on, or it is flagged from another event.
  /// </remarks>
  /// <param name="rewind">The refused rewind, and the rows it ran for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the flag was cleared and the rows completed; false when nothing was written.</returns>
  /// <docs>fundamentals/perspectives/rewind#a-refused-rewind</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:SettleRefusedRewindAsync_DefaultImplementation_SettlesNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs</tests>
  Task<bool> SettleRefusedRewindAsync(RefusedRewind rewind, CancellationToken cancellationToken = default) => Task.FromResult(false);

  /// <summary>
  /// Reclassifies a formerly-Sourced event type to Ephemeral across its stored history: stamps
  /// <c>EventFlags.Ephemeral</c> on the historical rows and offloads their inline bodies to
  /// <c>wh_event_body</c>, so the tier-1 reaper then reaps them consumption-gated. Pass the type's FULL
  /// name set (current CLR type name + former names) so a renamed type's history is matched under every
  /// name it was stored as. Streams that would become mixed (the type plus a Sourced event of another
  /// type) are skipped and reported, preserving the homogeneous-stream invariant. Deliberate,
  /// developer-invoked — never run implicitly. No-op on engines without the ephemeral body offload.
  /// </summary>
  /// <param name="eventTypeNames">The logical type's name set (current + former).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Counts of events reclassified, streams reclassified, and streams skipped as mixed.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task<EphemeralReclassificationResult> ReclassifyEventsEphemeralAsync(
    IReadOnlyList<string> eventTypeNames,
    CancellationToken cancellationToken = default) => Task.FromResult(EphemeralReclassificationResult.Empty);

  /// <summary>
  /// Counts stored Sourced (not-yet-ephemeral) events for the given type name set. Used by the startup
  /// reconciler to DETECT historical drift — a type made <c>[Ephemeral]</c> that still has pre-existing
  /// Sourced events the reaper cannot see. Read-only; returns 0 on engines without the offload.
  /// </summary>
  /// <param name="eventTypeNames">The logical type's name set (current + former).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of stored Sourced events across those names.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task<long> CountSourcedEventsForTypesAsync(
    IReadOnlyList<string> eventTypeNames,
    CancellationToken cancellationToken = default) => Task.FromResult(0L);

  /// <summary>
  /// Loads every stored type-definition fingerprint (a pre-register snapshot the reconciler diffs the
  /// code's current definitions against). Empty on engines without the fingerprint tables.
  /// </summary>
  /// <docs>fundamentals/events/type-definition-fingerprint</docs>
  Task<IReadOnlyList<TypeDefinitionInfo>> GetTypeDefinitionsAsync(
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TypeDefinitionInfo>>([]);

  /// <summary>
  /// Registers a type's current definition (content hashes) — idempotent by hash. Reports whether it was
  /// newly inserted plus the type's previous definition id, so the reconciler can record a lineage edge.
  /// No-op sentinel on engines without the fingerprint tables.
  /// </summary>
  /// <param name="eventTypeName">The type's (current) CLR name.</param>
  /// <param name="settingsHashHex">Lowercase-hex settings hash from the catalog entry.</param>
  /// <param name="schemaHashHex">Lowercase-hex schema hash from the catalog entry.</param>
  /// <param name="schemaVersion">Developer-declared schema version (0 until [SchemaVersion] exists).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/events/type-definition-fingerprint</docs>
  Task<TypeDefinitionRegistration> RegisterTypeDefinitionAsync(
    string eventTypeName,
    string settingsHashHex,
    string schemaHashHex,
    int schemaVersion,
    CancellationToken cancellationToken = default) => Task.FromResult(TypeDefinitionRegistration.None);

  /// <summary>
  /// Records a lineage edge between two definitions (how one superseded another + the migration that
  /// bridges them). No-op on engines without the fingerprint tables.
  /// </summary>
  /// <docs>fundamentals/events/type-definition-fingerprint</docs>
  Task RecordDefinitionLineageAsync(
    int fromDefinitionId,
    int toDefinitionId,
    DefinitionRelationship relationship,
    string? migrationRef,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Returns the subset of <paramref name="streamIds"/> that are <strong>StateBased</strong> — streams holding
  /// at least one event flagged <c>EventFlags.Ephemeral</c> OR <c>EventFlags.Compacted</c> (see
  /// <see cref="EventFlagsExtensions.IsStateBased"/>). The rebuild/rewind guards use this to refuse them: a
  /// StateBased stream's current state, not its event log, is the source of truth (ephemeral bodies are reaped;
  /// a compacted stream replays only to its <c>Compacted</c> origin), so replaying it from events would corrupt
  /// the projection. Empty on engines without the flags. (Was <c>GetEphemeralStreamIdsAsync</c>; widened when
  /// <c>Compacted</c> — permanent StateBased — joined ephemeral under the StateBased base.)
  /// </summary>
  /// <param name="streamIds">Candidate stream ids to classify.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ids among <paramref name="streamIds"/> that are StateBased.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(
    IReadOnlyList<Guid> streamIds,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyCollection<Guid>>([]);

  /// <summary>
  /// <see cref="GetStateBasedStreamIdsAsync(IReadOnlyList{Guid}, CancellationToken)"/> for a rebuild that may pass over
  /// some ephemeral types: an event of one of <paramref name="ignoredEphemeralTypes"/> does not make its stream
  /// state-based (a compaction origin always does). The rebuild passes the ephemeral side of each pair allowed to share a
  /// stream (<see cref="Perspectives.MixedStreamAllowance"/>) that the rebuilt read model does not apply, so a read model
  /// applying only the Sourced type rebuilds a mixed stream from its Sourced events (#2255). The default ignores
  /// nothing: an engine that does not implement it refuses every stream holding an ephemeral event, as before.
  /// </summary>
  /// <param name="streamIds">Candidate stream ids to classify.</param>
  /// <param name="ignoredEphemeralTypes">Ephemeral event types, as stored, that do not count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ids among <paramref name="streamIds"/> that are StateBased.</returns>
  /// <docs>fundamentals/events/ephemeral-events#allowing-mixed-streams</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedStreamAllowanceSqlTests.cs:StateBased_IgnoringTheAllowedEphemeralType_LeavesTheMixedStreamRebuildableAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:MixedStreamDefaults_IgnoreNothing_AndSyncNothingAsync</tests>
  Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(
    IReadOnlyList<Guid> streamIds,
    IReadOnlyList<string> ignoredEphemeralTypes,
    CancellationToken cancellationToken = default) => GetStateBasedStreamIdsAsync(streamIds, cancellationToken);

  /// <summary>
  /// Replaces the (ephemeral type, Sourced type) pairs allowed to share a stream with <paramref name="pairs"/> (#2255):
  /// the store's mixed-stream refusal (WHIZ133) lets either kind of an allowed pair join a stream holding the other.
  /// Called once at startup by the type-definition reconciler, from the registered read models
  /// (<see cref="Perspectives.MixedStreamAllowance"/>); an empty list allows nothing. No-op on engines without the
  /// refusal.
  /// </summary>
  /// <param name="pairs">The allowed pairs, under every stored name of each type.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/events/ephemeral-events#allowing-mixed-streams</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedStreamAllowanceSqlTests.cs:Sync_ReplacesThePairs_AndAnEmptyListClearsThemAsync</tests>
  Task SyncMixedStreamAllowancesAsync(
    IReadOnlyList<Perspectives.MixedStreamPair> pairs,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Replaces the per-type rewind-grace overrides (from <c>[Ephemeral(RewindGraceSeconds = …)]</c>): upserts
  /// the declared set and prunes any override no longer declared. Called once at startup by the reconciler.
  /// The reaper resolves <c>COALESCE(type grace, global default)</c> per event. No-op on engines without the
  /// grace table.
  /// </summary>
  /// <param name="graceOverrides">Types that declare a per-type grace (seconds); empty clears all overrides.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task SyncEphemeralTypeGraceAsync(
    IReadOnlyList<EphemeralTypeGrace> graceOverrides,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Carries each perspective's row-retention declaration into the perspective registry, so the
  /// reaper resolves enrollment and windows from SQL rather than needing them threaded in per cycle.
  /// Called once at startup. No-op on engines without the registry columns.
  /// </summary>
  /// <param name="declarations">Every perspective's declaration; drives enrolment and un-enrolment.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  Task SyncPerspectiveRetentionAsync(
    IReadOnlyList<PerspectiveRetentionDeclaration> declarations,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Finds the <c>(stream, perspective)</c> pairs the maintenance cycle must snapshot BEFORE it reaps: an
  /// ephemeral body that is consumed and aged past its grace window, whose consuming perspective has NO
  /// snapshot at/past the event's <c>commit_sequence</c>. Snapshotting these (via the runner's bootstrap
  /// hook) is what makes the reaper's coverage gate safe on low-volume / idle streams that never hit an
  /// event-count snapshot threshold. Empty on engines without the ephemeral body offload.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Distinct pairs (with the perspective cursor's last event id to snapshot at).</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task<IReadOnlyList<EphemeralSnapshotTarget>> GetEphemeralPairsNeedingSnapshotAsync(
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<EphemeralSnapshotTarget>>([]);

  /// <summary>
  /// Stream-integrity R1: selects persisted events from THIS service's event store for re-delivery
  /// to the wire, in original stored form, ordered by <c>(stream_id, version)</c> so per-stream
  /// bundles replay in append order. All <see cref="RedeliveryRequest"/> filters are conjunctive.
  /// The selection itself excludes at-most-once schedule occurrences (their delivery guarantee
  /// forbids re-delivery) and reaped ephemeral events (the body join — an absent body cannot be
  /// re-delivered). Default: empty (engines without an event store cannot re-deliver).
  /// </summary>
  /// <param name="request">Selection criteria and cap.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Selected events, capped at <see cref="RedeliveryRequest.MaxEvents"/>.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SelectRedeliveryEventsTests.cs</tests>
  Task<IReadOnlyList<RedeliveryEvent>> SelectRedeliveryEventsAsync(
    RedeliveryRequest request,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RedeliveryEvent>>([]);

  /// <summary>
  /// Stream-integrity Phase B: atomically advances this origin's checkpoint watermark to the
  /// highest STAMPED commit sequence and returns the per-(tenant, type) emission counts inside the
  /// advanced window — the payload of one <see cref="IntegrityCheckpoint"/>. Multi-instance safe:
  /// the watermark advance is an optimistic compare-and-swap, so exactly one instance wins each
  /// window (the others get null and skip the cycle). The FIRST call baselines (returns an empty
  /// window at the current watermark) so history is never counted retroactively. The baseline also
  /// takes a history floor: events written before it that the stamper sequences only afterwards
  /// (history left unstamped by an upgrade) land above the baseline but are left out of every
  /// window, since they were delivered under no sequence; the digests verify them instead. At-most-once
  /// schedule occurrences, checkpoints themselves and the <see cref="Whizbang.Core.SystemEvents.DigestExemptTypes"/>
  /// audit records are excluded from the counts. Default: null
  /// (engines without commit-sequence stamping cannot checkpoint).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The advanced window, or null when unsupported / lost the advance race.</returns>
  /// <docs>resilience/stream-integrity#checkpoint-history-floor</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointAdvanceTests.cs</tests>
  Task<IntegrityCheckpointWindow?> AdvanceIntegrityCheckpointAsync(
    CancellationToken cancellationToken = default) => Task.FromResult<IntegrityCheckpointWindow?>(null);

  /// <summary>
  /// Stream-integrity Phase B, consumer side: counts the events THIS service has persisted from
  /// the given origin inside an origin commit-sequence window, per (tenant, type) — the local half
  /// of a checkpoint comparison. Keys on the origin identity every received event already persists
  /// (<c>origin_service_id</c> + <c>origin_commit_sequence</c>). The
  /// <see cref="Whizbang.Core.SystemEvents.DigestExemptTypes"/> audit records are excluded, matching the origin's
  /// half. Default: empty (engines without origin stamping cannot verify).
  /// </summary>
  /// <param name="originServiceId">The origin whose window is being verified.</param>
  /// <param name="fromCommitSequence">Exclusive window floor.</param>
  /// <param name="toCommitSequence">Inclusive window watermark.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Per-(tenant, type) receipt counts inside the window.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointAdvanceTests.cs</tests>
  Task<IReadOnlyList<CheckpointBucket>> CountReceivedFromOriginAsync(
    Guid originServiceId,
    long fromCommitSequence,
    long toCommitSequence,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CheckpointBucket>>([]);

  /// <summary>
  /// Stream-integrity Phase S: the consumed-type registry — when each event type joined this
  /// service's consumed set, and its backfill status. Default: empty (engines without the
  /// registry table cannot track expansions).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Every registered consumed type with its backfill status.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumedTypeRegistryTests.cs</tests>
  Task<IReadOnlyList<ConsumedTypeRegistration>> GetConsumedTypeRegistrationsAsync(
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ConsumedTypeRegistration>>([]);

  /// <summary>
  /// Stream-integrity Phase S: registers newly-consumed event types. First boot registers the
  /// whole catalog as <see cref="ConsumedTypeBackfillStatus.Baseline"/> (nothing existed to miss);
  /// later boots register additions as <see cref="ConsumedTypeBackfillStatus.Pending"/>
  /// (an expansion — history exists this service never received). Idempotent and multi-instance
  /// safe (<c>ON CONFLICT DO NOTHING</c> — the first instance to boot wins each row). Default: no-op.
  /// </summary>
  /// <param name="eventTypes">Stored event type names to register.</param>
  /// <param name="asBaseline">True = first-boot registration (no backfill); false = expansion (Pending).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumedTypeRegistryTests.cs</tests>
  Task RegisterConsumedTypesAsync(
    IReadOnlyList<string> eventTypes,
    bool asBaseline,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Stream-integrity Phase S: marks pending expansions as
  /// <see cref="ConsumedTypeBackfillStatus.Requested"/> after the broadcast re-delivery request is
  /// sent. Only Pending rows transition (Baseline/Requested rows are untouched). Default: no-op.
  /// </summary>
  /// <param name="eventTypes">The requested types.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumedTypeRegistryTests.cs</tests>
  Task MarkConsumedTypeBackfillRequestedAsync(
    IReadOnlyList<string> eventTypes,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// #2092: queues paced backfills, one per (owner, event type). Idempotent and multi-instance safe: a pair already
  /// queued, running or ended keeps its row. Default: no-op (engines without the backfill table do not backfill).
  /// </summary>
  /// <param name="seeds">The pairs to queue.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SubscriptionBackfillStoreTests.cs</tests>
  Task EnqueueSubscriptionBackfillsAsync(
    IReadOnlyList<SubscriptionBackfillSeed> seeds,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>#2092: every paced backfill, running and ended. Default: empty.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The backfills' durable progress.</returns>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SubscriptionBackfillStoreTests.cs</tests>
  Task<IReadOnlyList<SubscriptionBackfillCursor>> GetSubscriptionBackfillsAsync(
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SubscriptionBackfillCursor>>([]);

  /// <summary>
  /// #2092: records that window <paramref name="window"/> of a running backfill was requested and awaits its answer
  /// until <paramref name="answerDueBy"/>. Requesting the same window again counts one more attempt; a new window starts
  /// its attempts at one. Default: no-op.
  /// </summary>
  /// <param name="backfillId">The backfill.</param>
  /// <param name="window">The window requested.</param>
  /// <param name="now">The request time.</param>
  /// <param name="answerDueBy">When the window stops waiting for its answer.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SubscriptionBackfillStoreTests.cs</tests>
  Task MarkSubscriptionBackfillWindowRequestedAsync(
    Guid backfillId,
    long window,
    DateTimeOffset now,
    DateTimeOffset answerDueBy,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// #2092: takes back a window request whose send failed. A window is recorded as requested before it is sent, so an
  /// owner that answers before the send returns finds it awaiting that answer; when the send then fails, the request
  /// never left and this puts the backfill back as <paramref name="requestedFrom"/> was, costing no attempt, so a later
  /// tick asks the window again. Applies only while the request recorded from that state is still the latest and still
  /// awaits its answer: an answer that landed meanwhile, or a later request, stands. Default: no-op.
  /// </summary>
  /// <param name="requestedFrom">The backfill as read when the window was requested, before it was recorded.</param>
  /// <param name="window">The window recorded as requested.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SubscriptionBackfillStoreTests.cs</tests>
  Task WithdrawSubscriptionBackfillWindowRequestAsync(
    SubscriptionBackfillCursor requestedFrom,
    long window,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// #2092: applies a window's answer to its running backfill: the position moves to where the window stopped, the
  /// events count, and an answer with nothing more ends the backfill as complete. Applies only to the window awaiting
  /// its answer, so a late or duplicate answer changes nothing. Default: null.
  /// </summary>
  /// <param name="answer">The origin's answer.</param>
  /// <param name="now">The time the answer is applied.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The backfill's progress after the answer, or null when the answer applied to nothing.</returns>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SubscriptionBackfillStoreTests.cs</tests>
  Task<SubscriptionBackfillCursor?> RecordSubscriptionBackfillAnswerAsync(
    BackfillWindowAnswer answer,
    DateTimeOffset now,
    CancellationToken cancellationToken = default) => Task.FromResult<SubscriptionBackfillCursor?>(null);

  /// <summary>#2092: ends a running backfill with <paramref name="outcome"/>. Default: no-op.</summary>
  /// <param name="backfillId">The backfill.</param>
  /// <param name="outcome">How it ended.</param>
  /// <param name="now">The time it ended.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SubscriptionBackfillStoreTests.cs</tests>
  Task EndSubscriptionBackfillAsync(
    Guid backfillId,
    SubscriptionBackfillOutcome outcome,
    DateTimeOffset now,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// #2092: the highest stamped commit sequence among this store's events of <paramref name="eventTypes"/>, live or
  /// archived (#2977), which a windowed backfill answer carries so the requester can estimate what remains. Default: null
  /// (unknown).
  /// </summary>
  /// <param name="eventTypes">Stored event type names.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The head, or null when the store holds none or cannot say.</returns>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SelectRedeliveryEventsTests.cs:HeadCommitSequence_IsTheHighestStampedSequenceOfTheTypesAsync</tests>
  Task<long?> GetRedeliveryHeadCommitSequenceAsync(
    IReadOnlyList<string> eventTypes,
    CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

  /// <summary>
  /// Stream-integrity Phase A: computes the order-independent identity digests of this store's
  /// events per (tenant, type, stream). <paramref name="originServiceId"/> null = OWN emissions
  /// (locally-originated rows — what this service publishes as an origin); a value = events
  /// RECEIVED from that origin (the consumer's half of a manifest comparison). Ephemeral events
  /// (mode-excluded from the deep audit) and at-most-once occurrences are excluded, matching
  /// Phase B's counts. The computation is bounded to events older than
  /// <paramref name="settleWindow"/> so in-flight deliveries never read as divergence.
  /// Default: empty (engines without the store cannot audit).
  /// </summary>
  /// <param name="originServiceId">Null = own emissions; a value = received from that origin.</param>
  /// <param name="eventTypes">Optional type filter (the consumer restricts to subscribed types).</param>
  /// <param name="settleWindow">Only events older than this are folded (default 1 hour).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Digest rows ordered by (tenant, type, stream).</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs</tests>
  Task<IReadOnlyList<StreamDigest>> ComputeStreamDigestsAsync(
    Guid? originServiceId,
    IReadOnlyList<string>? eventTypes,
    TimeSpan settleWindow,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<StreamDigest>>([]);

  /// <summary>
  /// Stream-integrity Phase A: the TYPE-level recompute — the same fold as
  /// <see cref="ComputeStreamDigestsAsync"/> rolled up per (tenant, type), with the roll-up done
  /// AT THE STORE. A types-level answer materialized per-stream first holds one row per stream in
  /// memory (a large store's first full audit has memory-killed consumers doing exactly that);
  /// rolled up at the store, the result is bounded by #types × #tenants. The XOR of a type's
  /// stream buckets equals folding every event of the type, because the buckets partition them.
  /// Default: delegates to the per-stream compute + C# roll-up (providers without a set-based
  /// store keep the old behavior).
  /// </summary>
  /// <param name="originServiceId">Null = own emissions; a value = received from that origin.</param>
  /// <param name="eventTypes">Optional type filter (the consumer restricts to subscribed types).</param>
  /// <param name="settleWindow">Only events older than this are folded (default 1 hour).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Type-level digest rows (StreamId = <see cref="Guid.Empty"/>), ordered by (tenant, type).</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs</tests>
  async Task<IReadOnlyList<StreamDigest>> ComputeTypeDigestsAsync(
    Guid? originServiceId,
    IReadOnlyList<string>? eventTypes,
    TimeSpan settleWindow,
    CancellationToken cancellationToken = default) =>
    IntegrityDigestMath.RollUpToTypes(
      await ComputeStreamDigestsAsync(originServiceId, eventTypes, settleWindow, cancellationToken).ConfigureAwait(false));

  /// <summary>
  /// Stream-integrity Phase L: finds LOCAL coverage gaps, streams holding settled, non-ephemeral,
  /// stamped events that a registered perspective (message association) should fold, where that
  /// perspective has NO cursor on the stream and the events have no pending work items (typically:
  /// the perspective was born after the history). An event without a commit sequence is never a gap:
  /// the stamp fence holds it back from every perspective until the stamper reaches it. Repair is a
  /// LOCAL rebuild. Default: empty.
  /// </summary>
  /// <param name="settleWindow">Only events older than this count (in-flight work is not a gap).</param>
  /// <param name="maxGaps">Hard bound on returned gaps — the report cap belongs in the query
  /// (fetching thousands of rows to report a hundred is the same flood one layer down).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Distinct (stream, perspective) gaps with their settled event counts, at most
  /// <paramref name="maxGaps"/> rows.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs</tests>
  Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
    TimeSpan settleWindow,
    int maxGaps,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PerspectiveCoverageGap>>([]);

  /// <summary>
  /// <see cref="GetPerspectiveCoverageGapsAsync(TimeSpan, int, CancellationToken)"/> resumed after a gap an earlier call
  /// returned (#2719): the walk starts at the first (stream, perspective) pair ordered after <paramref name="after"/>, so
  /// an audit whose report cap fills on the same leading gaps every cycle moves on through the store instead of naming
  /// them forever. Null starts from the beginning. The default ignores <paramref name="after"/> and asks from the start.
  /// </summary>
  /// <param name="settleWindow">Only events older than this count (in-flight work is not a gap).</param>
  /// <param name="maxGaps">Hard bound on returned gaps.</param>
  /// <param name="after">The last gap of the previous page (its stream and perspective), or null to start over.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Distinct (stream, perspective) gaps after <paramref name="after"/>, ordered by stream then perspective, at
  /// most <paramref name="maxGaps"/> rows.</returns>
  /// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs:CoverageGaps_ResumeAfterTheLastGapOfThePreviousPage_AndCoverEveryGapOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetPerspectiveCoverageGapsAsync_ResumedWithoutProviderSupport_AsksFromTheStartAsync</tests>
  Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
    TimeSpan settleWindow,
    int maxGaps,
    PerspectiveCoverageGap? after,
    CancellationToken cancellationToken = default) => GetPerspectiveCoverageGapsAsync(settleWindow, maxGaps, cancellationToken);

  /// <summary>
  /// <see cref="GetPerspectiveCoverageGapsAsync(TimeSpan, int, PerspectiveCoverageGap?, CancellationToken)"/> with the
  /// streams one query of the walk may visit (#3087). The walk still covers the store up to the report cap, but in queries
  /// of at most <paramref name="maxStreamsPerQuery"/> streams each, the next starting after the last stream the previous one
  /// visited, so no single statement's work grows with the store. The default ignores the bound and asks the unbounded
  /// overload.
  /// </summary>
  /// <param name="settleWindow">Only events older than this count (in-flight work is not a gap).</param>
  /// <param name="maxGaps">Hard bound on returned gaps.</param>
  /// <param name="after">The last gap of the previous page (its stream and perspective), or null to start over.</param>
  /// <param name="maxStreamsPerQuery">The streams one query of the walk visits; values below one are read as one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Distinct (stream, perspective) gaps after <paramref name="after"/>, ordered by stream then perspective, at
  /// most <paramref name="maxGaps"/> rows.</returns>
  /// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageGapWalkPageTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetPerspectiveCoverageGapsAsync_PagedWithoutProviderSupport_AsksTheResumedQueryAsync</tests>
  Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
    TimeSpan settleWindow,
    int maxGaps,
    PerspectiveCoverageGap? after,
    int maxStreamsPerQuery,
    CancellationToken cancellationToken = default) => GetPerspectiveCoverageGapsAsync(settleWindow, maxGaps, after, cancellationToken);

  /// <summary>
  /// Runs one statement of the coverage walk (#3349): the gaps of the streams it read to their end, and where the next
  /// statement starts. It reads at most <see cref="CoverageWalkLimits.EventsPerQuery"/> events of at most
  /// <see cref="CoverageWalkLimits.StreamsPerQuery"/> streams, and answers "refused" without reading any when the service
  /// already runs <see cref="CoverageWalkLimits.MaxConcurrent"/> of them. Walk through <see cref="Workers.PerspectiveCoverageWalk"/>,
  /// which runs the statements in turn and waits when one is refused. The default has no statements of its own: it asks the
  /// whole walk from <see cref="GetPerspectiveCoverageGapsAsync(TimeSpan, int, PerspectiveCoverageGap?, int, CancellationToken)"/>
  /// and answers it as the last page.
  /// </summary>
  /// <param name="query">The statement to run.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the statement found and where the next one starts.</returns>
  /// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageWalkBoundedWorkTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ReadCoverageWalkPageAsync_WithoutProviderSupport_AnswersTheWholeWalkAsItsLastPageAsync</tests>
  async Task<CoverageWalkPage> ReadCoverageWalkPageAsync(CoverageWalkQuery query, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(query);
    return new CoverageWalkPage(await GetPerspectiveCoverageGapsAsync(query.SettleWindow, query.MaxGaps, query.After,
      query.Limits.StreamsPerQuery, cancellationToken).ConfigureAwait(false), Next: null);
  }

  /// <summary>
  /// Claims the current integrity-audit cycle for the calling instance — the same
  /// first-instance-wins discipline the schema initializer (advisory lock) and the deep-prune
  /// watermark (settings CAS) already apply to their one-per-service work. True: this instance
  /// won and runs the cycle. False: a sibling instance ran one within <paramref name="claimWindow"/>
  /// — skip; the audit is per-SERVICE work, and every replica re-running the full-store digest
  /// recompute multiplies fleet-wide load for identical results. Default: always true
  /// (single-instance providers and engines without a settings store keep today's behavior).
  /// </summary>
  /// <param name="claimWindow">How recently a sibling's claim suppresses this one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerTests.cs</tests>
  Task<bool> TryClaimIntegrityAuditCycleAsync(
    TimeSpan claimWindow,
    CancellationToken cancellationToken = default) => Task.FromResult(true);

  /// <summary>
  /// Claims the startup type-definition reconciliation for the calling instance — the same
  /// first-instance-wins discipline as <see cref="TryClaimIntegrityAuditCycleAsync"/>. True: this
  /// instance won and performs the walk. False: a sibling already reconciled within
  /// <paramref name="claimWindow"/> — skip entirely.
  /// <para>
  /// The walk is idempotent, so every instance running it was never incorrect — merely N times the
  /// cost for one instance's worth of result. At fleet scale that is the expensive part: a catalog
  /// walk plus a register round-trip per message type, from every replica of every service, all at
  /// once during a deploy. Measured taking a shared server from 29% CPU / 62 connections to 99% /
  /// 272, which killed pods on their liveness probes and restarted the same work.
  /// </para>
  /// Default: always true (single-instance providers and engines without a settings store keep
  /// today's behavior).
  /// </summary>
  /// <param name="claimWindow">How recently a sibling's claim suppresses this one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDefinitionReconcilerTests.cs:Reconcile_SecondInstanceInTheWindow_SkipsTheWholeWalkAsync</tests>
  Task<bool> TryClaimTypeDefinitionReconcileAsync(
    TimeSpan claimWindow,
    CancellationToken cancellationToken = default) => Task.FromResult(true);

  /// <summary>
  /// Records a transport body-offload claim in the ledger: the database's only record of an
  /// offloaded blob once the message completes (the claim envelope rides <c>wh_outbox</c>/
  /// <c>wh_inbox</c>, and those rows are deleted on completion). Written by the offload hook at
  /// upload time; consumed by the passive expiry sweep, which is a query over this ledger instead
  /// of a container listing. Idempotent — at-least-once dispatch may replay the upload path.
  /// Default no-op: providers without a durable ledger fall back to store-side lifecycle rules.
  /// </summary>
  /// <param name="storageKey">The provider-minted storage key from the upload's claim ticket.</param>
  /// <param name="providerName">The keyed <c>IMessageBodyStore</c> registration that holds the blob.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/offloads/message-body-store</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OffloadClaimLedgerSqlTests.cs</tests>
  Task RecordOffloadClaimAsync(
    string storageKey,
    string providerName,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// The offload-claim ledger entries older than <paramref name="olderThan"/> — the passive
  /// sweep's work list. Age is evaluated against <c>uploaded_at</c> (DB clock) at query time, so a
  /// changed expiry window is retroactive over every existing blob by construction; nothing is
  /// stamped per blob. Default empty: no ledger, nothing to sweep.
  /// </summary>
  /// <param name="olderThan">The expiry window (<c>MessageBodyOffloadOptions.PassiveExpiry</c>).</param>
  /// <param name="batchSize">Upper bound per call; the sweep drains across cycles.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OffloadClaimLedgerSqlTests.cs</tests>
  Task<IReadOnlyList<OffloadClaimRecord>> GetExpiredOffloadClaimsAsync(
    TimeSpan olderThan,
    int batchSize,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<OffloadClaimRecord>>([]);

  /// <summary>
  /// Removes ledger rows whose blobs were successfully deleted (a missing blob counts —
  /// <c>IMessageBodyStore.DeleteAsync</c> is idempotent on not-found). The sweep passes ONLY the
  /// successes: a failed delete keeps its row and is retried next sweep, so the ledger row
  /// outlives the blob, never the reverse. Default no-op.
  /// </summary>
  /// <param name="storageKeys">Keys whose blob deletion succeeded.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OffloadClaimLedgerSqlTests.cs</tests>
  Task RemoveOffloadClaimsAsync(
    IReadOnlyCollection<string> storageKeys,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Claims one passive offload sweep for the calling instance — the same first-instance-wins
  /// CAS-watermark discipline as <see cref="TryClaimIntegrityAuditCycleAsync"/>, so N replicas do
  /// not issue N delete storms against the same container. Default true: a coordinator without
  /// the watermark substrate is single-instance by assumption and just runs.
  /// </summary>
  /// <param name="claimWindow">Minimum interval between sweeps service-wide.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OffloadClaimLedgerSqlTests.cs</tests>
  Task<bool> TryClaimOffloadSweepAsync(
    TimeSpan claimWindow,
    CancellationToken cancellationToken = default) => Task.FromResult(true);

  /// <summary>
  /// The pre-destruction seam's COLLECT phase for perspective rows: the retention sweeps' DELETE
  /// predicates as a SELECT, with row payloads, limited to the given perspective model type names —
  /// exactly the set the next sweep would destroy (holds excluded, acknowledgement gate honored on
  /// the expiry side, cap overflow included regardless). Default: empty (no seam substrate).
  /// </summary>
  /// <param name="clrTypeNames">The guarded perspective models' CLR type names.</param>
  /// <param name="perTableLimit">Bound per perspective table per cycle.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/pre-destruction-holds#guards</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task<IReadOnlyList<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>> GetPerspectiveRowsAboutToReapAsync(
    IReadOnlyCollection<string> clrTypeNames,
    int perTableLimit = 500,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>>([]);

  /// <summary>
  /// Postpones destruction of the given perspective rows until <paramref name="holdUntil"/> —
  /// a guard's Defer/Cancel made durable. Idempotent upsert; <see cref="DateTimeOffset.MaxValue"/>
  /// maps to keep-forever. Default: no-op.
  /// </summary>
  /// <param name="rows">The rows to hold.</param>
  /// <param name="holdUntil">When the hold lapses and the row is re-offered.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/pre-destruction-holds#decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task HoldPerspectiveRowDestructionAsync(
    IReadOnlyCollection<Whizbang.Core.Lifecycle.PerspectiveRowRef> rows,
    DateTimeOffset holdUntil,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Releases any holds on the given rows — a guard's Proceed after an earlier Defer. Default: no-op.
  /// </summary>
  /// <param name="rows">The rows to release.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/pre-destruction-holds#decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task ReleasePerspectiveRowHoldsAsync(
    IReadOnlyCollection<Whizbang.Core.Lifecycle.PerspectiveRowRef> rows,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Records a guard failure for the given rows and applies the destruction retry ladder: under
  /// the retry cap the rows are held for the backoff and re-offered; past it the configured
  /// <see cref="Whizbang.Core.Lifecycle.OnDestroyFailure"/> policy decides (forced delete or keep).
  /// Returns the batch's highest failure count. Default: <see cref="int.MaxValue"/> (no ladder
  /// substrate ⇒ the caller treats the batch as exhausted).
  /// </summary>
  /// <param name="rows">The rows the failing guard was offered.</param>
  /// <param name="retryBackoff">Delay before the batch is re-offered.</param>
  /// <param name="maxRetries">Retry cap before the failure policy applies.</param>
  /// <param name="onDestroyFailure">The policy applied past the cap.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/pre-destruction-holds#failures</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task<int> RecordPerspectiveRowDestructionFailureAsync(
    IReadOnlyCollection<Whizbang.Core.Lifecycle.PerspectiveRowRef> rows,
    TimeSpan retryBackoff,
    int maxRetries,
    Whizbang.Core.Lifecycle.OnDestroyFailure onDestroyFailure,
    CancellationToken cancellationToken = default) => Task.FromResult(int.MaxValue);

  /// <summary>
  /// Runs the enrolled-perspective expiry sweep (the [RowTtl]/max-age ladder), batched. This is
  /// the sweep's production invocation — the SQL alone has no caller. Default: unsupported no-op.
  /// </summary>
  /// <param name="batchSize">Rows deleted per perspective per cycle.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#how-rows-are-evicted</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task<PerspectiveRowReapResult> ReapEnrolledPerspectiveRowsAsync(
    int batchSize = 5000,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(new PerspectiveRowReapResult(0, "unsupported"));

  /// <summary>
  /// Runs the per-scope cap sweep ([RowCap] overflow eviction). Heavier than the expiry sweep
  /// (window function), intended for a slower, fleet-claimed cadence. Default: unsupported no-op.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#how-rows-are-evicted</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task<PerspectiveRowReapResult> ReapPerspectiveRowCapsAsync(
    int batchSize = 5000,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(new PerspectiveRowReapResult(0, "unsupported"));

  /// <summary>
  /// Claims one cap sweep for the calling instance — the same first-instance-wins CAS-watermark
  /// discipline as <see cref="TryClaimOffloadSweepAsync"/>. Default true.
  /// </summary>
  /// <param name="claimWindow">Minimum interval between cap sweeps service-wide.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#how-rows-are-evicted</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task<bool> TryClaimRowCapSweepAsync(
    TimeSpan claimWindow,
    CancellationToken cancellationToken = default) => Task.FromResult(true);

  /// <summary>
  /// Acknowledges retention enforcement for an enrolled perspective — the adoption gate's missing
  /// C# half. Until acknowledged, the expiry sweep reports what it would remove (see
  /// <see cref="CountPerspectiveRetentionBacklogAsync"/>) and removes nothing. Default: no-op.
  /// </summary>
  /// <param name="clrTypeName">The perspective model's CLR type name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#adoption-is-automatic</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task AcknowledgeRetentionEnforcementAsync(
    string clrTypeName,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Counts what retention enforcement WOULD remove for an enrolled perspective, without removing
  /// it — the number an operator reads before acknowledging. Default: 0.
  /// </summary>
  /// <param name="clrTypeName">The perspective model's CLR type name.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#adoption-is-automatic</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
  Task<long> CountPerspectiveRetentionBacklogAsync(
    string clrTypeName,
    CancellationToken cancellationToken = default) => Task.FromResult(0L);

  /// <summary>
  /// Adopts retention for every enrolled perspective that has not been acknowledged yet: reads the
  /// backlog its window would remove, opens the adoption gate (the acknowledgment
  /// <see cref="AcknowledgeRetentionEnforcementAsync"/> sets by hand), and reports one row per
  /// perspective so the adoption is visible. The maintenance worker calls this immediately before
  /// the enrolled reap when
  /// <see cref="Whizbang.Core.Configuration.PerspectiveRowRetentionOptions.AutoAcknowledge"/> is on,
  /// so a declared window is draining within one maintenance interval of the deploy. Idempotent: an
  /// acknowledged perspective produces no row. Default: nothing adopted.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetentionAutoAdoptionTests.cs</tests>
  Task<IReadOnlyList<PerspectiveRetentionAdoption>> AdoptEnrolledPerspectiveRetentionAsync(
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<PerspectiveRetentionAdoption>>([]);

  /// <summary>
  /// Atomically claims a batch of journaled origin evictions (what the row sweeps destroyed) for
  /// group-cascade processing — DELETE ... RETURNING, so N replicas never double-cascade.
  /// Default: empty.
  /// </summary>
  /// <param name="limit">Maximum journal entries claimed this cycle.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#stream-groups</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task<IReadOnlyList<Whizbang.Core.Lifecycle.PerspectiveRowRef>> DrainRowEvictionJournalAsync(
    int limit = 1000,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Whizbang.Core.Lifecycle.PerspectiveRowRef>>([]);

  /// <summary>
  /// Re-queues origin evictions whose cascade was deferred (a guard held a cascaded row), so the
  /// next cycle recomputes the closure and re-offers. Idempotent. Default: no-op.
  /// </summary>
  /// <param name="rows">The origin (table, row) pairs to re-journal.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/pre-destruction-holds#cascades</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task RequeueRowEvictionsAsync(
    IReadOnlyCollection<Whizbang.Core.Lifecycle.PerspectiveRowRef> rows,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// The (CLR type name, table name) pairs for the given perspective models, from the registry.
  /// The cascade uses it to map journal entries to group members and back. Default: empty.
  /// </summary>
  /// <param name="clrTypeNames">The perspective models to resolve.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#stream-groups</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task<IReadOnlyList<PerspectiveTableName>> GetPerspectiveTableNamesAsync(
    IReadOnlyCollection<string> clrTypeNames,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<PerspectiveTableName>>([]);

  /// <summary>
  /// Loads specific perspective rows as destruction targets (reason <c>cascade</c>) so a guard can
  /// be offered cascaded rows with their payloads, exactly like sweep-selected ones. Default: empty.
  /// </summary>
  /// <param name="clrTypeName">The perspective model's CLR type name.</param>
  /// <param name="tableName">The perspective's physical table.</param>
  /// <param name="rowIds">The rows to load.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/pre-destruction-holds#cascades</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task<IReadOnlyList<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>> GetPerspectiveRowsByIdsAsync(
    string clrTypeName,
    string tableName,
    IReadOnlyCollection<Guid> rowIds,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Whizbang.Core.Lifecycle.PerspectiveRowDestructionTarget>>([]);

  /// <summary>
  /// Executes one member table's share of the group cascade: hold-aware DELETE of the given rows
  /// (a guard's Defer survives it). Returns the count destroyed. Default: 0.
  /// </summary>
  /// <param name="tableName">The member perspective's physical table.</param>
  /// <param name="rowIds">The rows the closure marked for eviction.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#stream-groups</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task<int> CascadeDeletePerspectiveRowsAsync(
    string tableName,
    IReadOnlyCollection<Guid> rowIds,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// Folds the given streams' apply paths (version-ordered event-type sequences, run-length
  /// collapsed) into the persisted signature counts — call exactly once per stream, immediately
  /// before destroying its pointers. The stream dies; its shape survives. Default: 0.
  /// </summary>
  /// <param name="streamIds">The streams about to lose their pointers.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>operations/observability/apply-stacks#folding</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ApplyPathFoldSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamPrefixTruncatorFoldOrderTests.cs:Truncate_FoldsTheApplyPath_BeforeTheTruncateAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:FoldStreamApplyPaths_FoldsAStreamOnce_AndAnEmptySetIsNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateDriverParityTests.cs</tests>
  Task<int> FoldStreamApplyPathsAsync(
    IReadOnlyCollection<Guid> streamIds,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// Folds SETTLED streams — idle past the window, not yet folded — into the persisted apply-path
  /// signatures. Non-destructive and bounded; the watermark makes it fold-exactly-once by
  /// mechanism. Default: 0.
  /// </summary>
  /// <param name="idleWindow">How long a stream must be idle to count as settled.</param>
  /// <param name="limit">Streams folded per invocation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>operations/observability/apply-stacks#folding</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ApplyPathFoldSqlTests.cs</tests>
  Task<int> FoldSettledApplyPathsAsync(
    TimeSpan idleWindow,
    int limit = 1000,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// Claims one settled-fold sweep for the calling instance — the same first-instance-wins
  /// CAS-watermark discipline as <see cref="TryClaimRowCapSweepAsync"/>. Default true.
  /// </summary>
  /// <param name="claimWindow">Minimum interval between settled folds service-wide.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>operations/observability/apply-stacks#folding</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ApplyPathFoldSqlTests.cs</tests>
  Task<bool> TryClaimSettledFoldSweepAsync(
    TimeSpan claimWindow,
    CancellationToken cancellationToken = default) => Task.FromResult(true);

  /// <summary>
  /// The staged rebuild's presence reconcile: deletes the follower table's rows whose id is absent
  /// from EVERY announcer table (the conservative all-absent rule — announcer live tables
  /// materialize past eviction decisions the journal can no longer re-fire). Hold-aware. Returns
  /// the count removed. Default: 0.
  /// </summary>
  /// <param name="followerTable">The rebuilt follower perspective's physical table.</param>
  /// <param name="announcerTables">Its groups' announcer tables.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#stream-groups</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task<int> ReconcileFollowerPresenceAsync(
    string followerTable,
    IReadOnlyCollection<string> announcerTables,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// The presence reconcile scoped to the streams a rebuild just replayed: only their rows can have been resurrected,
  /// so only they are checked. A rebuild of one stream reconciling the whole follower table made a run over many
  /// streams cost streams times rows. Null scopes to the whole table. Default: the unscoped reconcile.
  /// </summary>
  /// <param name="followerTable">The rebuilt follower perspective's physical table.</param>
  /// <param name="announcerTables">Its groups' announcer tables.</param>
  /// <param name="streamIds">The streams rebuilt, or null for the whole table.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/row-retention#stream-groups</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
  Task<int> ReconcileFollowerPresenceAsync(
    string followerTable,
    IReadOnlyCollection<string> announcerTables,
    IReadOnlyCollection<Guid>? streamIds,
    CancellationToken cancellationToken = default) => ReconcileFollowerPresenceAsync(followerTable, announcerTables, cancellationToken);

  /// <summary>
  /// Stream-integrity Phase B: the DISTINCT event types this service has ever emitted into its own
  /// audited lane (the own-emissions digest rows). The checkpoint publisher fans its heartbeat out
  /// to these types' topics — the topics this origin's consumers already subscribe to — so a quiet
  /// period (no new emissions in the window) still heartbeats every historically-covered topic.
  /// Default: empty (engines without the digest table publish through the dispatcher fallback).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Distinct stored event-type names from the own-emissions digest lane.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs</tests>
  Task<IReadOnlyList<string>> GetOwnAuditedEventTypesAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<string>>([]);

  /// <summary>
  /// Stream-integrity A1c: reads the incrementally-maintained per-(tenant, type, stream) digests
  /// from <c>wh_stream_digests</c> — O(buckets) instead of a store-wide recompute. Same origin
  /// semantics as <see cref="ComputeStreamDigestsAsync"/> (null = own emissions; a value = events
  /// received from that origin). Rows carry <see cref="StreamDigest.UpdatedAt"/> so compare-time
  /// settle-skipping replaces the recompute's created-at settle filter. Default: empty (engines
  /// without the digest table cannot serve table-driven audits — callers fall back to recompute).
  /// </summary>
  /// <param name="originServiceId">Null = own emissions; a value = received from that origin.</param>
  /// <param name="eventTypes">Optional type filter.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Digest rows ordered by (tenant, type, stream), with bucket update times.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs</tests>
  Task<IReadOnlyList<StreamDigest>> GetStreamDigestsAsync(
    Guid? originServiceId,
    IReadOnlyList<string>? eventTypes,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<StreamDigest>>([]);

  /// <summary>
  /// Stream-integrity A1c: per-(tenant, type) digest roll-ups from <c>wh_stream_digests</c> —
  /// XOR of the type's stream buckets (valid because they partition the type's events) with
  /// summed counts and the newest bucket update time. The wire unit of the hierarchical audit:
  /// O(types) instead of O(streams) per exchange; mismatched types drill down to stream level.
  /// Rows carry <see cref="StreamDigest.StreamId"/> = <see cref="Guid.Empty"/>. Default: empty.
  /// </summary>
  /// <param name="originServiceId">Null = own emissions; a value = received from that origin.</param>
  /// <param name="eventTypes">Optional type filter.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Type-level roll-ups ordered by (tenant, type).</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs</tests>
  Task<IReadOnlyList<StreamDigest>> GetTypeDigestsAsync(
    Guid? originServiceId,
    IReadOnlyList<string>? eventTypes,
    CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<StreamDigest>>([]);

  /// <summary>
  /// Stream-integrity A1c: the trust-but-verify sweep — reconciles the incrementally-maintained
  /// digest table against a full recompute and HEALS it: drifted buckets updated in place,
  /// phantom buckets removed, missing buckets added. Only settled state participates (buckets
  /// updated inside <paramref name="settleWindow"/> and events created inside it are ignored) so
  /// in-flight folds never read as drift. Non-zero drift means an unaccounted write path touched
  /// audited rows — the caller alarms. Default: zeros (nothing to verify).
  /// </summary>
  /// <param name="settleWindow">Buckets/events younger than this are ignored.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Checked/healed bucket counts.</returns>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.cs</tests>
  Task<DigestVerificationResult> VerifyDigestTableAsync(
    TimeSpan settleWindow,
    CancellationToken cancellationToken = default) => Task.FromResult(new DigestVerificationResult {
      BucketsChecked = 0,
      DriftUpdated = 0,
      DriftRemoved = 0,
      DriftAdded = 0,
    });

  /// <summary>
  /// #2361: one slice of the full-history compare's heal. Takes the next <see cref="FullHistoryCompareRequest.MaxPerRun"/>
  /// streams in key order after the cursor the last slice stored (the streams the lifecycle ledger records and the
  /// streams the digest table holds, so a phantom bucket is in a slice too), heals those last written within
  /// <see cref="FullHistoryCompareRequest.Lookback"/> (and those the ledger cannot date) as
  /// <see cref="VerifyDigestTableAsync"/> heals the whole store, and stores where it stopped. A slice that reaches the end
  /// completes the pass, and the next slice starts again from the first stream. Default: zeros, a pass with nothing in it.
  /// </summary>
  /// <param name="request">The settle window, the lookback and the streams per slice.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Checked/healed bucket counts, the streams taken, and whether the pass completed.</returns>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.Slices.cs</tests>
  Task<DigestVerificationResult> VerifyDigestTableSliceAsync(
    FullHistoryCompareRequest request,
    CancellationToken cancellationToken = default) => Task.FromResult(new DigestVerificationResult {
      BucketsChecked = 0,
      DriftUpdated = 0,
      DriftRemoved = 0,
      DriftAdded = 0,
      PassCompleted = true,
    });

  /// <summary>
  /// #2361: where the full-history compare's ask to <paramref name="originServiceId"/> starts: the first sequence of the
  /// oldest epoch of that origin's lane sealed within <paramref name="lookback"/>, never above
  /// <paramref name="seal"/> (so the answer can still advance the seal). With no epoch sealed within the lookback it is
  /// the seal itself. Default: zero, the whole history.
  /// </summary>
  /// <param name="originServiceId">The origin asked.</param>
  /// <param name="lookback">How far back, by seal time, the ask reaches.</param>
  /// <param name="epochWidth">Sequence positions per epoch.</param>
  /// <param name="seal">The origin's current seal.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The sequence the ask starts from.</returns>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTableSqlTests.Slices.cs:TheAsksStart_IsTheOldestEpochSealedWithinTheLookback_NeverAboveTheSealAsync</tests>
  Task<long> GetFullHistoryCompareStartAsync(
    Guid originServiceId, TimeSpan lookback, long epochWidth, long seal,
    CancellationToken cancellationToken = default) => Task.FromResult(0L);
  /// <summary>
  /// Tables whose heap is disproportionate to their live rows, re-measured at call time.
  /// </summary>
  /// <remarks>
  /// Space a table holds but cannot use costs on every read — index heap-fetches pull emptier
  /// pages and the buffer cache holds fewer useful rows. Churn is the usual cause: autovacuum
  /// reclaims deleted rows to the free space map for reuse but never returns them to the OS, so
  /// the file stays large. A dropped column is the other, and autovacuum can never reclaim that
  /// at all. Only a table rewrite recovers either.
  /// </remarks>
  Task<IReadOnlyList<TableRewriteCandidate>> GetTablesNeedingRewriteAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<TableRewriteCandidate>>([]);

  /// <summary>
  /// The rewrite queue at a glance (#2319): how many tables are queued, the bloat threshold the scan compares with, and
  /// how many tables the post-rewrite floor held back.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The status; by default an empty queue at the default threshold, since a backend without a queue has none.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#online-rewrite</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs:TheCoordinator_ReadsTheQueueStatusAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTableMaintenanceTests.cs:TheQueueStatus_IsReadAsOnEfCoreAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetTableRewriteQueueStatusAsync_WithoutProviderSupport_IsAnEmptyQueueAsync</tests>
  Task<TableRewriteQueueStatus> GetTableRewriteQueueStatusAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult(new TableRewriteQueueStatus(0, Whizbang.Core.Workers.TableRewriteSettings.DEFAULT_BLOAT_THRESHOLD, 0));

  /// <summary>
  /// A framework table's whole size on disk (<c>pg_total_relation_size</c>: heap, TOAST and indexes), which the rewrite
  /// meters read before and after a rewrite for the bytes it returned (#2319).
  /// </summary>
  /// <param name="tableName">A framework table offered by <see cref="GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The bytes, or null when the table is not there or the backend does not measure it (the default).</returns>
  /// <docs>operations/observability/metrics#table-rewrites</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs:TheCoordinator_ReadsATablesTotalBytesAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTableMaintenanceTests.cs:TheQueueStatus_IsReadAsOnEfCoreAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetTableTotalBytesAsync_WithoutProviderSupport_MeasuresNothingAsync</tests>
  Task<long?> GetTableTotalBytesAsync(string tableName, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// Rewrites a table to reclaim unusable space, returning the ratio afterwards so the caller can
  /// confirm it worked. Takes an ACCESS EXCLUSIVE lock for the duration.
  /// </summary>
  /// <remarks>The <see cref="Whizbang.Core.Workers.VacuumFullTableRewriter"/> strategy's rewrite.</remarks>
  Task<double?> RewriteTableAsync(string tableName, CancellationToken cancellationToken = default) =>
    Task.FromResult<double?>(null);

  /// <summary>
  /// Rewrites a table as <see cref="RewriteTableAsync"/> does, and says as well how many dead rows the rewrite could not
  /// remove yet because an older transaction was still open (#3368).
  /// </summary>
  /// <remarks>Default: <see cref="RewriteTableAsync"/>, reporting no such rows.</remarks>
  /// <param name="tableName">A framework table offered by <see cref="GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The re-measured ratio, null when nothing was rewritten, and the dead rows left in the table.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#rewrite-held-by-an-older-transaction</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTableMaintenanceTests.cs:RewriteTable_ReportsTheDeadRowsAnOlderTransactionHoldsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:RewriteTableWithResultAsync_WithoutProviderSupport_WrapsTheRatioAsync</tests>
  async Task<TableRewriteResult> RewriteTableWithResultAsync(string tableName, CancellationToken cancellationToken = default) =>
    new(await RewriteTableAsync(tableName, cancellationToken).ConfigureAwait(false), 0);

  /// <summary>
  /// Rewrites a table with a program outside the process (the pg_repack client), returning the ratio afterwards so the
  /// caller can confirm it worked. The coordinator checks the table name, chooses the connection (the
  /// schema-initialization one, which owns the table, when configured; otherwise the application's, and only for a
  /// table its role owns), hands <paramref name="rewrite"/> the qualified table and that connection as libpq
  /// environment variables, then analyzes and re-measures the table.
  /// </summary>
  /// <param name="tableName">A framework table offered by <see cref="GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="rewrite">Runs the program; true when it rewrote the table.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// The re-measured bloat ratio, or null when nothing was rewritten: the program reported failure, the role does not
  /// own the table, or the coordinator cannot hand out a connection (the default).
  /// </returns>
  /// <remarks>The <see cref="Whizbang.Core.Workers.PgRepackTableRewriter"/> strategy's rewrite.</remarks>
  /// <docs>operations/infrastructure/storage-maintenance#pg-repack</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ExternalTableRewriteTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PgRepackTests.cs</tests>
  Task<double?> RewriteTableWithAsync(
      string tableName, Func<TableRewriteTarget, CancellationToken, Task<bool>> rewrite, CancellationToken cancellationToken = default) =>
    Task.FromResult<double?>(null);

  /// <summary>
  /// Rewrites a table online through pg_squeeze (<c>squeeze.squeeze_table</c>), which copies it while it stays readable
  /// and writable and takes an exclusive lock only for the final swap, then returns the ratio afterwards so the caller
  /// can confirm it worked.
  /// </summary>
  /// <remarks>
  /// The <see cref="Whizbang.Core.Workers.PgSqueezeTableRewriter"/> strategy's rewrite. The prerequisites pg_squeeze has
  /// (the extension, logical WAL, a free replication slot, an identity index, a role allowed to create a replication
  /// slot and owning the table) are checked first, and an unmet one is logged and returns null rather than calling it.
  /// Default: nothing is rewritten (null).
  /// </remarks>
  /// <param name="tableName">A framework table offered by <see cref="GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The re-measured bloat ratio, or null when nothing was rewritten.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#online-rewrite</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OnlineTableRewriteSqlTests.cs</tests>
  Task<double?> SqueezeTableAsync(string tableName, CancellationToken cancellationToken = default) =>
    Task.FromResult<double?>(null);

  /// <summary>
  /// Rewrites a table through pg_squeeze as <see cref="SqueezeTableAsync(string, CancellationToken)"/> does, waiting at most
  /// <paramref name="lockTimeouts"/> for the locks it needs itself (#3442).
  /// </summary>
  /// <remarks>
  /// pg_squeeze leaves blank index entries for rows that rely on a column default PostgreSQL never wrote into them. A table
  /// with such a column is made safe first, which takes a brief exclusive lock once per table; when that lock is not had in
  /// time nothing is squeezed and the table waits for a later cycle. Its indexes are read afterwards; one with blank
  /// entries is rebuilt, and the table is not squeezed again. Default: the squeeze without the timeouts.
  /// </remarks>
  /// <param name="tableName">A framework table offered by <see cref="GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="lockTimeouts">The longest the squeeze waits for each kind of lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The re-measured bloat ratio, or null when nothing was rewritten or the rewrite left a damaged index.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperUnwrittenDefaultIndexTests.cs</tests>
  Task<double?> SqueezeTableAsync(string tableName, SqueezeLockTimeouts lockTimeouts, CancellationToken cancellationToken = default) =>
    SqueezeTableAsync(tableName, cancellationToken);

  /// <summary>
  /// Measures one table's bloat ratio by <paramref name="method"/>, on the same scale as the estimate
  /// <see cref="GetTablesNeedingRewriteAsync"/> reports.
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="Whizbang.Core.Observability.BloatMeasurementMethod.Estimate"/> reads the catalog only.
  /// <see cref="Whizbang.Core.Observability.BloatMeasurementMethod.Approx"/> runs <c>pgstattuple_approx</c>, which reads
  /// the visibility map and scans only the pages that are not all-visible; the caller asks for it only while the
  /// pgstattuple capability is Ready. <see cref="Whizbang.Core.Observability.BloatMeasurementMethod.Exact"/> is never run
  /// by the library and is refused.
  /// </para>
  /// <para>Default: nothing is measured (null).</para>
  /// </remarks>
  /// <param name="tableName">A framework table offered by <see cref="GetTablesNeedingRewriteAsync"/>.</param>
  /// <param name="method">How to measure it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ratio, or null when the table has no rows to measure against or the backend does not measure.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs</tests>
  Task<double?> MeasureTableBloatAsync(
      string tableName, Whizbang.Core.Observability.BloatMeasurementMethod method, CancellationToken cancellationToken = default) =>
    Task.FromResult<double?>(null);

  /// <summary>
  /// Records that a table owes a rewrite, as <see cref="RequestTableRewriteAsync"/> does, together with the measurement
  /// that confirmed it and the estimate it confirmed, so the queue orders by the measured ratio and a reader can tell
  /// how it was obtained.
  /// </summary>
  /// <param name="tableName">The table.</param>
  /// <param name="measurement">The measured ratio and its method.</param>
  /// <param name="estimatedRatio">The estimate the measurement confirmed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the request is recorded.</returns>
  /// <remarks>Default: the request is recorded without its measurement.</remarks>
  /// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs</tests>
  Task RequestMeasuredTableRewriteAsync(
      string tableName, Whizbang.Core.Observability.BloatMeasurement measurement, double estimatedRatio,
      CancellationToken cancellationToken = default) =>
    RequestTableRewriteAsync(tableName, cancellationToken);

  /// <summary>
  /// Clears a table's recorded rewrite request, as <see cref="ClearTableRewriteRequestAsync"/> does, and records in the
  /// rewrite history which strategy carried it out, why the table was owed it, and its ratio before and after (#2301).
  /// Call only once the rewrite ran and the table was measured again: a rewrite that brought no gain ends its request too,
  /// and the ratio recorded here is the floor that holds the table back until it regrows (#3368). Not for a rewrite that an
  /// older open transaction kept from removing dead rows (<see cref="TableRewriteResult.UnremovableDeadRows"/>).
  /// </summary>
  /// <param name="outcome">The rewrite that carried out the request.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the request is cleared and the rewrite recorded.</returns>
  /// <remarks>Default: the request is cleared and nothing is recorded.</remarks>
  /// <docs>operations/infrastructure/storage-maintenance#rewrite-history</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FillFactorDecreaseRewriteTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs</tests>
  Task CompleteTableRewriteAsync(TableRewriteOutcome outcome, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(outcome);
    return ClearTableRewriteRequestAsync(outcome.TableName, cancellationToken);
  }

  /// <summary>Clears a table's recorded rewrite request. Call only once the rewrite ran.</summary>
  Task ClearTableRewriteRequestAsync(string tableName, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// Records that a table owes a rewrite, exactly as a migration does. The runtime maintenance
  /// cycle calls this when it detects bloat instead of taking an ACCESS EXCLUSIVE lock
  /// mid-traffic — the post-ready <c>Rewrite</c> startup step performs the recorded rewrites in
  /// the window they should always have had. Idempotent per table.
  /// </summary>
  Task RequestTableRewriteAsync(string tableName, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// Runs <c>VACUUM ANALYZE</c> on the work tables (outbox, inbox, perspective events, message
  /// deduplication), on a connection with the table owner's rights: the schema-initialization
  /// connection when one is configured, otherwise the coordinator's own connection for a table its role
  /// owns. A table it cannot vacuum is reported with the reason rather than vacuumed, because Postgres
  /// skips a non-owner's <c>VACUUM</c> with only a warning and the call would otherwise read as done.
  /// Default: nothing to vacuum.
  /// </summary>
  /// <remarks>
  /// Called by the maintainer duty's holder when it acquires the duty (#1351), never by every instance
  /// as it starts.
  /// </remarks>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One outcome per work table.</returns>
  /// <docs>operations/startup/capabilities-and-duties#vacuum-on-acquiring-the-maintainer-duty</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkTableVacuumTests.cs</tests>
  Task<IReadOnlyList<WorkTableVacuum>> VacuumWorkTablesAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<WorkTableVacuum>>([]);

  /// <summary>
  /// <see cref="VacuumWorkTablesAsync(CancellationToken)"/>, leaving alone a table the database records as vacuumed
  /// (manually or by autovacuum, from any instance) within <paramref name="skipTablesVacuumedWithin"/>: it comes back
  /// with <see cref="WorkTableVacuum.RecentlyVacuumed"/> set (#2140). Default: the vacuum without a window.
  /// </summary>
  /// <param name="skipTablesVacuumedWithin">How recent a vacuum makes another unnecessary; zero vacuums every table.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One outcome per work table.</returns>
  /// <docs>operations/startup/capabilities-and-duties#vacuum-on-acquiring-the-maintainer-duty</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkTableVacuumTests.cs:ATableVacuumedWithinTheWindow_IsLeftAlone_AndReportedAsRecentAsync</tests>
  Task<IReadOnlyList<WorkTableVacuum>> VacuumWorkTablesAsync(TimeSpan skipTablesVacuumedWithin, CancellationToken cancellationToken = default) =>
    VacuumWorkTablesAsync(cancellationToken);

  /// <summary>
  /// Every B-tree index on the queue tables that churn to empty, with its size and the size the catalog estimates it
  /// should have (#1746). The maintenance cycle's <see cref="Whizbang.Core.Workers.QueueIndexReindexStep"/> rebuilds the
  /// most bloated one and drops what an interrupted rebuild left behind.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One entry per index; empty when the backend does not survey its indexes (the default).</returns>
  /// <docs>operations/infrastructure/storage-maintenance#queue-index-rebuild</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
  Task<IReadOnlyList<QueueIndexBloat>> GetQueueIndexBloatAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<QueueIndexBloat>>([]);

  /// <summary>
  /// Drops an invalid index on a queue table with <c>DROP INDEX CONCURRENTLY</c>: what an interrupted
  /// <c>REINDEX CONCURRENTLY</c> leaves behind. A valid index, or one on any other table, is refused.
  /// </summary>
  /// <param name="indexName">An index <see cref="GetQueueIndexBloatAsync"/> reported as a leftover.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when it was dropped; false when it was not (the coordinator logs why), or by default.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#queue-index-leftovers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
  Task<bool> DropInvalidQueueIndexAsync(string indexName, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// Drops an invalid index on a queue table as <see cref="DropInvalidQueueIndexAsync(string, CancellationToken)"/> does,
  /// waiting at most <paramref name="lockTimeout"/> for each lock the drop needs (#2611). A drop that times out throws, and
  /// the leftover is dropped on a later cycle. Default: the drop without a bound.
  /// </summary>
  /// <param name="indexName">An index <see cref="GetQueueIndexBloatAsync"/> reported as a leftover.</param>
  /// <param name="lockTimeout">The longest the drop waits for any one lock (<c>lock_timeout</c>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when it was dropped; false when it was not (the coordinator logs why), or by default.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#a-rebuild-never-waits-for-hours</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
  Task<bool> DropInvalidQueueIndexAsync(string indexName, TimeSpan lockTimeout, CancellationToken cancellationToken = default) =>
    DropInvalidQueueIndexAsync(indexName, cancellationToken);

  /// <summary>
  /// Rebuilds a valid index on a queue table with <c>REINDEX INDEX CONCURRENTLY</c>, which cannot run inside a
  /// transaction and so runs on a connection of its own, and returns the index's size afterwards.
  /// </summary>
  /// <param name="indexName">An index <see cref="GetQueueIndexBloatAsync"/> reported.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The index's size in bytes after the rebuild; null when nothing was rebuilt (the coordinator logs why), or by default.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#queue-index-rebuild</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
  Task<long?> ReindexQueueIndexAsync(string indexName, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// Rebuilds a valid index on a queue table as <see cref="ReindexQueueIndexAsync(string, CancellationToken)"/> does,
  /// waiting at most <paramref name="lockTimeout"/> for each lock the rebuild needs, the waits for older transactions
  /// included (#2611). A rebuild that times out gives up and names the sessions it waited on, rather than holding its
  /// lock on the table while an old transaction stays open.
  /// </summary>
  /// <param name="indexName">An index <see cref="GetQueueIndexBloatAsync"/> reported.</param>
  /// <param name="lockTimeout">The longest the rebuild waits for any one lock (<c>lock_timeout</c>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the rebuild did. Default: the unbounded rebuild's size, never given up.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#a-rebuild-never-waits-for-hours</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
  async Task<QueueIndexRebuild> RebuildQueueIndexAsync(
      string indexName, TimeSpan lockTimeout, CancellationToken cancellationToken = default) =>
    new(await ReindexQueueIndexAsync(indexName, cancellationToken).ConfigureAwait(false));

  /// <summary>
  /// The indexes on framework tables a table rewrite left with blank entries, and those it may have where reading them
  /// cannot tell (#3442), the damaged ones first. An index is read once after each rewrite.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One entry per index owed a repair; empty when the backend has none (the default).</returns>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperUnwrittenDefaultIndexTests.cs</tests>
  Task<IReadOnlyList<DamagedIndex>> GetDamagedIndexesAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<DamagedIndex>>([]);

  /// <summary>
  /// Rebuilds a damaged index with <c>REINDEX CONCURRENTLY</c>, unless two rows still hold one of its keys (#3442).
  /// </summary>
  /// <param name="index">An index <see cref="GetDamagedIndexesAsync"/> reported.</param>
  /// <param name="lockTimeout">The longest the rebuild waits for any one lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the rebuild did; no size when nothing was rebuilt, or by default.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
  Task<QueueIndexRebuild> RebuildDamagedIndexAsync(DamagedIndex index, TimeSpan lockTimeout, CancellationToken cancellationToken = default) =>
    Task.FromResult(new QueueIndexRebuild(null));

  /// <summary>The streams that hold two or more rows under one key of a damaged index, in id order (#3442).</summary>
  /// <param name="index">An index <see cref="GetDamagedIndexesAsync"/> reported as <see cref="DamagedIndex.KeyedByStream"/>.</param>
  /// <param name="after">Only streams after this one; the empty id starts from the first.</param>
  /// <param name="limit">The most streams to return.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams; none by default.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
  Task<IReadOnlyList<Guid>> GetDuplicatedStreamsAsync(
      DamagedIndex index, Guid after, int limit, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([]);

  /// <summary>
  /// Leaves one row, the one written last, for each key of the index a stream holds twice (#3442). Call only once the
  /// stream has just been rebuilt from its events: the rows removed are not kept anywhere.
  /// </summary>
  /// <param name="index">An index <see cref="GetDamagedIndexesAsync"/> reported as <see cref="DamagedIndex.KeyedByStream"/>.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows removed; none by default.</returns>
  /// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
  Task<int> RemoveDuplicateRowsAsync(DamagedIndex index, Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// Records one transition on this instance's own row (#1636): the stage, what it is doing, the lifecycle phase and
  /// the library version, in one update. The only write of an instance's phase: a stage entered writes the phase it
  /// maps to, and a pause or a stand-by writes its phase and keeps the stage. Returns false when the instance has no row
  /// yet, which is expected before it registers. Not a heartbeat: liveness is not refreshed. Default: nothing is
  /// recorded.
  /// </summary>
  /// <param name="transition">What the row records.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether the instance's row now records the transition.</returns>
  /// <docs>operations/startup/startup-status#one-writer-of-the-phase</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InstanceTransitionSqlTests.cs</tests>
  Task<bool> RecordInstanceTransitionAsync(
      Startup.InstanceTransition transition, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// Whether this coordinator keeps instance rows that <see cref="RecordInstanceTransitionAsync"/> writes to (#1636).
  /// False (the default) is a store with nothing to record: the stage reporter then treats every stage as recorded, so
  /// a worker that waits for its instance's row to record an eligible stage starts at once rather than waiting for a
  /// record that can never come. True: a stage counts as recorded only once a write lands.
  /// </summary>
  /// <docs>operations/startup/startup-status#what-runs-in-each-stage</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:RecordsInstanceTransitions_WithoutProviderSupport_IsFalseAsync</tests>
  bool RecordsInstanceTransitions => false;

  /// <summary>
  /// Records the single fleet-wide standby request: this instance asking live older peers to
  /// drain and stand by before a breaking migration. True when this instance now holds the
  /// active request (first claim or idempotent re-request); false when another instance's
  /// request is active or this instance is evicted.
  /// </summary>
  Task<bool> RequestStandbyAsync(Guid instanceId, string version, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>Withdraws this instance's own standby request. Only the requester clears —
  /// a dead requester's request is voided by peers watching its liveness, never by deletion.</summary>
  Task<bool> ClearStandbyRequestAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>The active standby request, with the requester's last heartbeat so peers can bound
  /// their wait by the requester's liveness rather than its goodwill.</summary>
  Task<StandbyRequest?> GetStandbyRequestAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<StandbyRequest?>(null);

  /// <summary>
  /// The deliberate fence: tombstones an instance so its heartbeats, capability acquisitions and
  /// work claims are refused. Taken by the migrator during a breaking handshake, or by an
  /// operator — never an automatic consequence of slowness. Records who issued it and why.
  /// </summary>
  Task EvictInstanceAsync(Guid instanceId, Guid evictedBy, string reason, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// Records one exit of this instance in <c>wh_instance_exits</c> (#2126) and reads, in the same call, the instance's
  /// eviction tombstone (when, by which peer, why, and the heartbeat and window it was judged by), so the exit's log entry
  /// can state them. The default keeps no record: <see cref="InstanceExitRecordResult.NotKept"/>.
  /// </summary>
  /// <param name="exitRecord">The facts of the exit.</param>
  /// <param name="cancellationToken">Cancellation token: the host's stop budget.</param>
  /// <returns>Whether the row was written, and the tombstone when the instance has one.</returns>
  /// <docs>operations/startup/instance-exits#the-exit-record</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:RecordInstanceExitAsync_DefaultImplementation_KeepsNoRecordAsync</tests>
  Task<RunControl.InstanceExitRecordResult> RecordInstanceExitAsync(
      RunControl.InstanceExitRecord exitRecord, CancellationToken cancellationToken = default) =>
    Task.FromResult(RunControl.InstanceExitRecordResult.NotKept);

  /// <summary>
  /// Durable stream-integrity convergence state. Defaults keep the caller's prior behaviour when a
  /// provider cannot store it: reporting proceeds (over-reporting is recoverable) and repair does
  /// not (an unbounded repair request against real data is not).
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Mirrors IIntegrityRepairLedger.TryBeginReportAsync so a provider forwards the call unchanged. The parameter list is that interface's, and the two have to stay identical.")]
  Task<bool> IntegrityTryBeginReportAsync(
      IntegrityRepairLedger.DivergenceKey key, long originLo, long originHi, long localLo, long localHi,
      DateTimeOffset now, TimeSpan cooldown, CancellationToken cancellationToken = default) =>
    Task.FromResult(true);

  /// <inheritdoc cref="IntegrityTryBeginReportAsync"/>
  Task<bool> IntegrityTryBeginRepairAsync(
      IntegrityRepairLedger.DivergenceKey key, DateTimeOffset now, TimeSpan baseBackoff, int maxAttempts,
      CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>Forgets a bucket that folded identical.</summary>
  Task IntegrityMarkHealedAsync(IntegrityRepairLedger.DivergenceKey key, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// Batched <see cref="IntegrityTryBeginReportAsync"/> — one round trip for a manifest chunk's
  /// report decisions (element i answers observation i). Null = unsupported; the caller loops the
  /// singles. All observations share one origin (a manifest chunk is per-origin by construction).
  /// A durable implementation also records each observation's
  /// <see cref="IntegrityReportObservation.IsDeficit"/>, which decides whether the paced repair drain
  /// may claim the row.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  Task<IReadOnlyList<bool>?> IntegrityTryBeginReportBatchAsync(
    Guid originServiceId, IReadOnlyList<IntegrityReportObservation> observations,
    DateTimeOffset now, TimeSpan cooldown, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<bool>?>(null);

  /// <summary>
  /// Batched <see cref="IntegrityTryBeginRepairAsync"/>, capped at <paramref name="maxGrants"/>
  /// in order — past the cap keys are not consulted (a discarded grant burns attempt budget).
  /// Null = unsupported.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  Task<IReadOnlyList<bool>?> IntegrityTryBeginRepairBatchAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys,
    DateTimeOffset now, TimeSpan baseBackoff, int maxAttempts, int maxGrants,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<bool>?>(null);

  /// <summary>
  /// #2377: the pair guard's open halts (one per peer and side, not yet resumed), read once by a new process so a halt
  /// that began before a restart keeps its halted-at time and its alert. Null = unsupported: the guard keeps its state in
  /// memory, as before.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The open halts, or null.</returns>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPairHaltSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityPairHalts_WithoutProviderSupport_KeepNothingAsync</tests>
  Task<IReadOnlyList<IntegrityPairHaltRecord>?> IntegrityLoadPairHaltsAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityPairHaltRecord>?>(null);

  /// <summary>
  /// #2377: keeps a pair's halt as it is now (a new halt, or the same pair halted for another reason). One open halt is
  /// kept per peer and side: recording it again updates what it says and keeps the earliest halted-at, so a second
  /// instance of the service, or a restart, runs the alert clock from when the pair first halted. Null = unsupported.
  /// </summary>
  /// <param name="halt">The halt.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The open halt as kept (its halted-at and alerted-at may be earlier than this call's), or null.</returns>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPairHaltSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityPairHalts_WithoutProviderSupport_KeepNothingAsync</tests>
  Task<IntegrityPairHaltRecord?> IntegrityRecordPairHaltAsync(IntegrityPairHaltRecord halt, CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityPairHaltRecord?>(null);

  /// <summary>
  /// #2377: stamps the open halt of a pair with the time it was alerted, once; a later call keeps the first time. A no-op
  /// for engines that keep no halts.
  /// </summary>
  /// <param name="peer">The other service's name.</param>
  /// <param name="side">Which end this service is.</param>
  /// <param name="at">When the alert went out.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPairHaltSqlTests.cs</tests>
  Task IntegrityRecordPairHaltAlertAsync(string peer, IntegrityPairSide side, DateTimeOffset at, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2377: closes the open halt of a pair with the time it resumed. The closed halt stays as history for the
  /// <c>PairHistory</c> retention. A no-op for engines that keep no halts.
  /// </summary>
  /// <param name="peer">The other service's name.</param>
  /// <param name="side">Which end this service is.</param>
  /// <param name="at">When the pair resumed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPairHaltSqlTests.cs</tests>
  Task IntegrityRecordPairResumedAsync(string peer, IntegrityPairSide side, DateTimeOffset at, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2104: what the store keeps of the integrity gap tracker (known origins, pending gaps), read once by a new process.
  /// Null = unsupported: the tracker starts empty, as before, and learns from the next checkpoints.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The kept state, or null.</returns>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGapTrackerStoreSqlTests.cs</tests>
  Task<IntegrityGapTrackerState?> IntegrityLoadGapTrackerStateAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityGapTrackerState?>(null);

  /// <summary>
  /// #2104: keeps an origin's checkpoint (its name, its request address, and the time) so a restarted process knows
  /// the origin and its liveness. A null <paramref name="requestTopic"/> keeps the address already known. No-op =
  /// unsupported.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="originServiceName">Its logical name.</param>
  /// <param name="requestTopic">Its announced request address, or null.</param>
  /// <param name="checkpointAt">When the checkpoint was recorded.</param>
  /// <param name="latestCommitSequence">The checkpoint's watermark, the highest commit sequence the origin announced
  /// (#2261); the highest one announced is kept, for <c>verified_percent</c>. Null keeps the known one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGapTrackerStoreSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCompletionSqlTests.cs:TheSeals_CarryTheLatestCommitSequenceTheOriginsCheckpointsAnnouncedAsync</tests>
  Task IntegrityRecordOriginCheckpointAsync(
    Guid originServiceId, string originServiceName, string? requestTopic, DateTimeOffset checkpointAt,
    long? latestCommitSequence = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// #2104: replaces the kept pending gaps of one origin with <paramref name="pending"/> (empty = none), so a gap seen
  /// before a restart is confirmed by the first checkpoint after it. No-op = unsupported.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="pending">The origin's pending gaps after this checkpoint.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGapTrackerStoreSqlTests.cs</tests>
  Task IntegrityReplacePendingGapsAsync(
    Guid originServiceId, IReadOnlyList<IntegrityGapTracker.PendingGap> pending, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2211: takes (reads and forgets) where the last stream-level walk of one audit window of an origin stopped at the
  /// consumer's page budget, so the next drill-down of that window resumes after it instead of comparing the same
  /// leading streams again. A cursor is used once: a walk that ends, or is dropped, leaves none, and the next drill-down
  /// starts from the first stream. Null = no cursor kept, or unsupported (every drill-down starts from the first stream).
  /// </summary>
  /// <param name="originServiceId">The origin whose window is drilled.</param>
  /// <param name="windowSince">The window's first commit sequence (its start, which names it across audits).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The last stream the stopped walk compared, or null.</returns>
  /// <docs>resilience/stream-integrity#a-large-window-is-walked-across-audits</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDrillCursorSqlTests.cs</tests>
  Task<Guid?> IntegrityTakeDrillCursorAsync(Guid originServiceId, long windowSince, CancellationToken cancellationToken = default) =>
    Task.FromResult<Guid?>(null);

  /// <summary>
  /// #2966: takes (reads and forgets) the cursors kept for the given event types of one audit window of an origin, and
  /// answers where a walk of exactly those types resumes: after the smallest of them, or null (from the window's first
  /// stream) when one of the types has none. The types a drill-down walks rotate across audits, so a cursor kept for the
  /// window alone would hand one set of types the point another set stopped at, past streams it never compared. The
  /// default reads the window's cursor (<see cref="IntegrityTakeDrillCursorAsync(Guid, long, CancellationToken)"/>), as
  /// an engine without per-type cursors did.
  /// </summary>
  /// <param name="originServiceId">The origin whose window is drilled.</param>
  /// <param name="windowSince">The window's first commit sequence.</param>
  /// <param name="eventTypes">The types the walk compares.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The stream to resume after, or null.</returns>
  /// <docs>resilience/stream-integrity#each-types-walk-resumes-where-its-own-stopped</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDrillTypeCursorSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityTakeDrillCursorAsync_ForTypes_WithoutProviderSupport_ReadsTheWindowsCursorAsync</tests>
  Task<Guid?> IntegrityTakeDrillCursorAsync(
    Guid originServiceId, long windowSince, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken = default) =>
    IntegrityTakeDrillCursorAsync(originServiceId, windowSince, cancellationToken);

  /// <summary>
  /// #2211: keeps where a stream-level walk of one audit window of an origin stopped at the consumer's page budget
  /// (<see cref="StreamIntegrityOptions.MaxManifestPagesPerAudit"/>), replacing any cursor kept for that window, so the
  /// next drill-down resumes after it (<see cref="IntegrityTakeDrillCursorAsync"/>). No-op = unsupported.
  /// </summary>
  /// <param name="originServiceId">The origin whose window was walked.</param>
  /// <param name="windowSince">The window's first commit sequence.</param>
  /// <param name="resumeAfterStreamId">The last stream the walk compared.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the cursor is kept.</returns>
  /// <docs>resilience/stream-integrity#a-large-window-is-walked-across-audits</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDrillCursorSqlTests.cs</tests>
  Task IntegritySaveDrillCursorAsync(
    Guid originServiceId, long windowSince, Guid resumeAfterStreamId, DateTimeOffset now,
    CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2966: keeps where a stream-level walk of the given event types over one audit window of an origin stopped at the
  /// consumer's page budget, once per type, replacing the cursor kept for each, so the next walk of those types resumes
  /// after it (<see cref="IntegrityTakeDrillCursorAsync(Guid, long, IReadOnlyList{string}, CancellationToken)"/>). The
  /// default keeps the window's cursor, as an engine without per-type cursors did.
  /// </summary>
  /// <param name="originServiceId">The origin whose window was walked.</param>
  /// <param name="windowSince">The window's first commit sequence.</param>
  /// <param name="eventTypes">The types the walk compared.</param>
  /// <param name="resumeAfterStreamId">The last stream the walk compared.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the cursors are kept.</returns>
  /// <docs>resilience/stream-integrity#each-types-walk-resumes-where-its-own-stopped</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDrillTypeCursorSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegritySaveDrillCursorAsync_ForTypes_WithoutProviderSupport_KeepsTheWindowsCursorAsync</tests>
  Task IntegritySaveDrillCursorAsync(
    Guid originServiceId, long windowSince, IReadOnlyList<string> eventTypes, Guid resumeAfterStreamId, DateTimeOffset now,
    CancellationToken cancellationToken = default) =>
    IntegritySaveDrillCursorAsync(originServiceId, windowSince, resumeAfterStreamId, now, cancellationToken);

  /// <summary>
  /// #2103: records, per keyed ledger row, the one event its bucket is missing (or null when the comparison could not
  /// name one), so the paced repair drain asks the owner for that event instead of the stream. Pairs by position with
  /// <paramref name="keys"/>; a null clears an id recorded by an earlier comparison. No-op = unsupported, and the drain
  /// asks for the streams over their windows as before.
  /// </summary>
  /// <param name="originServiceId">The origin the keys belong to.</param>
  /// <param name="keys">The deficit buckets this comparison recorded.</param>
  /// <param name="missingEventIds">Per key, the one missing event, or null.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#one-missing-event-is-named</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordMissingEvents_TheClaimCarriesEachRowsNamedEvent_OrNoneAsync</tests>
  Task IntegrityRecordMissingEventsAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, IReadOnlyList<Guid?> missingEventIds,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// #2365: of the keyed deficit buckets a comparison found, counts those a redelivery answer filled since the last time
  /// this counted them: rows answered (<c>answered_at</c>) and not marked unhealable, short again. Each answer counts once,
  /// however many comparisons follow it. Default 0 = unsupported.
  /// </summary>
  /// <param name="originServiceId">The origin the keys belong to.</param>
  /// <param name="keys">The deficit buckets the comparison found.</param>
  /// <param name="now">The caller's clock, recorded as when each was counted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The buckets short again after an answer that filled them.</returns>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:ShortAfterAnswer_CountsEachFilledBucketOncePerAnswer_AndNothingElseAsync</tests>
  Task<int> IntegrityCountShortAfterAnswerAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, DateTimeOffset now,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// #2365: records a stream whose cut the seal gate holds (<paramref name="task"/> names the cut: <c>truncate</c> or
  /// <c>archive</c>), or forgets it (null) once its cut answers otherwise, for <c>eligible_not_yet_deleted</c>. Called by
  /// the prefix truncator and, since #2529, by the end-of-life step for a whole-stream archive. No-op = unsupported.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="task">The cut the seal holds, or null to forget the stream.</param>
  /// <param name="throughVersion">The last version the cut would remove; null for a whole-stream cut.</param>
  /// <param name="now">When the cut was held.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// #2666: the cut's refusals in a row, counting this one (the end-of-life step backs the stream off by them); 0 when the
  /// stream was forgotten, or unsupported.
  /// </returns>
  /// <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsAwaitingSealSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_CountsEachRefusalInARow_NamesTheOriginWhoseSealHoldsIt_AndForgetsOnAnyOtherAnswerAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:AWholeStreamArchiveTheSealHolds_IsRecordedAsAwaitingIt_ForEligibleNotYetDeletedAsync</tests>
  Task<int> RecordCutAwaitingSealAsync(Guid streamId, string? task, long? throughVersion, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// The record call published before #2666, kept so a consumer compiled against it still binds: it records a whole-stream
  /// cut (no version) through the counting overload above, which is the one an implementation overrides.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="task">The cut the seal holds, or null to forget the stream.</param>
  /// <param name="now">When the cut was held.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/PublishedSealHoldShapeTests.cs:ThePublishedFourValueRecord_StillBinds_AndRecordsAsAWholeStreamCutAsync</tests>
  Task RecordCutAwaitingSealAsync(Guid streamId, string? task, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    RecordCutAwaitingSealAsync(streamId, task, throughVersion: null, now, cancellationToken);

  /// <summary>
  /// #2365: the streams the seal gate holds, per task, each counted up to <paramref name="cap"/>. Read by the maintainer
  /// duty's holder. Default: not reported (no series).
  /// </summary>
  /// <param name="cap">The most rows one task's count reads.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The reading.</returns>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsAwaitingSealSqlTests.cs</tests>
  Task<Observability.CutsAwaitingSeal> GetCutsAwaitingSealAsync(int cap, CancellationToken cancellationToken = default) =>
    Task.FromResult(Observability.CutsAwaitingSeal.NotReported);

  /// <summary>
  /// #2365: notes this origin's rule fingerprint beside its current generation and answers the generation its rules last
  /// changed at: when the fingerprint differs from the one noted before, the change is recorded at
  /// <paramref name="currentGeneration"/>. An answer to an asker that knows an earlier generation says the history moved
  /// by a rule change. Null when no change was ever noted, or unsupported.
  /// </summary>
  /// <param name="rulesFingerprint">This service's rule fingerprint.</param>
  /// <param name="currentGeneration">The origin generation the answer carries.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The generation the rules last changed at, or null.</returns>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceHistoryMovedReasonTests.cs</tests>
  Task<long?> IntegrityNoteRulesAsync(string rulesFingerprint, long currentGeneration, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// #2365: records on the keyed ledger rows the trace of the comparison that recorded their deficit (its
  /// <c>traceparent</c> and the manifest ask's id), so the paced repair drain starts its request in that trace and the
  /// origin's answer and the repair join the audit that found the gap. A later comparison replaces it. No-op =
  /// unsupported, and the drain's requests start traces of their own.
  /// </summary>
  /// <param name="originServiceId">The origin the keys belong to.</param>
  /// <param name="keys">The deficit buckets this comparison recorded.</param>
  /// <param name="trace">The comparison's trace link.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordTrace_TheClaimCarriesEachRowsTrace_AndALaterComparisonReplacesItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordTraceAsync_WithoutProviderSupport_IsANoOpAsync</tests>
  Task IntegrityRecordTraceAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, Observability.IntegrityTraceLink trace,
    CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Stamps the compared window ([from, until] origin commit sequences) onto the keyed ledger
  /// rows — discovery-time context the paced repair drain later dispatches with, so a repair
  /// asks for exactly the slice that disagreed without the in-flight manifest. No-op = unsupported.
  /// </summary>
  /// <docs>proposals/paced-repair-drain</docs>
  Task IntegrityStampRepairWindowsAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys,
    long windowFrom, long windowUntil, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2861: <see cref="IntegrityStampRepairWindowsAsync"/> for the observations a comparison recorded, with each key's
  /// origin digest of the compared window. A durable ledger keeps, on each row, a window covering every window its bucket
  /// diverged in, and records the digest when the compared window is the row's whole window, so a gap that has since
  /// closed can be proven over that window before repair gives up on it. The default stamps the keys alone.
  /// </summary>
  /// <param name="originServiceId">The origin the observations belong to.</param>
  /// <param name="observations">The deficit observations the comparison recorded, with the origin's digest of the window.</param>
  /// <param name="windowFrom">The compared window's first origin commit sequence (inclusive).</param>
  /// <param name="windowUntil">The compared window's end (exclusive).</param>
  /// <param name="reportedAt">The instant the comparison reported the observations at (the report batch's now), so a
  /// row this comparison recorded takes the window while a row a whole-history comparison recorded earlier keeps its
  /// whole history; null when the caller does not say, and every row with no window takes it.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_AWindowedRowWhoseGapAlreadyClosed_IsHealedNotMarkedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityStampRepairWindowDigestsAsync_WithoutProviderSupport_StampsTheKeysAsync</tests>
  Task IntegrityStampRepairWindowDigestsAsync(
    Guid originServiceId, IReadOnlyList<IntegrityReportObservation> observations,
    long windowFrom, long windowUntil, DateTimeOffset? reportedAt = null, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(observations);
    return IntegrityStampRepairWindowsAsync(
      originServiceId, [.. observations.Select(o => o.Key)], windowFrom, windowUntil, cancellationToken);
  }

  /// <summary>
  /// #2861: forgets the ledger rows of <paramref name="keys"/> that a windowed comparison could not decide (the window
  /// cannot confirm a deficit), but only a row whose whole window lies inside [<paramref name="since"/>,
  /// <paramref name="through"/>): a row with a gap in another window, or one recorded over the whole history, is about
  /// more than this window says. Answers each forgotten row's age in seconds. Null = unsupported or failed; the caller
  /// then forgets the keys as before.
  /// </summary>
  /// <param name="originServiceId">The origin the keys belong to.</param>
  /// <param name="since">The window's first origin commit sequence (inclusive).</param>
  /// <param name="through">The window's end (exclusive).</param>
  /// <param name="keys">The buckets the window could not decide.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:ForgetUndecided_RemovesOnlyARowRecordedInsideTheWindow_AndCountsItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityForgetUndecidedWithinWindowAsync_WithoutProviderSupport_AnswersUnsupportedAsync</tests>
  Task<IReadOnlyList<double>?> IntegrityForgetUndecidedWithinWindowAsync(
    Guid originServiceId, long since, long through, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// Reads what the paced repair drain's admission check needs in one round trip: the drain's
  /// backlog (per-stream deficit rows, every origin, counted up to <paramref name="backlogCap"/> so
  /// the read stays bounded) and, for each of <paramref name="keys"/>, whether the ledger already
  /// tracks it as a deficit. Rows the drain never claims (identity mismatches, local surpluses, rows
  /// of unknown kind, buckets marked unhealable) are not counted, and only deficit rows are tracked. Null = unsupported or failed; the caller then
  /// admits by its per-comparison cap alone.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-caps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairBacklogProbeSqlTests.cs</tests>
  Task<IntegrityRepairBacklogProbe?> IntegrityProbeRepairBacklogAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, int backlogCap,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityRepairBacklogProbe?>(null);

  /// <summary>
  /// Atomically claims up to <paramref name="limit"/> repair-eligible ledger rows for the paced
  /// drain: past their exponential backoff, under <paramref name="maxAttempts"/> (a bucket that spent them is never
  /// claimed again until a reset, #2029), never with an answer pending or answered and awaiting the next
  /// comparison, restricted to
  /// <paramref name="originIds"/> (origins whose request topic is learned — nothing else could be
  /// sent), least-recently-attempted first, never the synthetic bulk lane. A claim stamps the
  /// attempt exactly like a burst-path grant, and concurrent drainers skip each other's locked
  /// rows, so a bucket is never double-dispatched. Empty = nothing eligible or unsupported.
  /// </summary>
  /// <docs>proposals/paced-repair-drain</docs>
  Task<IReadOnlyList<IntegrityRepairDrainItem>> IntegrityClaimRepairDrainAsync(
    IReadOnlyList<Guid> originIds, DateTimeOffset now, TimeSpan baseBackoff, int maxAttempts,
    int limit, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityRepairDrainItem>>([]);

  /// <summary>
  /// #2115: claims up to <paramref name="limit"/> ledger rows to re-check, oldest report first: rows of
  /// <paramref name="originIds"/> (origins whose request topic is learned) last reported before
  /// <paramref name="reportedBefore"/>, not looked at since then, each with the window it was compared over (both bounds
  /// null for a row compared over the whole history, #2208), never the type lane. A claim marks each row looked at
  /// (<paramref name="now"/>), so the next claim moves on to the next oldest and a row a re-check finds still divergent waits until its report is old again. Concurrent claimers skip each other's locked
  /// rows. Nothing is attempted and no repair is asked: a claimed row is compared again, never repaired. Empty = nothing
  /// that old, or unsupported.
  /// </summary>
  /// <param name="originIds">The origins a re-check can be asked of.</param>
  /// <param name="reportedBefore">Only rows last reported before this instant (the re-check threshold).</param>
  /// <param name="now">The instant the claim marks the rows looked at.</param>
  /// <param name="limit">The most rows to claim.</param>
  /// <param name="rearm">#2742: when a claimed row repair gave up on is given a fresh repair ladder. A given-up row whose
  /// back-off has passed is re-armed by the claim itself, so the origin is asked again; a given-up row on a stream
  /// archived here whose stored whole-stream digest equals the origin digest it recorded is removed as healed instead,
  /// and is not returned. A row still being repaired, or still in its back-off, keeps its ladder.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  /// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs</tests>
  Task<IReadOnlyList<IntegrityRepairDrainItem>> IntegrityClaimLedgerRecheckAsync(
    IReadOnlyList<Guid> originIds, DateTimeOffset reportedBefore, DateTimeOffset now, int limit, IntegrityGivenUpRearm rearm,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityRepairDrainItem>>([]);

  /// <summary>
  /// #2903: claims ledger rows to re-check as
  /// <see cref="IntegrityClaimLedgerRecheckAsync(IReadOnlyList{Guid}, DateTimeOffset, DateTimeOffset, int, IntegrityGivenUpRearm, CancellationToken)"/>
  /// does, and also an answered row already asked about since its answer whose last ask was at or before
  /// <paramref name="answerWaitBefore"/> while its answer is younger than <paramref name="reportedBefore"/>. The claim
  /// stamps a row when the ask is sent, and a compared answer removes the row, moves its window or clears the answer, so a
  /// row still answered after an ask is one whose answer was never compared (refused by the compare gate or the pair
  /// guard, dropped by the generation guard, never sent, lost to a restart); it is asked again instead of waiting out the
  /// threshold. A driver that does not support it claims as the older overload does.
  /// </summary>
  /// <param name="originIds">The origins a re-check can be asked of.</param>
  /// <param name="reportedBefore">Only rows last reported before this instant (the re-check threshold).</param>
  /// <param name="answerWaitBefore">An answered row last asked at or before this instant is asked again (the answer wait).</param>
  /// <param name="now">The instant the claim marks the rows looked at.</param>
  /// <param name="limit">The most rows to claim.</param>
  /// <param name="rearm">#2742: when a claimed row repair gave up on is given a fresh repair ladder.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The claimed rows.</returns>
  /// <docs>resilience/stream-integrity#an-answer-never-compared-is-asked-again</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowAskedSinceItsAnswer_WaitsTheAnswerWait_ThenIsAskedAgainWithNoComparisonInBetweenAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityClaimLedgerRecheckAsync_WithAnAnswerWait_WithoutProviderSupport_ClaimsAsTheOlderOverloadDoesAsync</tests>
  Task<IReadOnlyList<IntegrityRepairDrainItem>> IntegrityClaimLedgerRecheckAsync(
    IReadOnlyList<Guid> originIds, DateTimeOffset reportedBefore, DateTimeOffset answerWaitBefore, DateTimeOffset now, int limit,
    IntegrityGivenUpRearm rearm, CancellationToken cancellationToken = default) =>
    IntegrityClaimLedgerRecheckAsync(originIds, reportedBefore, now, limit, rearm, cancellationToken);

  /// <summary>
  /// Records that repair requests for <paramref name="keys"/> left, so neither the paced drain nor the burst grant
  /// asks again for <paramref name="timeout"/> or until a bundle answers (#2029). A key on the type lane (an empty
  /// stream id: a bulk or checkpoint request for the whole type) also covers the per-stream rows of its type whose
  /// stamped window lies inside [<paramref name="windowFrom"/>, <paramref name="windowUntil"/>], or every per-stream
  /// row of the type when either bound is null (#2034). Best-effort: 0 = nothing marked or unsupported, and an
  /// unmarked bucket waits out its backoff only.
  /// </summary>
  /// <param name="originServiceId">The origin the requests went to.</param>
  /// <param name="keys">The requested buckets.</param>
  /// <param name="windowFrom">The type-lane request's first origin commit sequence, in the ledger's window units.</param>
  /// <param name="windowUntil">The type-lane request's last origin commit sequence, in the ledger's window units.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="timeout">How long the answer may take before the bucket may be asked for again.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The ledger rows marked.</returns>
  /// <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_ABucketWithItsAnswerPending_IsNotClaimed_UntilTheAnswerTimeoutPassesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:MarkAnswerPending_OnTheTypeLane_CoversThePerStreamRowsInsideItsWindowAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The keys, the type-lane window's two bounds, the clock and the timeout are one record of a request that left; the window bounds only mean something together.")]
  Task<int> IntegrityMarkAnswerPendingAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, long? windowFrom, long? windowUntil,
    DateTimeOffset now, TimeSpan timeout, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// #2664: <see cref="IntegrityMarkAnswerPendingAsync(Guid, IReadOnlyList{IntegrityRepairLedger.DivergenceKey}, long?, long?, DateTimeOffset, TimeSpan, CancellationToken)"/>
  /// for a request that may be one step of a whole-history walk: a type-lane key's own row also records
  /// <paramref name="walkRequestId"/> as the walk step awaiting its window answer, which
  /// <see cref="IntegrityRecordTypeLaneWalkAsync"/> applies by that id. Null records that no walk step is awaited, so a
  /// late answer to an earlier step moves nothing. The paced drain marks every request through this overload. Default:
  /// the overload without it.
  /// </summary>
  /// <param name="originServiceId">The origin the requests went to.</param>
  /// <param name="keys">The requested buckets.</param>
  /// <param name="windowFrom">The type-lane request's first origin commit sequence, in the ledger's window units.</param>
  /// <param name="windowUntil">The type-lane request's last origin commit sequence, in the ledger's window units.</param>
  /// <param name="walkRequestId">The walk step's request id (its window's backfill id); null when the request is none.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="timeout">How long the answer may take before the bucket may be asked for again.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The ledger rows marked.</returns>
  /// <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityMarkAnswerPendingAsync_WithAWalkRequest_WithoutProviderSupport_MarksAsTheOverloadWithoutItAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The keys, the type-lane window's two bounds, the walk step, the clock and the timeout are one record of a request that left.")]
  Task<int> IntegrityMarkAnswerPendingAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, long? windowFrom, long? windowUntil,
    Guid? walkRequestId, DateTimeOffset now, TimeSpan timeout, CancellationToken cancellationToken = default) =>
    IntegrityMarkAnswerPendingAsync(originServiceId, keys, windowFrom, windowUntil, now, timeout, cancellationToken);

  /// <summary>
  /// #2664: applies an origin's window answer to the whole-history walk step awaiting it: the type-lane row whose
  /// recorded walk request is <see cref="BackfillWindowAnswer.BackfillId"/> continues after
  /// <see cref="BackfillWindowAnswer.StoppedAtCommitSequence"/> when the answer stopped at the origin's cap with more left,
  /// and starts again from the beginning when the answer reached the origin's head. Either way the step stops being
  /// awaited. An answer to anything else (a subscription backfill, a later step, a row since asked another way) moves
  /// nothing. Default: false.
  /// </summary>
  /// <param name="answer">The origin's window answer.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>True when a walk step was awaiting the answer and took it.</returns>
  /// <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatReachedTheHead_StartsTheNextWalkFromTheBeginningAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerToAStepNoLongerAwaited_MovesNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordTypeLaneWalkAsync_WithoutProviderSupport_TakesNothingAsync</tests>
  Task<bool> IntegrityRecordTypeLaneWalkAsync(
    BackfillWindowAnswer answer, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// #2223: takes back the answer-pending record of repair requests whose send failed. The paced drain records a request's
  /// buckets as awaiting their answer before it sends the request, so an origin that answers before the send returns
  /// finds them awaiting it; when the send then fails, the request never left, and this clears the wait and returns the
  /// attempt the drain's claim stamped at <paramref name="now"/>, so a failed send costs no attempt. Applies only to a
  /// bucket still awaiting the answer that mark recorded (<see cref="IntegrityMarkAnswerPendingAsync"/> with the same
  /// <paramref name="now"/> and <paramref name="timeout"/>) and claimed at that instant: an answer that landed meanwhile,
  /// or a later request, stands. Best-effort: 0 = nothing withdrawn or unsupported. Default: 0.
  /// </summary>
  /// <param name="originServiceId">The origin the request was for.</param>
  /// <param name="keys">The buckets the request covered.</param>
  /// <param name="now">The drain's instant: when the buckets were claimed and marked.</param>
  /// <param name="timeout">The answer timeout the mark recorded.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The ledger rows withdrawn.</returns>
  /// <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RepairDrainRecordsBeforeSendingTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityWithdrawAnswerPendingAsync_WithoutProviderSupport_WithdrawsNothingAsync</tests>
  Task<int> IntegrityWithdrawAnswerPendingAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, DateTimeOffset now, TimeSpan timeout,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// #2657: the events this store holds under <paramref name="originServiceId"/> in the given buckets whose repair-ledger
  /// row against that origin is a surplus (this side counts more than the origin reported), at most
  /// <paramref name="limit"/>: the events this service may have written itself that came back to it under that origin.
  /// The idle re-check names them to the origin, which answers which of them it holds as received from this service.
  /// Default: none.
  /// </summary>
  /// <param name="originServiceId">The origin the buckets are compared against.</param>
  /// <param name="keys">The buckets (tenant, type and stream; the key's origin is ignored).</param>
  /// <param name="limit">The most event ids to return.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The event ids, by id.</returns>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:SurplusCandidates_AreTheEventsUnderTheOrigin_InItsSurplusBucketsOnly_BoundedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegritySurplusCandidatesAsync_WithoutProviderSupport_NamesNoneAsync</tests>
  Task<IReadOnlyList<Guid>> IntegritySurplusCandidatesAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, int limit,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([]);

  /// <summary>
  /// #2657: which of <paramref name="eventIds"/> this store holds as received from <paramref name="requesterServiceId"/>
  /// (stored with that service as their origin): the proof that service wrote them, which its own store may lack.
  /// Default: none.
  /// </summary>
  /// <param name="requesterServiceId">The service that asked.</param>
  /// <param name="eventIds">The events it asked about.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The event ids held so, by id.</returns>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:HeldAsReceivedFrom_NamesOnlyTheEventsReceivedFromTheAsker_AmongThoseItAskedAboutAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityHeldAsReceivedFromAsync_WithoutProviderSupport_NamesNoneAsync</tests>
  Task<IReadOnlyList<Guid>> IntegrityHeldAsReceivedFromAsync(
    Guid requesterServiceId, IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([]);

  /// <summary>
  /// #2946: <see cref="ComputeStreamDigestsAsync"/>, folded against a settle cutoff read once, at the moment of the fold,
  /// from this store's clock, and that cutoff with the result: an asker compares the answer against a fold that leaves out
  /// exactly the events created after the same instant, however much later it compares. Default: the recompute with no
  /// cutoff to report (null), so the asker compares as before.
  /// </summary>
  /// <param name="originServiceId">Null for this service's own lane; otherwise the origin whose received lane is folded.</param>
  /// <param name="eventTypes">The types, or null for every type.</param>
  /// <param name="settleWindow">Only events created before the fold's moment less this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The digests and the cutoff they were folded against, when the engine reads one.</returns>
  /// <docs>resilience/stream-integrity#both-sides-leave-out-the-same-unsettled-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceSettleCutoffTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ComputeStreamDigestsSettledAsync_WithoutProviderSupport_ReportsNoCutoffAsync</tests>
  async Task<SettledStreamDigests> ComputeStreamDigestsSettledAsync(
    Guid? originServiceId, IReadOnlyList<string>? eventTypes, TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    new(await ComputeStreamDigestsAsync(originServiceId, eventTypes, settleWindow, cancellationToken).ConfigureAwait(false), null);

  /// <summary>
  /// #2946: <see cref="ComputeStreamDigestsForChunkAsync"/> over the whole history of <paramref name="streamIds"/>, counting
  /// only events created before <paramref name="settledBefore"/>, the cutoff the origin's answer was folded against, so both
  /// sides leave out the same unsettled events. Null when unsupported (the default): the asker then folds with its own
  /// settle window, as before.
  /// </summary>
  /// <param name="originServiceId">The origin whose received lane is compared.</param>
  /// <param name="streamIds">The manifest chunk's stream set.</param>
  /// <param name="settledBefore">The origin's settle cutoff.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The fold, or null when unsupported.</returns>
  /// <docs>resilience/stream-integrity#both-sides-leave-out-the-same-unsettled-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceSettleCutoffTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ComputeStreamDigestsForChunkSettledBeforeAsync_WithoutProviderSupport_IsUnsupportedAsync</tests>
  Task<IReadOnlyList<StreamDigest>?> ComputeStreamDigestsForChunkSettledBeforeAsync(
    Guid originServiceId, IReadOnlyList<Guid> streamIds, DateTimeOffset settledBefore, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamDigest>?>(null);

  /// <summary>
  /// #2943: the digest buckets this store keeps under <paramref name="requesterServiceId"/>'s lane (the events it holds as
  /// received from that service) for <paramref name="streamIds"/> and <paramref name="eventTypes"/> (null: every type), each
  /// holding something. A cut keeps its bucket, so this is exact for a stream archived here too, where no event is stored
  /// any more. Default: none.
  /// </summary>
  /// <param name="requesterServiceId">The service whose lane is read.</param>
  /// <param name="eventTypes">The types, or null for every type.</param>
  /// <param name="streamIds">The streams.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The buckets, as stream digests.</returns>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:RequesterLaneDigests_AreTheBucketsUnderTheAskersLane_ForTheNamedStreamsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRequesterLaneDigestsAsync_WithoutProviderSupport_NamesNoneAsync</tests>
  Task<IReadOnlyList<StreamDigest>> IntegrityRequesterLaneDigestsAsync(
    Guid requesterServiceId, IReadOnlyList<string>? eventTypes, IReadOnlyList<Guid> streamIds,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamDigest>>([]);

  /// <summary>
  /// #2943: per bucket of <paramref name="buckets"/> (tenant, type, stream), the ids of this service's own events in it:
  /// stored with no origin, in its database archive, or in its object-store position index (events written here). An
  /// asker leaves these out when it proposes which of its events this service holds under its lane. Default: none.
  /// </summary>
  /// <param name="buckets">The buckets.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The own events, by bucket.</returns>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:OwnEventIds_AreTheOriginsOwnEventsOfTheBuckets_StoredOrArchivedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityOwnEventIdsAsync_WithoutProviderSupport_NamesNoneAsync</tests>
  Task<IReadOnlyList<IntegrityOwnEvent>> IntegrityOwnEventIdsAsync(
    IReadOnlyList<StreamDigest> buckets, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityOwnEvent>>([]);

  /// <summary>
  /// #2943: per bucket <paramref name="originServiceId"/> reports it holds under this service's lane, returns to the local
  /// lane the events held here under that origin in the bucket that are not among <paramref name="originOwn"/> (the
  /// origin's own events), only when they fold to exactly that bucket (both digest lanes, both id lanes and the count),
  /// with the bookkeeping <see cref="IntegrityRestoreProvenWrittenHereAsync"/> uses. Nothing moves otherwise. Default:
  /// nothing moves.
  /// </summary>
  /// <param name="originServiceId">The origin that reported the buckets.</param>
  /// <param name="originOwn">The origin's own events in those buckets, which the proposal leaves out.</param>
  /// <param name="buckets">The buckets the origin holds under this service's lane.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The events moved.</returns>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:RestoreByLane_ReturnsTheEventsThatFoldToTheOriginsBucket_AndNoneWhenTheyDoNotAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRestoreWrittenHereByLaneAsync_WithoutProviderSupport_MovesNothingAsync</tests>
  Task<int> IntegrityRestoreWrittenHereByLaneAsync(
    Guid originServiceId, IReadOnlyList<Guid> originOwn, IReadOnlyList<StreamDigest> buckets,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// #2657: returns to the local lane exactly the <paramref name="eventIds"/> still stored under
  /// <paramref name="originServiceId"/>, the origin that answered it holds them as received from this service, with the
  /// bookkeeping the written-here restoration uses (digests, sealed epochs, the held set, the repair ledger re-armed).
  /// Nothing else moves. Default: nothing moves.
  /// </summary>
  /// <param name="originServiceId">The origin that named the events.</param>
  /// <param name="eventIds">The events it named.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The events moved.</returns>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ReturnsTheNamedRows_WithTheirBookkeeping_AndNoOtherAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRestoreProvenWrittenHereAsync_WithoutProviderSupport_MovesNothingAsync</tests>
  Task<int> IntegrityRestoreProvenWrittenHereAsync(
    Guid originServiceId, IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// Counts the repair-ledger buckets whose answer is on its way at <paramref name="now"/> (a request left for them and
  /// neither its answer landed nor its timeout passed), reading no further than <paramref name="limit"/> (#2184). The
  /// paced repair drain stops claiming while the count is at <c>MaxOutstandingRepairAnswers</c>, because answers can land
  /// hours after their requests and a burst of late answers loads this service's store however slowly they were asked.
  /// Defaults to none for engines with no ledger.
  /// </summary>
  /// <param name="now">The drain's instant.</param>
  /// <param name="limit">The most the caller needs counted: its cap.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The buckets awaiting an answer, at most <paramref name="limit"/>.</returns>
  /// <docs>resilience/stream-integrity#outstanding-repair-answers-are-capped</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerPendingCountSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityCountAnswerPendingAsync_WithoutProviderSupport_CountsNothingAsync</tests>
  Task<int> IntegrityCountAnswerPendingAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// Records a committed redelivery bundle's answer when its children commit (#2029, #2033): the buckets it covered,
  /// and their type lane, stop waiting for it and are not asked for again until the next comparison; the buckets of a
  /// bundle that changed nothing (every event already stored and none adoptable), and any bucket with an event the
  /// store refused to restore, are marked as ones repair cannot change. Presence is judged here, at commit, because
  /// the deferred reconcile runs after the bundle's own children are stored and would count them as present.
  /// </summary>
  /// <param name="originServiceId">The origin the bundle names.</param>
  /// <param name="eventIds">The bundle's event ids.</param>
  /// <param name="commitSequences">Each event's origin commit sequence, parallel to <paramref name="eventIds"/>.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the bundle answered; null = unsupported or failed, and the reconcile judges the bundle as before.</returns>
  /// <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ABundleWhoseEventsWereAllStoredAlready_MarksTheBucketAtCommitAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ChildrenTheBundleJustBrought_AreAbsentAtCommit_ThoughAReconcileAfterTheyAreStoredFindsThemPresentAsync</tests>
  Task<IntegrityBundleAnswer?> IntegrityRecordBundleAnswerAsync(
    Guid originServiceId, IReadOnlyList<Guid> eventIds, IReadOnlyList<long?> commitSequences, DateTimeOffset now,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityBundleAnswer?>(null);

  /// <summary>
  /// <see cref="IntegrityRecordBundleAnswerAsync(Guid, IReadOnlyList{Guid}, IReadOnlyList{long?}, DateTimeOffset, CancellationToken)"/>
  /// for a bundle that says which window it answers (#2143): a bucket of a bundle that changed nothing is marked only
  /// when <paramref name="answeredWindow"/> covers the bucket's compared window (a whole-history bucket needs a
  /// whole-history answer) or the bundle carried the event the bucket is missing (#2103). Any other bucket is recorded
  /// as answered and stays repairable. A null window (an origin that predates it) marks as the overload without it
  /// does. The default ignores the window, as a store that cannot judge coverage behaves as before.
  /// </summary>
  /// <param name="originServiceId">The origin the bundle names.</param>
  /// <param name="eventIds">The bundle's event ids.</param>
  /// <param name="commitSequences">Each event's origin commit sequence, parallel to <paramref name="eventIds"/>.</param>
  /// <param name="answeredWindow">The window the bundle answers; null when the origin did not say.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The answer, or null when the store cannot record it.</returns>
  /// <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs</tests>
  Task<IntegrityBundleAnswer?> IntegrityRecordBundleAnswerAsync(
    Guid originServiceId, IReadOnlyList<Guid> eventIds, IReadOnlyList<long?> commitSequences,
    RedeliveryAnswerWindow? answeredWindow, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    IntegrityRecordBundleAnswerAsync(originServiceId, eventIds, commitSequences, now, cancellationToken);

  /// <summary>Batched <see cref="IntegrityMarkHealedAsync"/>. False = unsupported.</summary>
  /// <docs>resilience/stream-integrity</docs>
  Task<bool> IntegrityMarkHealedBatchAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// <see cref="IntegrityMarkHealedBatchAsync"/>, additionally returning each healed bucket's age
  /// in seconds (first sighting → heal) read from the rows the delete destroys — the per-stream
  /// time-to-reconcile at zero extra work. Null = unsupported (fall back to the ageless batch or
  /// singles); an empty list is a real answer (no tracked bucket matched).
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  Task<IReadOnlyList<double>?> IntegrityMarkHealedBatchWithAgesAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// Durable <see cref="IIntegrityRepairLedger.MarkTypesHealedWithAgesAsync"/>: forgets every ledger row of each
  /// (origin, tenant, type) in <paramref name="typeKeys"/>, the type lane and every per-stream row (a key's stream id is
  /// not read), and returns each forgotten row's age in seconds (first sighting to heal). Null = unsupported; an empty
  /// list is a real answer (no row of those types was tracked).
  /// </summary>
  /// <param name="originServiceId">The origin the types were proven complete for.</param>
  /// <param name="typeKeys">The proven (tenant, type) pairs.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ages of the rows forgotten, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-matching-type-heals-its-type-lane</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeHealSqlTests.cs</tests>
  Task<IReadOnlyList<double>?> IntegrityMarkTypesHealedWithAgesAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> typeKeys,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// Durable <see cref="IIntegrityRepairLedger.MarkUnhealableBatchAsync"/>: marks the tracked ledger rows of
  /// <paramref name="keys"/> as buckets repair cannot change, and returns the keys this call marked (a row already
  /// marked, or a key with no row, is not returned). Null = unsupported.
  /// </summary>
  /// <docs>resilience/stream-integrity#unhealable-buckets</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnhealableSqlTests.cs</tests>
  Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>?> IntegrityMarkUnhealableBatchAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, DateTimeOffset now,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>?>(null);

  /// <summary>
  /// <see cref="IntegrityMarkUnhealableBatchAsync(Guid, IReadOnlyList{IntegrityRepairLedger.DivergenceKey}, DateTimeOffset, CancellationToken)"/>
  /// for a redelivery that says which window it answered (#2143): only the rows whose compared window
  /// <paramref name="answeredWindow"/> covers, or whose missing event is among <paramref name="answeredEventIds"/>
  /// (#2103), are marked. The default ignores the window, as a store that cannot judge coverage behaves as before.
  /// </summary>
  /// <param name="originServiceId">The origin the redelivery names.</param>
  /// <param name="keys">The buckets the redelivery covered.</param>
  /// <param name="answeredWindow">The window the redelivery answered.</param>
  /// <param name="answeredEventIds">The events the redelivery carried.</param>
  /// <param name="now">The caller's clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The keys this call marked; null = unsupported.</returns>
  /// <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs</tests>
  Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>?> IntegrityMarkUnhealableBatchAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, RedeliveryAnswerWindow answeredWindow,
    IReadOnlyList<Guid> answeredEventIds, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    IntegrityMarkUnhealableBatchAsync(originServiceId, keys, now, cancellationToken);

  /// <summary>
  /// Reconciles the events of one redelivery bundle that this store already holds. An event stored before the
  /// store recorded origins (or stored without its origin commit sequence) has those columns empty, so
  /// origin-keyed verification counts it as missing however many times it is redelivered. Each such event adopts
  /// the origin identity the bundle carries: <paramref name="originServiceId"/> fills an empty origin, the event's
  /// sequence in <paramref name="commitSequences"/> fills an empty origin commit sequence, its integrity digest
  /// moves from the local lane to the origin's lane, and the sealed epochs it touched are refolded. An event that
  /// already carries a different origin is never changed. An event with an empty origin whose stored first hop
  /// names another service than <paramref name="originServiceName"/> was not authored by the origin (an event this
  /// service authored, which the origin's store had filed as its own), so it adopts nothing and is counted as
  /// <see cref="RedeliveredBucketPresence.RefusedForeignOrigin"/> (#1844); a first hop that carries no service identity
  /// adopts as above. Events the store does not hold are not reported; the bundle stores them as usual, unless the store
  /// refused to restore one past deduplication because its stream's earlier history was truncated here, which is
  /// counted as <see cref="RedeliveredBucketPresence.RefusedTruncated"/> (#1843).
  /// </summary>
  /// <param name="originServiceId">The origin the bundle names.</param>
  /// <param name="originServiceName">The origin's service name, from the bundle's first hop, compared with the stored
  /// first hop's service without case (one service's name can be configured with different casing on different
  /// hosts). Null, blank or the Unknown sentinel when the bundle carries none, which leaves the first-hop check
  /// nothing to compare, so the event adopts as when a stored hop has no service identity: refusing would leave that
  /// history requested forever.</param>
  /// <param name="eventIds">The bundle's event ids.</param>
  /// <param name="commitSequences">Each event's origin commit sequence, parallel to <paramref name="eventIds"/>;
  /// null when the origin had not stamped it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Per (stream, tenant, type) bucket, how many of the bundle's events the store held, how many of those
  /// adopted the origin identity, how many the first-hop check refused, and how many the store refused to restore;
  /// null = unsupported.</returns>
  /// <docs>resilience/stream-integrity#pre-stamp-history</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredOriginAdoptionSqlTests.cs</tests>
  Task<IReadOnlyList<RedeliveredBucketPresence>?> AdoptRedeliveredOriginAsync(
    Guid originServiceId, string? originServiceName, IReadOnlyList<Guid> eventIds, IReadOnlyList<long?> commitSequences,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<RedeliveredBucketPresence>?>(null);

  /// <summary>
  /// Reconciles many redelivery bundles at once (#2099), each as <see cref="AdoptRedeliveredOriginAsync"/> reconciles
  /// one, so that a backlog of recorded reconciles drains at the cost of the bundles rather than of the sealed epochs
  /// each one touches. Every bundle's streams are locked once, the fills are one update, and each sealed digest epoch
  /// that holds a moved event is refolded once for the whole batch. An event two bundles of the batch name adopts once,
  /// for the first bundle that can fill it; the other counts it present and not adopted, as a later call would.
  /// </summary>
  /// <param name="bundles">The bundles, in the order a sequence of single calls would have reconciled them.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Per bundle, in the order given, its buckets as <see cref="AdoptRedeliveredOriginAsync"/> returns them, with
  /// <see cref="RedeliveredBucketPresence.OriginsFilled"/> set; null = unsupported, and the caller reconciles each bundle
  /// on its own.</returns>
  /// <docs>resilience/stream-integrity#redelivery-reconciles-run-as-a-batch</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBatchReconcileCoordinatorTests.cs</tests>
  Task<IReadOnlyList<IReadOnlyList<RedeliveredBucketPresence>>?> ReconcileRedeliveredBundlesAsync(
    IReadOnlyList<RedeliveredBundle> bundles, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IReadOnlyList<RedeliveredBucketPresence>>?>(null);

  /// <summary>
  /// Records the domains an origin announced on its checkpoint as its claim set, replacing the claims it made before:
  /// a domain it no longer announces is given up, and an empty list gives up all of them (#2008). Domains key without
  /// case. A null <paramref name="requestTopic"/> keeps the request address already on record.
  /// </summary>
  /// <param name="ownerServiceId">The announcing origin's id.</param>
  /// <param name="ownerServiceName">The announcing origin's logical name.</param>
  /// <param name="requestTopic">The topic the origin consumes directed integrity requests on, when it announced one.</param>
  /// <param name="domains">The announced owned domains.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The claims other owners hold on the announced domains (the conflicts); empty when there are none or the
  /// store keeps no claims.</returns>
  /// <docs>resilience/stream-integrity#ownership-is-exchanged-on-the-checkpoint</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDomainClaimsSqlTests.cs</tests>
  Task<IReadOnlyList<IntegrityDomainClaim>> RecordIntegrityDomainClaimsAsync(
    Guid ownerServiceId, string ownerServiceName, string? requestTopic, IReadOnlyList<string> domains,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityDomainClaim>>([]);

  /// <summary>Every domain claim on record, conflicting ones included; build an <see cref="IntegrityDomainOwnership"/>
  /// from them to resolve owners (#2008).</summary>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The claims, ordered by domain and owner; empty when none are recorded or the store keeps no claims.</returns>
  /// <docs>resilience/stream-integrity#ownership-is-exchanged-on-the-checkpoint</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDomainClaimsSqlTests.cs:Record_StoresTheOwnersClaims_KeyedWithoutCaseAsync</tests>
  Task<IReadOnlyList<IntegrityDomainClaim>> GetIntegrityDomainClaimsAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityDomainClaim>>([]);

  /// <summary>
  /// Of <paramref name="eventIds"/>, each event this store holds whose stored first hop names a known origin, with that
  /// origin (#2867): the evidence the redelivery receive path weighs before the owner of a child's namespace.
  /// </summary>
  /// <param name="eventIds">The events to look up.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Each held event's first-hop origin; empty when none, or when the store keeps no origins.</returns>
  /// <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_ThroughTheCoordinator_AnswerTheHeldEventsAsync</tests>
  Task<IReadOnlyDictionary<Guid, Guid>> GetFirstHopOriginsAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(new Dictionary<Guid, Guid>());

  /// <summary>
  /// Which of <paramref name="eventIds"/> the handled ledger records as handled here, and when the ledger's coverage
  /// starts (#2273). A repaired event inside the coverage that the ledger does not hold was never handled here.
  /// </summary>
  /// <param name="eventIds">The repaired events' ids.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The handled subset and the coverage start; <see cref="HandledLedgerAnswer.NoLedger"/> (no coverage, so
  /// nothing can be proven never handled) for a store that keeps no ledger.</returns>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HandledLedgerSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:LookupHandledEvents_Default_HasNoLedgerAsync</tests>
  Task<HandledLedgerAnswer> LookupHandledEventsAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken = default) =>
    Task.FromResult(HandledLedgerAnswer.NoLedger);

  /// <summary>
  /// #2354: one batch of the operational retention sweep. For every Rolling table the operational retention covers,
  /// removes up to <paramref name="batchSize"/> rows that are closed and older than their category's resting period in
  /// <paramref name="retention"/>, and reports what is left. A category missing from <paramref name="retention"/> removes
  /// nothing and is still reported. Default: nothing swept, for engines without the tables.
  /// </summary>
  /// <param name="retention">Each category's resting period.</param>
  /// <param name="batchSize">Rows removed per table at most.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>One result per swept table.</returns>
  /// <docs>operations/infrastructure/operational-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:Coordinator_SweepOperationalRetentionAsync_DrivesTheSqlFunctionAsync</tests>
  Task<IReadOnlyList<Whizbang.Core.Workers.OperationalRetentionSweepResult>> SweepOperationalRetentionAsync(
    IReadOnlyDictionary<Whizbang.Core.Workers.OperationalCategory, TimeSpan> retention, int batchSize,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Whizbang.Core.Workers.OperationalRetentionSweepResult>>([]);

  /// <summary>
  /// Keeps the handled ledger to <paramref name="keep"/> (#2273): first moves the ledger's coverage start up to
  /// <paramref name="now"/> minus <paramref name="keep"/>, then removes the records of events older than that from the
  /// rows a partition drop does not remove. Coverage moves before anything is removed, so no reader ever sees a window
  /// with records missing as complete.
  /// </summary>
  /// <param name="now">The moment the sweep runs at.</param>
  /// <param name="keep">How long records are kept: the configured repair receptor lookback.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The records removed; zero for a store that keeps no ledger.</returns>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HandledLedgerSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:SweepHandledLedger_Default_RemovesNothingAsync</tests>
  Task<long> SweepHandledLedgerAsync(DateTimeOffset now, TimeSpan keep, CancellationToken cancellationToken = default) =>
    Task.FromResult(0L);

  /// <summary>
  /// The next batch of the re-attribution walk (#2008): the rows after the walk's durable cursor by commit sequence, at
  /// most <paramref name="maxEvents"/> of them, and the distinct types among them that carry no origin. A fingerprint
  /// other than the one the walk last ran under restarts the walk from the beginning.
  /// </summary>
  /// <param name="ownershipFingerprint">The fingerprint of the ownership map and this service's owned domains
  /// (<see cref="IntegrityDomainOwnership.Fingerprint"/>).</param>
  /// <param name="maxEvents">The most rows the batch scans.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The batch (empty, at the cursor, once the walk has caught up); null when the store cannot re-attribute.</returns>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Window_IsTheNextBatchByCommitSequence_WithTheTypesThatHaveNoOriginAsync</tests>
  Task<OriginReattributionWindow?> GetOriginReattributionWindowAsync(
    string ownershipFingerprint, int maxEvents, CancellationToken cancellationToken = default) =>
    Task.FromResult<OriginReattributionWindow?>(null);

  /// <summary>
  /// Applies one re-attribution batch (#2008): rows without an origin whose type has a known owner take it as origin
  /// (unless their stored first hop names a third service), move to the owner's digest lane, refold sealed local
  /// epochs and re-arm the owner's ledger buckets they land in; rows of a type with no known owner are counted. The
  /// cursor moves to the batch's ceiling only if it still reads the batch's floor.
  /// </summary>
  /// <param name="batch">The window and its non-owned types with their owners.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>What the batch did; null when the store cannot re-attribute.</returns>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ARowAnotherServiceOwns_TakesTheOwnerAsOrigin_AndItsDigestMovesLanesAsync</tests>
  Task<OriginReattributionResult?> ReattributeOriginsAsync(
    OriginReattributionBatch batch, CancellationToken cancellationToken = default) =>
    Task.FromResult<OriginReattributionResult?>(null);

  /// <summary>
  /// Records a stream-integrity delivery for the maintainer's drain (#2001). Recorded once: a delivery whose
  /// <paramref name="deliveryId"/> is already recorded is left as it is.
  /// </summary>
  /// <param name="deliveryId">The delivery's identity, derived from its type and payload (<c>IntegrityDeliveryId</c>).</param>
  /// <param name="deliveryType">Which registered handler runs it.</param>
  /// <param name="payload">The delivery as JSON.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether it was recorded now or already; <see cref="IntegrityDeliveryEnqueueResult.Unsupported"/> when the
  /// store cannot record deliveries, and the caller handles the delivery inline, as before.</returns>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDeliverySqlTests.cs:Enqueue_TheSameDeliveryTwice_RecordsItOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityDeliveryCoordinatorDefaultsTests.cs:ACoordinatorWithoutTheQueue_ReportsUnsupported_AndIsInertAsync</tests>
  Task<IntegrityDeliveryEnqueueResult> EnqueueIntegrityDeliveryAsync(
    Guid deliveryId, string deliveryType, string payload, CancellationToken cancellationToken = default) =>
    Task.FromResult(IntegrityDeliveryEnqueueResult.Unsupported);

  /// <summary>
  /// Leases up to <paramref name="maxDeliveries"/> due integrity deliveries in arrival order, skipping rows another
  /// drain holds, and makes each one not due again for <paramref name="lease"/>, so a drain that overlaps this one
  /// while the maintainer duty fails over does not take them too.
  /// </summary>
  /// <param name="maxDeliveries">The most to lease.</param>
  /// <param name="lease">How long the leased deliveries stay invisible to another drain.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The leased deliveries, oldest first; empty when none is due or the store has no queue.</returns>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDeliverySqlTests.cs:Lease_ReturnsDueDeliveriesInArrivalOrder_AndPushesThemOutByTheLeaseAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDeliverySqlTests.cs:Lease_SkipsADeliveryAnotherDrainHoldsLockedAsync</tests>
  Task<IReadOnlyList<IntegrityDelivery>> LeaseIntegrityDeliveriesAsync(
    int maxDeliveries, TimeSpan lease, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityDelivery>>([]);

  /// <summary>Deletes an integrity delivery the drain handled, or dropped.</summary>
  /// <param name="deliveryId">The delivery.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDeliverySqlTests.cs:Complete_DeletesTheDeliveryAsync</tests>
  Task CompleteIntegrityDeliveryAsync(Guid deliveryId, CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Records a failed attempt of an integrity delivery: counts it, keeps <paramref name="failure"/>, and holds the
  /// delivery back for <paramref name="backoff"/>.
  /// </summary>
  /// <param name="deliveryId">The delivery.</param>
  /// <param name="failure">What failed, for an operator.</param>
  /// <param name="backoff">How long before it is due again.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDeliverySqlTests.cs:Fail_CountsTheAttempt_KeepsTheError_AndHoldsItForTheBackoffAsync</tests>
  Task FailIntegrityDeliveryAsync(
    Guid deliveryId, string failure, TimeSpan backoff, CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Forgets the repair-ledger rows of event types this service does not consume (#2058): a type nothing here consumes
  /// is never stored here, so every bucket of it reads as a deficit no repair can heal (the redelivery is discarded at
  /// the receive boundary). Run by the integrity audit each cycle with the consumed set, so a ledger recorded before the
  /// audit was narrowed, or before a consumer was removed, heals itself. A null list forgets nothing. Defaults to
  /// nothing forgotten for engines with no ledger.
  /// </summary>
  /// <param name="consumedEventTypes">The event types this service consumes, in the assembly-qualified wire form.</param>
  /// <param name="absorbedNamespaces">The event namespaces this service absorbs (lowercase): their types are stored
  /// here whether or not anything consumes them, so their rows are kept.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The ledger rows forgotten.</returns>
  /// <docs>resilience/stream-integrity#the-integrity-surface-is-what-the-service-consumes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerForgetUnconsumedSqlTests.cs</tests>
  Task<int> IntegrityForgetUnconsumedEventTypesAsync(
    IReadOnlyList<string> consumedEventTypes, IReadOnlyCollection<string> absorbedNamespaces,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// Forgets the repair-ledger rows recorded under an origin that does not own the row's event type. An origin's answer
  /// leaves out every type it does not own (#2008), so such a row is never compared again: it can neither heal nor clear,
  /// and with repair on it is marked unhealable and holds the unhealed gauge up for good. Rows like these were written
  /// before comparisons ignored a non-owner's digests (#2032), when a service still reported events it had only received
  /// as its own. Run by the integrity audit each cycle: every distinct (origin, type) pair the ledger holds is judged
  /// once by <paramref name="isNotAuthoritative"/> (the audit passes
  /// <see cref="IntegrityDomainOwnership.IsNotAuthoritative"/>), and every row of a judged pair is forgotten. The judge
  /// also receives the pair's own last report (the latest report across its rows, never the origin's checkpoint, #2703),
  /// so the audit forgets the rows of a type no service owns once their origin has been silent about it past
  /// <c>UnownedTypeOriginSilenceDays</c> (#2185): no owner can repair them and their origin no longer answers. A repair
  /// answer that names types its origin does not serve forgets that origin's rows of them the same way (#2703). Defaults
  /// to nothing forgotten for engines with no ledger.
  /// </summary>
  /// <param name="isNotAuthoritative">The judge, given the origin, the type and the pair's last report: true when no
  /// owner will ever answer the pair's rows.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The ledger rows forgotten.</returns>
  /// <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
  /// <docs>resilience/stream-integrity#a-type-no-service-owns</docs>
  /// <docs>resilience/stream-integrity#an-origin-answers-every-request</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerForgetNonOwnerSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnownedAgeOutSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityForgetNonOwnerLedgerRowsAsync_WithoutProviderSupport_ForgetsNothingAsync</tests>
  Task<int> IntegrityForgetNonOwnerLedgerRowsAsync(
    Func<Guid, string, DateTimeOffset, bool> isNotAuthoritative, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// Reads the ledger as a gauge: unhealed buckets, how many have spent their repair budget, and
  /// the age of the oldest; the answer states and the integrity delivery queue; and the deficit
  /// events left to heal with the unhealable buckets (#2203). Defaults to "nothing to report" for
  /// engines with no ledger.
  /// </summary>
  /// <param name="maxRepairAttempts">The repair budget, so the query can count who has spent it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  Task<Observability.LedgerGaugeSnapshot> GetIntegrityLedgerSummaryAsync(
    int maxRepairAttempts, CancellationToken cancellationToken = default) =>
    Task.FromResult(Observability.LedgerGaugeSnapshot.Empty);

  /// <summary>
  /// Reads the open repair backlog for its gauges (#2256): the ledger's buckets counted once per origin and state, and
  /// the depth of the integrity delivery queue, in one grouped read. Only the instance whose turn it is to do the
  /// maintainer's work asks (<see cref="Startup.MaintainerDuty"/>), so N instances do not each count the same shared
  /// ledger. Defaults to <see cref="Observability.LedgerBacklogSnapshot.NotReported"/> for engines with no ledger: no
  /// series, never a zero that reads as a healed service.
  /// </summary>
  /// <param name="maxRepairAttempts">The repair budget, so a bucket that has spent it reads as exhausted.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The reading, or the not-reported reading.</returns>
  /// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBacklogSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetIntegrityLedgerBacklogAsync_WithoutProviderSupport_ReportsNothingAsync</tests>
  Task<Observability.LedgerBacklogSnapshot> GetIntegrityLedgerBacklogAsync(
    int maxRepairAttempts, CancellationToken cancellationToken = default) =>
    Task.FromResult(Observability.LedgerBacklogSnapshot.NotReported);

  /// <summary>
  /// Reads the seal gauges' reading (#2365): per lane, the sequence below which every digest epoch is sealed and the
  /// seconds since that frontier last advanced, and the share of the epochs sealed within <paramref name="lookback"/>
  /// the seal re-check covered within <paramref name="recheckEvery"/>. Read by the maintainer duty's holder. Defaults to
  /// <see cref="Observability.IntegritySealReading.NotReported"/> for engines with no epochs: no series, never a zero.
  /// </summary>
  /// <param name="lookback"><c>SealRecheck:Lookback</c>.</param>
  /// <param name="recheckEvery"><c>SealRecheck:RecheckEvery</c>.</param>
  /// <param name="now">The reading's clock.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The reading, or the not-reported reading.</returns>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegritySealReadingSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetIntegritySealReadingAsync_WithoutProviderSupport_ReportsNothingAsync</tests>
  Task<Observability.IntegritySealReading> GetIntegritySealReadingAsync(
    TimeSpan lookback, TimeSpan recheckEvery, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult(Observability.IntegritySealReading.NotReported);

  /// <summary>
  /// Adds the ledger buckets one instance opened and closed to the service's shared per-minute tally (#2261), and prunes
  /// the minutes before <paramref name="keepSince"/> in the same call. Every instance writes its own counts, so the
  /// repair progress and ETA read from the tally are per service and outlive a restart. Defaults to false (not written)
  /// for engines with no ledger; the caller then keeps its counts for the next attempt.
  /// </summary>
  /// <param name="at">This instance's clock; the counts land in its minute.</param>
  /// <param name="opened">Buckets opened since the last write.</param>
  /// <param name="closed">Buckets closed since the last write.</param>
  /// <param name="keepSince">Minutes before this are removed.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>Whether the counts were written.</returns>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCompletionSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityAddLedgerTallyAsync_WithoutProviderSupport_WritesNothingAsync</tests>
  Task<bool> IntegrityAddLedgerTallyAsync(
    DateTimeOffset at, long opened, long closed, DateTimeOffset keepSince, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// Reads the service's ledger buckets opened and closed since <paramref name="since"/> from the shared tally (#2261),
  /// for <c>repair_close_ratio_percent</c> and <c>backlog_eta_seconds</c>. Defaults to null (no reading) for engines with no
  /// ledger: the gauges then report no series, never a zero.
  /// </summary>
  /// <param name="since">The window's start.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The window's counts, or null.</returns>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCompletionSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetIntegrityLedgerTallyAsync_WithoutProviderSupport_ReportsNothingAsync</tests>
  Task<IntegrityLedgerTally?> GetIntegrityLedgerTallyAsync(DateTimeOffset since, CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityLedgerTally?>(null);

  /// <summary>
  /// Tier-2 deep maintenance (E1 #13b3): prunes ANCIENT ephemeral event-store pointers whose bodies the
  /// tier-1 reaper already deleted — keeping the NEWEST pointer per stream so the ephemeral rebuild guard
  /// and the perspective cursor's last-event target survive the prune. The backing implementation is
  /// OPT-IN (disabled by default) and self-gated to a long interval, so calling this every maintenance
  /// cycle is cheap; it only actually prunes when enabled AND due. Default: unsupported no-op (engines
  /// without the ephemeral body offload have nothing to prune).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Rows pruned plus a status string (<c>disabled</c> | <c>not due</c> | <c>ok</c> | …).</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>

  Task<EphemeralPointerPruneResult> PruneAncientEphemeralPointersAsync(
    CancellationToken cancellationToken = default) =>
    Task.FromResult(new EphemeralPointerPruneResult(0, "unsupported"));

  /// <summary>
  /// Advances the digest-epoch closure frontier (migration 092): folds every closable epoch —
  /// settled max beyond it AND no unsettled event inside its range — into immutable
  /// <c>wh_digest_epochs</c> bucket rows, up to <paramref name="maxEpochs"/> across all lanes.
  /// Called from the maintenance cycle (<see cref="DigestEpochClosureCycle"/>, #3087: one epoch per call, up to the
  /// cycle's cap); the epoch substrate is inert without this.
  /// </summary>
  /// <param name="settleSeconds">The settle window — MUST equal the audit's
  /// (<see cref="StreamIntegrityOptions.AuditSettleWindowMinutes"/> in seconds), or a seal could
  /// disagree with a manifest folded over the same range.</param>
  /// <param name="maxEpochs">Cap on epochs closed this call, bounding the cycle's recompute work.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// Epochs closed, or <c>-1</c> for engines without the substrate. The sentinel is deliberate:
  /// this is a default interface method, and a default that returned a plausible <c>0</c> would
  /// make a missed override look exactly like a healthy idle system (the same silent-fallback
  /// hazard the byte-budget overload documented).
  /// </returns>
  /// <docs>resilience/stream-integrity</docs>

  Task<int> CloseDigestEpochsAsync(
    int settleSeconds, int maxEpochs, CancellationToken cancellationToken = default) =>
    Task.FromResult(-1);

  /// <summary>
  /// #2353: <see cref="CloseDigestEpochsAsync(int, int, CancellationToken)"/> with the configured epoch width
  /// (<see cref="SealingOptions.EpochWidth"/>): the width is written to the store's <c>integrity_epoch_width</c> setting
  /// first, so a lane met for the first time pins it. A lane already pinned keeps its own width. Default: the call
  /// without a width, for engines that keep the width elsewhere.
  /// </summary>
  /// <param name="settleSeconds">The settle window, which must equal the audit's.</param>
  /// <param name="maxEpochs">Cap on epochs closed this call.</param>
  /// <param name="epochWidth">The width a lane met for the first time is pinned at.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Epochs closed, or <c>-1</c> for engines without the substrate.</returns>
  /// <docs>resilience/stream-integrity#sealing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:Coordinator_CloseDigestEpochsAsync_WithAWidth_SetsItForLanesClosedFromNowOnAsync</tests>
  Task<int> CloseDigestEpochsAsync(
    int settleSeconds, int maxEpochs, long epochWidth, CancellationToken cancellationToken = default) =>
    CloseDigestEpochsAsync(settleSeconds, maxEpochs, cancellationToken);

  /// <summary>
  /// #3087: one closure statement of a maintenance cycle (<see cref="DigestEpochClosureCycle"/>): closes up to
  /// <paramref name="maxEpochs"/> epochs, where an epoch found blocked by an unsettled event counts against the budget as
  /// the read it is, never visits a lane in <paramref name="skipLanes"/>, and reports the lanes it found blocked so the
  /// cycle's later statements skip them. With a width, the width is written first, as
  /// <see cref="CloseDigestEpochsAsync(int, int, long, CancellationToken)"/> writes it. Default: the call without the skip
  /// list, reporting no blocked lane, for engines without the substrate.
  /// </summary>
  /// <param name="settleSeconds">The settle window, which must equal the audit's.</param>
  /// <param name="maxEpochs">Cap on epochs read this call, closed or found blocked.</param>
  /// <param name="epochWidth">The width a lane met for the first time is pinned at; null writes none.</param>
  /// <param name="skipLanes">Lanes the cycle's earlier statements found blocked.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The epochs closed and the lanes found blocked.</returns>
  /// <docs>resilience/stream-integrity#sealing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DigestEpochSqlTests.cs:Coordinator_ACycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:DigestEpochClosureCycle_WithoutProviderSupport_ClosesNothingAsync</tests>
  async Task<DigestEpochClosure> CloseDigestEpochsAsync(
      int settleSeconds, int maxEpochs, long? epochWidth, IReadOnlyCollection<Guid> skipLanes,
      CancellationToken cancellationToken = default) {
    var closed = epochWidth is { } width
      ? await CloseDigestEpochsAsync(settleSeconds, maxEpochs, width, cancellationToken).ConfigureAwait(false)
      : await CloseDigestEpochsAsync(settleSeconds, maxEpochs, cancellationToken).ConfigureAwait(false);
    return new DigestEpochClosure(closed, []);
  }

  /// <summary>
  /// #3087: re-checks the next batch of queued sealed received epochs (migration 593's heal queue), refolding those that
  /// drifted, with the store's <c>integrity_epoch_heal_per_cycle</c> budget (default 8). Its own statement, run once per
  /// maintenance cycle beside the cycle's closures (<see cref="DigestEpochClosureCycle"/>), so the closures, one epoch per
  /// statement, never carry the heal's refolds. Default: nothing to heal, for engines without the substrate.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Epochs refolded, or <c>-1</c> for engines without the substrate.</returns>
  /// <docs>resilience/stream-integrity#healing-epochs-that-drifted</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:Closing_HealsTheQueue_WithTheConfiguredBudget_BesideTheEpochsItClosesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:DigestEpochClosureCycle_WithoutProviderSupport_ClosesNothingAsync</tests>
  Task<int> HealQueuedDigestEpochsAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult(-1);

  /// <summary>
  /// #3219: drains the sealed-epoch refold queue (#3205): up to <paramref name="maxEpochs"/> distinct queued epochs, oldest
  /// first, each under a lock it only tries (an epoch another transaction is refolding stays queued), refolding the ones
  /// whose fold drifted and advancing the origin generation once when a local sealed epoch was rewritten. It reports what
  /// it drained and what still waits, and records the epochs that waited longer than <paramref name="staleAfter"/> as the
  /// service's health fact <see cref="Observability.IntegrityHealthFacts.SEALED_EPOCH_REFOLDS_UNDRAINED"/>. Called by
  /// every running instance on every maintenance tick, whatever the integrity options and however busy the service is,
  /// because a commit queues wherever a sealed epoch exists. Default: no reading, for engines without the queue.
  /// </summary>
  /// <param name="maxEpochs">The most distinct epochs this call drains.</param>
  /// <param name="staleAfter">How long an epoch may wait before it counts as not draining.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The drain's reading, or <see cref="SealedEpochRefoldDrain.NotReported"/>.</returns>
  /// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:TheDrain_RefoldsAQueuedReceivedEpoch_AndReportsWhatItDrainedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:DrainSealedEpochRefoldsAsync_WithoutProviderSupport_ReportsNothingAsync</tests>
  Task<SealedEpochRefoldDrain> DrainSealedEpochRefoldsAsync(
      int maxEpochs, TimeSpan staleAfter, CancellationToken cancellationToken = default) =>
    Task.FromResult(SealedEpochRefoldDrain.NotReported);

  /// <summary>
  /// #2363: whether a cut (a truncate, close the books, an archive, an end-of-life cut) waits until the history it removes
  /// is sealed here, and, for this service's own history, until every consumer reported having verified it. Written to
  /// the store's <c>integrity_cut_waits_for_seal</c> and <c>integrity_cut_waits_for_consumers</c> settings, only when
  /// they change. The maintenance cycle writes them from <see cref="SealingOptions.Enabled"/> and
  /// <see cref="SealingOptions.CutWaitsForConsumers"/>, so turning sealing off never leaves a cut waiting for a seal that
  /// cannot come. Default: nothing to write, for engines whose cuts carry no digest.
  /// </summary>
  /// <param name="waitForSeal">A cut waits for this service's seal.</param>
  /// <param name="waitForConsumers">A cut of this service's own history also waits for every consumer's reported seal.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the settings are written.</returns>
  /// <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestCoordinatorTests.cs:Coordinator_SetCutGatesAsync_WritesBothSettings_AndAChangeAsync</tests>
  Task SetCutGatesAsync(bool waitForSeal, bool waitForConsumers, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2363: records the seal a consumer reported with a windowed manifest request (its <c>SinceSequence</c>): how far it
  /// has verified this service's history. Read by the cut gate when <see cref="SealingOptions.CutWaitsForConsumers"/> is
  /// on. Default: nothing to record.
  /// </summary>
  /// <param name="requesterService">The consumer service that asked.</param>
  /// <param name="sealedThrough">The exclusive end of what it has verified.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the seal is recorded.</returns>
  /// <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestCoordinatorTests.cs:Coordinator_RecordConsumerSealAsync_RecordsWhatTheConsumerVerifiedAsync</tests>
  Task RecordConsumerSealAsync(string requesterService, long sealedThrough, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2363: the resting period of carried detail. Clears the per-stream carried part of up to
  /// <paramref name="batchSize"/> digest buckets whose last cut is older than <paramref name="olderThan"/>; the bucket's
  /// digest stays, and the epochs keep what was removed. Default: nothing to clear.
  /// </summary>
  /// <param name="olderThan">The <see cref="Whizbang.Core.Workers.OperationalCategory.CarriedDetail"/> resting period.</param>
  /// <param name="batchSize">Buckets cleared at most.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The buckets cleared.</returns>
  /// <docs>resilience/stream-integrity#carried-detail-rests-then-rolls-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestCoordinatorTests.cs:Coordinator_RollOffCarriedDetailAsync_ClearsOnlyDetailPastItsRestAsync</tests>
  Task<int> RollOffCarriedDetailAsync(TimeSpan olderThan, int batchSize, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// The lane's SETTLED maximum sequence — the watermark ceiling for negotiated-scope answers
  /// (#80-B). An answer must never claim coverage of an unsettled sequence, or the asker could
  /// seal over an in-flight delivery. Null = unsupported (engines without sequence lanes) or
  /// nothing settled; callers treat both as "cannot window".
  /// </summary>
  /// <param name="originServiceId">Null = the local lane (own emissions); a value = the received
  /// lane for that origin, measured on the ORIGIN's sequence.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task<long?> GetIntegritySettledMaxAsync(
    Guid? originServiceId, TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// Negotiated-scope type-level digest read (#80-B): folds only the window
  /// <c>[sinceSequence, untilSequence)</c>. Epochs fully inside the window contribute their
  /// SEALED fold (authoritative); partially covered epochs fold live over just the covered
  /// fringe — a seal is indivisible. <see cref="WindowedDigestResult.ComputedThrough"/> is the
  /// exclusive end actually covered, capped at the settled max. Null return = the engine cannot
  /// window (no substrate) — the caller answers unwindowed rather than silently wrong.
  /// </summary>
  /// <param name="originServiceId">Null = the local lane; a value = that origin's received lane.</param>
  /// <param name="eventTypes">Types to fold (null = all).</param>
  /// <param name="sinceSequence">Inclusive window start — the asker's current watermark.</param>
  /// <param name="untilSequence">Exclusive window end; null = through the settled max.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task<WindowedDigestResult?> ComputeTypeDigestsWindowedAsync(
    Guid? originServiceId, IReadOnlyList<string>? eventTypes,
    long sinceSequence, long? untilSequence, TimeSpan settleWindow,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<WindowedDigestResult?>(null);

  /// <summary>
  /// Negotiated-scope stream-level digest read (#80-B): the drill-down granularity, bounded on
  /// BOTH cursor dimensions — the sequence window <c>[sinceSequence, untilSequence)</c> and a
  /// stream-id page (<paramref name="resumeAfterStreamId"/> + <paramref name="maxDigests"/>).
  /// A non-null <see cref="WindowedDigestResult.ResumeAfterStreamId"/> in the result means the
  /// window is NOT complete: ask again from there, and never advance a seal past a partial
  /// window. Null return = the engine cannot window.
  /// </summary>
  /// <param name="originServiceId">Null = the local lane; a value = that origin's received lane.</param>
  /// <param name="eventTypes">Types to fold (null = all).</param>
  /// <param name="sinceSequence">Inclusive window start — the asker's current watermark.</param>
  /// <param name="untilSequence">Exclusive window end; null = through the settled max.</param>
  /// <param name="resumeAfterStreamId">Page start: only streams ABOVE this id (null = from the first).</param>
  /// <param name="maxDigests">The asker's page bound — whole streams are paged, never split.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The parameters are the window being asked for: origin, event types, the sequence range, the paging cursor and its bound, and the settle horizon. A request object would become public API in Core and would have to be versioned alongside the method.")]
  Task<WindowedDigestResult?> ComputeStreamDigestsWindowedAsync(
    Guid? originServiceId, IReadOnlyList<string>? eventTypes,
    long sinceSequence, long? untilSequence, Guid? resumeAfterStreamId, int maxDigests,
    TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<WindowedDigestResult?>(null);

  /// <summary>
  /// #3034: whether this store counts its archived history in a stream-level window
  /// (<see cref="ComputeStreamDigestsWindowedCountingArchivedAsync"/> as an origin,
  /// <see cref="ComputeStreamDigestsForChunkCountingArchivedAsync"/> as a consumer). A consumer asks an origin to count its
  /// archived history (<see cref="RequestIntegrityManifest.CountsArchivedHistory"/>) only when it counts its own. The
  /// default is false: such a store asks and answers live history only, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ArchivedHistoryInWindows_WithoutProviderSupport_IsNeitherCountedNorAskedForAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_TheCoordinator_FoldsThroughTheArchivedWindow_AndSaysItCountsArchivedHistoryAsync</tests>
  bool CountsArchivedHistoryInWindows => false;

  /// <summary>
  /// #3052: of <paramref name="streamIds"/>, the streams this service purged (a purge marker or a kept position): no
  /// answer from this service can bring their purged events back. An origin names them on its answer's last bundle
  /// (<see cref="Whizbang.Core.Minting.RedeliveryComposite.PurgedStreamIds"/>) when the answer carried none of their
  /// events. The default names none, as an engine that keeps no purge record.
  /// </summary>
  /// <param name="streamIds">The streams a redelivery request named that its answer did not reach.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The purged streams among them.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs</tests>
  Task<IReadOnlyList<Guid>> IntegrityPurgedStreamsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([]);

  /// <summary>
  /// #3052: marks this service's repair-ledger deficit rows of <paramref name="streamIds"/> under
  /// <paramref name="originServiceId"/> as ones repair cannot change, because the origin answered that it purged those
  /// streams: no answer will bring their missing events. Returns the rows this call marked (a row already marked is not
  /// returned), so each is reported once. A marked row stops being requested and is reported again only if either side's
  /// digest changes. The default marks none.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="streamIds">The streams it said it purged.</param>
  /// <param name="now">The mark's instant.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows marked.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs</tests>
  Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>> IntegrityMarkPurgedStreamsUnhealableAsync(
    Guid originServiceId, IReadOnlyList<Guid> streamIds, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>>([]);

  /// <summary>
  /// #3052: whether a window's type-level mismatch is exactly what this service has recorded as lost: the per-stream
  /// ledger rows of the (tenant, type) under <paramref name="originServiceId"/> that repair cannot change, over their
  /// windows inside <c>[sinceSequence, untilSequence)</c>, account for the whole difference (both hash lanes and the
  /// count). Such a window is not drilled down again: every stream it would name is already recorded. Any other
  /// difference beside them (a new gap, a changed digest) and the answer is false. The default is false.
  /// </summary>
  /// <param name="originServiceId">The origin compared.</param>
  /// <param name="tenantScope">The tenant; null for none.</param>
  /// <param name="eventType">The type.</param>
  /// <param name="sinceSequence">Inclusive window start.</param>
  /// <param name="untilSequence">Exclusive window end.</param>
  /// <param name="differenceLo">The origin's lane 0 XOR this service's.</param>
  /// <param name="differenceHi">The origin's lane 1 XOR this service's.</param>
  /// <param name="differenceCount">The origin's count minus this service's.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the recorded losses account for the whole difference.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The window's key (origin, tenant, type), its range, and the difference to account for (two lanes and a count).")]
  Task<bool> IntegrityWindowMismatchIsRecordedLossAsync(
    Guid originServiceId, string? tenantScope, string eventType, long sinceSequence, long untilSequence,
    long differenceLo, long differenceHi, long differenceCount, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// #3054: of <paramref name="streamIds"/>, the streams whose archived history this service cannot place in a window: its
  /// archive holds a row of the stream with neither an origin nor a commit sequence (a prefix truncate's archive before it
  /// kept each event's place). A stream-level answer names them (<see cref="IntegrityManifest.UncomparableStreamIds"/>).
  /// The default names none, as an engine whose archive keeps every event's place.
  /// </summary>
  /// <param name="streamIds">The streams an answer names.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams among them that cannot be compared.</returns>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:UncomparableStreams_WithoutProviderSupport_NameRecordAndExplainNothingAsync</tests>
  Task<IReadOnlyList<Guid>> IntegrityUnplaceableArchivedStreamsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([]);

  /// <summary>
  /// #3054: records, under <paramref name="originServiceId"/>, each stream its stream-level answer named as one it cannot
  /// compare: a repair-ledger row each, never a deficit, marked as a loss no repair changes, so no repair asks for it and the
  /// ledger re-check leaves it alone. Pairs by position: <paramref name="originDigests"/> are the answer's digests of those
  /// streams, <paramref name="localDigests"/> this service's (null where it holds none). Returns the rows this call recorded
  /// (a row recorded so already is not returned), so each is reported once. The default records none.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="originDigests">The answer's digests of the streams it cannot compare.</param>
  /// <param name="localDigests">This service's digests of the same buckets, or null.</param>
  /// <param name="windowSince">The answer's window start.</param>
  /// <param name="windowUntil">The answer's window end (exclusive).</param>
  /// <param name="now">The record's instant.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows recorded.</returns>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:UncomparableStreams_WithoutProviderSupport_NameRecordAndExplainNothingAsync</tests>
  Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>> IntegrityRecordUncomparableStreamsAsync(
    Guid originServiceId, IReadOnlyList<StreamDigest> originDigests, IReadOnlyList<StreamDigest?> localDigests,
    long windowSince, long windowUntil, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>>([]);

  /// <summary>
  /// #3010: records, under <paramref name="originServiceId"/>, each equal-count, different-fold stream bucket of a windowed
  /// stream-level answer that an earlier audit already reported with exactly the same digests (paired by position, as
  /// <see cref="IntegrityRecordUncomparableStreamsAsync"/>): a difference no redelivery changes and nothing else changed
  /// either, recorded as a stream that cannot be compared, so its window is not drilled into every audit. A difference seen
  /// once, or one whose digests moved since, is not recorded: the engine may still be resolving it. Returns the rows this
  /// call recorded, and those an earlier call recorded with the same digests (so each is left out of every report, and
  /// warned about once). The default records none.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="originDigests">The answer's digests of the equal-count, different-fold buckets.</param>
  /// <param name="localDigests">This service's digests of the same buckets.</param>
  /// <param name="windowSince">The answer's window start.</param>
  /// <param name="windowUntil">The answer's window end (exclusive).</param>
  /// <param name="now">The record's instant.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows recorded now or before, each saying which.</returns>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:SettledIdentityDifferences_WithoutProviderSupport_RecordNothingAsync</tests>
  Task<IReadOnlyList<SettledIdentityDifference>> IntegrityRecordSettledIdentityDifferencesAsync(
    Guid originServiceId, IReadOnlyList<StreamDigest> originDigests, IReadOnlyList<StreamDigest?> localDigests,
    long windowSince, long windowUntil, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<SettledIdentityDifference>>([]);

  /// <summary>
  /// #3054: whether a window's type-level mismatch is the difference the streams the origin cannot compare were learned to
  /// explain. With such a stream recorded in the window, the difference is learned once the window's drill-down is done (no
  /// stream row of the type still open in it, no drill-down cursor of it kept); a learned difference that no longer
  /// matches is forgotten, so the window is drilled again and anything new in it is named. Such a window is not drilled down
  /// again and stays unsealed. The default is false.
  /// </summary>
  /// <param name="originServiceId">The origin compared.</param>
  /// <param name="tenantScope">The tenant; null for none.</param>
  /// <param name="eventType">The type.</param>
  /// <param name="sinceSequence">Inclusive window start.</param>
  /// <param name="untilSequence">Exclusive window end.</param>
  /// <param name="differenceLo">The origin's lane 0 XOR this service's.</param>
  /// <param name="differenceHi">The origin's lane 1 XOR this service's.</param>
  /// <param name="differenceCount">The origin's count minus this service's.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True when the streams the origin cannot compare explain the whole difference.</returns>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:UncomparableStreams_WithoutProviderSupport_NameRecordAndExplainNothingAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The window's key (origin, tenant, type), its range, and the difference to explain (two lanes and a count).")]
  Task<bool> IntegrityWindowMismatchIsUncomparableAsync(
    Guid originServiceId, string? tenantScope, string eventType, long sinceSequence, long untilSequence,
    long differenceLo, long differenceHi, long differenceCount, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// #3034: <see cref="ComputeStreamDigestsWindowedAsync"/> over this service's own lane, counting in each stream's digest
  /// the stream's history held only in the archive: events archived to the archive table, and events archived to an object
  /// store whose positions are indexed, where the index accounts for every event the stream's cut carried (so an event the
  /// digests leave out is never counted). A stream with a superseding event in its archive is counted live only, as before.
  /// Null when this engine cannot; the origin then answers live history only and does not echo the ask.
  /// </summary>
  /// <param name="eventTypes">Types to fold (null = all).</param>
  /// <param name="sinceSequence">Inclusive window start.</param>
  /// <param name="untilSequence">Exclusive window end; null = through the settled max.</param>
  /// <param name="resumeAfterStreamId">Page start: only streams above this id (null = from the first).</param>
  /// <param name="maxDigests">The asker's page bound: whole streams are paged, never split.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The page, or null when unsupported.</returns>
  /// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs</tests>
  Task<WindowedDigestResult?> ComputeStreamDigestsWindowedCountingArchivedAsync(
    IReadOnlyList<string>? eventTypes, long sinceSequence, long? untilSequence, Guid? resumeAfterStreamId, int maxDigests,
    TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<WindowedDigestResult?>(null);

  /// <summary>
  /// #3052: <see cref="ComputeStreamDigestsWindowedForStreamsAsync"/> counting the named streams' archived history as
  /// <see cref="ComputeStreamDigestsWindowedCountingArchivedAsync"/> counts it (the archive table, an object store's
  /// position index, and the positions a purge kept), for an asker that names its streams (a ledger re-check) and asks for
  /// archived history. Null when this engine cannot; the origin then answers live history only and does not echo the ask.
  /// </summary>
  /// <param name="eventTypes">The types asked for; null = all.</param>
  /// <param name="sinceSequence">Inclusive window start.</param>
  /// <param name="untilSequence">Exclusive window end; null = through the settled head.</param>
  /// <param name="streamIds">The streams named.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The named streams' digests, or null when unsupported.</returns>
  /// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_ANamedAskCountingArchivedHistory_CountsTheNamedStreamsAloneAsync</tests>
  Task<WindowedDigestResult?> ComputeStreamDigestsWindowedForStreamsCountingArchivedAsync(
    IReadOnlyList<string>? eventTypes, long sinceSequence, long? untilSequence, IReadOnlyList<Guid> streamIds,
    TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<WindowedDigestResult?>(null);

  /// <summary>
  /// #3034: <see cref="ComputeStreamDigestsForChunkAsync"/> over the window <c>[sinceSequence, untilSequence)</c>,
  /// counting the events this store holds from the origin in its archive table at their origin positions, as the origin
  /// counts its archived history when it echoes <see cref="IntegrityManifest.CountsArchivedHistory"/>. A stream this store
  /// archived to an object store (whose received events keep no position index), whose archive holds a superseding event, or
  /// whose archive holds an event with neither an origin nor a position (#3054: a prefix truncate's archive before it kept
  /// each event's place) cannot be folded by window, and is returned as <see cref="ArchivedChunkFold.Unfoldable"/>: neither
  /// side compares it.
  /// Null when this engine cannot.
  /// </summary>
  /// <param name="originServiceId">The origin whose received lane is compared.</param>
  /// <param name="streamIds">The manifest chunk's streams.</param>
  /// <param name="sinceSequence">Inclusive window start on the origin's sequence.</param>
  /// <param name="untilSequence">Exclusive window end.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The fold and the streams it cannot fold, or null when unsupported.</returns>
  /// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs</tests>
  Task<ArchivedChunkFold?> ComputeStreamDigestsForChunkCountingArchivedAsync(
    Guid originServiceId, IReadOnlyList<Guid> streamIds, long sinceSequence, long untilSequence, TimeSpan settleWindow,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<ArchivedChunkFold?>(null);

  /// <summary>
  /// #2815: the origin's answer to a re-check that names its streams: the digests of exactly <paramref name="streamIds"/>
  /// on this service's own lane over the window <c>[sinceSequence, untilSequence)</c>, clamped at the settled head as
  /// <see cref="ComputeStreamDigestsWindowedAsync"/> clamps it, folded by the same rule, unpaged (the asker bounds the
  /// streams it names). A stream with nothing in the window has no row. Null when this engine cannot fold a window by
  /// stream; the origin then answers every stream of the types, paged.
  /// </summary>
  /// <param name="eventTypes">The types asked for; null = all.</param>
  /// <param name="sinceSequence">Inclusive window start.</param>
  /// <param name="untilSequence">Exclusive window end; null = through the settled head.</param>
  /// <param name="streamIds">The streams to fold.</param>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The window's digests of those streams and the watermark, or null when unsupported.</returns>
  /// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs</tests>
  Task<WindowedDigestResult?> ComputeStreamDigestsWindowedForStreamsAsync(
    IReadOnlyList<string>? eventTypes, long sinceSequence, long? untilSequence, IReadOnlyList<Guid> streamIds,
    TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<WindowedDigestResult?>(null);

  /// <summary>
  /// The CHUNK-BOUNDED local fold for stream-level manifest COMPARISON: digests for exactly
  /// <paramref name="streamIds"/> on the origin's received lane, optionally limited to the
  /// half-open window <c>[sinceSequence, untilSequence)</c> (both null = full history). The local
  /// side of a chunk comparison only ever needs the streams the chunk names: observed live,
  /// folding the whole lane (or the whole window) to check one 500-stream chunk OOM-crashlooped
  /// an entire fleet within seconds of each audit. Memory is bounded by the chunk size no matter
  /// how large the lane is. Null return = unsupported (callers fall back to the legacy paths). #2978: a window also counts
  /// the events of a stream archived here that its cut carried without a position and the position fill then placed
  /// inside the window, at their placed positions; the full history counts what the cut carried instead.
  /// </summary>
  /// <param name="originServiceId">The origin whose received lane is compared.</param>
  /// <param name="streamIds">The manifest chunk's stream set (bounded by the origin's chunk size).</param>
  /// <param name="sinceSequence">Inclusive window start on the origin's sequence; null = no floor.</param>
  /// <param name="untilSequence">Exclusive window end; null = no ceiling.</param>
  /// <param name="settleWindow">Only events older than this count — matching the answer side.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <docs>resilience/stream-integrity#a-window-counts-the-carried-events-placed-in-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedCarriedWindowFoldSqlTests.cs</tests>
  Task<IReadOnlyList<StreamDigest>?> ComputeStreamDigestsForChunkAsync(
    Guid originServiceId, IReadOnlyList<Guid> streamIds,
    long? sinceSequence, long? untilSequence, TimeSpan settleWindow,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamDigest>?>(null);

  /// <summary>
  /// #2927: the digests of this service's own events from <paramref name="originServiceId"/> at or below the floors that
  /// origin announced (each stream's events whose origin stream version, or stream version when the origin's is not
  /// recorded, is at or below its floor), per (tenant, type, stream), folded by the rule every comparison fold uses and
  /// split as the comparison counts them: what the placed fold of <c>[sinceSequence, untilSequence)</c> counts, and what
  /// is held without the origin's sequence. Both null: the whole history, everything placed. A comparison with that
  /// origin leaves these out of its own folds, so both sides compare what both still hold. Null when this engine cannot
  /// fold them: nothing is left out, and the surplus stays visible.
  /// </summary>
  /// <param name="originServiceId">The origin that announced the floors.</param>
  /// <param name="floors">The announced floors.</param>
  /// <param name="sinceSequence">The compared window's inclusive start; null with <paramref name="untilSequence"/> for the whole history.</param>
  /// <param name="untilSequence">The compared window's exclusive end.</param>
  /// <param name="settleWindow">Only events older than this count, as in the folds compared.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The prefix to leave out, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityUncarriedCutSqlTests.cs:CutPrefix_FoldsOnlyThisServicesEventsAtOrBelowTheFloor_SplitAsTheComparisonCountsThemAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ComputeCutPrefixDigestsAsync_WithoutProviderSupport_LeavesNothingOutAsync</tests>
  Task<IntegrityCutPrefix?> ComputeCutPrefixDigestsAsync(
    Guid originServiceId, IReadOnlyList<StreamCutFloor> floors, long? sinceSequence, long? untilSequence,
    TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityCutPrefix?>(null);

  /// <summary>
  /// #2927: the epoch grid of this service's own lane: the width its epochs fold by and the end of the history sealed into
  /// them. An integrity answer aligns a type-level window to it, so a window over sealed history folds whole epochs, which
  /// keep what cuts removed. Null when this engine keeps no epochs, none is sealed yet, or on failure: the answer is then
  /// over the exact window asked, as before.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The grid, or null.</returns>
  /// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceCutHistoryRealShapeTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetIntegrityEpochGridAsync_WithoutProviderSupport_IsNullAsync</tests>
  Task<IntegrityEpochGrid?> GetIntegrityEpochGridAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityEpochGrid?>(null);

  /// <summary>
  /// #2927: the streams this service cut before cuts carried their digest, with the version each cut reached, for an
  /// integrity answer to announce: of <paramref name="streamIds"/> (null: every stream), at most <paramref name="limit"/>,
  /// each only while the cut still stands. Recorded once, by the migration that introduced them. Empty when this engine
  /// keeps none, or on failure: the answer then announces nothing, and its consumers see the surplus as before.
  /// </summary>
  /// <param name="streamIds">The streams an answer names, or null for a type-level answer.</param>
  /// <param name="limit">The most floors one answer announces.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The floors to announce.</returns>
  /// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityUncarriedCutSqlTests.cs:Floors_AreAnnouncedOnlyWhileTheCutStands_ForTheStreamsAskedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityUncarriedCutFloorsAsync_WithoutProviderSupport_AnnouncesNoneAsync</tests>
  Task<IReadOnlyList<StreamCutFloor>> IntegrityUncarriedCutFloorsAsync(
    IReadOnlyList<Guid>? streamIds, int limit, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamCutFloor>>([]);

  /// <summary>
  /// #3044: claims up to <paramref name="limit"/> streams of <paramref name="originServiceId"/> whose start this service
  /// could not settle alone (held from above version 1, no recorded cut) and that are due an ask (never asked, or asked
  /// <paramref name="reaskAfter"/> before <paramref name="now"/>), stamping them with <paramref name="requestId"/>, the
  /// audit ask that carries the question. Empty when this engine keeps no start records, or on failure: nothing is asked.
  /// </summary>
  /// <param name="originServiceId">The origin the audit asks.</param>
  /// <param name="requestId">The ask's id, which its answer echoes.</param>
  /// <param name="now">The audit's clock.</param>
  /// <param name="reaskAfter">How long an open start waits between asks.</param>
  /// <param name="limit">The most streams one ask names.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams to ask about.</returns>
  /// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceStreamStartTests.cs:ALostFirstEvent_TheOriginHolds_IsSettledNotTruncated_AndRepairedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:StreamStartMethods_WithoutProviderSupport_AskAnswerAndSettleNothingAsync</tests>
  Task<IReadOnlyList<Guid>> IntegrityClaimStreamStartQuestionsAsync(
    Guid originServiceId, Guid requestId, DateTimeOffset now, TimeSpan reaskAfter, int limit,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<Guid>>([]);

  /// <summary>
  /// #3044: the origin's side of a stream start question: for each of <paramref name="streamIds"/>, the lowest version this
  /// service holds, live or archived, and the floor of a cut it recorded. Empty when this engine cannot tell, or on failure:
  /// the asker then reads every start it asked about as one its origin cannot answer, and never guesses.
  /// </summary>
  /// <param name="streamIds">The streams asked about.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One answer per stream asked about.</returns>
  /// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceStreamStartTests.cs:ACutTheOriginMadeToo_IsSettledByTheOriginsFloorAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:StreamStartMethods_WithoutProviderSupport_AskAnswerAndSettleNothingAsync</tests>
  Task<IReadOnlyList<StreamStartAnswer>> IntegrityStreamStartsAsync(
    IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamStartAnswer>>([]);

  /// <summary>
  /// #3044: records an origin's answer to the stream start questions the ask <paramref name="requestId"/> carried: a start
  /// the origin holds from version 1 is settled not truncated (repair resends what was lost), one it cut too is settled
  /// truncated at its floor, and one it can settle neither way stays open. <paramref name="answers"/> null is an answer
  /// from an origin that predates the question: every start asked stays open. Returns what was settled, and each start
  /// left open the first time it is (to report it once). Empty when this engine keeps no start records, or on failure.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="requestId">The ask the answer echoes.</param>
  /// <param name="answers">The answer's <see cref="IntegrityManifest.StreamStarts"/>.</param>
  /// <param name="now">The receiving clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The starts settled, and those newly left open.</returns>
  /// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceStreamStartTests.cs:ACutNeitherSideRecorded_IsReportedOnce_AndSettledByTheOperatorAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:StreamStartMethods_WithoutProviderSupport_AskAnswerAndSettleNothingAsync</tests>
  Task<IReadOnlyList<StreamStartSettlement>> IntegritySettleStreamStartsAsync(
    Guid originServiceId, Guid requestId, IReadOnlyList<StreamStartAnswer>? answers, DateTimeOffset now,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamStartSettlement>>([]);

  /// <summary>
  /// #2102: the digests of the events this store holds from <paramref name="originServiceId"/> WITHOUT the origin's
  /// commit sequence (re-attributed history, whose origin is recorded and whose sequence is not). A fold over an
  /// origin-sequence window leaves these events out, so a windowed comparison places them with
  /// <see cref="IntegrityDigestMath.PlaceHeld"/> instead of reading their bucket as short. Folded under the same
  /// predicates as every digest fold (not ephemeral, not at-most-once, not exempt, older than the settle window).
  /// With <paramref name="streamIds"/>, one row per (tenant, type, stream) of those streams; without, one row per
  /// (tenant, type) with <see cref="StreamDigest.StreamId"/> = <see cref="Guid.Empty"/>. The default returns nothing:
  /// a store that cannot tell holds no such events as far as a comparison knows, and compares as before.
  /// </summary>
  /// <param name="originServiceId">The origin the events were received from.</param>
  /// <param name="eventTypes">The stored event types to fold.</param>
  /// <param name="streamIds">The streams to fold, one row per stream; null for one row per (tenant, type).</param>
  /// <param name="settleWindow">Only events older than this count, matching the windowed folds.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The folds; empty when there are none, or the store cannot tell.</returns>
  /// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedReceivedDigestSqlTests.cs</tests>
  Task<IReadOnlyList<StreamDigest>> ComputeUnsequencedReceivedDigestsAsync(
    Guid originServiceId, IReadOnlyList<string> eventTypes, IReadOnlyList<Guid>? streamIds, TimeSpan settleWindow,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamDigest>>([]);

  /// <summary>
  /// #3265: the digests of the events this store received from <paramref name="originServiceId"/> without the origin's
  /// position and then cut before the position was known: carried, unplaced, their removal parked outside every epoch. No
  /// window counts them, and the store no longer holds them, so a windowed comparison asks whether they could be what a
  /// short bucket lacks, and sends that bucket to the held-subset search, which places them by verification. One row per
  /// (tenant, type) with <see cref="StreamDigest.StreamId"/> = <see cref="Guid.Empty"/>; only events received before the
  /// settle window count, as in every digest fold. The default returns nothing: a store that cannot tell carries no such
  /// events as far as a comparison knows, and compares as before.
  /// </summary>
  /// <param name="originServiceId">The origin the events were received from.</param>
  /// <param name="eventTypes">The event types to fold.</param>
  /// <param name="settleWindow">Only events received before this window count, matching the windowed folds.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The folds; empty when there are none, or the store cannot tell.</returns>
  /// <docs>resilience/stream-integrity#a-carried-event-the-origin-cannot-position-is-placed-by-its-digest</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:CarriedUnplacedTypeDigests_FoldEachTenantAndTypesSettledUnplacedCarriedEvents_AndNothingElseAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:ComputeCarriedUnplacedDigestsAsync_WithoutProviderSupport_ReturnsNothingAsync</tests>
  Task<IReadOnlyList<StreamDigest>> ComputeCarriedUnplacedDigestsAsync(
    Guid originServiceId, IReadOnlyList<string> eventTypes, TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<StreamDigest>>([]);

  /// <summary>
  /// #3321: which of <paramref name="buckets"/> hold an event an operator excluded that <paramref name="originServiceId"/>
  /// answered unknown. The origin may still count it: it answers unknown for an event it purged before it kept per-event
  /// positions, which its sealed epoch keeps counting. A windowed comparison sends such a bucket to the held-subset search
  /// when it is short, and the search tells by digest which of the excluded events the origin counts there. The default
  /// returns none: a store that cannot tell compares as before.
  /// </summary>
  /// <param name="originServiceId">The origin the events were received from.</param>
  /// <param name="buckets">The (tenant, type) buckets to look in.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The tenant ('' when none) and type of each bucket that holds one.</returns>
  /// <docs>resilience/integrity-exclusions#an-excluded-event-the-origin-still-counts</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:UnknownBuckets_NamesOnlyTheAskedBucketsHoldingAnUnknownMarkAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityBucketsWithUnknownExclusionsAsync_WithoutProviderSupport_NamesNoneAsync</tests>
  Task<IReadOnlyList<(string TenantScope, string EventType)>> IntegrityBucketsWithUnknownExclusionsAsync(
    Guid originServiceId, IReadOnlyList<StreamDigest> buckets, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<(string TenantScope, string EventType)>>([]);

  /// <summary>
  /// #3014: places, by verification, the events this store holds from <paramref name="originServiceId"/> without the
  /// origin's commit sequence in the one epoch the window <c>[sinceSequence, untilSequence)</c> is, when that window's fold
  /// here with them placed equals the origin's digest of each bucket in <paramref name="originBuckets"/> exactly. Only
  /// events the origin answered unknown at least <paramref name="unknownAnswersBeforeResolution"/> times are placed: one
  /// it can still position is left to the origin-position fill. All or nothing: a window that is not one epoch of this
  /// store's lane for the origin, a bucket that does not verify, or a held event the origin may still position places
  /// nothing. A seal never passes an event nobody positioned, placed or excluded, so a window that matches only with held
  /// events seals only once they are placed. The default places nothing, and such a window stays unsealed.
  /// </summary>
  /// <param name="originServiceId">The origin the events were received from.</param>
  /// <param name="sinceSequence">The window's inclusive start.</param>
  /// <param name="untilSequence">The window's exclusive end.</param>
  /// <param name="originBuckets">The origin's (tenant, type) digests of the window that the held events completed.</param>
  /// <param name="unknownAnswersBeforeResolution">The unknown answers after which the origin can no longer position an
  /// event (<see cref="OriginPositionFillOptions.UnknownAnswersBeforeResolution"/>).</param>
  /// <param name="settleWindow">Only events older than this count, matching the windowed folds.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The events placed; 0 when nothing was.</returns>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The window being placed in, the origin's digests that verify it, the unknown-answer bound and the settle horizon: a request object would become public API in Core and would have to be versioned alongside the method.")]
  Task<int> IntegrityPlaceHeldInWindowAsync(
    Guid originServiceId, long sinceSequence, long untilSequence, IReadOnlyList<StreamDigest> originBuckets,
    int unknownAnswersBeforeResolution, TimeSpan settleWindow, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// #3071, #3075: for each bucket of a one-epoch window whose held events cover the deficit without all belonging there,
  /// places the one subset of them whose size is the deficit and whose digest is the difference, by verification: the
  /// epoch's fold here with it placed equals the origin's. Within <paramref name="maxCandidates"/> candidates and
  /// <paramref name="maxCombinations"/> combinations the subset is tried in combinations; past either, the bucket's whole
  /// held set is searched by digest, reading at most <paramref name="maxPairs"/> pairs (#3243). No match, more than one,
  /// or a search past its bound places nothing, and the outcome says why. The default places nothing.
  /// </summary>
  /// <param name="originServiceId">The origin the events were received from.</param>
  /// <param name="sinceSequence">The window's inclusive start.</param>
  /// <param name="untilSequence">The window's exclusive end.</param>
  /// <param name="originBuckets">The origin's (tenant, type) digests of the window for the buckets to search.</param>
  /// <param name="unknownAnswersBeforeResolution">The unknown answers after which the origin can no longer position an event.</param>
  /// <param name="settleWindow">Only events older than this count, matching the windowed folds.</param>
  /// <param name="maxCandidates">The most held events of a bucket searched (<see cref="OriginPositionFillOptions.HeldSubsetMaxCandidates"/>).</param>
  /// <param name="maxCombinations">The most combinations evaluated for a bucket (<see cref="OriginPositionFillOptions.HeldSubsetMaxCombinations"/>).</param>
  /// <param name="maxPairs">The most pairs a search by digest reads for a bucket (<see cref="OriginPositionFillOptions.HeldSubsetMaxPairs"/>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One outcome per bucket searched; empty when nothing was.</returns>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityPlaceHeldSubsetsInWindowAsync_WithoutProviderSupport_PlacesNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "The window, the origin's digests, the unknown-answer bound, the settle horizon and the three search bounds: a request object would become public API in Core and would have to be versioned alongside the method.")]
  Task<IReadOnlyList<HeldSubsetOutcome>> IntegrityPlaceHeldSubsetsInWindowAsync(
    Guid originServiceId, long sinceSequence, long untilSequence, IReadOnlyList<StreamDigest> originBuckets,
    int unknownAnswersBeforeResolution, TimeSpan settleWindow, int maxCandidates, int maxCombinations, int maxPairs,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<HeldSubsetOutcome>>([]);

  /// <summary>
  /// #3266: for a window that is one sealed epoch, records the positioned events of each bucket this service holds more of
  /// than the origin folded, so the position fill asks the origin about them by id: an origin can lose events it delivered
  /// with positions, with no purge or position record, and the seal then stays at the epoch. A bucket recorded before at the
  /// same counts is not read again; one holding more than <paramref name="maxEventsPerBucket"/> events in the epoch records
  /// none, and its outcome says so. Nothing is excluded: an event the origin answers it does not hold is reported to an
  /// operator. The default records nothing.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="sinceSequence">The window's inclusive start.</param>
  /// <param name="untilSequence">The window's exclusive end.</param>
  /// <param name="buckets">The buckets of the window this service holds more of than the origin.</param>
  /// <param name="maxEventsPerBucket">The most events of one bucket recorded (<see cref="OriginPositionFillOptions.SurplusAskMaxEventsPerBucket"/>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One outcome per bucket; empty when nothing was recorded.</returns>
  /// <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordSurplusAsync_WithoutProviderSupport_RecordsNothingAsync</tests>
  Task<IReadOnlyList<SurplusAskOutcome>> IntegrityRecordSurplusAsync(
    Guid originServiceId, long sinceSequence, long untilSequence, IReadOnlyList<SurplusBucket> buckets, int maxEventsPerBucket,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<SurplusAskOutcome>>([]);

  /// <summary>
  /// The consumer's verified watermark for an origin (#80-C): every sequence below it proved
  /// clean in a past complete-window audit, so steady-state audits start here instead of zero —
  /// what stops verified history from being re-shipped and re-verified forever. Default 0 =
  /// nothing verified (engines without the seal store audit from the beginning every time).
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task<long> GetIntegritySealAsync(Guid originServiceId, CancellationToken cancellationToken = default) =>
    Task.FromResult(0L);

  /// <summary>
  /// #2961: the highest commit sequence an origin's checkpoints announced to this service (the greatest kept,
  /// <c>wh_integrity_known_origins.last_commit_sequence</c>), or null when none was recorded. An answer that says nothing
  /// is settled at or above a window's start is no evidence the window matches while the origin announced history there.
  /// Default null: a store that records no checkpoints knows of no announced history.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The announced head, or null.</returns>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetIntegrityAnnouncedHeadAsync_WithoutProviderSupport_KnowsNoHeadAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ThreeServiceArchivedHistoryTests.cs:AnEmptyAnswerBelowAnAnnouncedHead_IsNotRememberedAsAFullMatchAsync</tests>
  Task<long?> GetIntegrityAnnouncedHeadAsync(Guid originServiceId, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// Advances the seal after a window proved clean AND complete (every bucket matched, one chunk,
  /// no resume cursor). Monotonic — a late or replayed advance can only move it forward. Default
  /// no-op for engines without the seal store.
  /// </summary>
  /// <remarks>#3024: the seal then takes every range of verified history kept above it (by the generation guard, when a
  /// rewrite reached below it) that it now reaches, so it can end past <c>through</c>.</remarks>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="through">The verified window's exclusive end — the next audit's start.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task AdvanceIntegritySealAsync(Guid originServiceId, long through, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #3051: keeps a window that verified on its own above the seal, <c>[from, until)</c>, beside the seal, so the seal takes
  /// it once it reaches it and no later walk asks for it again. Nothing is kept against a generation other than the one
  /// recorded beside the seal; a window starting at or below the seal advances it instead. Default no-op: an engine without
  /// the seal store keeps nothing, and its walks ask from the seal as before.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="generation">The origin generation the window was verified against (the answer's).</param>
  /// <param name="from">The window's first position.</param>
  /// <param name="until">The window's end, exclusive.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityKeepVerifiedRangeAsync_WithoutProviderSupport_KeepsNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs</tests>
  Task IntegrityKeepVerifiedRangeAsync(
      Guid originServiceId, long generation, long from, long until, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #3051: where an audit's walk goes on after a window ending at <paramref name="from"/>: from the seal when the window
  /// sealed; past a window that did not seal, from where the last audit's walk stopped when that lies further up (so each
  /// audit spends its budget on history the last one did not reach); in either case past every range kept beside the seal.
  /// Default: the later of <paramref name="from"/> and the seal, as every walk went on before.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="from">The end of the window the walk compared.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The first position of the walk's next window.</returns>
  /// <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityWalkFromAsync_WithoutProviderSupport_GoesOnFromTheLaterOfTheWindowsEndAndTheSealAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs</tests>
  async Task<long> IntegrityWalkFromAsync(Guid originServiceId, long from, CancellationToken cancellationToken = default) =>
    Math.Max(from, await GetIntegritySealAsync(originServiceId, cancellationToken).ConfigureAwait(false));

  /// <summary>
  /// #3051: records where an audit's walk stopped: <paramref name="resumeFrom"/>, the next window's start, when the walk
  /// spent its budget (kept only above the seal); null when the walk reached the origin's settled head, so the next walk
  /// past a window that does not seal starts over above the seal. Default no-op: nothing is recorded.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="resumeFrom">Where the next walk goes on, or null to start over.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#an-audit-walks-past-a-window-it-cannot-seal</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordWalkStoppedAsync_WithoutProviderSupport_RecordsNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditWalkPastStuckSealSqlTests.cs</tests>
  Task IntegrityRecordWalkStoppedAsync(Guid originServiceId, long? resumeFrom, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2349: records how a type-level compare of an origin's window above the seal ended. A full match (the seal advanced
  /// over it, or the origin had nothing settled above it) remembers the seal, the origin generation recorded beside it,
  /// the origin's last checkpoint position and the highest position this store holds from the origin, so a later audit
  /// can skip the ask while none of them moves. The memo is kept only while everything held from the origin lies below
  /// the seal. A mismatch forgets the memo, so the next audit asks again. Default no-op (no memo store).
  /// </summary>
  /// <param name="originServiceId">The origin the compare was against.</param>
  /// <param name="fullMatch">True when the window matched in full; false when a type disagreed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAskMemoSqlTests.cs</tests>
  Task IntegrityRecordCompareOutcomeAsync(Guid originServiceId, bool fullMatch, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2668: where the lowest discrepancy repair gave up on against an origin begins. Among the origin's repair-ledger
  /// rows that are unhealable, exhausted or at <paramref name="maxRepairAttempts"/>, and that reach the seal (their window
  /// ends at or above it, or they have no window), the lowest window floor; a row compared over the whole history counts
  /// as 0. Null when no such row exists. The seal may advance up to this position, never past it: when a window starting
  /// at the seal does not match and this floor lies above the seal and inside the window, the consumer asks the origin
  /// for the window from the seal to the floor, and a match there advances the seal to it. Default null (no ledger): the
  /// seal stays where a window that did not match left it, as before.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="maxRepairAttempts">A ledger row at this many repair attempts counts as exhausted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The floor of the lowest unresolved discrepancy, or null when none pins the seal.</returns>
  /// <docs>resilience/stream-integrity#a-seal-advances-below-a-gap</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealAdvancesBelowGapSqlTests.cs</tests>
  Task<long?> IntegrityLowestUnresolvedDiscrepancyAsync(
    Guid originServiceId, int maxRepairAttempts, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// #2865: the pin narrowing last left for the origin (<see cref="IntegritySealPin"/>), or null when none is kept. Default
  /// null (no store): every audit narrows a window that did not match from the seal again.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pin, or null.</returns>
  /// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinSqlTests.cs</tests>
  Task<IntegritySealPin?> IntegrityGetSealPinAsync(Guid originServiceId, CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegritySealPin?>(null);

  /// <summary>
  /// #2865: keeps the pin narrowing left for the origin, one per origin, the later replacing the earlier. Default: keeps
  /// nothing.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="pin">The pin.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinSqlTests.cs</tests>
  Task IntegrityRecordSealPinAsync(Guid originServiceId, IntegritySealPin pin, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #3164: reads the integrity health findings of every audited origin pair and of the service for the health report and
  /// its gauges: the discrepancies repair gave up on at or above each seal, why each seal stops when the audit recorded a
  /// reason, and the health facts recorded. Only the instance holding the maintainer duty asks. Defaults to
  /// <see cref="Observability.IntegrityHealthReading.NotReported"/> for engines with no ledger.
  /// </summary>
  /// <param name="maxRepairAttempts">The repair budget, so a discrepancy that has spent it reads as exhausted.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The reading, or the not-reported reading.</returns>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:GetIntegrityHealthAsync_WithoutProviderSupport_ReportsNothingAsync</tests>
  Task<Observability.IntegrityHealthReading> GetIntegrityHealthAsync(
    int maxRepairAttempts, CancellationToken cancellationToken = default) =>
    Task.FromResult(Observability.IntegrityHealthReading.NotReported);

  /// <summary>
  /// #3164: records why the origin's seal stops, one of <see cref="Observability.IntegritySealStops"/>, at the range
  /// [<paramref name="from"/>, <paramref name="until"/>), one per origin, the later replacing the earlier. The health
  /// report states it while the seal has not passed <paramref name="from"/>. Default: records nothing.
  /// </summary>
  /// <param name="originServiceId">The origin the seal is against.</param>
  /// <param name="reason">One of <see cref="Observability.IntegritySealStops"/>.</param>
  /// <param name="from">The first position the seal cannot pass.</param>
  /// <param name="until">The exclusive end of the range the audit could not decide.</param>
  /// <param name="at">When it was recorded.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordSealStopAsync_WithoutProviderSupport_IsANoOpAsync</tests>
  Task IntegrityRecordSealStopAsync(
    Guid originServiceId, string reason, long from, long until, DateTimeOffset at, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #3293: records that one chunk of an origin's answer in several chunks matched: chunk <paramref name="chunkIndex"/> of
  /// the <paramref name="chunkCount"/> chunks of answer <paramref name="answerId"/>, over the window
  /// [<paramref name="from"/>, <paramref name="until"/>). Returns <see cref="IntegrityAnswerChunkRecorded.Completed"/> true
  /// to exactly one call per answer, the one whose chunk was the last of them to match, so the window is certified once,
  /// whatever order the chunks arrive in and whichever instance compares each. A chunk recorded twice counts once; a chunk
  /// whose count or window differs from the answer's first is not counted; an answer whose first chunk was recorded more
  /// than a day before <paramref name="at"/> is forgotten and never completes. Default: records nothing and never completes,
  /// so a window answered in several chunks is not certified, as before.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="answerId">The answer's id (<see cref="IntegrityManifest.AnswerId"/>).</param>
  /// <param name="chunkIndex">The chunk's place in the answer, from 0.</param>
  /// <param name="chunkCount">How many chunks the answer has; at least 2.</param>
  /// <param name="from">The window's start.</param>
  /// <param name="until">The window's exclusive end.</param>
  /// <param name="at">When the chunk was compared.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether this chunk completed the answer, and whether an earlier answer for the window is still incomplete.</returns>
  /// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordAnswerChunkAsync_WithoutProviderSupport_NeverCompletesAsync</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One chunk of one answer: the origin, the answer and the chunk's place in it, the window it covers, the clock and cancellation.")]
  Task<IntegrityAnswerChunkRecorded> IntegrityRecordAnswerChunkAsync(
    Guid originServiceId, Guid answerId, int chunkIndex, int chunkCount, long from, long until, DateTimeOffset at,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(default(IntegrityAnswerChunkRecorded));

  /// <summary>
  /// #3164: records a health fact, a named count of something that needs an operator's attention, for the origin
  /// (<see cref="Guid.Empty"/>: the whole service), the later replacing the earlier. The health report, its gauges and the
  /// SQL report state every fact recorded; a count above zero makes its pair (or the service) unhealthy. This is the
  /// extension point for additional health facts (<see cref="Observability.IntegrityHealthFacts"/>). Default: records
  /// nothing.
  /// </summary>
  /// <param name="originServiceId">The origin, or <see cref="Guid.Empty"/> for the whole service.</param>
  /// <param name="fact">The fact's name.</param>
  /// <param name="value">The count; zero records that nothing needs attention.</param>
  /// <param name="at">When it was recorded.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#health-facts</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRecordHealthFactAsync_WithoutProviderSupport_IsANoOpAsync</tests>
  Task IntegrityRecordHealthFactAsync(
    Guid originServiceId, string fact, long value, DateTimeOffset at, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// #2865: a stream bucket of the origin's lane counts one event more than the origin's and differs from it by exactly
  /// <paramref name="slotLo"/> and <paramref name="slotHi"/>: when the bucket carries something and a copy this service
  /// counts in it is exactly that slot, the key was counted twice (its carried copy and a newer one stored before carried
  /// keys were recorded); it is recorded carried and counted once. Default false (no store): nothing changes.
  /// </summary>
  /// <param name="originServiceId">The origin, which is the bucket's lane.</param>
  /// <param name="tenantScope">The bucket's tenant scope.</param>
  /// <param name="eventType">The bucket's type.</param>
  /// <param name="streamId">The bucket's stream.</param>
  /// <param name="slotLo">The origin's lane 0 XOR this service's.</param>
  /// <param name="slotHi">The origin's lane 1 XOR this service's.</param>
  /// <param name="now">The clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether the key was recognized and counted once.</returns>
  /// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoubleCountedSlotSqlTests.cs</tests>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters",
    Justification = "One bucket's key (origin, tenant, type, stream), the difference's two lanes, the clock and cancellation.")]
  Task<bool> IntegrityResolveDoubleCountedSlotAsync(
    Guid originServiceId, string? tenantScope, string eventType, Guid streamId, long slotLo, long slotHi, DateTimeOffset now,
    CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// #2699: forgets every type-lane ledger row (the empty stream) of the origin that a type-level comparison proved
  /// healed: a row whose recorded window ends at or below <paramref name="through"/>, or that has no window. Called only
  /// when the comparison proved the whole consumed surface through <paramref name="through"/>: a window that started at
  /// or below the seal (everything beneath it was verified), was not cut short by the origin's cap, came in one chunk
  /// and matched in every bucket, or an origin that had nothing settled above such a window's start. A type whose whole
  /// history sits below the seal is in no such answer, so the per-type heal never reached its type lane. Returns each
  /// forgotten row's age in seconds (first sighting to heal). Default null (no ledger): nothing is forgotten.
  /// </summary>
  /// <param name="originServiceId">The origin the surface was proven against.</param>
  /// <param name="through">The exclusive end of the proven history (the answer's watermark).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ages of the rows forgotten, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-proven-surface-heals-every-type-lane</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs</tests>
  Task<IReadOnlyList<double>?> IntegrityHealTypeLanesThroughAsync(
    Guid originServiceId, long through, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// #2930: forgets every per-stream ledger row of the origin whose recorded window ends at or below
  /// <paramref name="through"/>. Called after every seal advance, through the position the advance proved: the seal moves
  /// only past history a comparison found equal in every bucket, so a per-stream row whose window lies wholly below it is a
  /// gap already closed (on the census, rows a repair had answered and one given up on, whose counts agreed on both
  /// sides). A row with no window (a whole-history comparison recorded it) and a row whose window reaches past
  /// <paramref name="through"/> are kept, as are the type lanes, which <see cref="IntegrityHealTypeLanesThroughAsync"/>
  /// heals. Returns each forgotten row's age in seconds (first sighting to heal). Default null (no ledger): nothing is
  /// forgotten.
  /// </summary>
  /// <param name="originServiceId">The origin whose seal advanced.</param>
  /// <param name="through">The exclusive end of the proven history (the seal's new position).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ages of the rows forgotten, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-seal-advance-heals-the-stream-rows-below-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:HealStreamRowsThrough_ForgetsTheOriginsStreamRowsBelowTheSeal_AndNothingElseAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePerStreamRowBelowSealTests.cs:APerStreamRowWhoseCountsAgree_IsHealedOnceTheSealPassesItsWindowAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityHealStreamRowsThroughAsync_WithoutProviderSupport_HealsNothingAsync</tests>
  Task<IReadOnlyList<double>?> IntegrityHealStreamRowsThroughAsync(
    Guid originServiceId, long through, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// #2928: forgets the ledger rows of <paramref name="eventTypes"/> after a complete whole-history type-level re-check
  /// answer named no digest of those types (the origin holds nothing digest-eligible of them), when this service holds no
  /// stored digest of them either: a type lane when no stream of its (tenant, type) has one, a per-stream row when its
  /// stream has none. Both sides fold by the same rule, so a type neither holds anything of agrees; on the census these
  /// were checkpoint gaps on ephemeral types, which checkpoints count and digests leave out, and nothing else could ever
  /// close them. Returns each forgotten row's age in seconds (first sighting to heal). Default null (no ledger): nothing is
  /// forgotten.
  /// </summary>
  /// <param name="originServiceId">The origin whose answer named no digest of the types.</param>
  /// <param name="eventTypes">The stored type names the re-check asked about and the answer named no digest of.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ages of the rows forgotten, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-type-neither-side-holds-heals-its-lanes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:HealTypesAbsentOnBothSides_ForgetsOnlyTheRowsOfTypesThisServiceHoldsNothingOfAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceEphemeralTypeLaneTests.cs:Recheck_ATypeLaneOverEventsBothSidesHoldAlike_HealsWhateverTheTypesFlagsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityHealTypesAbsentOnBothSidesAsync_WithoutProviderSupport_HealsNothingAsync</tests>
  Task<IReadOnlyList<double>?> IntegrityHealTypesAbsentOnBothSidesAsync(
    Guid originServiceId, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// #2702: forgets the per-stream ledger rows of <paramref name="eventTypes"/> whose bucket a complete re-check answer
  /// shows absent on both sides: the origin's answer named none of its stream (<paramref name="presentStreams"/> lists
  /// every stream the answer named) and this service holds no digest of it. Only rows the answer covered: with a window
  /// (<paramref name="through"/> set), a row whose recorded window lies inside [<paramref name="since"/>,
  /// <paramref name="through"/>); without one, a row with no window (compared over the whole history). A stream holding
  /// only ephemeral events on both sides is such a bucket: no digest counts them, so no comparison ever matched it.
  /// Returns each forgotten row's age in seconds. Default null (no ledger): nothing is forgotten.
  /// </summary>
  /// <param name="originServiceId">The origin that answered.</param>
  /// <param name="eventTypes">The types the re-check asked for and this service compares.</param>
  /// <param name="since">The answer's window start; null for an unwindowed answer.</param>
  /// <param name="through">The answer's exclusive watermark; null for an unwindowed answer.</param>
  /// <param name="presentStreams">Every stream the answer named a digest for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The ages of the rows forgotten, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-bucket-absent-on-both-sides-is-healed</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs</tests>
  Task<IReadOnlyList<double>?> IntegrityHealBucketsAbsentOnBothSidesAsync(
    Guid originServiceId, IReadOnlyList<string> eventTypes, long? since, long? through, IReadOnlyList<Guid> presentStreams,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<double>?>(null);

  /// <summary>
  /// #2722: whether this service's STORED digest of each stream bucket, over the stream's whole history, equals the origin
  /// digest given: one flag per element of <paramref name="originDigests"/>, in order. The stored digest keeps what an
  /// archive or a cut carried, so a stream whose events this service archived still folds whole here, though a fold of a
  /// window over its stored events reads short. A stored digest equal to the origin's digest of a window means this service
  /// holds exactly that window's events, so the window has nothing missing, whatever window the comparison asked for. An
  /// origin digest of zero matches nothing. Reads only. Default null (no stored digests): nothing is proven.
  /// </summary>
  /// <param name="originServiceId">The origin whose lane the buckets are in.</param>
  /// <param name="originDigests">The origin's digests, one per stream bucket.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One flag per bucket, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityStoredDigestsMatchAsync_WithoutProviderSupport_ProvesNothingAsync</tests>
  Task<IReadOnlyList<bool>?> IntegrityStoredDigestsMatchAsync(
    Guid originServiceId, IReadOnlyList<StreamDigest> originDigests, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<bool>?>(null);

  /// <summary>
  /// #2815: what a stream-level re-check answer proves of the per-stream ledger rows of its origin, given that it covered
  /// only [<see cref="IntegrityRecheckWindowProof.Since"/>, <see cref="IntegrityRecheckWindowProof.Through"/>). A row is
  /// proven over that slice when its bucket matched there, or (on a page whose stream bounds the answer stated) when it
  /// is a deficit row, or a row of a stream this service holds nothing of, of an asked type whose stream lies inside the
  /// page and that the page did not name. Of the rows whose window starts inside the slice, a proven row whose window
  /// ends inside it is forgotten as healed, and one whose window runs past the slice's end has its window start moved to
  /// that end: the next re-check asks only what is left, so a row wider than the origin's audit window cap is walked to
  /// its end over successive re-checks instead of being asked for its first slice forever. Default null (no ledger):
  /// nothing is proven, and the caller heals as it did before.
  /// </summary>
  /// <param name="proof">The answer's slice, the matched buckets and the page's bounds.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The forgotten rows' ages and the number of rows moved on, or null when unsupported or failed.</returns>
  /// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityProveRecheckWindowAsync_WithoutProviderSupport_ProvesNothingAsync</tests>
  Task<IntegrityRecheckWindowOutcome?> IntegrityProveRecheckWindowAsync(
    IntegrityRecheckWindowProof proof, CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityRecheckWindowOutcome?>(null);

  /// <summary>
  /// #2723: re-arms each type-lane row (the empty stream) of <paramref name="typeKeys"/> that repair gave up on (marked
  /// unhealable, exhausted, or at <paramref name="maxRepairAttempts"/>) when a comparison now reports its type short in
  /// a different window than the one the row holds: the row takes the reported window and a fresh attempt budget, so a
  /// real gap elsewhere in the type's history is asked for, though it is smaller than the deficit the row recorded. A row
  /// whose window is the reported one, a row still being repaired and a per-stream row are left as they are. A lifted
  /// unhealable mark counts as a reopened bucket. Returns the rows re-armed. Default 0 (no ledger).
  /// </summary>
  /// <param name="originServiceId">The origin the comparison was against.</param>
  /// <param name="typeKeys">The type lanes the comparison found short (stream ids are ignored).</param>
  /// <param name="windowFrom">The reported window's start (null: from the start, 0).</param>
  /// <param name="windowUntil">The reported window's end.</param>
  /// <param name="maxRepairAttempts">A row at this many repair attempts counts as exhausted.</param>
  /// <param name="now">The comparison's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows re-armed.</returns>
  /// <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs</tests>
  Task<int> IntegrityRearmTypeLanesForWindowAsync(
    Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> typeKeys, long? windowFrom, long windowUntil,
    int maxRepairAttempts, DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// #3223: decides again each type-lane row (the empty stream) recorded as a deficit over exactly the compared window when
  /// the comparison finds its type no longer short there (an observation whose <see cref="IntegrityReportObservation.DeficitEvents"/>,
  /// the origin's count less this service's, is zero or less): the row records the observation's digests and difference,
  /// is no longer a deficit, and its repair ladder is cleared, so a deficit repair could never close no longer pins the
  /// seal. A row over another window, a per-stream row, a row still short and a row that is no deficit are left as they
  /// are; an unhealable mark, the given-up re-arms and a recorded loss stay. Returns the rows decided again. Default 0 (no
  /// ledger).
  /// </summary>
  /// <param name="originServiceId">The origin the comparison was against.</param>
  /// <param name="observations">The type lanes the comparison found not short, with its digests and difference (stream ids are ignored).</param>
  /// <param name="windowFrom">The compared window's start (null: from the start, 0).</param>
  /// <param name="windowUntil">The compared window's end.</param>
  /// <param name="now">The comparison's clock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows decided again.</returns>
  /// <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRedecideSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityRedecideTypeLanesAsync_WithoutProviderSupport_DecidesNothingAsync</tests>
  Task<int> IntegrityRedecideTypeLanesAsync(
    Guid originServiceId, IReadOnlyList<IntegrityReportObservation> observations, long? windowFrom, long windowUntil,
    DateTimeOffset now, CancellationToken cancellationToken = default) =>
    Task.FromResult(0);

  /// <summary>
  /// #2723: claims up to <paramref name="limit"/> type-lane rows (the empty stream) of <paramref name="originIds"/> that
  /// repair gave up on (marked unhealable, exhausted, or at the attempt budget <paramref name="rearm"/> names) and that were not
  /// re-checked since <paramref name="recheckedBefore"/>, least recently re-checked first, stamping each as re-checked at
  /// <paramref name="now"/>. The idle re-check asks each one's origin for its type's roll-up over the whole history; a
  /// roll-up that matches heals the row, whatever the seal and the other types. Default none (no ledger).
  /// </summary>
  /// <param name="originIds">The origins whose request topic is known.</param>
  /// <param name="recheckedBefore">A row re-checked at or after this is not claimed.</param>
  /// <param name="rearm">The attempt budget (a row at this many repair attempts counts as exhausted) and, #2742, the
  /// back-off after which the claim gives a claimed row a fresh repair ladder, so its origin is asked again.</param>
  /// <param name="now">The tick's clock, stamped on each claimed row.</param>
  /// <param name="limit">The most rows claimed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The claimed type lanes, each keyed with the empty stream.</returns>
  /// <docs>resilience/stream-integrity#a-type-lane-repair-gave-up-on-is-rechecked-over-the-whole-history</docs>
  /// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:IntegrityClaimTypeLaneRecheckAsync_WithoutProviderSupport_ClaimsNothingAsync</tests>
  Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>> IntegrityClaimTypeLaneRecheckAsync(
    IReadOnlyList<Guid> originIds, DateTimeOffset recheckedBefore, IntegrityGivenUpRearm rearm, DateTimeOffset now, int limit,
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>>([]);

  /// <summary>
  /// #2349: whether the audit asks an origin this cycle. <see cref="IntegrityAskDecision.Skip"/> when a full match is
  /// remembered, none of its four values moved, and the last ask is younger than <paramref name="maxSkip"/>; any other
  /// answer asks and records <paramref name="now"/> as the last ask. Default
  /// <see cref="IntegrityAskDecision.NothingRemembered"/>: an engine without the memo asks every cycle, as before.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="now">The audit's clock.</param>
  /// <param name="maxSkip">The longest an unchanged origin goes unasked.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAskMemoSqlTests.cs</tests>
  Task<IntegrityAskDecision> IntegrityDecideOriginAskAsync(
    Guid originServiceId, DateTimeOffset now, TimeSpan maxSkip, CancellationToken cancellationToken = default) =>
    Task.FromResult(IntegrityAskDecision.NothingRemembered);

  /// <summary>
  /// #80-D: the sweep's SEAL backstop — recomputes each closed digest epoch from the store,
  /// compares bucket-for-bucket, and refolds on drift. Epochs holding an unsettled arrival are
  /// skipped whole (verifying now would fold an in-flight delivery into a seal). Default: nothing
  /// checked, for engines without the epoch substrate.
  /// </summary>
  /// <param name="settleWindow">The settle window — an arrival younger than this blocks its epoch.</param>
  /// <param name="maxEpochs">Cap on epochs recomputed this call.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task<EpochVerificationResult> VerifyDigestEpochsAsync(
    TimeSpan settleWindow, int maxEpochs, CancellationToken cancellationToken = default) =>
    Task.FromResult(new EpochVerificationResult(0, 0));

  /// <summary>
  /// #2353: the sealed-history re-check. Recomputes the sealed digest epochs sealed within
  /// <see cref="SealRecheckRequest.Lookback"/> that were not re-checked within <see cref="SealRecheckRequest.RecheckEvery"/>,
  /// least recently re-checked first, up to <see cref="SealRecheckRequest.MaxEpochs"/>, and refolds a drifted one when
  /// <see cref="SealRecheckRequest.Refold"/>. Each epoch records when it was re-checked, so a call resumes past what the
  /// last one reached. Epochs holding an unsettled arrival are skipped whole. Default: nothing checked, for engines
  /// without the epoch substrate.
  /// </summary>
  /// <param name="request">The re-check's limits.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#seal-re-check</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealRecheckRotationSqlTests.cs:Coordinator_RecheckDigestEpochsAsync_DrivesTheSqlFunctionAsync</tests>
  Task<EpochVerificationResult> RecheckDigestEpochsAsync(
    SealRecheckRequest request, CancellationToken cancellationToken = default) =>
    Task.FromResult(new EpochVerificationResult(0, 0));

  /// <summary>
  /// #80-F: this origin's history generation, stamped on every manifest answer so consumers can
  /// distinguish deliberate change from damage. #2262: it moves only after a rewrite of this
  /// origin's own lane, and each move records the lowest position the rewrite touched
  /// (<see cref="GetIntegrityHistoryRewriteAsync"/>). Default 0 for engines without the generation
  /// store.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task<long> GetIntegrityOriginGenerationAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult(0L);

  /// <summary>
  /// #80-F: the consumer-side generation guard, one atomic call. True = the carried generation
  /// matches the stored one (or first contact) — compare away. False = the origin's history
  /// legitimately moved: the seal was reset to zero, the new generation recorded, and the caller
  /// must SKIP this comparison round (its windows were aligned to the old world). The reset
  /// happens once per generation change. Default true (no store — proceed as before).
  /// </summary>
  /// <param name="originServiceId">The origin whose generation the manifest carried.</param>
  /// <param name="generation">The carried generation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  Task<bool> EnsureIntegritySealGenerationAsync(
    Guid originServiceId, long generation, CancellationToken cancellationToken = default) =>
    Task.FromResult(true);

  /// <summary>
  /// #2262: the generation guard with the origin's rewrite floor. The carried generation matches the stored one (or
  /// first contact): true. A newer generation whose <paramref name="rewrite"/> counts from the stored generation or an
  /// earlier one: the generation is recorded, a seal at or below the floor is kept (true, compare away), and a seal
  /// above it falls to the floor (false: the round in flight was asked from the old seal). Otherwise (no floor, a floor
  /// from a later generation, a generation that went back) the seal resets to zero as before (false). Default: the
  /// generation-only guard.
  /// </summary>
  /// <remarks>
  /// #3024: with <see cref="IntegrityHistoryRewrite.Ranges"/> set, the rewritten ranges are subtracted from what this
  /// consumer verified instead: the seal falls to the first position they reached below it (false), and the verified
  /// history above that point they did not reach is kept, for <see cref="AdvanceIntegritySealAsync"/> to take back. Without
  /// ranges a floor is one range with no end, so nothing above it is kept.
  /// </remarks>
  /// <param name="originServiceId">The origin whose generation the manifest carried.</param>
  /// <param name="generation">The carried generation.</param>
  /// <param name="rewrite">How far the origin's history was rewritten since a generation; null when it cannot say.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealKeptRangesSqlTests.cs</tests>
  Task<bool> EnsureIntegritySealGenerationAsync(
    Guid originServiceId, long generation, IntegrityHistoryRewrite? rewrite, CancellationToken cancellationToken = default) =>
    EnsureIntegritySealGenerationAsync(originServiceId, generation, cancellationToken);

  /// <summary>
  /// #2262: the origin generation this consumer recorded beside its seal for an origin, named on every ask so the
  /// origin can answer how far its history was rewritten since. Null before first contact. Default null (no store).
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:SealGeneration_IsNullBeforeFirstContactAsync</tests>
  Task<long?> GetIntegritySealGenerationAsync(Guid originServiceId, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// #2262: the origin side: the lowest position of this origin's own lane that any rewrite after
  /// <paramref name="sinceGeneration"/> touched. Null when the origin cannot vouch (its rewrite log does not reach back
  /// that far, or the engine keeps none, the default).
  /// </summary>
  /// <param name="sinceGeneration">The generation the asker recorded.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:HistoryRewrite_SinceAGenerationTheLogReaches_IsTheLowestFloorAfterItAsync</tests>
  Task<IntegrityHistoryRewrite?> GetIntegrityHistoryRewriteAsync(long sinceGeneration, CancellationToken cancellationToken = default) =>
    Task.FromResult<IntegrityHistoryRewrite?>(null);

  /// <summary>
  /// A1 (Archival &amp; Compaction): the gated prefix truncate of a durable Sourced stream: remove the detail at
  /// or below <paramref name="throughVersion"/> once the CONSUMPTION GATE holds (every perspective has processed
  /// every event at/below the truncate point) AND a CARRY-FORWARD event survives above it (the domain's closing
  /// event / new origin). The domain appends its carry-forward event BEFORE calling this. Named for what it does
  /// since #1731 (it was <c>CloseStreamAsync</c>), which leaves "close" to closing the books. Default:
  /// unsupported no-op (engines without the primitive).
  /// </summary>
  /// <param name="streamId">The stream whose prefix to truncate.</param>
  /// <param name="throughVersion">The inclusive per-stream version below which detail is truncated.</param>
  /// <param name="archive">
  /// When <see langword="true"/>, the detail is copied to the cold-storage archive (<c>wh_event_archive</c>,
  /// retrievable via <see cref="GetArchivedEventsAsync"/>) BEFORE the truncate, atomically. When
  /// <see langword="false"/> (default), the detail is discarded.
  /// </param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// A status (<c>truncated</c> | <c>blocked</c> | <c>no_carry_forward</c> | <c>held</c> | <c>cursor_behind</c> |
  /// <c>debug_skipped</c> | <c>unsupported</c>) plus the number of events truncated. On <c>truncated</c>, every
  /// perspective cursor inside the truncated range has moved onto the first surviving event, and every snapshot
  /// a rewind could no longer replay from has been removed.
  /// </returns>
  /// <docs>fundamentals/events/event-streams#truncating-a-stream-prefix</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_ConsumptionGate_BlocksThenTruncatesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:TruncateStreamPrefixAsync_WithoutProviderSupport_UsesInheritedDefaultAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:Truncate_ConsumptionGate_BlocksThenTruncatesAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:Truncator_AHookToldProceed_SeesTheDetailActuallyTruncated_AndIsAnnouncedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateDriverParityTests.cs</tests>
  Task<StreamTruncateResult> TruncateStreamPrefixAsync(
    Guid streamId, long throughVersion, bool archive = false, CancellationToken cancellationToken = default) =>
    Task.FromResult(new StreamTruncateResult("unsupported", 0));

  /// <summary>
  /// The events a prefix truncate of <paramref name="streamId"/> through <paramref name="throughVersion"/> would
  /// remove: every stored event of the stream at or below that version, in version order. The prefix truncator
  /// reads them before the truncate so the destruction-stage receptors (#1504) can be handed the events the
  /// truncate removes, the way the ephemeral reap hands them the bodies it deletes. Default: empty (engines
  /// without the truncate primitive).
  /// </summary>
  /// <param name="streamId">The stream about to be truncated.</param>
  /// <param name="throughVersion">The inclusive per-stream version the truncate removes through.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The (event, stream, type) of each event at or below the truncate point.</returns>
  /// <docs>fundamentals/lifecycle/lifecycle-stages#destruction</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:GetStreamTruncateTargets_ListsTheStreamsEventsThroughTheCloseVersionAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:GetStreamTruncateTargets_ListsTheStreamsEventsThroughTheTruncatePointAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateDriverParityTests.cs</tests>
  Task<IReadOnlyList<EphemeralDestructionTarget>> GetStreamTruncateTargetsAsync(
    Guid streamId, long throughVersion, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<EphemeralDestructionTarget>>([]);

  /// <summary>
  /// A1: read the archived detail of a truncated stream prefix from cold storage (<c>wh_event_archive</c>), ordered
  /// by version. This is the retrieval side of an archiving truncate (<see cref="TruncateStreamPrefixAsync"/> with
  /// <c>archive: true</c>): the period's raw events, preserved out of the hot store for audit / full replay.
  /// Default: empty (engines without the archive store).
  /// </summary>
  /// <param name="streamId">The stream whose archived detail to read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The archived events for the stream, ordered by version.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:CloseStream_Archive_MovesDetailToColdStorage_RetrievableAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:Truncate_Archive_WritesTheDetailToColdStorage_AndReadsItBackInVersionOrderAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateDriverParityTests.cs</tests>
  Task<IReadOnlyList<ArchivedEvent>> GetArchivedEventsAsync(
    Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<ArchivedEvent>>([]);

  /// <summary>
  /// A1 — the distinct perspective names that consume any event in <paramref name="streamId"/> at or below
  /// <paramref name="throughVersion"/> (via the message associations of those events' types). Used by
  /// <see cref="Whizbang.Core.Lifecycle.IStreamPrefixTruncator"/> to decide whether a discarding truncate would strand a
  /// <see cref="Whizbang.Core.Attributes.FullHistoryAttribute"/> projection. Default: empty.
  /// </summary>
  /// <param name="streamId">The stream being truncated.</param>
  /// <param name="throughVersion">The inclusive per-stream version below which detail would be truncated.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The distinct consuming perspective names.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:GetConsumingPerspectiveNames_ReturnsDistinctAssociatedPerspectivesInRangeAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:GetConsumingPerspectiveNames_ReturnsTheDistinctPerspectivesInTheRangeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateDriverParityTests.cs</tests>
  Task<IReadOnlyList<string>> GetConsumingPerspectiveNamesAsync(
    Guid streamId, long throughVersion, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<string>>([]);

  /// <summary>
  /// E3 — the per-stream version of the event with id <paramref name="eventId"/>, or <c>null</c> if unknown.
  /// A Tier-2 compaction truncates an ephemeral stream through the version of the snapshot's anchor event, so this
  /// maps that anchor event id to the truncate point. Default: <c>null</c>.
  /// </summary>
  /// <param name="eventId">The event id to look up.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The event's per-stream version, or <c>null</c>.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamCloseSqlTests.cs:GetEventVersion_ReturnsPerStreamVersion_NullForUnknownAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPrefixTruncateTests.cs:GetEventVersion_ReturnsThePerStreamVersion_NullForAnUnknownEventAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixTruncateDriverParityTests.cs</tests>
  Task<long?> GetEventVersionAsync(Guid eventId, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// E2 destruction hooks: the ephemeral event bodies the tier-1 reaper is about to delete THIS cycle —
  /// the exact consumption-gated + aged-past-grace + snapshot-covered set of Task 8's <c>DELETE</c>, as a
  /// query. The maintenance worker fires a registered <c>IDestructionHook</c> for each before the reap, so
  /// a hook can preserve / compact / archive the body first. Default: empty (engines without the offload).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The (event, stream, type) targets about to be reaped.</returns>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task<IReadOnlyList<EphemeralDestructionTarget>> GetEphemeralBodiesAboutToReapAsync(
    CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<EphemeralDestructionTarget>>([]);

  /// <summary>
  /// E2-3: hold the given ephemeral bodies from the reaper until <paramref name="holdUntil"/>, honoring a
  /// PreDestruction hook's decision — <c>Cancel</c> passes a far-future instant (keep the data; the
  /// developer's leak-risk call), <c>Defer(until)</c> passes that instant (after which the body is offered
  /// to the hook again). Task 8's reap skips any body with an active hold. Idempotent (upsert). Default
  /// no-op (engines without the ephemeral body offload).
  /// </summary>
  /// <param name="eventIds">The event bodies to hold.</param>
  /// <param name="holdUntil">The instant the hold lapses (e.g. <see cref="DateTimeOffset.MaxValue"/> for Cancel).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task HoldEphemeralDestructionAsync(
    IReadOnlyList<Guid> eventIds, DateTimeOffset holdUntil, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// E2-5: records a destruction FAILURE for a batch (a throwing <c>PreDestruction</c> hook). Increments each
  /// event's attempt count and holds the batch until <paramref name="retryHoldUntil"/> so the next cycle
  /// re-offers it to the hook — UNLESS the attempt would exceed <paramref name="maxRetries"/>, in which case
  /// the hold is set in the past so the reaper FORCE-deletes the batch (a permanently-broken hook can never
  /// leak storage). Returns the highest attempt count in the batch. Default returns <see cref="int.MaxValue"/>
  /// (engines without the hold infra ⇒ forced delete ⇒ the prior fail-open behaviour).
  /// </summary>
  /// <param name="eventIds">The failed batch's event bodies.</param>
  /// <param name="retryHoldUntil">When the retry hold lapses (now + the configured backoff).</param>
  /// <param name="maxRetries">Attempts allowed before a forced delete.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Task<int> RecordDestructionFailureAsync(
    IReadOnlyList<Guid> eventIds, DateTimeOffset retryHoldUntil, int maxRetries,
    Lifecycle.OnDestroyFailure onFailure = Lifecycle.OnDestroyFailure.RetryThenForcedDelete,
    CancellationToken cancellationToken = default) => Task.FromResult(int.MaxValue);

  /// <summary>
  /// Completes perspective events by deleting the specified work items from wh_perspective_events.
  /// Called per-stream immediately after processing (drain mode — no buffering).
  /// </summary>
  /// <param name="workItemIds">Array of event_work_id values to delete</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Number of rows deleted</returns>
  /// <docs>operations/workers/perspective-worker#completion-flush-path</docs>
  Task<int> CompletePerspectiveEventsAsync(
    Guid[] workItemIds,
    CancellationToken cancellationToken = default) => CompletePerspectiveEventsAsync(workItemIds, debugMode: false, cancellationToken);

  /// <summary>
  /// Same as the simpler <see cref="CompletePerspectiveEventsAsync(Guid[], CancellationToken)"/>
  /// overload but propagates <paramref name="debugMode"/> to the SQL. Production: DELETEs the rows.
  /// Debug: retains rows with <c>processed_at</c> stamped.
  /// </summary>
  /// <param name="workItemIds">Array of event_work_id values to complete.</param>
  /// <param name="debugMode">From <see cref="IWorkCoordinatorStrategy.DebugMode"/> at the call site.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Number of rows affected.</returns>
  Task<int> CompletePerspectiveEventsAsync(
    Guid[] workItemIds,
    bool debugMode,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// Batch-fetches events for multiple streams in a single call.
  /// Returns denormalized rows joining wh_perspective_events with wh_event_store.
  /// Only returns events leased to the requesting instance.
  /// C# determines which perspectives apply from EventType using its registry.
  /// </summary>
  /// <param name="instanceId">Instance ID to filter leased events</param>
  /// <param name="streamIds">Stream IDs to fetch events for</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>List of stream event data for processing</returns>
  /// <docs>operations/workers/perspective-worker#the-perspective-work-pipeline</docs>
  Task<List<StreamEventData>> GetStreamEventsAsync(
    Guid instanceId,
    Guid[] streamIds,
    CancellationToken cancellationToken = default) => Task.FromResult(new List<StreamEventData>());

  /// <summary>
  /// Reactive orphan disposal (#679). When <see cref="GetStreamEventsAsync"/> returns nothing
  /// for a leased stream, its rows may be orphaned — their source event is absent from the
  /// event store, so they can never project and would re-claim forever. This disposes such
  /// rows ON CONTACT for the given streams, scoped to this instance's leases and keyed on
  /// <paramref name="maxAttempts"/>: a row attempted that many times with no surviving event is
  /// unambiguously an orphan, so attempts (not age) are the safety. Returns the count reaped.
  /// Default is a no-op for coordinators that do not back a relational event store.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#error-tracking-retry</docs>
  Task<int> ReapExhaustedOrphanedPerspectiveRowsAsync(
    Guid instanceId,
    IReadOnlyList<Guid> streamIds,
    int maxAttempts,
    CancellationToken cancellationToken = default) => Task.FromResult(0);

  /// <summary>
  /// Slice 26.6b — returns the local service's stable identity from
  /// <c>wh_service_config</c>. Cached by callers (publish path) at startup; queried
  /// once per process. Default implementation returns <see cref="Guid.Empty"/> for
  /// legacy/in-memory coordinators that don't track service identity.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) =>
    Task.FromResult(Guid.Empty);

  /// <summary>
  /// Gives a broker-dead-lettered message durable custody as a <c>wh_dead_letters</c> row
  /// (<c>source_table='broker'</c>, <see cref="MessageFailureReason.BrokerDeadLetter"/>), storing
  /// the RAW wire body verbatim — no deserialization, and records the payload type the wire's envelope
  /// type wraps, the form a received inbox row stores (#934). Idempotent on the wire message id:
  /// <c>true</c> = custody row created; <c>false</c> = duplicate (custody already exists — the
  /// caller may settle the broker message). A FAILED import throws instead of returning
  /// <c>false</c>, so callers can distinguish "safe to settle" from "leave it for the next pass".
  /// The default implementation THROWS <see cref="NotSupportedException"/> — a legacy/in-memory
  /// coordinator cannot give custody, and returning <c>false</c> here would read as "duplicate,
  /// settle at the broker" and silently lose the message.
  /// </summary>
  /// <docs>operations/dead-letter-queue/transport-recovery</docs>
  Task<bool> ImportBrokerDeadLetterAsync(
      Whizbang.Core.Transports.BrokerDeadLetterImport import,
      CancellationToken cancellationToken = default) =>
    throw new NotSupportedException(
      "This IWorkCoordinator does not support broker dead-letter import; messages stay on the broker DLQ.");

  /// <summary>
  /// Per-stream-id payload fetch for the OutboxDrainWorker. Given stream_ids that
  /// <see cref="ClaimWorkAsync"/> emitted as <see cref="WorkBatch.OutboxStreamIds"/>, returns the
  /// actual leased outbox rows for those streams in stream-FIFO order. Caps at
  /// <paramref name="maxPerStream"/> rows per stream so one busy stream cannot monopolize a fetch.
  /// </summary>
  /// <param name="streamIds">Stream ids to fetch leased outbox rows for.</param>
  /// <param name="instanceId">Calling instance — only its leased rows are returned.</param>
  /// <param name="maxPerStream">Per-stream cap. Default 100.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Leased outbox rows in (stream_id, created_at, message_id) order.</returns>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream = 100,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<OutboxBatchRow>>([]);

  /// <summary>
  /// Byte-budgeted outbox fetch: bounds the slice by payload bytes as well as row count — the
  /// outbox sibling of the byte-budgeted <c>FetchInboxBatchAsync</c> overload below, and shaped
  /// as a separate overload for the same reason (see that overload's remarks: changing a
  /// defaulted-interface-method signature silently un-implements it for every existing
  /// implementer). The default delegates to the count-only overload, so an engine that has not
  /// implemented this keeps its previous behavior (unbounded by bytes).
  /// </summary>
  /// <param name="streamIds">Streams to drain.</param>
  /// <param name="instanceId">The claiming instance.</param>
  /// <param name="maxPerStream">Row cap per stream.</param>
  /// <param name="maxBytes">Payload-byte cap per stream; null disables it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    CancellationToken cancellationToken = default)
    => FetchOutboxBatchAsync(streamIds, instanceId, maxPerStream, cancellationToken);

  /// <summary>
  /// The byte-budgeted outbox fetch, told whether the calling instance has a transport (#3426). An instance with none
  /// never sends a row that has a destination and its claim leaves such a row unleased
  /// (<see cref="ClaimWorkRequest.HasTransport"/>), so for it that row does not hold back the rows the instance holds
  /// behind it on the stream: they are returned past it. A separate overload for the reason the byte-budgeted one is.
  /// The default ignores the fact and delegates, so an engine that has not implemented this fetches as before.
  /// </summary>
  /// <param name="streamIds">Streams to drain.</param>
  /// <param name="instanceId">The claiming instance.</param>
  /// <param name="maxPerStream">Row cap per stream.</param>
  /// <param name="maxBytes">Payload-byte cap per stream; null disables it.</param>
  /// <param name="hasTransport">Whether the calling instance has a transport registered.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#an-instance-with-no-transport</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:TheTransportAwareOutboxCalls_DefaultToTheCallsThatIgnoreTheFactAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimCoordinatorTests.cs:TheDrainsFetchAndContinuation_ForAnInstanceWithNoTransport_PassTheRowsThatNeedOneAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTransportlessClaimTests.cs:TheDrainsFetchAndContinuation_ForAnInstanceWithNoTransport_PassTheRowsThatNeedOneAsync</tests>
  Task<IReadOnlyList<OutboxBatchRow>> FetchOutboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    bool hasTransport,
    CancellationToken cancellationToken = default)
    => FetchOutboxBatchAsync(streamIds, instanceId, maxPerStream, maxBytes, cancellationToken);

  /// <summary>
  /// Continues outbox streams from the lease this instance already holds, without waiting for the
  /// next claim cycle. For each stream whose lease this instance holds, leases up to
  /// <paramref name="runLength"/> of the stream's next consecutive rows (stopping at the first row it
  /// may not take) and returns the rows it holds AFTER the last one the drain published, in
  /// <see cref="FetchOutboxBatchAsync(IReadOnlyList{Guid}, Guid, int, long?, CancellationToken)"/>'s
  /// shape and order. Rows at or before a stream's cursor are published and awaiting their
  /// completion; they are never returned again.
  /// </summary>
  /// <remarks>
  /// A stream the instance does not own, or one with nothing after its cursor, returns nothing. The
  /// default returns nothing, which a caller reads as "wait for the next claim", the behavior before
  /// continuation existed.
  /// </remarks>
  /// <param name="streams">Each stream to continue and the last message the drain published on it.</param>
  /// <param name="instanceId">The instance holding the streams' leases.</param>
  /// <param name="runLength">Most rows returned per stream.</param>
  /// <param name="maxBytes">Payload-byte cap per stream, as the fetch applies it; null disables it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunCoordinatorTests.cs:ContinueOutboxStreamsAsync_ReturnsTheNextRunAfterTheCursorAsync</tests>
  Task<IReadOnlyList<OutboxBatchRow>> ContinueOutboxStreamsAsync(
    IReadOnlyList<OutboxStreamCursor> streams,
    Guid instanceId,
    int runLength,
    long? maxBytes,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<OutboxBatchRow>>([]);

  /// <summary>
  /// The continuation, told whether the calling instance has a transport (#3426). For an instance with none, a row that
  /// has a destination is skipped: it is neither leased nor counted an attempt, and the run goes on behind it. The
  /// default ignores the fact and delegates, so an engine that has not implemented this continues as before.
  /// </summary>
  /// <param name="streams">Each stream to continue and the last message the drain published on it.</param>
  /// <param name="instanceId">The instance holding the streams' leases.</param>
  /// <param name="runLength">Most rows returned per stream.</param>
  /// <param name="maxBytes">Payload-byte cap per stream, as the fetch applies it; null disables it.</param>
  /// <param name="hasTransport">Whether the calling instance has a transport registered.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#an-instance-with-no-transport</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultInterfaceTests.cs:TheTransportAwareOutboxCalls_DefaultToTheCallsThatIgnoreTheFactAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TransportlessClaimCoordinatorTests.cs:TheDrainsFetchAndContinuation_ForAnInstanceWithNoTransport_PassTheRowsThatNeedOneAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTransportlessClaimTests.cs:TheDrainsFetchAndContinuation_ForAnInstanceWithNoTransport_PassTheRowsThatNeedOneAsync</tests>
  Task<IReadOnlyList<OutboxBatchRow>> ContinueOutboxStreamsAsync(
    IReadOnlyList<OutboxStreamCursor> streams,
    Guid instanceId,
    int runLength,
    long? maxBytes,
    bool hasTransport,
    CancellationToken cancellationToken = default)
    => ContinueOutboxStreamsAsync(streams, instanceId, runLength, maxBytes, cancellationToken);

  /// <summary>
  /// Per-stream-id payload fetch for the InboxDrainWorker. Mirror of
  /// <see cref="FetchOutboxBatchAsync"/> for <c>wh_inbox</c>, ordered by received_at within each stream.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream = 100,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<InboxBatchRow>>([]);

  /// <summary>
  /// Byte-budgeted fetch: bounds the slice by payload bytes as well as row count.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A separate overload rather than a parameter on the one above, deliberately. Changing the
  /// signature of a method that carries a default implementation SILENTLY un-implements it for
  /// every existing implementer — their method stops matching the interface, the class still
  /// compiles, and every call quietly falls through to the default. Doing exactly that here broke
  /// nineteen drain tests with empty results and no diagnostic, and would have done the same to
  /// any consumer's own coordinator.
  /// </para>
  /// <para>
  /// The default delegates to the count-only overload, so an engine that has not implemented this
  /// keeps its previous behavior (unbounded by bytes) instead of silently returning nothing.
  /// </para>
  /// </remarks>
  /// <param name="streamIds">Streams to drain.</param>
  /// <param name="instanceId">The claiming instance.</param>
  /// <param name="maxPerStream">Row cap per stream.</param>
  /// <param name="maxBytes">Payload-byte cap per stream; null disables it.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    CancellationToken cancellationToken = default)
    => FetchInboxBatchAsync(streamIds, instanceId, maxPerStream, cancellationToken);

  /// <summary>
  /// The inbox drain's fetch (#2958): stores the held, not yet stored received events of <paramref name="streamIds"/>
  /// first (the store pass that also runs in the claim), then returns what
  /// <see cref="FetchInboxBatchAsync(IReadOnlyList{Guid}, Guid, int, long?, CancellationToken)"/> returns for them. The
  /// drain fetches only streams a committed claim leased, so the claim's lease and stream ledger are in place, the order
  /// the store pass needs (#1256). Idempotent with the claim's own pass.
  /// </summary>
  /// <param name="streamIds">Streams to drain.</param>
  /// <param name="instanceId">The claiming instance.</param>
  /// <param name="maxPerStream">Row cap per stream.</param>
  /// <param name="maxBytes">Payload-byte cap per stream; null disables it.</param>
  /// <param name="partitionCount">The partition count the claim stores under (<c>ClaimWorkerOptions.PartitionCount</c>).</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The fetched rows. The default stores nothing and fetches as the byte-budgeted overload does: an engine
  /// whose claim stores everything it leases has nothing left to store.</returns>
  /// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/InboxDrainStoresWhatItFetchesTests.cs</tests>
  Task<IReadOnlyList<InboxBatchRow>> FetchInboxBatchStoredAsync(
    IReadOnlyList<Guid> streamIds,
    Guid instanceId,
    int maxPerStream,
    long? maxBytes,
    int partitionCount,
    CancellationToken cancellationToken = default)
    => FetchInboxBatchAsync(streamIds, instanceId, maxPerStream, maxBytes, cancellationToken);

  /// <summary>
  /// Cheap ID-only prefetch for the perspective drainer (Phase H step 7 slice 2). Returns
  /// (event_work_id, event_id) tuples for unprocessed <c>wh_perspective_events</c> rows leased
  /// to the caller, scoped to a single (stream_id, perspective_name), ordered by event_id ASC.
  /// The drainer uses this BEFORE pulling event bodies so it can filter against the in-memory
  /// cooldown cache and the cached cursor without paying the body-fetch + JSON-deserialize cost
  /// when no actual apply work is needed.
  /// </summary>
  /// <param name="streamId">Stream id to scope to.</param>
  /// <param name="perspectiveName">Perspective name to scope to.</param>
  /// <param name="instanceId">Calling instance id — only its leased rows are returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Pending event rows in event_id ASC order.</returns>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  Task<IReadOnlyList<PendingPerspectiveEvent>> FetchPendingPerspectiveEventsAsync(
    Guid streamId,
    string perspectiveName,
    Guid instanceId,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<PendingPerspectiveEvent>>([]);

  /// <summary>
  /// Slice 25: atomic per-stream claim+fetch. Claims (or re-leases) ALL eligible pending
  /// rows for <paramref name="streamId"/> / <paramref name="perspectiveName"/> to
  /// <paramref name="instanceId"/> — including orphans, expired-lease rows, and the
  /// caller's own rows whose lease should be extended — then returns the post-claim set
  /// in event_id ASC order. Prevents the cursor-advances-past-orphaned-rows race that
  /// produced residual cursor inversions after slices 23 + 24c shipped: a row that
  /// existed in <c>wh_perspective_events</c> but wasn't yet claimed by anyone was
  /// invisible to <see cref="FetchPendingPerspectiveEventsAsync"/>, so the cursor
  /// could advance past it, only for it to surface later (now behind cursor) and trigger
  /// a rewind.
  /// </summary>
  /// <param name="streamId">Stream id to scope to.</param>
  /// <param name="perspectiveName">Perspective name to scope to.</param>
  /// <param name="instanceId">Calling instance id — rows are leased to this id.</param>
  /// <param name="leaseDuration">Lease duration applied to claimed rows.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Pending event rows now leased to <paramref name="instanceId"/>, in event_id ASC order.</returns>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  Task<IReadOnlyList<PendingPerspectiveEvent>> ClaimAndFetchPendingPerspectiveEventsAsync(
    Guid streamId,
    string perspectiveName,
    Guid instanceId,
    TimeSpan leaseDuration,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<PendingPerspectiveEvent>>([]);

  /// <summary>
  /// Scoped event-body fetch from <c>wh_event_store</c> by event_id list (Phase H step 7 slice 4).
  /// Used by the perspective drainer AFTER its prefetch + filter pipeline narrows pending tuples
  /// to only those needing apply. Drainer pairs the result back to its prefetched
  /// <see cref="PendingPerspectiveEvent"/> tuples by event_id in C#, so the returned
  /// <see cref="StreamEventData.EventWorkId"/> is always <see cref="Guid.Empty"/>.
  /// </summary>
  /// <param name="eventIds">Event ids to fetch.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Matching event-store rows ordered by event_id ASC. Missing ids are silently dropped.</returns>
  /// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
  Task<IReadOnlyList<StreamEventData>> FetchEventsByIdsAsync(
    IReadOnlyList<Guid> eventIds,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<StreamEventData>>([]);

  /// <summary>
  /// The collective sink queue of one stream (#963): every unprocessed <c>__collective__</c> work row of
  /// <paramref name="streamId"/>, in the order its collectives apply, which is the order the database committed them
  /// (<c>commit_sequence</c> ascending, an unstamped row last, then <c>event_id</c>), the order a replay reads the
  /// stream in. Collectives that share an ordering key share a stream, so this is the queue that keeps them in line.
  /// </summary>
  /// <param name="streamId">The sink stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// The queue, or null when the engine does not provide one; the sink then reads the stream after its cursor, the
  /// behavior before the queue existed.
  /// </returns>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerCollectiveSinkTests.cs:CollectiveSink_OrderedQueue_AppliesInCommitOrder_WhenIdsRunBackwardAsync</tests>
  Task<IReadOnlyList<CollectiveSinkQueueEntry>?> FetchCollectiveSinkQueueAsync(
    Guid streamId,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<CollectiveSinkQueueEntry>?>(null);

  /// <summary>
  /// The head of one stream's collective sink queue (#1524): the queue of
  /// <see cref="FetchCollectiveSinkQueueAsync"/>, in the same order, from its start while each row is one
  /// <paramref name="throughWorkIds"/> names, then the first row it does not name, and nothing after that. A sink run
  /// applies only the leading rows it holds, so it reads its own rows and one more instead of the whole queue, which
  /// on a busy ordering key is the difference between linear and quadratic work.
  /// </summary>
  /// <param name="streamId">The sink stream.</param>
  /// <param name="throughWorkIds">The work rows the walk continues past: the run's held rows, and any row it already
  /// applied whose completion has not been written yet.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>
  /// The head, or null when the engine does not provide one; the sink then reads the whole queue with
  /// <see cref="FetchCollectiveSinkQueueAsync"/>. An engine that provides the head also answers
  /// <see cref="FetchCollectiveSinkQueueMembersAsync"/> without reading the whole queue.
  /// </returns>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CollectiveSinkQueueSqlTests.cs:FetchCollectiveSinkQueueHeadAsync_ReturnsTheHeadAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerCollectiveSinkQueueHeadTests.cs:CollectiveSink_QueueHead_NeverReadsTheWholeQueueAsync</tests>
  Task<IReadOnlyList<CollectiveSinkQueueEntry>?> FetchCollectiveSinkQueueHeadAsync(
    Guid streamId,
    IReadOnlyCollection<Guid> throughWorkIds,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<CollectiveSinkQueueEntry>?>(null);

  /// <summary>
  /// Which of the named rows are still in one stream's collective sink queue (#1524): each queued row whose work id
  /// is in <paramref name="workIds"/> or whose event is in <paramref name="eventIds"/>, in no particular order. The
  /// sink asks it for the rows it holds (a held row no longer queued was applied already) and for the predecessors
  /// its collectives name (#1003).
  /// </summary>
  /// <param name="streamId">The sink stream.</param>
  /// <param name="workIds">Work rows to look for.</param>
  /// <param name="eventIds">Events whose work rows to look for.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The named rows still queued. By default this filters <see cref="FetchCollectiveSinkQueueAsync"/>, and
  /// is empty when the engine has no queue.</returns>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CollectiveSinkQueueSqlTests.cs:FetchCollectiveSinkQueueMembersAsync_ReturnsTheNamedRowsStillQueuedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorCollectiveSinkQueueDefaultsTests.cs:Members_ByDefault_FilterTheWholeQueueAsync</tests>
  async Task<IReadOnlyList<CollectiveSinkQueueEntry>> FetchCollectiveSinkQueueMembersAsync(
    Guid streamId,
    IReadOnlyCollection<Guid> workIds,
    IReadOnlyCollection<Guid> eventIds,
    CancellationToken cancellationToken = default) {
    var queue = await FetchCollectiveSinkQueueAsync(streamId, cancellationToken).ConfigureAwait(false);
    return queue is null ? [] : [.. queue.Where(e => workIds.Contains(e.EventWorkId) || eventIds.Contains(e.EventId))];
  }

  /// <summary>
  /// Runs database maintenance tasks: purges completed messages, old deduplication entries,
  /// and stuck inbox messages. Called periodically by MaintenanceWorker.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Results for each maintenance task with row counts and durations.</returns>
  /// <docs>operations/infrastructure/maintenance</docs>
  Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);

  /// <summary>
  /// Runs the maintenance tasks as <see cref="PerformMaintenanceAsync(CancellationToken)"/> does, with the ephemeral body
  /// reap restricted to <paramref name="ephemeralReapEventIds"/>: the batch the maintenance worker read with
  /// <see cref="GetEphemeralBodiesAboutToReapAsync"/> and gave its destruction hook and compaction handler. A body that
  /// became eligible after that read is left for the next cycle, so no body is reaped unseen (#1999). <c>null</c>
  /// restricts nothing, for a cycle that read no batch. Default: the unrestricted call, for an engine with no ephemeral
  /// body offload, whose batch is always empty.
  /// </summary>
  /// <param name="ephemeralReapEventIds">The only ephemeral bodies the reap may delete, or <c>null</c> for any eligible one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Results for each maintenance task with row counts and durations.</returns>
  /// <docs>fundamentals/events/ephemeral-events#reap-deletes-what-the-hook-saw</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReapSeenSetTests.cs:Reap_GivenIds_DeletesOnlyThose_AnEmptyListNothing_AndNullEveryEligibleBodyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerReapScopeTests.cs:TheRestrictedCall_OnAnEngineThatImplementsOnlyTheUnrestrictedOne_RunsItAsync</tests>
  Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(
    IReadOnlyCollection<Guid>? ephemeralReapEventIds,
    CancellationToken cancellationToken = default)
    => PerformMaintenanceAsync(cancellationToken);

  /// <summary>
  /// Deletes <c>wh_inbox</c> rows whose <c>message_type</c> is NOT in the provided list of
  /// locally-handled types. Slice 3 of the resilient-transport plan — companion to slice 2's
  /// receptor-registry filter at receive. Slice 2 prevents new orphans from landing; this
  /// purges rows that accumulated before deploy or after a service stops consuming a type.
  /// </summary>
  /// <remarks>
  /// Pass the union of locally-handled assembly-qualified CLR type names (from receptor +
  /// perspective registries). Empty list = no-op (safe). Skips leased rows to avoid stomping
  /// on actively-dispatching work. Default impl returns empty list so non-Postgres backends
  /// and test fakes don't need to override.
  /// </remarks>
  /// <param name="handledTypeNames">Assembly-qualified type names handled locally.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Tuples of <c>(MessageId, MessageType, HandlerName)</c> that were deleted, for logging.</returns>
  Task<IReadOnlyList<PurgedOrphanInboxRow>> PurgeOrphanInboxAsync(
    IReadOnlyList<string> handledTypeNames,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<PurgedOrphanInboxRow>>([]);

  /// <summary>
  /// The distinct message types of the pending, unleased <c>wh_inbox</c> rows: the rows
  /// <see cref="PurgeOrphanInboxAsync"/> may delete. The orphan-inbox janitor asks the receive boundary's keep decision
  /// about each (#2066), so a type it keeps without a consumer (an absorbed namespace) is never purged. Default: none,
  /// which leaves the janitor's purge list as it was.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The distinct message type names.</returns>
  /// <docs>operations/workers/orphan-inbox-janitor</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorLifecycleAndJanitorTests.cs:GetPendingInboxMessageTypesAsync_ReturnsTheDistinctTypesOfPendingUnleasedRowsAsync</tests>
  Task<IReadOnlyList<string>> GetPendingInboxMessageTypesAsync(CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<string>>([]);

  /// <summary>
  /// Deletes pending, unleased <c>wh_inbox</c> rows whose <c>message_type</c> names one of
  /// <paramref name="messageTypeNames"/>: the maintenance sweep's way to drop work this service has decided
  /// not to perform. The maintenance worker passes <see cref="RepairTraffic.InboxMessageTypeNames"/> while
  /// <see cref="StreamIntegrityOptions.RepairMode"/> is <see cref="IntegrityRepairMode.ReportOnly"/>; without
  /// the sweep, a repair row that failed and backed off waits out its schedule and is only then discarded,
  /// one row per dispatch, long after the operator opted down.
  /// </summary>
  /// <remarks>
  /// A stored <c>message_type</c> may carry assembly version metadata or an envelope wrapper around the
  /// normalized name, so implementations match by containment of each normalized name. Leased rows are
  /// skipped: a row mid-dispatch is discarded by the dispatch seam, which applies the same mode check, and
  /// deleting under a live lease could race its completion. Empty list = no-op. Default impl returns 0 so
  /// non-Postgres backends and test fakes need not override.
  /// </remarks>
  /// <param name="messageTypeNames">Normalized assembly-qualified type names (see
  /// <see cref="EventTypeMatchingHelper.NormalizeTypeName"/>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows deleted.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegritySweepTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DiscardPendingMessagesSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperDiscardPendingMessagesTests.cs</tests>
  Task<long> DiscardPendingInboxMessagesAsync(
    IReadOnlyList<string> messageTypeNames,
    CancellationToken cancellationToken = default)
    => Task.FromResult(0L);

  /// <summary>
  /// The outbox half of <see cref="DiscardPendingInboxMessagesAsync"/>: deletes pending, unleased
  /// <c>wh_outbox</c> rows whose <c>message_type</c> names one of <paramref name="messageTypeNames"/>. The
  /// maintenance worker passes <see cref="IntegrityTraffic.OutboxTypesToDiscard"/>: what this service
  /// minted for a stream-integrity feature that is now off and never published (checkpoints, audit asks,
  /// report events, repair bundles), which would otherwise sit unpublished for as long as the feature is off.
  /// </summary>
  /// <remarks>Same matching and lease rules as the inbox half; empty list = no-op; default impl returns 0.</remarks>
  /// <param name="messageTypeNames">Normalized assembly-qualified type names.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows deleted.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerIntegritySweepTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DiscardPendingMessagesSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperDiscardPendingMessagesTests.cs</tests>
  Task<long> DiscardPendingOutboxMessagesAsync(
    IReadOnlyList<string> messageTypeNames,
    CancellationToken cancellationToken = default)
    => Task.FromResult(0L);

  /// <summary>
  /// Of <paramref name="streamIds"/>, the streams that still have a message of one of
  /// <paramref name="messageTypeNames"/> waiting: an outbox row not yet published (including one
  /// scheduled for later) or an inbox row not yet finished (including one being handled now).
  /// </summary>
  /// <remarks>
  /// <para>
  /// Answers "is a wake-up still coming for this stream?" without reading the payloads. The saga
  /// sweep asks it before re-arming a saga's completion watchdog, so it never wakes a saga early or
  /// starts a second chain beside a live one.
  /// </para>
  /// <para>
  /// Type names match by containment, like the discard sweeps: a stored <c>message_type</c> may carry
  /// assembly version metadata or an envelope wrapper around the normalized name. A message on the
  /// transport between the two tables is in neither, which the caller covers with its own guard.
  /// </para>
  /// <para>
  /// The default returns <see langword="null"/>: this coordinator cannot tell. A caller must then act
  /// as if every stream had a wake coming, which is the side on which nothing is duplicated.
  /// </para>
  /// </remarks>
  /// <param name="streamIds">The streams to check.</param>
  /// <param name="messageTypeNames">Normalized type names to look for.</param>
  /// <param name="cancellationToken">Cancels the query.</param>
  /// <returns>The subset of <paramref name="streamIds"/> with such a message waiting, or <see langword="null"/> when unknown.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#stranded-sagas</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamsWithPendingMessagesSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamsWithPendingMessagesTests.cs</tests>
  Task<IReadOnlySet<Guid>?> GetStreamsWithPendingMessagesAsync(
    IReadOnlyList<Guid> streamIds,
    IReadOnlyList<string> messageTypeNames,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlySet<Guid>?>(null);

  /// <summary>
  /// v0.657 slice 5: structural canary for the "row claimed but never drained"
  /// bug class. Returns <c>wh_outbox</c> rows whose <c>attempts</c> exceeds
  /// <paramref name="maxAttempts"/> AND have not been processed.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A production forensic investigation exposed a class of bug — silent stuck rows — that bypasses
  /// every downstream defense. This surface lets the maintenance worker log a
  /// Warning per row exhibiting the symptom, independent of root cause.
  /// </para>
  /// <para>
  /// Default impl returns empty list so non-Postgres backends and test fakes
  /// don't need to override. Postgres backend uses a partial index gated on
  /// <c>attempts &gt; 5</c> so query cost is O(log N) on a near-empty set.
  /// </para>
  /// </remarks>
  /// <param name="maxAttempts">Threshold — rows with attempts &gt; this are surfaced.</param>
  /// <param name="limit">Cap on returned rows so log emission is bounded under saturation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>operations/observability/stuck-row-sentinel</docs>
  Task<IReadOnlyList<StuckRow>> FindStuckOutboxRowsAsync(
    int maxAttempts,
    int limit,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<StuckRow>>([]);

  /// <summary>
  /// Per-group statistics over coalesce-pending outbox rows
  /// (<c>coalesce_group IS NOT NULL AND processed_at IS NULL</c>) — the coalesce shipper's
  /// per-tick view for its quiet-window / max-delay firing decisions. Served by the
  /// worker index (<c>idx_outbox_coalesce_pending</c>); only pending singles ever live in it.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Stats per pending group; empty when nothing is pending (or for non-SQL fakes).</returns>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoalesceFoldCoordinatorSqlTests.cs:GetPendingCoalesceGroupStats_ReturnsPerGroupCountsAndAgesAsync</tests>
  Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default)
    // Default no-op for test fakes and stores without coalescing support.
    => Task.FromResult<IReadOnlyList<CoalesceGroupStats>>([]);

  /// <summary>
  /// Fetches up to <paramref name="limit"/> pending singles for <paramref name="group"/>,
  /// oldest first, as full <see cref="OutboxMessage"/> rows. SQL implementations use
  /// <c>FOR UPDATE SKIP LOCKED</c> so two shippers folding the same group at the same instant
  /// partition the rows instead of colliding. The residual fetch→complete race window is
  /// tolerated by design: composites are identity-preserving, so a double-folded single
  /// dedups at the consumer's inbox rather than double-delivering.
  /// </summary>
  /// <param name="group">The coalesce group (tag string).</param>
  /// <param name="limit">Maximum rows to fetch (the binding's MaxBatchCount).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The fetched pending singles; empty when the group has drained.</returns>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoalesceFoldCoordinatorSqlTests.cs:FetchPendingCoalesce_ReturnsOldestFirstUpToLimitAsync</tests>
  Task<IReadOnlyList<OutboxMessage>> FetchPendingCoalesceAsync(string group, int limit, CancellationToken cancellationToken = default)
    // Default no-op for test fakes and stores without coalescing support.
    => Task.FromResult<IReadOnlyList<OutboxMessage>>([]);

  /// <summary>
  /// Completes one fold IN ONE TRANSACTION: inserts <paramref name="compositeMessages"/> as
  /// immediately-shippable outbox rows (via the store seam, so the doorbell and partition
  /// stamping behave exactly as any store) and marks the <paramref name="foldedIds"/> singles
  /// processed. Crash-safety falls out of the transaction: a single is either still pending
  /// (floor intact) or folded (composite exists) — never both, never neither.
  /// </summary>
  /// <param name="foldedIds">Message ids of the singles this fold bundles.</param>
  /// <param name="compositeMessages">The built composite outbox message(s).</param>
  /// <param name="partitionCount">Partition count for the store seam.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoalesceFoldCoordinatorSqlTests.cs:CompleteCoalesceFold_InsertsCompositeAndCompletesSinglesAtomicallyAsync</tests>
  Task CompleteCoalesceFoldAsync(
    IReadOnlyList<Guid> foldedIds,
    OutboxMessage[] compositeMessages,
    int partitionCount,
    CancellationToken cancellationToken = default)
    // Default no-op for test fakes and stores without coalescing support.
    => Task.CompletedTask;

  /// <summary>
  /// The deadline-degrade release: clears <c>coalesce_group</c> and <c>scheduled_for</c> on
  /// <paramref name="group"/>'s rows whose floor has matured
  /// (<c>scheduled_for &lt;= NOW() AND processed_at IS NULL</c>), moving them into the
  /// eligible-scan index so the normal pump ships them individually. Run once on shipper
  /// startup (recovery) and each tick as a backstop — degraded is slower, never lost, and the
  /// transition is explicit and counted, never a silent query union.
  /// </summary>
  /// <param name="group">The coalesce group (tag string).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows released.</returns>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoalesceFoldCoordinatorSqlTests.cs:ReleaseMaturedCoalesce_ReleasesOnlyMaturedRows_AndClaimShipsThemAsync</tests>
  Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default)
    // Default no-op for test fakes and stores without coalescing support.
    => Task.FromResult(0);

  /// <summary>Mirror of <see cref="FindStuckOutboxRowsAsync"/> for <c>wh_inbox</c>.</summary>
  /// <docs>operations/observability/stuck-row-sentinel</docs>
  Task<IReadOnlyList<StuckRow>> FindStuckInboxRowsAsync(
    int maxAttempts,
    int limit,
    CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyList<StuckRow>>([]);

  /// <summary>
  /// Drops the given inbox rows that are still unprocessed and past <paramref name="maxAttempts"/>, and returns how many
  /// (#2117). The maintenance cycle calls it for exhausted control-plane rows, which are never stored in the dead-letter
  /// table, when no dispatcher concluded them. In debug mode a row is kept with its processed time stamped.
  /// </summary>
  /// <param name="messageIds">The rows to drop.</param>
  /// <param name="maxAttempts">The attempt ceiling, re-checked so a row concluded meanwhile is left alone.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows dropped. Default: none, for engines without an inbox.</returns>
  /// <docs>operations/observability/stuck-row-sentinel#exhausted-rows-are-concluded</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ExhaustedInboxDropSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDefaultsTests.cs:DropExhaustedInboxRowsAsync_WithoutProviderSupport_DropsNothingAsync</tests>
  Task<int> DropExhaustedInboxRowsAsync(
    IReadOnlyList<Guid> messageIds,
    int maxAttempts,
    CancellationToken cancellationToken = default)
    => Task.FromResult(0);
}

/// <summary>
/// One inbox row deleted by <see cref="IWorkCoordinator.PurgeOrphanInboxAsync"/>. Returned for
/// structured logging and metrics — operators want to see which type names dominated a purge.
/// </summary>
public sealed record PurgedOrphanInboxRow(Guid MessageId, string MessageType, string HandlerName);

/// <summary>
/// Result of a single maintenance task executed by <see cref="IWorkCoordinator.PerformMaintenanceAsync"/>.
/// </summary>
/// <param name="TaskName">Name of the maintenance task (e.g., "purge_completed_outbox").</param>
/// <param name="RowsAffected">Number of rows affected by the task.</param>
/// <param name="DurationMs">Duration of the task in milliseconds.</param>
/// <param name="Status">Status of the task (e.g., "ok").</param>
/// <docs>operations/infrastructure/maintenance</docs>
public sealed record MaintenanceResult(string TaskName, long RowsAffected, double DurationMs, string Status);

/// <summary>
/// <summary>
/// Information about a perspective cursor that requires rewind.
/// Returned by <see cref="IWorkCoordinator.GetCursorsRequiringRewindAsync"/>.
/// </summary>
/// <param name="StreamId">The stream requiring rewind.</param>
/// <param name="PerspectiveName">The perspective that needs rewind on this stream.</param>
/// <param name="LastEventId">Current cursor position.</param>
/// <param name="RewindTriggerEventId">The late-arriving event that triggered the rewind.</param>
/// <docs>fundamentals/perspectives/rewind</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoordinatorRecordSurfaceTests.cs:RewindCursorInfo_PositionalCtor_RoundTripsAllValuesAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoordinatorRecordSurfaceTests.cs:RewindCursorInfo_NullsAreAllowedAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerStartupAndMaintenanceTests.cs:Startup_RewindScanBlockingMode_StartsConsumersAndHoldsOnlyTheBarrierAsync</tests>
public record RewindCursorInfo(Guid StreamId, string PerspectiveName, Guid? LastEventId, Guid? RewindTriggerEventId);

/// <summary>What one carry of rewind flags no queued work carries did (#2811).</summary>
/// <param name="Carried">Flags whose trigger (or its floor) was queued.</param>
/// <param name="Cleared">Flags cleared because nothing at or after the trigger can be replayed.</param>
/// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs</tests>
public readonly record struct FlaggedRewindCarry(int Carried, int Cleared);

/// <summary>A flagged rewind whose replay found nothing to apply (#3464).</summary>
/// <param name="StreamId">The stream that was replayed.</param>
/// <param name="PerspectiveName">The perspective it was replayed for.</param>
/// <param name="TriggerEventId">The event the cursor was flagged from.</param>
/// <param name="EventWorkIds">The queued rows the rewind ran for.</param>
/// <param name="Generation">The cursor generation the flag was read under; null when the reader does not track one.</param>
/// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs</tests>
public sealed record EmptyRewind(
  Guid StreamId, string PerspectiveName, Guid TriggerEventId, IReadOnlyList<Guid> EventWorkIds, long? Generation);

/// <summary>A flagged rewind that was refused, its late event dropped (#3478).</summary>
/// <param name="StreamId">The stream whose history is gone.</param>
/// <param name="PerspectiveName">The perspective the rewind was asked for.</param>
/// <param name="DroppedEventId">The event the cursor was flagged from, which the refusal dropped.</param>
/// <param name="EventWorkIds">The queued rows the rewind ran for.</param>
/// <param name="Generation">The cursor generation the flag was read under; null when the reader does not track one.</param>
/// <docs>fundamentals/perspectives/rewind#a-refused-rewind</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs</tests>
public sealed record RefusedRewind(
  Guid StreamId, string PerspectiveName, Guid DroppedEventId, IReadOnlyList<Guid> EventWorkIds, long? Generation);

/// <summary>
/// An event where all perspectives completed but PostLifecycle was never fired.
/// Returned by <see cref="IWorkCoordinator.GetOrphanedLifecycleEventsAsync"/> for replay.
/// </summary>
/// <param name="EventId">The event's unique identifier.</param>
/// <param name="StreamId">The stream the event belongs to.</param>
/// <param name="Envelope">The deserialized message envelope for receptor invocation.</param>
/// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
public sealed record OrphanedLifecycleEvent(Guid EventId, Guid StreamId, IMessageEnvelope Envelope);

/// <summary>A span of time over when events were stored, on the clock that stamps them.</summary>
/// <param name="From">The first moment of the span.</param>
/// <param name="To">The first moment after the span.</param>
/// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:AnEventIsInTheWindow_FromItsStartUpToItsEndAsync</tests>
public readonly record struct OrphanedLifecycleWindow(DateTimeOffset From, DateTimeOffset To);

/// <summary>The last event a page of <see cref="IWorkCoordinator.GetOrphanedLifecycleEventsAsync"/> read: the next page starts after it.</summary>
/// <param name="CreatedAt">When it was stored.</param>
/// <param name="EventId">Its id, which orders the events stored at one moment.</param>
/// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:Pages_ReturnEveryEventOfTheWindowOnce_OldestFirstAsync</tests>
public readonly record struct OrphanedLifecyclePosition(DateTimeOffset CreatedAt, Guid EventId);

/// <summary>One page of events whose terminal lifecycle stages never finished.</summary>
/// <param name="Events">The events, oldest first.</param>
/// <param name="Next">What to pass for the next page, or null when the window is read to its end.</param>
/// <docs>fundamentals/lifecycle/lifecycle-coordinator#lifecycle-reconciliation</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrphanedLifecycleReplaySqlTests.cs:Pages_ReturnEveryEventOfTheWindowOnce_OldestFirstAsync</tests>
public sealed record OrphanedLifecyclePage(IReadOnlyList<OrphanedLifecycleEvent> Events, OrphanedLifecyclePosition? Next) {
  /// <summary>No events, and no more pages.</summary>
  public static OrphanedLifecyclePage Empty { get; } = new([], null);
}

/// <summary>
/// Outcome of <see cref="IWorkCoordinator.ReclassifyEventsEphemeralAsync"/>: how many historical events of
/// a type were reclassified Sourced→Ephemeral, across how many streams, and how many streams were skipped
/// because reclassifying there would have produced a mixed (part-Sourced, part-Ephemeral) stream.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
public sealed record EphemeralReclassificationResult(
  long EventsReclassified,
  long StreamsReclassified,
  long StreamsBlocked) {
  /// <summary>Nothing reclassified — the default/no-op result.</summary>
  public static EphemeralReclassificationResult Empty { get; } = new(0, 0, 0);
}

/// <summary>
/// A per-type rewind-grace override — the type's (current) CLR name and its
/// <c>[Ephemeral(RewindGraceSeconds)]</c> value in seconds.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
public sealed record EphemeralTypeGrace(string EventTypeName, int GraceSeconds);

/// <summary>
/// One perspective's row-retention declaration, carried from the C# registry into the perspective
/// registry so the reaper can sweep only enrolled perspectives.
/// </summary>
/// <remarks>
/// Enrollment and duration are separate: an enrolled perspective with both windows null is swept
/// but has no default rule, so its rows expire only by an explicitly assigned expiry. Null stays
/// distinct from zero, which would mean expire-immediately.
/// </remarks>
/// <docs>fundamentals/perspectives/row-retention</docs>
public sealed record PerspectiveRetentionDeclaration(
  string ClrTypeName,
  bool Enrolled,
  int? TtlSeconds,
  int? MaxAgeSeconds,
  int? CapPerScope = null,
  string? CapScopeKey = null);

/// <summary>
/// One offload-claim ledger entry: the storage key of a transport-offloaded blob and the keyed
/// store that holds it. The passive sweep resolves the provider per claim, deletes the blob, and
/// removes the row only on success.
/// </summary>
/// <docs>fundamentals/offloads/message-body-store</docs>
public sealed record OffloadClaimRecord(string StorageKey, string ProviderName);

/// <summary>Outcome of one perspective-row retention sweep invocation.</summary>
/// <param name="RowsAffected">Rows destroyed by the sweep.</param>
/// <param name="Status">The sweep's status string (<c>ok</c>, <c>skipped (debug_mode=true)</c>, <c>unsupported</c>, …).</param>
/// <docs>fundamentals/perspectives/row-retention#how-rows-are-evicted</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveRowDestructionSeamSqlTests.cs</tests>
public sealed record PerspectiveRowReapResult(int RowsAffected, string Status);

/// <summary>
/// One perspective whose declared retention window the maintenance cycle adopted: the registry key
/// and the rows past the window at the moment the gate opened (see
/// <see cref="IWorkCoordinator.AdoptEnrolledPerspectiveRetentionAsync"/>).
/// </summary>
/// <param name="ClrTypeName">The perspective model's CLR type name, the registry key.</param>
/// <param name="Backlog">Rows past the declared window when adoption happened.</param>
/// <docs>fundamentals/perspectives/row-retention</docs>
public sealed record PerspectiveRetentionAdoption(string ClrTypeName, long Backlog);

/// <summary>A perspective model's registry identity: its CLR type name and physical table.</summary>
/// <param name="ClrTypeName">The model's CLR type name (the registry key).</param>
/// <param name="TableName">The perspective's physical table.</param>
/// <docs>fundamentals/perspectives/row-retention#stream-groups</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamGroupCascadeSqlTests.cs</tests>
public sealed record PerspectiveTableName(string ClrTypeName, string TableName);

/// <summary>
/// A <c>(stream, perspective)</c> pair that must be snapshotted before the reaper deletes its consumed,
/// aged ephemeral bodies, carrying the perspective cursor's last processed event id and the reap boundary, the last
/// body (by version) the cycle is about to reap (#2296). The snapshot is taken through the boundary, so a late event
/// below the cursor but above the boundary still finds a rewind floor.
/// </summary>
/// <param name="StreamId">The stream.</param>
/// <param name="PerspectiveName">The perspective whose rewind floor the snapshot is.</param>
/// <param name="LastEventId">The cursor's last processed event.</param>
/// <param name="BoundaryEventId">The last body the cycle is about to reap, or null when the reader does not say; the
/// bootstrap is then taken at the cursor.</param>
/// <docs>fundamentals/events/ephemeral-events#the-reap-boundary-snapshot</docs>
public sealed record EphemeralSnapshotTarget(Guid StreamId, string PerspectiveName, Guid LastEventId, Guid? BoundaryEventId = null);

/// <summary>
/// Result of the tier-2 ancient-ephemeral-pointer prune
/// (<see cref="IWorkCoordinator.PruneAncientEphemeralPointersAsync"/>): how many pointers were deleted and
/// why/why-not (<c>disabled</c> | <c>skipped (debug_mode=true)</c> | <c>not due</c> | <c>running on another instance</c> |
/// <c>ok</c> | <c>ok (more due, next cycle)</c> | <c>unsupported</c>).
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
public sealed record EphemeralPointerPruneResult(long RowsPruned, string Status) {
  /// <summary>The status of a call that left pointers to read: the next call is due at once.</summary>
  public const string MORE_DUE = "ok (more due, next cycle)";

  /// <summary>Whether the prune's drain is under way, so calling it again now goes on with it (#3354).</summary>
  /// <docs>fundamentals/events/ephemeral-events#a-drain-is-many-short-calls</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/EphemeralPointerPruneDrainTests.cs</tests>
  public bool MoreDue => Status == MORE_DUE;
}

/// <summary>
/// Result of an A1 gated prefix truncate (<see cref="IWorkCoordinator.TruncateStreamPrefixAsync"/>): the
/// <see cref="Status"/> (<c>truncated</c> = detail removed | <c>blocked</c> = a perspective has not consumed
/// past the truncate point | <c>no_carry_forward</c> = no surviving event above the truncate point | <c>held</c> = an
/// active destruction hold covers an event in the range | <c>cursor_behind</c> = a perspective whose cursor is in
/// the range has not yet consumed the first surviving event, so its cursor cannot move onto it | <c>debug_skipped</c>
/// | <c>unsupported</c>) and how many events were truncated (0 unless <c>truncated</c>). Named
/// <c>StreamCloseResult</c> until #1731. <c>HeldRefusals</c> (#2666) is, for an <c>awaiting_seal</c> answer, the cut's
/// refusals in a row the seal gate's record counted; 0 otherwise.
/// </summary>
/// <docs>fundamentals/events/event-streams#truncating-a-stream-prefix</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/PublishedSealHoldShapeTests.cs:ThePublishedTwoValueTruncateResult_StillConstructsAndDeconstructs_AndRefusalsAreSetByNameAsync</tests>
public sealed record StreamTruncateResult(string Status, long EventsTruncated) {
  /// <summary>
  /// #2666: for an <c>awaiting_seal</c> answer, the cut's refusals in a row the seal gate's record counted; 0 otherwise.
  /// A named member rather than a third positional value, so the published constructor and deconstruction keep their shape.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
  public int HeldRefusals { get; init; }
}

/// <summary>
/// The <see cref="StreamTruncateResult.Status"/> values the prefix truncator adds to the coordinator's when it runs a
/// disposition it cannot carry out (#1735). Nothing was removed in either case.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#dispositions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamPrefixTruncatorDispositionTests.cs</tests>
public static class StreamTruncateStatus {
  /// <summary><see cref="Lifecycle.Disposition.Compact"/> with no <see cref="Lifecycle.ICompactionHandler"/> registered.</summary>
  public const string COMPACTION_UNAVAILABLE = "compaction_unavailable";

  /// <summary>
  /// <see cref="Lifecycle.Disposition.CryptoShred"/> before it shipped. The prefix truncate no longer returns it (#2980); it
  /// is kept so a caller that compares with it still compiles.
  /// </summary>
  public const string CRYPTO_SHRED_UNAVAILABLE = "crypto_shred_unavailable";

  /// <summary>
  /// <see cref="Lifecycle.Disposition.CryptoShred"/> while a key a protected event of the range is sealed under is still
  /// held, or cannot be checked (#2980): the detail is kept, since discarding it would discard data nobody erased. The
  /// truncate discards it once every such key is destroyed.
  /// </summary>
  public const string CRYPTO_SHRED_KEYS_LIVE = "crypto_shred_keys_live";
}

/// <summary>
/// #3034: a consumer's fold of a stream-level window counting its archived history
/// (<see cref="IWorkCoordinator.ComputeStreamDigestsForChunkCountingArchivedAsync"/>).
/// </summary>
/// <param name="Digests">The window's digest of each stream that has one, live and archived history together.</param>
/// <param name="Unfoldable">The streams whose archived history cannot be folded by window here: neither side compares
/// them.</param>
/// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
public sealed record ArchivedChunkFold(IReadOnlyList<StreamDigest> Digests, IReadOnlyList<Guid> Unfoldable);

/// <summary>
/// An event read back from the A1 cold-storage archive (<c>wh_event_archive</c>) via
/// <see cref="IWorkCoordinator.GetArchivedEventsAsync"/>: the preserved detail of a truncated stream prefix. Carries
/// identity + type + the raw body/metadata JSON (typed-envelope rehydration into a rebuild is a later phase).
/// <see cref="Whizbang.Core.Archival.IArchiveStore.ReadAsync"/> returns the same type with every stored column filled,
/// so a reader can rebuild the event exactly as the hot store held it.
/// </summary>
/// <docs>fundamentals/events/archive-store#reading-an-archive</docs>
public sealed record ArchivedEvent(
  Guid EventId, Guid StreamId, long Version, string EventType, string? EventDataJson, string? MetadataJson) {
  /// <summary>The event's scope as stored (<c>jsonb</c> text), or null when it had none.</summary>
  public string? ScopeJson { get; init; }

  /// <summary>The aggregate id stored with the event, or null.</summary>
  public Guid? AggregateId { get; init; }

  /// <summary>The aggregate (stream) type stored with the event, or null.</summary>
  public string? AggregateType { get; init; }

  /// <summary>When the event was first stored, or null for a row archived without it.</summary>
  public DateTimeOffset? CreatedAt { get; init; }

  /// <summary>The event's flags (<c>EventFlags</c> bits), or null for a row archived before flags were kept.</summary>
  public int? Flags { get; init; }

  /// <summary>The event's local commit sequence, or null for a row archived before it was kept or never stamped.</summary>
  public long? CommitSequence { get; init; }

  /// <summary>The service the event originated in, for a received event; null for a local one.</summary>
  public Guid? OriginServiceId { get; init; }

  /// <summary>The event's commit sequence in its origin service, for a received event.</summary>
  public long? OriginCommitSequence { get; init; }

  /// <summary>
  /// #2800: the version the event's origin appended it at in its stream, for a received event; null for a local one, an
  /// event archived before the archive kept it, or one received from an origin that sent none.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
  public long? OriginStreamVersion { get; init; }
}

/// <summary>
/// An ephemeral event body the reaper is about to delete (E2), passed to a destruction hook so it can
/// preserve the body before the reap. Carries the identity + type needed to build a
/// <see cref="Whizbang.Core.Lifecycle.DestructionContext"/>.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
public sealed record EphemeralDestructionTarget(Guid EventId, Guid StreamId, string EventType);

/// <summary>
/// A stored type-definition fingerprint row — one distinct type-definition-version keyed by its content
/// hashes (lowercase hex). Loaded on startup so the reconciler can diff the code's current definitions.
/// </summary>
/// <docs>fundamentals/events/type-definition-fingerprint</docs>
public sealed record TypeDefinitionInfo(
  int DefinitionId,
  string EventType,
  string SettingsHashHex,
  string SchemaHashHex,
  int SchemaVersion);

/// <summary>
/// Result of <see cref="IWorkCoordinator.RegisterTypeDefinitionAsync"/>: the definition's id, whether it
/// was newly inserted, and the type's previous definition id (non-null only on a genuinely new insert).
/// </summary>
/// <docs>fundamentals/events/type-definition-fingerprint</docs>
public sealed record TypeDefinitionRegistration(int DefinitionId, bool IsNew, int? PreviousDefinitionId) {
  /// <summary>No-op sentinel for engines without the fingerprint tables.</summary>
  public static TypeDefinitionRegistration None { get; } = new(0, false, null);
}

/// <summary>
/// How one type definition superseded another — labels a <c>wh_definition_lineage</c> edge so a stale
/// definition names the kind of migration that brings its events current.
/// </summary>
/// <docs>fundamentals/events/type-definition-fingerprint</docs>
public enum DefinitionRelationship {
  /// <summary>The payload schema changed — events need upcasting.</summary>
  SchemaUpgradedTo = 0,
  /// <summary>The storage classification changed (e.g. Sourced → Ephemeral) — events need reclassifying.</summary>
  ReclassifiedTo = 1,
  /// <summary>Behavioral settings changed without a storage-class or schema change.</summary>
  MetadataChangedTo = 2,
}

/// <summary>
/// Information about a perspective cursor.
/// Used by PerspectiveWorker to determine where to start reading events.
/// </summary>
public record PerspectiveCursorInfo {
  /// <summary>
  /// Stream ID for the checkpoint.
  /// </summary>
  public required Guid StreamId { get; init; }

  /// <summary>
  /// Name of the perspective.
  /// </summary>
  public required string PerspectiveName { get; init; }

  /// <summary>
  /// Last event ID that was successfully processed.
  /// NULL if perspective has never processed this stream.
  /// </summary>
  public Guid? LastEventId { get; init; }

  /// <summary>
  /// Slice 26.13 — commit_sequence of <see cref="LastEventId"/> at the time of cursor
  /// advance. Hydrated by joining <c>wh_perspective_cursors.last_event_id</c> to
  /// <c>wh_event_store.commit_sequence</c>. NULL when the cursor has never advanced or when
  /// the underlying event hasn't been stamped yet. PerspectiveWorker prefetch uses this to
  /// warm <see cref="Whizbang.Core.Workers.PerspectiveCursorCache.SetCommitSequence"/> so the
  /// commit-sequence-based inversion detector runs on cold caches (process start, post-rewind),
  /// not the UUIDv7 event_id fallback path.
  /// </summary>
  public long? LastCommitSequence { get; init; }

  /// <summary>
  /// Current processing status.
  /// </summary>
  public PerspectiveProcessingStatus Status { get; init; }

  /// <summary>
  /// The event ID that triggered a rewind (set when status has RewindRequired flag).
  /// NULL when no rewind is needed.
  /// </summary>
  public Guid? RewindTriggerEventId { get; init; }

  /// <summary>
  /// The commit-sequence frontier the last completed replay of this pair read through
  /// (<see cref="PerspectiveCursorCompletion.ReplayedThroughCommitSequence"/>); null when no replay recorded one. A work
  /// row for an event stamped at or below it is already applied (#2366).
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  public long? ReplayedThroughCommitSequence { get; init; }

  /// <summary>
  /// The cursor's generation (#2788): raised each time a writer asks for a rewind on it (sets the flag, names a trigger,
  /// restamps the flag times or clears the replay frontier), never by a completion that settles one. Null for a driver or
  /// revision that does not read it.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs</tests>
  public long? Generation { get; init; }

  /// <summary>
  /// Whether a rebuild of a strict perspective holds the cursor now (#2788, <see cref="Perspectives.IPerspectiveRebuildHolds"/>):
  /// the rebuild is rewriting the stream's row, and a worker leaves the stream until the hold is released or lapses.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs</tests>
  public bool HeldByRebuild { get; init; }
}

/// <summary>
/// Result of a claim/drain cycle containing work that needs processing.
/// </summary>
/// <summary>
/// Statistics gathered periodically for observability gauges.
/// Contains expensive COUNT-based metrics that are too costly for every-tick measurement.
/// </summary>
public record WorkCoordinatorStatistics {
  /// <summary>Unprocessed perspective events awaiting projection.</summary>
  public long PendingPerspectiveEvents { get; init; }

  /// <summary>Unprocessed outbox messages awaiting publishing.</summary>
  public long PendingOutbox { get; init; }

  /// <summary>Unprocessed inbox messages awaiting handling.</summary>
  public long PendingInbox { get; init; }

  /// <summary>Active streams tracked in wh_active_streams.</summary>
  public long ActiveStreams { get; init; }
}

/// <summary>
/// One inbox stream of a claim as the batch hook sees it (priority step 1): the stream's most urgent row, its
/// oldest arrival and how many of its rows the batch holds, folded by the coordinator over the rows the claim
/// returned for the stream.
/// </summary>
/// <docs>fundamentals/messaging/message-priority#hooks</docs>
public sealed record InboxStreamFold(Guid StreamId, int FoldedPriority, DateTimeOffset? OldestReceivedAt, int PendingRows);

/// <summary>
/// Contains the results of a work batch poll including work items for this instance to process.
/// </summary>
public record WorkBatch {
  /// <summary>
  /// Inbox work to process (includes both new pending messages and orphaned messages with expired leases).
  /// From the application's perspective, these are the next messages to handle.
  /// </summary>
  public required List<InboxWork> InboxWork { get; init; }

  /// <summary>
  /// Perspective checkpoints to process (catch-up processing for perspectives).
  /// Each item represents a stream that needs perspective updates.
  /// </summary>
  public required List<PerspectiveWork> PerspectiveWork { get; init; }

  /// <summary>The inbox streams of this claim folded for the batch hooks (priority step 1); empty when the coordinator does not fold.</summary>
  /// <docs>fundamentals/messaging/message-priority#hooks</docs>
  public IReadOnlyList<InboxStreamFold> InboxStreams { get; init; } = [];

  /// <summary>
  /// Stream IDs that have leased perspective events for this instance.
  /// The worker determines which perspectives apply from event types using its C# registry.
  /// Replaces the per-event PerspectiveWork return for drain mode.
  /// </summary>
  public List<Guid> PerspectiveStreamIds { get; init; } = [];

  /// <summary>
  /// Distinct stream IDs that have leased outbox messages for this instance — the per-stream-id
  /// drain channel surface for the new <c>OutboxDrainWorker</c>. Restored from the archive plan's
  /// poller-vs-drainer split: the poller emits stream_ids only (small payload); the drainer
  /// fetches payloads on demand via <see cref="IWorkCoordinator.FetchOutboxBatchAsync"/>. It is the only outbox
  /// surface of a claim: a batch carries no outbox rows (#3397).
  /// </summary>
  public List<Guid> OutboxStreamIds { get; init; } = [];

  /// <summary>
  /// True when this claim's outbox ACQUISITION leased its whole row bound
  /// (<see cref="ClaimWorkRequest.MaxOutboxAcquireRows"/>), so the backlog it was taken from is at
  /// least that large again and the claim loop may claim once more without waiting. Only new work
  /// sets it: a claim that re-offers what the instance already holds leaves it false, which is what
  /// keeps an immediate re-claim from turning into a re-offer spin. False when the store does not
  /// report it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/claim-loop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerAcquisitionBoundsTests.cs:FullOutboxAcquisition_ClaimsAgainWithoutSpacingAsync</tests>
  public bool OutboxAcquisitionFull { get; init; }

  /// <summary>
  /// How many inbox rows this claim's acquisition leased (#2958), as the store says it; null when it does not say (a
  /// store, or a schema, that does not report it). A claim returns the streams it acquired and the streams it re-offers
  /// in one set, so only this count says whether the claim took new rows at all.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/claim-loop#stealing</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerStealLogTests.cs</tests>
  public int? InboxRowsAcquired { get; init; }

  /// <summary>
  /// True when the claim found the calling instance's registration row missing or stale. The claim
  /// never writes that row (#1226): a write inside the claim's transaction held the row until the
  /// claim committed, and a heartbeat for the same instance waited for the whole claim. The caller
  /// registers instead, in a statement of its own, once the claim has returned. False when the store
  /// does not report it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/claim-loop</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerRegistrationTests.cs:AClaimThatReportsAStaleRegistration_IsFollowedByARegistrationOnThePinnedConnectionAsync</tests>
  public bool InstanceRegistrationStale { get; init; }

  /// <summary>
  /// True when the claim was handed a partition assignment version (<see cref="ClaimWorkRequest.PartitionAssignment"/>)
  /// that is no longer the published one, or whose lease has run out (#1254). The claim ranked itself instead, and
  /// the caller refreshes its cached copy. False when the store does not report it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/ClaimWorkerPartitionAssignmentTests.cs:AClaimThatReportsTheAssignmentStale_MarksTheCacheStaleAsync</tests>
  public bool PartitionAssignmentStale { get; init; }

  /// <summary>
  /// The partition epoch this instance held each claimed stream's partition at when it claimed it, keyed by stream id
  /// (#2556). Present only when the service owns partitions by map. A write that commits a result for the stream names
  /// it, and lands only while it is still the partition's epoch. A value of -1 means the claim was made without owning
  /// the partition, so nothing written under it lands. Empty when the service does not own by map, or the store does
  /// not report epochs.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AClaimInMapMode_CarriesTheEpochOfEachStreamsPartitionAsync</tests>
  public IReadOnlyDictionary<Guid, long> StreamEpochs { get; init; } = new Dictionary<Guid, long>();

  /// <summary>
  /// The partition number of each claimed stream, keyed by stream id, as the claim reported it; read with
  /// <see cref="StreamEpochs"/> to name a write's tenure. Empty when the store does not report it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AClaimInMapMode_CarriesTheEpochOfEachStreamsPartitionAsync</tests>
  public IReadOnlyDictionary<Guid, int> StreamPartitions { get; init; } = new Dictionary<Guid, int>();

  /// <summary>
  /// True when the service owns partitions by map and the claim found no valid partition map, so it claimed nothing and
  /// the instance waits for the assigner to publish one (#2554). The coordinator counts and warns about it; the caller
  /// may back off. False when the store does not report it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AClaimWithNoValidMap_IsCounted_AndWarnedOncePerStreakAsync</tests>
  public bool PartitionMapUnavailable { get; init; }

  /// <summary>
  /// This instance's untruncated outstanding-work counts, taken in the SAME round trip and snapshot
  /// as the claim, when the request asked for them (<see cref="ClaimWorkRequest.IncludeOutstanding"/>)
  /// and the store supports it. Null means "not measured here" — the caller must fall back to
  /// <see cref="IWorkCoordinator.CountOutstandingWorkAsync"/>, never treat it as zero.
  /// </summary>
  public OutstandingWork? Outstanding { get; init; }

  /// <summary>
  /// Distinct stream IDs that have leased inbox messages for this instance — the per-stream-id
  /// drain channel surface for the new <c>InboxDrainWorker</c>. Mirror of
  /// <see cref="OutboxStreamIds"/> for inbox dispatch.
  /// </summary>
  public List<Guid> InboxStreamIds { get; init; } = [];

  /// <summary>
  /// Results of sync inquiries from this batch call.
  /// Contains pending counts for each perspective/stream combination queried.
  /// Null if no sync inquiries were passed in the request.
  /// </summary>
  /// <docs>fundamentals/perspectives/sync</docs>
  public List<SyncInquiryResult>? SyncInquiryResults { get; init; }
}

/// <summary>
/// Represents an outbox message to be stored by store_outbox_messages.
/// Used for immediate processing pattern (store + immediately return for publishing).
/// Envelope is IMessageEnvelope&lt;JsonElement&gt; for AOT-compatible, type-safe serialization.
/// </summary>
public record OutboxMessage : Whizbang.Core.Priority.IPrioritized {
  /// <summary>
  /// Unique message ID (should be UUIDv7 for time-ordered, database-friendly IDs).
  /// </summary>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// Destination to publish to (topic name).
  /// Null for local-only events that should be stored in event store but not transported.
  /// When null, event is persisted but transport publishing is skipped.
  /// </summary>
  public string? Destination { get; init; }

  /// <summary>
  /// Complete MessageEnvelope object (including payload as JsonElement, hops, metadata).
  /// JsonElement provides AOT-compatible serialization without runtime type resolution.
  /// </summary>
  public required IMessageEnvelope<JsonElement> Envelope { get; init; }

  /// <summary>
  /// Envelope metadata extracted for storage in separate metadata column.
  /// Contains MessageId and Hops for observability and tracing.
  /// </summary>
  public required EnvelopeMetadata Metadata { get; init; }

  /// <summary>
  /// Assembly-qualified name of the envelope type (e.g., "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.CreateProductCommand, MyApp]], Whizbang.Core").
  /// Required for proper deserialization of the envelope from the database.
  /// </summary>
  public required string EnvelopeType { get; init; }

  /// <summary>
  /// Stream ID for ordering (aggregate ID or message ID).
  /// Events from the same stream must be processed in order.
  /// </summary>
  public Guid? StreamId { get; init; }

  /// <summary>
  /// Whether this message is an event (implements IEvent).
  /// If true and stream_id is not null, it will be persisted to the event store.
  /// </summary>
  public bool IsEvent { get; init; }

  /// <summary>
  /// The priority the producer declared for this message (<see cref="Whizbang.Core.Priority.WorkPriority"/>),
  /// stamped by the dispatcher from context and the producer hooks; zero when nothing was declared. Stored
  /// in the row's <c>priority</c> column as the effective number.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#declaration</docs>
  public int Priority { get; init; }

  /// <summary>
  /// How long the outbox holds this event for its commit-order stamp before publishing it: zero for no hold,
  /// <see cref="SequenceHold.UNTIL_STAMPED_MILLISECONDS"/> to hold until stamped, otherwise the most it is held, in
  /// milliseconds. Decided by the dispatcher (<see cref="SequenceIntegrityPolicy"/>) and stored by
  /// <c>store_outbox_messages</c> as the row's <c>sequence_hold_until</c>. Ignored on a message that is not an event.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity</docs>
  public int SequenceHoldMilliseconds { get; init; }

  /// <summary>
  /// Whether this message is a composite event (implements
  /// <see cref="Whizbang.Core.Minting.ICompositeEvent"/>) that the
  /// receiver fans out into N inner events. Set at producer-side dispatch
  /// time; surfaces on the wire via destination metadata and on the
  /// receiving inbox row so observability dashboards can distinguish
  /// composite vs. regular flow and so the receiver expansion path
  /// (slice 10) can detect work to expand without re-running the payload
  /// type check.
  /// </summary>
  /// <remarks>
  /// Categorization bitmask combining all event categories the framework
  /// understands at dispatch time:
  /// <list type="bullet">
  ///   <item><description><see cref="EventFlags.Composite"/> — wire-only fan-out bundle of inner events (W3 slice 9)</description></item>
  ///   <item><description><see cref="EventFlags.Collective"/> — first-class persistable scope-mutation event (Slice 3' of the collective-events feature)</description></item>
  /// </list>
  /// Replaces the two separate boolean columns (<c>is_composite</c>,
  /// <c>is_collective</c>) with one bitmask. New categories ship by
  /// adding a flag value to <see cref="EventFlags"/>; no schema
  /// migration required.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsTransportTests.cs:OutboxMessage_Flags_DefaultsToNoneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsTransportTests.cs:OutboxMessage_Flags_AcceptsCollectiveAndCompositeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsWireFormTests.cs:OutboxMessage_OptionsWithAStringEnumConverter_WritesFlagsAsTheNumberAsync</tests>
  [JsonConverter(typeof(EventFlagsNumberJsonConverter))]
  public EventFlags Flags { get; init; }

  /// <summary>
  /// Multi-tenancy and security scope extracted from the envelope.
  /// Stored in the dedicated scope JSONB column for query filtering.
  /// </summary>
  public PerspectiveScope? Scope { get; init; }

  /// <summary>
  /// Assembly-qualified name of the message payload type (e.g., "MyApp.Commands.CreateProductCommand, MyApp").
  /// Used for deserialization and stored in the event_type database column.
  /// </summary>
  public required string MessageType { get; init; }

  /// <summary>
  /// Optional UTC instant when the message becomes eligible for delivery. Carried from
  /// <see cref="Whizbang.Core.Dispatch.DispatchOptions.ScheduledFor"/> through the dispatcher
  /// chain into <c>store_outbox_messages</c>, which writes it to <c>wh_outbox.scheduled_for</c>.
  /// The pickup query (<c>FetchOutboxInboxBatch</c>, migration 040) and the NOTIFY-based
  /// wake (<c>NotifyScheduledRetryDue</c>, migration 049) gate visibility on
  /// <c>scheduled_for IS NULL OR scheduled_for &lt;= NOW()</c> already.
  /// </summary>
  /// <remarks>
  /// <para>Null (default) means immediate delivery — the row is publishable as soon as the
  /// outbox publisher next claims it. Non-null defers the row until the timestamp elapses,
  /// then the NOTIFY-based wake-up (mig 049) signals the owning instance to pick it up
  /// without paying the polling tax.</para>
  /// <para>This is the producer-side surface for the same column the retry-backoff SQL
  /// paths (migrations 017/018/019) write internally. The two are orthogonal: a failed
  /// scheduled-delivery retries with backoff on top of its original schedule.</para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OutboxMessageScheduledForTests.cs:OutboxMessage_ScheduledFor_PropertyExistsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OutboxMessageScheduledForTests.cs:OutboxMessage_ScheduledFor_DefaultIsNullAsync</tests>
  public DateTimeOffset? ScheduledFor { get; init; }

  /// <summary>
  /// The coalesce group this message is pending under, or null (default) for a normal
  /// immediately-shippable message. Stamped at the mint seams (see
  /// <see cref="Whizbang.Core.Tags.CoalesceGroupResolver"/>) when the message's type carries a
  /// tag with an enabled coalesce binding, always together with the
  /// <see cref="ScheduledFor"/> max-delay floor. Persisted to <c>wh_outbox.coalesce_group</c>;
  /// rows with a non-null group are excluded from the claim path's eligible scan by index
  /// predicate until a coalesce worker folds them into a composite (marking them processed) or
  /// releases them (group and floor cleared) at the deadline.
  /// </summary>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/CoalesceGroupResolverTests.cs:Apply_BoundTag_StampsGroupAndMaxDelayFloorAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CoalesceMintStampingTests.cs:AddOutboxMessage_BoundTag_StampsGroupAndFloorAsync</tests>
  public string? CoalesceGroup { get; init; }

  /// <summary>
  /// The position this message's stored event holds in this service's commit lane, the
  /// <c>SourceCommitSequence</c> a direct delivery of it carries under this service's id (#1628). Read
  /// by <see cref="IWorkCoordinator.FetchPendingCoalesceAsync"/> so a fold can hand each child of its
  /// composite the sequence the child would have carried on its own. Null when the message is not
  /// stored as an event here, when the commit stamper has not reached it yet, when it was forwarded
  /// from another origin (its direct delivery carries that origin's identity, which one composite
  /// cannot carry per child), and on every message not read back by that fetch.
  /// </summary>
  /// <remarks>Never written: storing a message ignores it, and the store stamps the sequence itself.</remarks>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoalesceFoldCoordinatorSqlTests.cs:FetchPendingCoalesce_ReadsEachSinglesPositionInThisServicesCommitLaneAsync</tests>
  [JsonIgnore]
  public long? SourceCommitSequence { get; init; }

  /// <summary>
  /// #2800: the version this service's store appended the message at in its stream, read by the coalesce fetch beside
  /// <see cref="SourceCommitSequence"/>: the version a direct delivery of the message carries (<c>sver</c>), present
  /// whether or not the stamper has reached it. Null when the message is not stored as an event here, when it was
  /// forwarded from another origin, and on every message not read back by that fetch.
  /// </summary>
  /// <remarks>Never written: storing a message ignores it.</remarks>
  /// <docs>fundamentals/messages/message-tags#coalescing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoalesceFoldCoordinatorSqlTests.cs:FetchPendingCoalesce_ReadsEachSinglesStreamVersionAsync</tests>
  [JsonIgnore]
  public long? SourceStreamVersion { get; init; }

  /// <summary>
  /// Set on a collective with an ordering key (#1003): the type it is named by when it becomes a predecessor
  /// (<see cref="CollectivePredecessorLink.TypeFor"/>). The store links it to the collective stored before it on its
  /// key, writing that one's id and type into its payload, and makes it the key's head, in the storing transaction.
  /// Null for every other message, which is stored as before.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#ordering-across-services</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherKeyedCollectiveStreamTests.cs:PublishAsync_KeyedCollective_MarksItsOutboxRowForALinkAsync</tests>
  public string? CollectiveLinkType { get; init; }

  /// <summary>
  /// Whether a refusal of this event by the mixed-stream guard (<c>WHIZ133</c>: one stream never holds both ephemeral
  /// and Sourced events) fails the store with <see cref="MixedStreamEventException"/> instead of dead-lettering the row.
  /// Set by the flushes whose caller awaits the store (the immediate and scoped strategies); false (the default) on
  /// every background write, where only the refused row is dead-lettered and the rest of the write is stored. The same
  /// flag asks the store to raise <see cref="StreamSealedException"/> for this event when its stream is sealed (#1733),
  /// for the same reason: the caller awaits the write.
  /// </summary>
  /// <docs>operations/diagnostics/whiz133</docs>
  /// <docs>fundamentals/events/stream-end-of-life#a-sealed-stream-refuses-appends</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedStreamGuardSqlTests.cs:Store_DirectCommitOfASourcedEventOnAnEphemeralStream_ThrowsMixedStreamEventExceptionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:StoreOutboxMessages_AnAwaitedWriteToASealedStream_ThrowsStreamSealedException_AndStoresNothingAsync</tests>
  public bool RaiseOnMixedStream { get; init; }

  /// <summary>
  /// The version of this event's stream its unit of work read, when the event is the unit's first on that stream (#2659):
  /// the store appends it only if the stream is still at that version, and otherwise refuses the write with
  /// <see cref="StreamVersionConflictException"/>. Stamped by the unit of work when it reads the stream through
  /// <see cref="Perspectives.IStreamModel{TModel}"/> (or names a version through <see cref="StreamVersionExpectation"/>),
  /// never set by hand. Null (the default) appends as before.
  /// </summary>
  /// <remarks>
  /// Checked only on a write its caller awaits (<see cref="RaiseOnMixedStream"/>): a background write carries many
  /// callers' messages, and one caller's conflict must not roll back the others. Never stored: it rides the call that
  /// stores the batch.
  /// </remarks>
  /// <docs>fundamentals/event-store/optimistic-concurrency</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamVersionCheckSqlTests.cs:Store_AnAwaitedEventNamingAnOlderVersion_RaisesAndStoresNothingAsync</tests>
  public long? ExpectedStreamVersion { get; init; }
}
/// <summary>
/// Per-group view over coalesce-pending outbox rows, returned by
/// <see cref="IWorkCoordinator.GetPendingCoalesceGroupStatsAsync"/>. The coalesce shipper
/// fires a fold when the group has gone quiet (<see cref="NewestCreatedAt"/> older than the
/// binding's SlideSeconds) or overdue (<see cref="OldestCreatedAt"/> older than
/// MaxDelaySeconds).
/// </summary>
/// <docs>fundamentals/messages/message-tags#coalescing</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/CoalesceShipWorkerTests.cs:RunOnce_GroupQuiet_FoldsAsync</tests>
public sealed record CoalesceGroupStats {
  /// <summary>The coalesce group (tag string).</summary>
  public required string Group { get; init; }

  /// <summary>Pending (unprocessed, still-grouped) singles in the group.</summary>
  public required long PendingCount { get; init; }

  /// <summary>Creation instant of the group's oldest pending single.</summary>
  public required DateTimeOffset OldestCreatedAt { get; init; }

  /// <summary>Creation instant of the group's newest pending single.</summary>
  public required DateTimeOffset NewestCreatedAt { get; init; }
}


/// <summary>
/// Represents an inbox message to be stored by store_inbox_messages.
/// Includes atomic deduplication (ON CONFLICT DO NOTHING) and optional event store integration.
/// Envelope is IMessageEnvelope&lt;JsonElement&gt; for AOT-compatible, type-safe serialization.
/// </summary>
public record InboxMessage : Whizbang.Core.Priority.IPrioritized {
  /// <summary>
  /// Unique message ID (should be UUIDv7 for time-ordered, database-friendly IDs).
  /// </summary>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// Handler name (e.g., "ServiceBusConsumer").
  /// </summary>
  public required string HandlerName { get; init; }

  /// <summary>
  /// Complete MessageEnvelope object (including payload as JsonElement, hops, metadata).
  /// JsonElement provides AOT-compatible serialization without runtime type resolution.
  /// </summary>
  public required IMessageEnvelope<JsonElement> Envelope { get; init; }

  /// <summary>
  /// Assembly-qualified name of the envelope type (e.g., "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.ProductCreatedEvent, MyApp]], Whizbang.Core").
  /// Required for proper deserialization of the envelope from the database.
  /// </summary>
  public required string EnvelopeType { get; init; }

  /// <summary>
  /// Stream ID for ordering (aggregate ID or message ID).
  /// Events from the same stream must be processed in order.
  /// </summary>
  public Guid? StreamId { get; init; }

  /// <summary>
  /// Whether this message is an event (implements IEvent).
  /// If true and stream_id is not null, it will be persisted to the event store.
  /// </summary>
  public bool IsEvent { get; init; }

  /// <summary>
  /// The effective priority this consumer stores for the row (<see cref="Whizbang.Core.Priority.WorkPriority"/>):
  /// the declared number after the receive hooks, never zero once classified.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#declaration</docs>
  public int Priority { get; init; }

  /// <summary>
  /// Categorization bitmask preserved from the originating
  /// <see cref="OutboxMessage.Flags"/>. The transport consumer worker
  /// copies this value when storing the inbox row so the projection
  /// runner can branch on individual flag bits
  /// (<c>(Flags &amp; EventFlags.Collective) != 0</c>) without
  /// re-running the payload type check.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsTransportTests.cs:InboxMessage_Flags_DefaultsToNoneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsTransportTests.cs:InboxMessage_Flags_AcceptsCollectiveAndCompositeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsWireFormTests.cs:InboxMessage_OptionsWithAStringEnumConverter_WritesFlagsAsTheNumberAsync</tests>
  [JsonConverter(typeof(EventFlagsNumberJsonConverter))]
  public EventFlags Flags { get; init; }

  /// <summary>
  /// Multi-tenancy and security scope extracted from the envelope.
  /// Stored in the dedicated scope JSONB column for query filtering.
  /// </summary>
  public PerspectiveScope? Scope { get; init; }

  /// <summary>
  /// Envelope metadata including MessageId, Hops, and DispatchContext.
  /// Stored in the inbox metadata JSONB column for query filtering and observability.
  /// </summary>
  public EnvelopeMetadata? Metadata { get; init; }

  /// <summary>
  /// Assembly-qualified name of the message payload type (e.g., "MyApp.Events.ProductCreatedEvent, MyApp").
  /// Used for deserialization and stored in the event_type database column.
  /// </summary>
  public required string MessageType { get; init; }

  /// <summary>
  /// Slice 26 — originating service's identity, copied from the envelope's
  /// <see cref="MessageEnvelope{T}.SourceServiceId"/>. Persisted into
  /// <c>wh_inbox.source_service_id</c>. When omitted (default <see cref="Guid.Empty"/>),
  /// the SQL trigger COALESCEs to the local <c>wh_service_config.service_id</c>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public Guid SourceServiceId { get; init; }

  /// <summary>
  /// Slice 26 — source service's <c>commit_sequence</c> stamp, copied from the envelope's
  /// <see cref="MessageEnvelope{T}.SourceCommitSequence"/>. Persisted into
  /// <c>wh_inbox.source_commit_sequence</c>. Defaults to 0.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public long SourceCommitSequence { get; init; }

  /// <summary>
  /// #2800: the version the origin appended the event at in its stream, copied from the envelope's
  /// <see cref="MessageEnvelope{T}.SourceStreamVersion"/>; null from an older producer or for a message that is not an
  /// event. Persisted into <c>wh_inbox.source_stream_version</c>; it places an event received without a commit sequence
  /// among its origin's events.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedInboxMessageBuilderOriginVersionTests.cs</tests>
  public long? SourceStreamVersion { get; init; }

  /// <summary>
  /// #1627: for a received order-critical event whose producer named its stream's previous published event, of a type
  /// this service consumes, that event's commit sequence at <see cref="SourceServiceId"/>; null otherwise. The copy into
  /// the event store holds the row until an event of that origin at that position is stored, or
  /// <see cref="PredecessorWaitMilliseconds"/> passes. Persisted into <c>wh_inbox.source_predecessor_sequence</c>.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedInboxMessageBuilderGapWaitTests.cs</tests>
  public long? PredecessorCommitSequence { get; init; }

  /// <summary>
  /// #1627: the longest the event waits for <see cref="PredecessorCommitSequence"/>, in milliseconds from its arrival;
  /// null when it waits for nothing. Persisted into <c>wh_inbox.predecessor_wait_ms</c>.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedInboxMessageBuilderGapWaitTests.cs</tests>
  public int? PredecessorWaitMilliseconds { get; init; }

  /// <summary>
  /// The dead letter this message re-enters the inbox from, set only by dead-letter recovery. A message that
  /// names its dead letter claims it as it is stored, is stored even though its id was already seen (the
  /// observation is still counted), and settles the dead letter when it completes: Recovered once processed, held
  /// for review when a gate completes it unprocessed (#1664). Null for every delivery.
  /// </summary>
  /// <docs>operations/dead-letter-queue/transport-recovery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredDeadLetterReentrySqlTests.cs:ARecoveredMessage_IsStoredInTheSameWorkShapeAsADeliveryOfTheSameEnvelopeAsync</tests>
  public Guid? RecoveredFromDeadLetterId { get; init; }

  /// <summary>
  /// Why the consumer decided not to process this message, set when it skipped it on receive (one of
  /// <see cref="InboxReceiveDiscard"/>). The message is still stored, so the skip is durable and inspectable: the store
  /// writes the row already settled (Stored and Published) with the reason in its error column, and never claims,
  /// copies or dispatches it (#1720). The row keeps no body: its envelope and metadata are stored empty, since nothing
  /// reads a settled row's body and deduplication does not need it (migration 368). Null for every message the
  /// consumer processes.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#batch-handler</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveSqlTests.cs:AMessageDiscardedOnReceive_IsStoredSettled_WithItsReason_AndNeverClaimedOrCopiedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDiscardedOnReceiveKeepsNoBodySqlTests.cs:AMessageDiscardedOnReceive_IsStoredWithoutItsBody_AndIsStillADuplicateOnRedeliveryAsync</tests>
  public string? DiscardedOnReceive { get; init; }

  /// <summary>
  /// Set on the children of a redelivery that stream integrity or an operator requested (a
  /// <see cref="Whizbang.Core.Minting.RedeliveryComposite"/>): inbox deduplication is checked against the event store
  /// rather than trusted alone. A child whose id deduplication remembers but which neither the event store nor the
  /// inbox holds is stored again, as state only, so a repairable gap converges instead of being asked for forever
  /// (#1843). It is refused, stored settled with the reason, when its stream's earlier history was truncated here,
  /// because restoring it could bring back an event removed on purpose. False for every other message: deduplication
  /// alone decides, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#remembered-but-missing</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveredMissingEventRestoreSqlTests.cs</tests>
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool RestoreIfMissing { get; init; }
}

/// <summary>
/// Represents a message completion with granular status tracking.
/// Indicates which processing stages completed successfully.
/// </summary>
public record MessageCompletion {
  /// <summary>
  /// Message ID that completed.
  /// </summary>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// Which stages of processing completed successfully.
  /// Use bitwise OR to combine multiple stages (e.g., Stored | EventStored).
  /// </summary>
  public required MessageProcessingStatus Status { get; init; }
}

/// <summary>
/// Represents a message failure with partial completion tracking.
/// Indicates which stages succeeded before the failure occurred.
/// </summary>
public record MessageFailure {
  /// <summary>Creates a failure; its <see cref="Reason"/> is <see cref="MessageFailureReason.Unknown"/> until set.</summary>
  public MessageFailure() { }

  /// <summary>
  /// The constructor JSON is read with. The .NET 10 System.Text.Json source generator assigns every init-only member
  /// whether or not the JSON names it, and takes the value of an absent one from the constructor parameter it matches, so
  /// the parameter is what keeps <see cref="Reason"/>'s default there (#3277). A zero is a reason a writer can mean, so
  /// the accessor cannot tell it from an absent one.
  /// </summary>
  /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
#pragma warning disable S3427 // The default is read by the JSON source generator; code calls the parameterless constructor.
  [JsonConstructor]
  internal MessageFailure(MessageFailureReason reason = MessageFailureReason.Unknown) => Reason = reason;
#pragma warning restore S3427

  /// <summary>
  /// Message ID that failed.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithReason_StoresReasonAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithoutReason_DefaultsToUnknownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_AllReasonTypes_CanBeAssignedAsync</tests>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// Which stages of processing completed successfully before failure.
  /// For example: (Stored | EventStored) indicates storage succeeded but next stage failed.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithReason_StoresReasonAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithoutReason_DefaultsToUnknownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_AllReasonTypes_CanBeAssignedAsync</tests>
  public required MessageProcessingStatus CompletedStatus { get; init; }

  /// <summary>
  /// Error message or exception details.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithReason_StoresReasonAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithoutReason_DefaultsToUnknownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_AllReasonTypes_CanBeAssignedAsync</tests>
  public required string Error { get; init; }

  /// <summary>
  /// Classified reason for the failure.
  /// Enables typed filtering and handling of different failure scenarios.
  /// Defaults to Unknown if not specified.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithReason_StoresReasonAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_WithoutReason_DefaultsToUnknownAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageFailureTests.cs:MessageFailure_AllReasonTypes_CanBeAssignedAsync</tests>
  public MessageFailureReason Reason { get; init; } = MessageFailureReason.Unknown;

  /// <summary>
  /// The partition this work belongs to and the epoch it was claimed under (<see cref="WorkBatch.StreamEpochs"/>), when
  /// the service owns partitions by map. The write lands only while that epoch is still the partition's; otherwise it is
  /// reported fenced and the work stays for the current owner (#2556). Null names none, and the write is not fenced.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  public int? PartitionNumber { get; init; }

  /// <inheritdoc cref="PartitionNumber"/>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  public long? PartitionEpoch { get; init; }

  /// <summary>
  /// The stack trace of the exception behind the failure, when the worker caught one (#3406). The outbox failure path
  /// records it on a schedule occurrence's run row; for any other message it is not stored.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MessagePublishStrategyTests.cs:ToFailure_CarriesTheResultAsync</tests>
  public string? StackTrace { get; init; }

  /// <summary>
  /// How long the failed attempt took, for a schedule occurrence (#3406). The failure flush fills it from what the
  /// pre-fire gate timed; it is <see langword="null"/> for every other message.
  /// </summary>
  /// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OccurrenceOutcomeFlushTests.cs:AFailedOccurrence_IsReportedWithHowLongItsAttemptTookAsync</tests>
  public int? DurationMilliseconds { get; init; }
}

/// <summary>
/// Shared constraint for work items that expose a MessageId and Status.
/// Used by <see cref="OrderedStreamProcessor"/> to generically process inbox and outbox messages.
/// </summary>
public interface IHasMessageIdAndStatus {
  /// <summary>
  /// Unique message ID.
  /// </summary>
  Guid MessageId { get; }

  /// <summary>
  /// Current processing status flags.
  /// </summary>
  MessageProcessingStatus Status { get; }
}

/// <summary>
/// Represents outbox work that needs to be published.
/// Includes both new pending messages and messages with expired leases (orphaned).
/// Envelope is IMessageEnvelope&lt;JsonElement&gt; for AOT-compatible, type-safe serialization.
/// </summary>
public record OutboxWork : IHasMessageIdAndStatus, Whizbang.Core.Priority.IPrioritized {
  /// <summary>
  /// Unique message ID.
  /// </summary>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// True when the row is an event. The transport routes an event to the topic the dispatcher chose, whatever its
  /// type name looks like; only a non-event row is classified by its name.
  /// </summary>
  public bool IsEvent { get; init; }

  /// <summary>
  /// Destination to publish to (topic name).
  /// Null for local-only events that were stored but should not be transported.
  /// Transport publishing should be skipped when destination is null.
  /// </summary>
  public string? Destination { get; init; }

  /// <summary>
  /// Complete MessageEnvelope object with JsonElement payload.
  /// Deserialized from database - ready to publish.
  /// JsonElement provides AOT-compatible serialization without runtime type resolution.
  /// </summary>
  public required IMessageEnvelope<JsonElement> Envelope { get; init; }

  /// <summary>
  /// Priority step 1 on the wire: the row's number, the same one stamped inside <see cref="Envelope"/> before publish
  /// (<see cref="Whizbang.Core.Priority.WorkPriority.FirstDeclared"/> of the row and the stored envelope).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/OutboxDrainWorkerGapTests.cs:OutboxDrainWorker_PublishesTheRowsPriorityOnTheWireAsync</tests>
  public int Priority { get; init; }

  /// <summary>
  /// Assembly-qualified name of the envelope type (e.g., "Whizbang.Core.MessageEnvelope`1[[MyApp.CreateProductCommand, MyApp]], Whizbang.Core").
  /// Required for proper deserialization when publishing to transports.
  /// Stored in database but Envelope.GetType() at runtime returns MessageEnvelope&lt;JsonElement&gt; which loses the original payload type.
  /// </summary>
  public required string EnvelopeType { get; init; }

  /// <summary>
  /// Assembly-qualified name of the message payload type (e.g., "MyApp.Commands.CreateProductCommand, MyApp").
  /// Used for deserialization and stored in the event_type database column.
  /// </summary>
  public required string MessageType { get; init; }

  /// <summary>
  /// Stream ID for ordering (aggregate ID or message ID).
  /// Events from the same stream must be processed in order.
  /// </summary>
  public Guid? StreamId { get; init; }

  /// <summary>
  /// Partition number (computed from stream_id via consistent hashing).
  /// Used for load distribution and ensuring same stream goes to same instance.
  /// </summary>
  public int? PartitionNumber { get; init; }

  /// <summary>
  /// Number of previous publishing attempts.
  /// </summary>
  public required int Attempts { get; init; }

  /// <summary>
  /// The message's raw <c>wh_outbox.metadata</c> JSON, as stored. The typed envelope metadata is a closed
  /// shape, so provider-stamped keys (e.g. the temporal engine's <c>scheduleId</c> /
  /// <c>deliveryGuarantee</c> / <c>authorityPrincipalId</c> on a schedule occurrence) only survive here.
  /// Consumed by <c>IOccurrencePublishGate</c> to recognise an occurrence before it is published.
  /// </summary>
  public string? MetadataJson { get; init; }

  /// <summary>
  /// Current processing status flags.
  /// Indicates which stages have been completed (e.g., Stored, EventStored, Published).
  /// </summary>
  public MessageProcessingStatus Status { get; init; }

  /// <summary>
  /// Work batch flags indicating metadata about this work item.
  /// Examples: NewlyStored, Orphaned, FromEventStore, RetryAfterFailure.
  /// </summary>
  public WorkBatchOptions Flags { get; init; }

  /// <summary>
  /// JSONB metadata from database.
  /// First row includes acknowledgement counts for completion tracking.
  /// Contains keys like outbox_completions_processed, outbox_failures_processed, etc.
  /// </summary>
  public Dictionary<string, JsonElement>? Metadata { get; init; }
}

/// <summary>
/// Represents inbox work that needs to be processed.
/// Includes both new pending messages and messages with expired leases (orphaned).
/// From the application's perspective, these are the next messages to handle.
/// Envelope is IMessageEnvelope&lt;JsonElement&gt; for AOT-compatible, type-safe serialization.
/// </summary>
public record InboxWork : IHasMessageIdAndStatus, Whizbang.Core.Priority.IPrioritized {
  /// <summary>
  /// Unique message ID.
  /// </summary>
  public required Guid MessageId { get; init; }

  /// <summary>
  /// Complete MessageEnvelope object with JsonElement payload.
  /// Deserialized from database - ready to process.
  /// JsonElement provides AOT-compatible serialization without runtime type resolution.
  /// </summary>
  public required IMessageEnvelope<JsonElement> Envelope { get; init; }

  /// <summary>
  /// Assembly-qualified name of the message payload type (e.g., "MyApp.Events.ProductCreatedEvent, MyApp").
  /// Used for deserializing the JsonElement payload back to the actual event type.
  /// </summary>
  public required string MessageType { get; init; }

  /// <summary>
  /// Stream ID for ordering (aggregate ID or message ID).
  /// Events from the same stream must be processed in order.
  /// </summary>
  public Guid? StreamId { get; init; }

  /// <summary>
  /// Partition number (computed from stream_id via consistent hashing).
  /// Used for load distribution and ensuring same stream goes to same instance.
  /// </summary>
  public int? PartitionNumber { get; init; }

  /// <summary>
  /// The row's effective priority (<see cref="Whizbang.Core.Priority.WorkPriority"/>), entered as the ambient
  /// parent (<see cref="Whizbang.Core.Priority.PriorityContext"/>) while the row is handled so what the handler
  /// produces inherits it.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#declaration</docs>
  public int Priority { get; init; }

  /// <summary>
  /// Number of previous processing attempts.
  /// Used for retry logic, poison message detection, and MaxInboxAttempts purge.
  /// </summary>
  public int Attempts { get; init; }

  /// <summary>
  /// The handler this inbox row is addressed to (the row's <c>handler_name</c>), when the store
  /// supplied it. Rides on the typed envelope's dispatch context so an emission made while handling
  /// the row derives an identity that names the handler (<see cref="EmissionIdentity"/>); null when
  /// the row came from a store that does not carry it.
  /// </summary>
  public string? HandlerName { get; init; }

  /// <summary>
  /// The scheme the row records (#2633): the one it first ran under, so a receptor its handling invokes locally derives
  /// the first run's ids on a retry. Rides on the typed envelope's dispatch context, as <see cref="HandlerName"/> does.
  /// Null when the row came from a store that does not record one, and the handling then runs under this build's scheme.
  /// </summary>
  /// <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
  public HandlingDerivationScheme? DerivationScheme { get; init; }

  /// <summary>
  /// Current processing status flags.
  /// Indicates which stages have been completed (e.g., Stored, EventStored).
  /// </summary>
  public MessageProcessingStatus Status { get; init; }

  /// <summary>
  /// Work batch flags indicating metadata about this work item.
  /// Examples: NewlyStored, Orphaned, FromEventStore, RetryAfterFailure.
  /// </summary>
  public WorkBatchOptions Flags { get; init; }

  /// <summary>
  /// JSONB metadata from database.
  /// First row includes acknowledgement counts if no outbox work exists.
  /// Contains keys like inbox_completions_processed, inbox_failures_processed, etc.
  /// </summary>
  public Dictionary<string, JsonElement>? Metadata { get; init; }

  /// <summary>
  /// Previous error text persisted on the inbox row (<c>wh_inbox.error</c>), populated
  /// by the most recent <c>process_inbox_failures</c> cycle. NULL when no prior failure
  /// has been recorded for this row.
  /// </summary>
  /// <remarks>
  /// Mirrors <see cref="OutboxBatchRow.Error"/>. Used by InboxDispatchWorker's
  /// pre-publish DLQ gate (release/v0.651.0-alpha.1, the inbox-side equivalent of the
  /// v0.648 outbox forensic-preservation slice): when attempts exceed
  /// <c>MaxInboxAttempts</c>, the worker prefers the real exception text from this
  /// field over the synthetic <c>"InboxDispatchWorker dead-lettered: attempts=N"</c>
  /// meta-message — restoring fingerprint cluster diversity in <c>wh_dead_letters</c>.
  /// </remarks>
  /// <docs>operations/dead-letter-queue/internal-dlq</docs>
  public string? Error { get; init; }
}

/// <summary>
/// Represents a perspective cursor completion.
/// Indicates successful processing of an event by a perspective (read model projection).
/// </summary>
public record PerspectiveCursorCompletion {
  /// <summary>
  /// Stream ID being processed.
  /// </summary>
  public required Guid StreamId { get; init; }

  /// <summary>
  /// Name of the perspective that processed the event.
  /// </summary>
  public required string PerspectiveName { get; init; }

  /// <summary>
  /// Type of the perspective that processed the event.
  /// Provides the actual <see cref="Type"/> of the perspective class for precise identification.
  /// Null in unit tests or when type information is unavailable.
  /// Runtime-only property - not serialized to database. Use PerspectiveName for database queries.
  /// </summary>
  [JsonIgnore]
  public Type? PerspectiveType { get; init; }

  /// <summary>
  /// Last event ID processed (checkpoint position).
  /// UUIDv7 - naturally ordered by time, doubles as sequence number.
  /// </summary>
  public required Guid LastEventId { get; init; }

  /// <summary>
  /// Commit sequence of <see cref="LastEventId"/>, as the runner saw it. Null when the runner did not
  /// resolve one.
  /// </summary>
  /// <remarks>
  /// The worker keeps two cursors per stream and perspective, the last event id and the last commit
  /// sequence, and the inversion detector reads the commit sequence whenever it has one. The caller used
  /// to rediscover it by looking <see cref="LastEventId"/> up among the rows the batch claimed, which
  /// works only while the run applied those rows. A rewind re-reads the stream and finishes at its
  /// frontier, which is not one of them, so the lookup came back empty and the commit-sequence cursor
  /// kept a pre-rewind value while the event-id cursor moved. The two then described different positions
  /// and the detector under-reported against the stale one (#1365). The run that moved the position is
  /// the thing that knows where it ended, so it reports it.
  /// </remarks>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public long? LastCommitSequence { get; init; }

  /// <summary>
  /// The partition this work belongs to and the epoch it was claimed under (<see cref="WorkBatch.StreamEpochs"/>), when
  /// the service owns partitions by map. The write lands only while that epoch is still the partition's; otherwise it is
  /// reported fenced and the work stays for the current owner (#2556). Null names none, and the write is not fenced.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  public int? PartitionNumber { get; init; }

  /// <inheritdoc cref="PartitionNumber"/>
  /// <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
  public long? PartitionEpoch { get; init; }


  /// <summary>
  /// The commit-sequence frontier a completed replay (a rewind or a rebuild) read through: every event of the stream
  /// stamped at or below it was folded into the row. Null for a live apply, which reads only the events it was given.
  /// </summary>
  /// <remarks>
  /// The cursor stores it (<c>wh_perspective_cursors.replayed_through_commit_sequence</c>, never lowered), so a work row
  /// for an event at or below it is known to be applied whichever instance takes it, after a restart too: a copy of an
  /// event a rewind already read, queued again under a new work row, is completed without a second rewind (#2366).
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.cs:AStuckCursorOnTheHighestIdAtTheLowestVersion_ConvergesAfterOneRewind_AndARequeuedCopyIsNotRewoundAsync</tests>
  public long? ReplayedThroughCommitSequence { get; init; }

  /// <summary>
  /// The cursor generation the worker read before it applied what this completion reports (#2788); null when the caller
  /// does not track one (a rebuild, an older instance), and then the completion is written as before. When the stored
  /// generation has moved on, a writer asked for a rewind in the meantime: the cursor is left as it is, flag and position
  /// included, and the stream is redone through the rewind.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs</tests>
  public long? Generation { get; init; }

  /// <summary>
  /// Whether this batch actually changed the row: it was written, or it was purged.
  /// </summary>
  /// <remarks>
  /// A fold can complete without touching the row. Every event may decline to produce a model, in which
  /// case the save is skipped so a batch of pure <c>ApplyResult.None()</c> cannot insert a phantom default
  /// row. That is right for the live path and invisible to the caller: <see cref="Status"/> reads
  /// <c>Completed</c> and <see cref="EventsProcessed"/> counts the fold either way, so a rebuild that
  /// repaired a row and one that touched nothing report the same thing. Rebuild counters key off this
  /// instead, the way <c>RebuildResult.StreamsRequested</c> was added so a caller could tell "none of the
  /// streams you named" from "nothing to do" (#1162).
  /// </para>
  /// <para>
  /// <strong>It defaults to <c>false</c>, so set it wherever a row is written.</strong> Every production
  /// construction site states it explicitly, including the ones that write nothing, because the default is
  /// the dangerous direction: a path that forgets it reports a real write as a no-op, which is the same
  /// silent miscount this property exists to end, pointing the other way. Making it <c>required</c> would
  /// have the compiler enforce that, at the cost of breaking every caller that constructs this record.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  public bool RowChanged { get; init; }

  /// <summary>
  /// Why a run that folded events left the row untouched (<see cref="RowChanged"/> false): no event produced a model,
  /// the row's ordering guard refused the write, or the refused write's fold equals the stored row (#2252). A rebuild
  /// counts the last as rebuilt and verified, since the read model was already right.
  /// <see cref="Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason.Unreported"/> when the run wrote the row,
  /// folded nothing, or does not say.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/RebuildAlreadyCorrectRowTests.cs:RebuildStreamsAsync_AFoldEqualToTheStoredRowTheGuardRefused_IsRebuiltAndVerifiedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/RebuildAlreadyCorrectRowTests.cs:RebuildStreamsAsync_AFoldThatDiffersFromTheStoredRowTheGuardRefused_FailsAsRefusedAsync</tests>
  public Whizbang.Core.Perspectives.PerspectiveRowUnchangedReason UnchangedReason { get; init; }

  /// <summary>
  /// Processing status (e.g., Completed, CatchingUp).
  /// </summary>
  public required PerspectiveProcessingStatus Status { get; init; }

  /// <summary>
  /// Number of events processed in this run.
  /// Used by rewind observability to populate PerspectiveRewindCompleted.EventsReplayed.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorDtoSurfaceTests.cs:PerspectiveCursorCompletion_ProcessedEventIds_DefaultsEmptyAndRoundTripsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveApplyIdempotencyTests.cs:RunAsync_RerunWithSameEvents_SkipsAllAndDoesNotReWriteAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveApplyIdempotencyTests.cs:RunAsync_RerunWithMixOfAppliedAndNewEvents_AppliesOnlyNewAsync</tests>
  public int EventsProcessed { get; init; }

  /// <summary>
  /// The type of the event that purged the row, when this run left it purged; null otherwise. A rebuild reports it so
  /// a deleted row says why it is gone (#1151).
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#terminal-purges</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildStreamsAsync_WhenTheLastEventAlwaysPurges_DeletesTheRowWithoutFoldingTheStreamAsync</tests>
  public string? PurgedBy { get; init; }

  /// <summary>
  /// Event IDs actually processed by the runner in this batch.
  /// Used by complete_perspective_cursor_work to mark only these specific events
  /// as processed, preventing concurrent late-arriving events from being
  /// incorrectly marked as processed via range-based cursor advancement.
  /// </summary>
  /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
  public Guid[] ProcessedEventIds { get; init => field = value ?? []; } = [];

  /// <summary>
  /// The late events this run dropped, without applying them, instead of rewinding for them. Empty when it dropped none.
  /// </summary>
  /// <remarks>
  /// An ephemeral perspective cannot rewind for an event that lands behind its row once no snapshot floor precedes it:
  /// a replay would read bodies that are already reaped. The runner keeps the row as it is, leaves the cursor where it
  /// is, and names the straggler here so the worker retires its work. Before the runner reported it, the work stayed
  /// pending, so every claim found the same event again and dropped it again (#1862).
  /// A rewind whose replay needs a stream's archived history, after that archive was deleted, drops its late event the
  /// same way (#1964): a replay would fold the hot events alone, so the row and the cursor are left as they are.
  /// </remarks>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  /// <docs>fundamentals/perspectives/rewind#deleted-archive</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RewindDeletedArchiveTests.cs:ARewindFromTheStreamsStart_OfAStreamWhoseArchiveWasDeleted_IsRefused_AndNamesTheLateEventDroppedAsync</tests>
  [JsonIgnore]
  public Guid[] DroppedStragglers { get; init; } = [];

  /// <summary>
  /// Whether this run was a rewind that read the stream to its end and found no event to apply (#3464). Nothing was
  /// written, no position was reached and <see cref="Status"/> is <c>None</c>.
  /// </summary>
  /// <remarks>
  /// It is not <c>Completed</c>, which says the events of the batch are applied: whether the request is finished is the
  /// store's to say (<see cref="IWorkCoordinator.SettleEmptyRewindAsync"/>), since this instance may not register a type a
  /// newer one reads. A rewind that did not run (a stream lock held elsewhere, a dropped late event) leaves it false.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseReplayTests.EmptyReplay.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.EmptyReplay.cs</tests>
  [JsonIgnore]
  public bool NothingToReplay { get; init; }
}

/// <summary>
/// Represents a perspective cursor failure.
/// Indicates failed processing of an event by a perspective (read model projection).
/// </summary>
public record PerspectiveCursorFailure {
  /// <summary>
  /// Stream ID being processed.
  /// </summary>
  public required Guid StreamId { get; init; }

  /// <summary>
  /// Name of the perspective that failed to process the event.
  /// </summary>
  public required string PerspectiveName { get; init; }

  /// <summary>
  /// Last event ID attempted (checkpoint position at failure).
  /// UUIDv7 - naturally ordered by time, doubles as sequence number.
  /// </summary>
  public required Guid LastEventId { get; init; }

  /// <summary>
  /// Processing status (e.g., Failed).
  /// </summary>
  public required PerspectiveProcessingStatus Status { get; init; }

  /// <summary>
  /// Error message or exception details.
  /// </summary>
  public required string Error { get; init; }

  /// <summary>
  /// Event IDs actually processed by the runner before the failure occurred.
  /// Used by complete_perspective_cursor_work to mark only these specific events
  /// as processed, preventing concurrent late-arriving events from being
  /// incorrectly marked as processed via range-based cursor advancement.
  /// </summary>
  /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
  public Guid[] ProcessedEventIds { get; init => field = value ?? []; } = [];
}

/// <summary>
/// Represents perspective cursor work that needs to be processed.
/// Each item indicates a stream that has new events for a specific perspective to process.
/// </summary>
public record PerspectiveWork {
  /// <summary>
  /// Work ID from wh_perspective_events (event_work_id).
  /// Used to report completion and trigger deletion of the event row.
  /// </summary>
  public Guid WorkId { get; init; }

  /// <summary>
  /// Stream ID to process.
  /// </summary>
  public required Guid StreamId { get; init; }

  /// <summary>
  /// Name of the perspective that needs to process events from this stream.
  /// </summary>
  public required string PerspectiveName { get; init; }

  /// <summary>
  /// Last event ID that was successfully processed by this perspective for this stream.
  /// NULL if perspective has never processed this stream (starting from beginning).
  /// UUIDv7 - naturally ordered by time, doubles as sequence number.
  /// </summary>
  public Guid? LastProcessedEventId { get; init; }

  /// <summary>
  /// Current processing status for this checkpoint.
  /// </summary>
  public PerspectiveProcessingStatus Status { get; init; }

  /// <summary>
  /// Partition number (computed from stream_id via consistent hashing).
  /// Used for load distribution and ensuring same stream goes to same instance.
  /// </summary>
  public int? PartitionNumber { get; init; }

  /// <summary>
  /// Work batch flags indicating metadata about this work item.
  /// Examples: NewCheckpoint (first time processing stream), CatchingUp, Orphaned.
  /// </summary>
  public WorkBatchOptions Flags { get; init; }

  /// <summary>
  /// JSONB metadata from database.
  /// First row includes acknowledgement counts if no outbox/inbox work exists.
  /// Contains keys like perspective_completions_processed, perspective_failures_processed, etc.
  /// </summary>
  public Dictionary<string, JsonElement>? Metadata { get; init; }
}

/// <summary>
/// One unprocessed <c>__collective__</c> work row in a sink stream's queue, in the order the stream's collectives
/// apply. See <see cref="IWorkCoordinator.FetchCollectiveSinkQueueAsync"/>.
/// </summary>
/// <param name="EventWorkId">The work row (<c>wh_perspective_events.event_work_id</c>).</param>
/// <param name="EventId">The collective event the row applies.</param>
/// <param name="CommitSequence">The event's <c>commit_sequence</c>; null until the commit-order stamper reaches it.</param>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveSinkQueueEntry(Guid EventWorkId, Guid EventId, long? CommitSequence);

/// <summary>
/// Represents a single event fetched for stream processing via get_stream_events.
/// Denormalized row: one per (stream, event). C# groups by StreamId.
/// No perspective_name — C# determines applicable perspectives from EventType using registry.
/// </summary>
public record StreamEventData {
  /// <summary>Stream that this event belongs to.</summary>
  public required Guid StreamId { get; init; }

  /// <summary>Event ID from wh_event_store (UUIDv7, naturally ordered).</summary>
  public required Guid EventId { get; init; }

  /// <summary>Event type (assembly-qualified name). Used to determine which perspectives apply.</summary>
  public required string EventType { get; init; }

  /// <summary>Serialized event data from wh_event_store.</summary>
  public required string EventData { get; init; }

  /// <summary>Serialized metadata JSONB from wh_event_store. Contains MessageId, Hops, DispatchContext.</summary>
  public string? Metadata { get; init; }

  /// <summary>Serialized scope JSONB from wh_event_store. Contains tenant context (TenantId, UserId, etc.).</summary>
  public string? Scope { get; init; }

  /// <summary>Work ID from wh_perspective_events. Used for completion reporting via CompletePerspectiveEventsAsync.</summary>
  public required Guid EventWorkId { get; init; }

  /// <summary>
  /// Perspective name from wh_perspective_events.perspective_name. Required for the cooldown
  /// gate's per-perspective filter — without it, marking ANY perspective's work_id as
  /// recently-processed under the same event_id would prevent OTHER perspectives' Apply from
  /// running on subsequent drains for the same event (a production silent-skip bug).
  /// </summary>
  public string? PerspectiveName { get; init; }

  /// <summary>
  /// Slice 26 — <c>wh_event_store.commit_sequence</c>, populated post-commit by the stamper
  /// worker. NULL means the stamper hasn't caught up yet — downstream consumers should treat
  /// this row as "not stable for cursor comparison" and either defer or fall back to event_id
  /// ordering.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public long? CommitSequence { get; init; }

  /// <summary>
  /// v0.502 slice C.4c: <c>wh_perspective_events.attempts</c> for this work row, one-based
  /// post-claim count. PerspectiveWorker uses this to dead-letter rows that exceed
  /// <see cref="Whizbang.Core.Workers.PerspectiveWorkerOptions.MaxPerspectiveEventAttempts"/>
  /// before deserialization + apply runs. Default 0 for legacy fakes / in-memory coordinators
  /// that don't track attempts.
  /// </summary>
  /// <docs>operations/dead-letter-queue/perspective-events</docs>
  public int Attempts { get; init; }

  /// <summary>
  /// <c>wh_perspective_events.failures</c> for this work row: the number of apply failures
  /// recorded by <c>process_perspective_event_failures</c>. This, not <see cref="Attempts"/>, is
  /// the input to the dead-letter decision. <see cref="Attempts"/> counts leases (dispatch starts),
  /// and a lease can lapse without an apply when the worker skips the row, dies mid-batch, or
  /// classifies it as recently processed; counting those toward dead-lettering turned lease churn
  /// under a backlog into thrash-casualty dead letters for perfectly good events. Default 0 for
  /// legacy fakes and drivers that predate the column.
  /// </summary>
  /// <docs>operations/dead-letter-queue/perspective-events</docs>
  public int Failures { get; init; }

  /// <summary>
  /// Whether the event is the first in its stream (<c>get_stream_events.out_first_in_stream</c>, migration 264): the
  /// event at version 1, or at version 0 for a stream whose numbering began there. The drain carries it onto the
  /// envelope (<see cref="Observability.MessageEnvelope{T}.IsFirstInLocalStream"/>) for the perspective runner (#1878).
  /// False for a driver or function revision that does not return it.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FirstEventInStreamReadTests.cs:GetStreamEvents_ReturnsWhetherEachEventIsTheFirstInItsStreamAsync</tests>
  public bool IsFirstInStream { get; init; }

  /// <summary>
  /// The event's stream version (<c>get_stream_events_in_stream_order.out_version</c>, #2551), its position in its stream. The drain
  /// carries it onto the envelope (<see cref="Observability.MessageEnvelope{T}.LocalStreamVersion"/>) and applies a
  /// stream in this order, never by id. Null for a driver or function revision that does not return it, and then the
  /// events keep the order the read returned them in.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchStreamOrderSqlTests.cs</tests>
  public long? Version { get; init; }

  /// <summary>
  /// The generation of the stream's cursor for this row's perspective when the row was fetched
  /// (<c>get_stream_events_in_stream_order.out_cursor_generation</c>, #2788); null when the pair has no cursor yet, or for a
  /// driver or function revision that does not return it. A writer that asks for a rewind raises it, so a worker whose
  /// cached cursor names a lower generation reads the cursor again before it applies anything.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorGenerationSqlTests.cs</tests>
  public long? CursorGeneration { get; init; }

  /// <summary>
  /// The commit sequence of the cursor's event when this row's event is below it by commit sequence yet follows it in the
  /// stream's order (<c>get_stream_events_with_origin_order.out_follows_cursor_at</c>, #2933): the cursor's event is of the
  /// row's origin, and the row follows every applied event of that origin by the cursor's origin marks, so a replay deals it
  /// into a place after them. Null when it does not, when the fetch could not judge it, or for a driver that does not.
  /// The drain trusts it only when it is the commit sequence its own cursor holds, and carries it onto the envelope
  /// (<see cref="Observability.MessageEnvelope{T}.FollowsCursorAt"/>) for the perspective runner.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheDrainFetch_NamesTheCursorsSequence_ForARowBelowItThatFollowsItInItsOriginsOrder_AndNoneOtherwiseAsync</tests>
  public long? FollowsCursorAt { get; init; }

  /// <summary>
  /// What a driver says, in <see cref="UnreadableReason"/>, about an ephemeral event whose body is gone: the reap deleted
  /// it past its retention, so it never comes back.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  public const string BODY_REAPED = "the event is ephemeral and its body was reaped past its retention";

  /// <summary>
  /// What a driver says, in <see cref="UnreadableReason"/>, about an event that is not ephemeral and has no stored body.
  /// A Sourced body is never reaped, so its absence means something else deleted it.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  public const string BODY_MISSING = "the event is not ephemeral and has no stored body; nothing in the framework deletes it";

  /// <summary>
  /// Why the row's event cannot be read, when the read could tell (#2591): <see cref="BODY_REAPED"/> for an ephemeral event
  /// whose body the reap deleted, <see cref="BODY_MISSING"/> for any other event without a body. Null for a readable row.
  /// Such a row carries its identity (stream, event, work id, perspective, counts) and an empty <see cref="EventData"/>.
  /// The perspective worker dead-letters a reaped one on first sight, fails a missing one for the bounded retry, and
  /// applies the other rows of the batch.
  /// </summary>
  /// <docs>operations/workers/perspective-worker#unreadable-stored-events</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyStreamReadTests.cs</tests>
  public string? UnreadableReason { get; init; }
}

/// <summary>
/// Represents a perspective event completion (used to delete processed wh_perspective_events rows).
/// Property names match the SQL function's expected JSONB format (EventWorkId, StatusFlags).
/// </summary>
public record PerspectiveEventCompletion {
  /// <summary>Creates a completion; its <see cref="StatusFlags"/> say completed until set.</summary>
  public PerspectiveEventCompletion() { }

  /// <summary>
  /// The constructor JSON is read with: its parameter keeps the default of <see cref="StatusFlags"/> when the JSON leaves
  /// them out, on .NET 10 too (#3277; see <see cref="MessageFailure"/>).
  /// </summary>
  /// <tests>tests/Whizbang.Packages.Component.Tests/JsonAbsentMemberDefaultTests.cs:EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync</tests>
#pragma warning disable S3427 // The default is read by the JSON source generator; code calls the parameterless constructor.
  [JsonConstructor]
  internal PerspectiveEventCompletion(int statusFlags = (int)PerspectiveProcessingStatus.Completed) => StatusFlags = statusFlags;
#pragma warning restore S3427

  /// <summary>
  /// Work ID from wh_perspective_events (event_work_id).
  /// </summary>
  public required Guid EventWorkId { get; init; }

  /// <summary>
  /// Status flags to set on the event (e.g., Completed = 2).
  /// </summary>
  public int StatusFlags { get; init; } = (int)PerspectiveProcessingStatus.Completed;
}

/// <summary>
/// One pending perspective-event row returned from
/// <see cref="IWorkCoordinator.FetchPendingPerspectiveEventsAsync"/>. Carries only the IDs needed
/// for the drainer's cheap-first pipeline: cooldown filter, cursor-inversion check, and
/// scoped body fetch. Never carries event bodies — those are fetched separately for the subset
/// of rows that survive filtering.
/// </summary>
/// <remarks>
/// Production forensic G6: <see cref="CommitSequence"/> carries <c>wh_event_store.commit_sequence</c> via
/// a LEFT JOIN inside the SQL fn. The drainer's inversion detector compares against the
/// cached cursor's commit_sequence directly — no per-event GetCommitSequence round-trip,
/// no UUIDv7 lex-inversion edge case. Null when the stamper hasn't caught up yet; callers
/// fall back to event_id compare.
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
public sealed record PendingPerspectiveEvent(Guid EventWorkId, Guid EventId, long? CommitSequence = null);

/// <summary>
/// Where the drain stands on one outbox stream: the stream, and the last message it published there.
/// Passed to <see cref="IWorkCoordinator.ContinueOutboxStreamsAsync"/> so the continuation returns only
/// the rows after it.
/// </summary>
/// <param name="StreamId">The outbox stream.</param>
/// <param name="LastPublishedMessageId">The last message the drain published on the stream.</param>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
public sealed record OutboxStreamCursor(Guid StreamId, Guid LastPublishedMessageId) {
  /// <summary>
  /// The stream position of the last row the drain published (<see cref="OutboxBatchRow.StreamPosition"/>, #2551): the
  /// continuation returns the rows after it in emission order. 0 when nothing carries one.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxEmissionOrderTests.cs:TheContinuation_ResumesAfterTheLastPositionPublished_NotTheLargestIdAsync</tests>
  public long LastPublishedPosition { get; init; }
}

/// <summary>
/// One leased outbox row returned from <see cref="IWorkCoordinator.FetchOutboxBatchAsync"/>.
/// The drainer worker deserializes <see cref="EventData"/> into a typed envelope before publishing.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
public sealed record OutboxBatchRow : Whizbang.Core.Priority.IPrioritized {
  /// <summary>
  /// The row's position in its stream (#2551): its emission position, the order store_outbox_messages was handed the
  /// stream's messages in. The drain publishes a stream in this order and never by id; 0 when the fetch predates it.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxEmissionOrderTests.cs:AStreamsRows_AreFetchedInEmissionOrder_WithTheirPositions_ThoughTheirIdsSortOtherwiseAsync</tests>
  public long StreamPosition { get; init; }

  /// <summary>Priority step 1: the number the producer declared, stored on the row (0 when the fetch predates the column).</summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MessagePrioritySqlTests.cs:FetchOutboxBatch_ReturnsTheRowsPriorityAsync</tests>
  public int Priority { get; init; }

  /// <summary>Outbox message id (wh_outbox.message_id).</summary>
  public required Guid MessageId { get; init; }
  /// <summary>Stream id this message belongs to (may be null for unbound messages).</summary>
  public Guid? StreamId { get; init; }
  /// <summary>Transport destination (topic). Null for event-store-only messages.</summary>
  public string? Destination { get; init; }
  /// <summary>Assembly-qualified message payload type.</summary>
  public required string MessageType { get; init; }
  /// <summary>Assembly-qualified envelope type.</summary>
  public string? EnvelopeType { get; init; }
  /// <summary>Serialized envelope JSON (event_data column).</summary>
  public required string EventData { get; init; }
  /// <summary>Hop metadata JSON.</summary>
  public required string Metadata { get; init; }
  /// <summary>Scope JSON (may be null).</summary>
  public string? Scope { get; init; }
  /// <summary>Status bit flags.</summary>
  public int Status { get; init; }
  /// <summary>Number of previous publish attempts.</summary>
  public int Attempts { get; init; }
  /// <summary>Computed partition for this stream.</summary>
  public int? PartitionNumber { get; init; }
  /// <summary>True if this outbox message is also written to the event store.</summary>
  public bool IsEvent { get; init; }

  /// <summary>
  /// Slice 26.6b — JOINed <c>wh_event_store.commit_sequence</c>. Null until the stamper
  /// has caught up (publish should defer or fall back to publishing without the stamp
  /// when null). Used by the publisher to populate envelope <c>SourceCommitSequence</c>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public long? CommitSequence { get; init; }

  /// <summary>
  /// Slice 26.6b — JOINed <c>wh_event_store.origin_service_id</c>. Non-null only for 1:1
  /// forwarded events; null for locally-originated. Publisher COALESCEs to the local
  /// <c>wh_service_config.service_id</c> when null.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public Guid? OriginServiceId { get; init; }

  /// <summary>
  /// Slice 26.6b — JOINed <c>wh_event_store.origin_commit_sequence</c>. Companion to
  /// <see cref="OriginServiceId"/>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  public long? OriginCommitSequence { get; init; }

  /// <summary>
  /// #1627: for an order-critical event (held until stamped) written here, the commit sequence of its stream's previous
  /// published event, as the stamper recorded it; null for every other row. The drain puts it on the envelope.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AnEventHeldUntilStamped_CarriesItsRecordedPredecessorAsync</tests>
  public long? PredecessorCommitSequence { get; init; }

  /// <summary>#1627: the type of the event <see cref="PredecessorCommitSequence"/> names; null when it names none.</summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AnEventHeldUntilStamped_CarriesItsRecordedPredecessorAsync</tests>
  public string? PredecessorEventType { get; init; }

  /// <summary>
  /// #2800: the version the event's origin appended it at in its stream, read from the event-store row the fetch joins:
  /// this store's version for an event written here, the stored origin version for a received event forwarded from here.
  /// Present whether or not the event is stamped, so the drain puts a position on the wire for an event it publishes
  /// before its stamp. Null for a command, or a forwarded event whose origin sent none.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxOriginVersionSqlTests.cs:Fetch_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync</tests>
  public long? OriginStreamVersion { get; init; }

  /// <summary>
  /// Slice 1 of release/v0.648.0-alpha.1 — the row's existing <c>wh_outbox.error</c>
  /// column value from the last <c>process_outbox_failures</c> cycle. Used by the
  /// pre-publish DLQ gate so the DLQ row's <c>error_text</c> + fingerprint reflect
  /// the actual root cause (a real exception stack from a prior failure) instead
  /// of a meta-message like <c>"OutboxDrainWorker dead-lettered: attempts=N > max=10"</c>
  /// — the meta-message collapses every DLQ row to a single fingerprint, wiping
  /// out triage value (observed in production: tens of thousands of rows collapsed
  /// to one fingerprint cluster). NULL when no failure has been recorded against the row yet (the
  /// gate falls back to the meta-message in that case).
  /// </summary>
  /// <docs>operations/dead-letter-queue/internal-dlq</docs>
  public string? Error { get; init; }
}

/// <summary>
/// One leased inbox row returned from <see cref="IWorkCoordinator.FetchInboxBatchAsync"/>.
/// The drainer worker deserializes <see cref="EventData"/> into a typed envelope before dispatching to its handler.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain</docs>
public sealed record InboxBatchRow : Whizbang.Core.Priority.IPrioritized {
  /// <summary>Inbox message id (wh_inbox.message_id).</summary>
  public required Guid MessageId { get; init; }
  /// <summary>Stream id this message belongs to (may be null).</summary>
  public Guid? StreamId { get; init; }
  /// <summary>Handler name (e.g., the receptor type's full name).</summary>
  public required string HandlerName { get; init; }
  /// <summary>Assembly-qualified message payload type.</summary>
  public required string MessageType { get; init; }
  /// <summary>Serialized envelope JSON (event_data column).</summary>
  public required string EventData { get; init; }
  /// <summary>Hop metadata JSON.</summary>
  public required string Metadata { get; init; }
  /// <summary>Scope JSON (may be null).</summary>
  public string? Scope { get; init; }
  /// <summary>Status bit flags.</summary>
  public int Status { get; init; }
  /// <summary>Number of previous handler attempts.</summary>
  public int Attempts { get; init; }
  /// <summary>Computed partition for this stream.</summary>
  public int? PartitionNumber { get; init; }
  /// <summary>True if this inbox message is also written to the event store.</summary>
  public bool IsEvent { get; init; }

  /// <summary>
  /// The row's position in its stream, as <c>fetch_inbox_batch_in_stream_order</c> ranked it (#2551): a received event by its stored
  /// version (the receive order), a command by its arrival, each kind in the arrival slots it holds. The drain
  /// dispatches a stream in this order and never by id. 0 when the fetch predates the column, and then the rows keep the
  /// order the fetch returned them in.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchStreamOrderSqlTests.cs</tests>
  public long StreamPosition { get; init; }

  /// <summary>The row's effective priority (<see cref="Whizbang.Core.Priority.WorkPriority"/>).</summary>
  /// <docs>fundamentals/messaging/message-priority#declaration</docs>
  public int Priority { get; init; }
  /// <summary>
  /// Previous error text persisted on the inbox row (<c>wh_inbox.error</c>), populated
  /// by the most recent <c>process_inbox_failures</c> cycle. NULL when no prior failure
  /// has been recorded. Plumbed into <see cref="InboxWork.Error"/> for the v0.651
  /// inbox forensic-preservation slice.
  /// </summary>
  public string? Error { get; init; }
  /// <summary>
  /// The scheme the row records (<c>wh_inbox_state.derivation_scheme</c>, #2633): the scheme it first ran under, which the
  /// claim stamps on a row's first claim and the fetch returns, <see cref="HandlingDerivationScheme.SharedWithCaller"/>
  /// for a row a build before the column claimed first. Null from a store that does not record one.
  /// </summary>
  /// <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
  public HandlingDerivationScheme? DerivationScheme { get; init; }
}


/// <summary>A table offered for rewrite, with the measurement that justified offering it.</summary>
/// <param name="TableName">Unqualified table name.</param>
/// <param name="BloatRatio">
/// Heap bytes per live row over the expected row width; ~1.0 is lean. For a queued table measured before it was queued,
/// the measured ratio, which the queue is ordered by; otherwise the catalog estimate. <see cref="Method"/> says which.
/// </param>
/// <param name="Requested">True when a migration explicitly recorded that this table owes a rewrite.</param>
public readonly record struct TableRewriteCandidate(string TableName, double BloatRatio, bool Requested) {
  /// <summary>
  /// The table's size in bytes, its heap and its TOAST relation (<c>pg_table_size</c>, #2319), what an online rewrite
  /// copies; 0 when the backend does not measure it. The online rewrite spends <c>OnlineRewriteMaxBytesPerCycle</c> by it.
  /// </summary>
  public long SizeBytes { get; init; }

  /// <summary>
  /// How <see cref="BloatRatio"/> was obtained: the measurement a queued table was confirmed with, or
  /// <see cref="Whizbang.Core.Observability.BloatMeasurementMethod.Estimate"/> for the catalog estimate (a table not yet
  /// queued, or one queued without a measurement).
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
  public Whizbang.Core.Observability.BloatMeasurementMethod Method { get; init; }

  /// <summary>
  /// The ratio at or above which a table is offered for rewrite (<c>table_rewrite_bloat_threshold</c>), against which a
  /// measurement confirms or rejects the estimate; 0 when the backend does not report it, and then no measurement
  /// rejects one.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
  public double RewriteThreshold { get; init; }

  /// <summary>
  /// Why the table is offered: <see cref="TableRewriteReason.Bloat"/> (the default) when it measures over the bloat
  /// threshold, or <see cref="TableRewriteReason.FillFactorDecrease"/> when it is offered only because its fillfactor
  /// was lowered while it held rows (#2300), which an online strategy honors once and a blocking rewrite never does.
  /// </summary>
  /// <docs>operations/infrastructure/storage-maintenance#fillfactor-decrease</docs>
  public TableRewriteReason Reason { get; init; }
}

/// <summary>
/// A rewrite that carried out a table's request: which strategy did it, why the table was owed it, and its bloat ratio
/// before and after (#2301). Recorded in the rewrite history as the request is cleared.
/// </summary>
/// <param name="TableName">The bare table name.</param>
/// <param name="Strategy">The <see cref="Whizbang.Core.Workers.ITableRewriter.Strategy"/> that rewrote it.</param>
/// <param name="Reason">Why it was owed the rewrite.</param>
/// <param name="BloatBefore">The ratio it was offered with.</param>
/// <param name="BloatAfter">The ratio measured after the rewrite.</param>
/// <docs>operations/infrastructure/storage-maintenance#rewrite-history</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FillFactorDecreaseRewriteTests.cs</tests>
public sealed record TableRewriteOutcome(
  string TableName, string Strategy, TableRewriteReason Reason, double BloatBefore, double BloatAfter);

/// <summary>
/// The rewrite queue at a glance (#2319): how many tables are queued, the bloat threshold, and how many tables reach the
/// threshold but are held back by the floor their last rewrite set. The online rewrite step reports it when it has
/// nothing to rewrite, so "nothing to do" reads differently from "never ran".
/// </summary>
/// <param name="Requested">The tables in the <c>pending_table_rewrites</c> queue.</param>
/// <param name="Threshold">The bloat ratio at or above which a table is offered (<c>table_rewrite_bloat_threshold</c>).</param>
/// <param name="HeldByFloor">
/// The tables at or above <paramref name="Threshold"/> that are not offered because their last rewrite left them at a
/// ratio whose regrowth floor (<c>bloat_after</c> times <c>table_rewrite_regrowth_factor</c>) they have not reached.
/// </param>
/// <docs>operations/infrastructure/storage-maintenance#post-rewrite-floor</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteRegrowthFloorSqlTests.cs:TheCoordinator_ReadsTheQueueStatusAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/OnlineTableRewriteStepTests.cs</tests>
public sealed record TableRewriteQueueStatus(int Requested, double Threshold, int HeldByFloor);

/// <summary>Why a table is offered for rewrite (<see cref="TableRewriteCandidate.Reason"/>).</summary>
/// <docs>operations/infrastructure/storage-maintenance#fillfactor-decrease</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/OnlineTableRewriteStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FillFactorDecreaseRewriteTests.cs</tests>
public enum TableRewriteReason {
  // Each value is explicit: the numbers are public API, so a new member takes the next free number and is declared last.
  /// <summary>The table measures over the bloat threshold; rewritten under every strategy's usual rules.</summary>
  Bloat = 0,

  /// <summary>
  /// The table is compact, but its fillfactor was lowered while it held rows, so its pages are packed fuller than the
  /// new value. Rewritten once, and only by an online strategy (pg_squeeze or pg_repack); never by <c>VACUUM FULL</c>.
  /// </summary>
  FillFactorDecrease = 1,
}

/// <summary>What vacuuming one work table did (#1351).</summary>
/// <param name="TableName">Unqualified table name.</param>
/// <param name="Vacuumed">True when <c>VACUUM ANALYZE</c> ran on a connection with the owner's rights.</param>
/// <param name="SkippedReason">Why it did not run, naming the table and the role; null when it ran.</param>
/// <docs>operations/startup/capabilities-and-duties#vacuum-on-acquiring-the-maintainer-duty</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkTableVacuumTests.cs</tests>
public readonly record struct WorkTableVacuum(string TableName, bool Vacuumed, string? SkippedReason) {
  /// <summary>
  /// True when the table was not vacuumed because the database records a vacuum of it inside the caller's window
  /// (#2140); <see cref="SkippedReason"/> then says how long ago. Not a failure: nothing was left undone.
  /// </summary>
  public bool RecentlyVacuumed { get; init; }
}

/// <summary>
/// One B-tree index on a queue table that churns to empty, as <see cref="IWorkCoordinator.GetQueueIndexBloatAsync"/>
/// surveys it (#1746).
/// </summary>
/// <param name="IndexName">Unqualified index name.</param>
/// <param name="TableName">Unqualified name of the queue table it indexes.</param>
/// <param name="SizeBytes">The index's size on disk (<c>pg_relation_size</c>).</param>
/// <param name="ExpectedBytes">
/// The size a freshly built index over the same rows should have, estimated from the catalog; null when the catalog cannot
/// say (the index has never been vacuumed or analyzed, or a column it holds has no statistics and no fixed width).
/// </param>
/// <docs>operations/infrastructure/storage-maintenance#queue-index-rebuild</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/QueueIndexReindexStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
public readonly record struct QueueIndexBloat(string IndexName, string TableName, long SizeBytes, long? ExpectedBytes) {
  /// <summary>False for an index Postgres marks invalid (<c>pg_index.indisvalid</c>): a build that did not finish.</summary>
  public bool Valid { get; init; }

  /// <summary>
  /// True when an index build is running on this index's table now, or one this role cannot see is running in the
  /// database: an invalid index may then be that build's work in progress rather than a leftover.
  /// </summary>
  public bool BuildInProgress { get; init; }

  /// <summary>How <see cref="Ratio"/> was obtained: the catalog estimate.</summary>
  /// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
  public Whizbang.Core.Observability.BloatMeasurementMethod Method { get; init; }

  /// <summary>The index's size over its expected size; about 1.0 is lean. Null when the expected size is not known.</summary>
  public double? Ratio => ExpectedBytes is > 0 and var expected ? (double)SizeBytes / expected : null;

  /// <summary>
  /// True for an invalid index named the way <c>REINDEX CONCURRENTLY</c> names the copy it builds (<c>_ccnew</c>) or the
  /// original it retires (<c>_ccold</c>), optionally followed by digits: what an interrupted rebuild leaves behind.
  /// </summary>
  public bool IsReindexLeftover => !Valid && QueueIndexNames.IsReindexLeftoverName(IndexName);
}

/// <summary>
/// What one bounded rebuild of a queue index did (#2611): rebuilt, with its size after; not run; or given up after a lock
/// wait passed its bound, with the sessions it was waiting on.
/// </summary>
/// <param name="SizeAfterBytes">The index's size after the rebuild; null when it was not rebuilt.</param>
/// <docs>operations/infrastructure/storage-maintenance#a-rebuild-never-waits-for-hours</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/QueueIndexReindexStepTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
public sealed record QueueIndexRebuild(long? SizeAfterBytes) {
  /// <summary>
  /// How long a rebuild or a leftover's drop waits for any one lock unless configured otherwise: one minute. A concurrent
  /// rebuild waits for every transaction older than it, so an idle transaction could otherwise hold it, and the table lock
  /// it holds meanwhile, for as long as that transaction stays open.
  /// </summary>
  public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromMinutes(1);

  /// <summary>True when the rebuild gave up because a lock wait passed its bound; it is tried again on a later cycle.</summary>
  public bool GaveUp { get; init; }

  /// <summary>
  /// The sessions the rebuild was waiting on when it gave up, oldest transaction first: those whose transaction is older
  /// than the rebuild and still open, and those holding a lock on the table. Empty when it did not give up, or when
  /// none was still there by the time it looked.
  /// </summary>
  public IReadOnlyList<QueueIndexBlocker> Blockers { get; init; } = [];

  /// <summary>
  /// Sessions in the database whose activity this role may not read (it needs <c>pg_read_all_stats</c>, which
  /// <c>pg_monitor</c> grants), so whether they were among the blockers is not known. Zero when every session is visible.
  /// </summary>
  public int HiddenSessions { get; init; }
}

/// <summary>A session a queue-index rebuild was waiting on when it gave up (#2611).</summary>
/// <param name="Pid">The session's backend process id (<c>pg_stat_activity.pid</c>).</param>
/// <param name="TransactionAge">How long its transaction has been open; null when this role may not read it.</param>
/// <docs>operations/infrastructure/storage-maintenance#a-rebuild-never-waits-for-hours</docs>
public readonly record struct QueueIndexBlocker(int Pid, TimeSpan? TransactionAge);

/// <summary>The names <c>REINDEX CONCURRENTLY</c> gives the indexes it builds and retires (#1746).</summary>
/// <docs>operations/infrastructure/storage-maintenance#queue-index-leftovers</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/QueueIndexReindexStepTests.cs</tests>
public static class QueueIndexNames {
  /// <summary>
  /// Whether <paramref name="indexName"/> ends with <c>_ccnew</c> or <c>_ccold</c>, optionally followed by digits (Postgres
  /// appends a number when the plain name is taken). Checked character by character, with no pattern engine.
  /// </summary>
  /// <param name="indexName">An unqualified index name.</param>
  /// <returns>True when the name is one a concurrent rebuild gives.</returns>
  public static bool IsReindexLeftoverName(string? indexName) {
    if (string.IsNullOrEmpty(indexName)) {
      return false;
    }
    var end = indexName.Length;
    while (end > 0 && char.IsAsciiDigit(indexName[end - 1])) {
      end--;
    }
    var stem = indexName.AsSpan(0, end);
    return stem.EndsWith("_ccnew", StringComparison.Ordinal) || stem.EndsWith("_ccold", StringComparison.Ordinal);
  }
}
