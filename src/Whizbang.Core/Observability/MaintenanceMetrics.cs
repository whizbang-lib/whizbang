// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for the maintenance cycle's per-task outcomes. Meter name: <c>Whizbang.Maintenance</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>perform_maintenance</c> returns one result row per task (dedup sweep, ephemeral body reap,
/// expired perspective-row reap, …). These instruments make those outcomes queryable and
/// alertable across the fleet instead of only visible in per-pod logs — the primary consumer is
/// perspective row retention, where <c>rows_affected</c> tagged
/// <c>task=reap_expired_perspective_rows</c> is the "is retention working" signal and a
/// sustained-zero (with expired rows accumulating) means the maintenance cadence is losing to
/// churn:
/// </para>
/// <list type="bullet">
///   <item><description><b>RowsAffected</b> — rows deleted/processed by a task in one cycle.
///   Tagged by <c>task</c>.</description></item>
///   <item><description><b>TaskDuration</b> — a task's per-cycle wall time (ms). Tagged by
///   <c>task</c>; watches reap cost as tables scale.</description></item>
///   <item><description><b>whizbang.maintenance.pending_rows</b> and
///   <b>whizbang.ephemeral.history_walk_remaining</b> (#2289): what cleanup has left to do, so a dashboard can tell
///   "nothing left to clean" from "cleanup is falling behind". See
///   <see cref="UpdatePendingReclamation(PendingReclamation)"/>.</description></item>
///   <item><description><b>whizbang.maintenance.stream_disposition.*</b> (#3378): what the end-of-life step did with
///   streams, what it put off and why, what still waits, and how long a run took.</description></item>
/// </list>
/// </remarks>
/// <docs>fundamentals/perspectives/row-retention</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsTests.cs</tests>
/// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsPendingTests.cs</tests>
public sealed class MaintenanceMetrics {
#pragma warning disable CA1707
  /// <summary>OpenTelemetry meter name.</summary>
  public const string METER_NAME = "Whizbang.Maintenance";
#pragma warning restore CA1707

  /// <summary>Rows affected by a maintenance task in one cycle. Tagged by <c>task</c>.</summary>
  public PassiveCounter<long> RowsAffected { get; }

  /// <summary>A maintenance task's per-cycle duration in milliseconds. Tagged by <c>task</c>.</summary>
  public Histogram<double> TaskDuration { get; }

  /// <summary>
  /// Rows past a declared retention window at the moment the maintenance cycle adopted it (opened
  /// the adoption gate). Tagged by <c>perspective</c>; the first day of a retroactive window.
  /// </summary>
  public PassiveCounter<long> RetentionAdopted { get; }

  /// <summary>
  /// Operational records the retention sweep removed (#2354). Tagged by <c>category</c> only. Exported to Prometheus as
  /// <c>whizbang_maintenance_operational_rows_expired_total</c>.
  /// </summary>
  /// <docs>operations/infrastructure/operational-retention#metrics</docs>
  public PassiveCounter<long> OperationalRowsExpired { get; }

  /// <summary>Tag on <see cref="QueueIndexRebuildsGaveUp"/>: the index whose rebuild gave up.</summary>
  public const string INDEX_TAG = "index";

  /// <summary>Tag on <see cref="QueueIndexRebuildsGaveUp"/>: the queue table the index is on.</summary>
  public const string TABLE_TAG = "table";

  /// <summary>
  /// Concurrent rebuilds of a queue index that gave up because a lock wait passed
  /// <c>Whizbang:Workers:Maintenance:ReindexLockTimeout</c> (#2611), tagged <see cref="INDEX_TAG"/> and
  /// <see cref="TABLE_TAG"/>. The rebuild is tried again on a later cycle; sustained non-zero means a transaction stays
  /// open across cycles, and the step's warning names it.
  /// </summary>
  /// <docs>operations/observability/metrics#queue-index-rebuild</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs:TheStep_BehindAnIdleTransaction_GivesUp_NamesTheBlocker_CountsIt_AndLeavesNoLeftoverAsync</tests>
  public PassiveCounter<long> QueueIndexRebuildsGaveUp { get; }

  /// <summary>
  /// Indexes a table rewrite had damaged, or may have, that the maintenance cycle rebuilt (#3442), tagged
  /// <see cref="INDEX_TAG"/> and <see cref="TABLE_TAG"/>.
  /// </summary>
  /// <docs>operations/observability/metrics#damaged-indexes</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DamagedIndexRepairStepTests.cs</tests>
  public PassiveCounter<long> DamagedIndexesRepaired { get; }

  // The damaged indexes the last cycle could not repair (#3442), replaced whole by each one.
  private IReadOnlyList<Whizbang.Core.Messaging.DamagedIndex> _damagedIndexes = [];

  /// <summary>
  /// Replaces the damaged indexes the last cycle left (#3442), for <c>whizbang.maintenance.damaged_index.blank_entries</c>
  /// and <c>whizbang.maintenance.damaged_index.duplicate_keys</c> and the <c>index-integrity</c> health component; null
  /// withdraws them, so an instance without the maintainer duty reports none.
  /// </summary>
  /// <param name="reading">The indexes not repaired; null withdraws the reading.</param>
  /// <docs>operations/observability/metrics#damaged-indexes</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DamagedIndexRepairStepTests.cs</tests>
  public void UpdateDamagedIndexes(IReadOnlyList<Whizbang.Core.Messaging.DamagedIndex>? reading) =>
    Volatile.Write(ref _damagedIndexes, reading ?? []);

  /// <summary>The damaged indexes the last cycle left, for the health source.</summary>
  internal IReadOnlyList<Whizbang.Core.Messaging.DamagedIndex> CurrentDamagedIndexes => Volatile.Read(ref _damagedIndexes);

  private IEnumerable<Measurement<long>> _observeDamagedIndexes(Func<Whizbang.Core.Messaging.DamagedIndex, long> value) =>
    CurrentDamagedIndexes.Where(static d => d.Proven).Select(d => new Measurement<long>(value(d),
      new KeyValuePair<string, object?>(INDEX_TAG, d.IndexName), new KeyValuePair<string, object?>(TABLE_TAG, d.TableName)));

  /// <summary>
  /// Round 11 (#3068): maintenance tasks and registered steps that failed, one per failed cycle, tagged by <c>task</c> (the
  /// task's or step's name). Read beside <c>whizbang.maintenance.consecutive_failures</c>, the run each is in now.
  /// </summary>
  /// <docs>operations/infrastructure/maintenance#a-task-that-keeps-failing-is-reported</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepFailingCycleAfterCycle_IsCountedEachCycle_AndReportedOnceAtTheConfiguredRunAsync</tests>
  public PassiveCounter<long> TaskFailures { get; }

  // Round 11 (#3068): the cycles in a row each task that has failed failed, zero once it ran again.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _failedInARow = new(StringComparer.Ordinal);

  /// <summary>Tag on <see cref="Passes"/>: what started the pass (<see cref="Whizbang.Core.Workers.MaintenanceRunTrigger"/>).</summary>
  public const string TRIGGER_TAG = "trigger";

  /// <summary>Tag on <see cref="Passes"/>: how the idle gate let the pass through (<see cref="Whizbang.Core.Workers.MaintenanceRunAdmission"/>).</summary>
  public const string ADMISSION_TAG = "admission";

  /// <summary>
  /// Maintenance passes this process ran (#2752), tagged <see cref="TRIGGER_TAG"/> (<c>FirstAfterStart</c>,
  /// <c>Interval</c>) and <see cref="ADMISSION_TAG"/> (<c>Settled</c>, <c>Unmeasured</c>, <c>ForcedAfterDeferrals</c>,
  /// <c>Ungated</c>). A deferred tick is not a pass. A rising <c>ForcedAfterDeferrals</c> series means the service does
  /// not settle between passes, so cleanup runs under load.
  /// </summary>
  /// <docs>fundamentals/workers/maintenance-steps#observing-a-pass</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:EachPass_IsCounted_TaggedByTriggerAndAdmissionAsync</tests>
  public PassiveCounter<long> Passes { get; }

  /// <summary>Tag on <see cref="StreamsDisposed"/> and <see cref="StreamEventsDisposed"/>: a <see cref="StreamDispositionOutcome"/>.</summary>
  public const string OUTCOME_TAG = "outcome";

  /// <summary>Tag on <see cref="StreamsPutOff"/>: a <see cref="StreamPutOffReason"/>, or the status the store or the truncate answered.</summary>
  public const string REASON_TAG = "reason";

  /// <summary>
  /// The <see cref="TRIGGER_TAG"/> of a sealed stream whose finalize grace passed; any other stream's is the name of its
  /// <see cref="Lifecycle.StreamEndOfLifeTrigger"/>.
  /// </summary>
  public const string FINALIZE_GRACE_TRIGGER = "FinalizeGrace";

  /// <summary>
  /// Streams the end-of-life step disposed of (#3378), tagged <see cref="OUTCOME_TAG"/> and <see cref="TRIGGER_TAG"/> (what
  /// made it due, not what started the maintenance pass).
  /// </summary>
  /// <docs>operations/observability/metrics#stream-end-of-life</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:EachDisposition_CountsItsStreamAndEvents_ByOutcomeAndTriggerAsync</tests>
  public PassiveCounter<long> StreamsDisposed { get; }

  /// <summary>Events that left the hot store with the streams <see cref="StreamsDisposed"/> counts, tagged alike (#3378).</summary>
  /// <docs>operations/observability/metrics#stream-end-of-life</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:EachDisposition_CountsItsStreamAndEvents_ByOutcomeAndTriggerAsync</tests>
  public PassiveCounter<long> StreamEventsDisposed { get; }

  /// <summary>
  /// Streams the end-of-life step put off or was refused (#3378), tagged <see cref="REASON_TAG"/> and
  /// <see cref="TRIGGER_TAG"/>, once for each try.
  /// </summary>
  /// <docs>operations/observability/metrics#stream-end-of-life</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:AStreamPutOff_IsCountedByItsReasonAsync</tests>
  public PassiveCounter<long> StreamsPutOff { get; }

  /// <summary>How long one run of the end-of-life step took, in milliseconds (#3378), a failed one included.</summary>
  /// <docs>operations/observability/metrics#stream-end-of-life</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs:ARunOfTheStep_RecordsHowLongItTook_AFailedOneTooAsync</tests>
  public Histogram<double> StreamDispositionDuration { get; }

  // The latest operational retention reading (#2354), replaced whole by each one.
  private IReadOnlyList<Whizbang.Core.Workers.OperationalRetentionSweepResult> _operational = [];

  // The latest pending-reclamation reading (#2289), replaced whole by each one.
  private PendingReclamation _pending = PendingReclamation.None;

  /// <summary>Initializes a new instance of <see cref="MaintenanceMetrics"/>.</summary>
  public MaintenanceMetrics(WhizbangMetrics whizbangMetrics) {
    ArgumentNullException.ThrowIfNull(whizbangMetrics);
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    RowsAffected = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.rows_affected",
      description: "Rows affected by a maintenance task in one cycle; tagged by task");
    TaskDuration = meter.CreateHistogram<double>(
      "whizbang.maintenance.task_duration",
      unit: "ms",
      description: "A maintenance task's per-cycle duration in milliseconds; tagged by task");
    RetentionAdopted = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.retention_adopted",
      description: "Rows past the window when the maintenance cycle adopted a perspective's declared retention; tagged by perspective");
    OperationalRowsExpired = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.operational_rows_expired",
      description: "Operational records the retention sweep removed past their resting period; tagged by category");
    OperationalRowsExpired.Touch(CATEGORY_TAG, Enum.GetNames<Whizbang.Core.Workers.OperationalCategory>());
    QueueIndexRebuildsGaveUp = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.queue_index_rebuild.gave_up",
      description: "Concurrent rebuilds of a queue index that gave up because a lock wait passed ReindexLockTimeout; tagged by index and table");
    DamagedIndexesRepaired = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.damaged_index.repaired",
      description: "Indexes a table rewrite had left with blank entries, or may have, that the maintenance cycle rebuilt; tagged by index and table");
    meter.CreateObservableGauge(
      "whizbang.maintenance.damaged_index.blank_entries",
      () => _observeDamagedIndexes(static d => d.BlankEntries ?? 0),
      description: "Blank entries in an index a table rewrite damaged and the last cycle could not repair; tagged by index and table; reported by the maintainer duty's holder only");
    meter.CreateObservableGauge(
      "whizbang.maintenance.damaged_index.duplicate_keys",
      () => _observeDamagedIndexes(static d => d.DuplicateKeys),
      description: "Keys of a damaged unique index that two or more rows hold, which keeps it from being rebuilt; tagged by index and table; reported by the maintainer duty's holder only");
    TaskFailures = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.task_failures",
      description: "Maintenance tasks and registered steps that failed, one per failed cycle; tagged by task");
    meter.CreateObservableGauge(
      "whizbang.maintenance.consecutive_failures",
      () => _failedInARow.Select(f => new Measurement<long>(f.Value, new KeyValuePair<string, object?>("task", f.Key))),
      description: "The cycles in a row a maintenance task or step that has failed failed, 0 once it ran again; tagged by task. "
                   + "At Whizbang:Workers:Maintenance:FailedCyclesBeforeError the failure is logged as an error");
    Passes = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.passes",
      description: "Maintenance passes this process ran; tagged by trigger (FirstAfterStart, Interval, OnDemand) and admission (Settled, Unmeasured, ForcedAfterDeferrals, Ungated, PassedOver)");
    // A cycle's pass is first-after-start or on the interval; a direct run is not a pass and is not counted.
    Whizbang.Core.Workers.MaintenanceRunTrigger[] cycleTriggers =
      [Whizbang.Core.Workers.MaintenanceRunTrigger.FirstAfterStart, Whizbang.Core.Workers.MaintenanceRunTrigger.Interval];
    foreach (var trigger in cycleTriggers) {
      foreach (var admission in Enum.GetValues<Whizbang.Core.Workers.MaintenanceRunAdmission>()) {
        Passes.Touch(_passTags(trigger, admission));
      }
    }
    meter.CreateObservableGauge(
      "whizbang.maintenance.operational_rows",
      _observeOperationalRows,
      description: "Operational records left after the last retention sweep (open rows, which are state, excluded); tagged by category");
    meter.CreateObservableGauge(
      "whizbang.maintenance.operational_oldest_age_seconds",
      _observeOperationalOldestAge,
      unit: "s",
      description: "Age of the oldest operational record left after the last retention sweep; tagged by category. Above twice the category's retention, the sweep is not keeping up");
    // #2289: what cleanup has left to do, read by PendingReclamationSampler on its own window.
    meter.CreateObservableGauge(
      "whizbang.maintenance.pending_rows",
      _observePendingRows,
      description: "Rows a maintenance task would remove now; tagged by task, and capped=true when the count stopped at the cap (at least that many)");
    // #3378: what the end-of-life step did.
    StreamsDisposed = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.stream_disposition.streams",
      description: "Streams the end-of-life step disposed of; tagged by outcome (archived, purged, compacted, truncated) and trigger (FinalizeGrace, IdleTtl, MaxAge, TenantByteCap, VersionCap)");
    StreamEventsDisposed = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.stream_disposition.events",
      description: "Events that left the hot store with the streams the end-of-life step disposed of; tagged by outcome and trigger");
    StreamsPutOff = meter.CreatePassiveCounter<long>(
      "whizbang.maintenance.stream_disposition.put_off",
      description: "Streams the end-of-life step put off or was refused, once for each try; tagged by reason and trigger");
    StreamDispositionDuration = meter.CreateHistogram<double>(
      "whizbang.maintenance.stream_disposition.duration",
      unit: "ms",
      description: "How long one run of the end-of-life step took, in milliseconds");
    meter.CreateObservableGauge(
      "whizbang.maintenance.stream_disposition.waiting",
      _observeWaitingStreams,
      description: "Streams past their end-of-life policy or finalize grace that the step has not reached, after its last run; counted up to a cap (capped=true: at least that many); reported by the maintainer duty's holder only");
    meter.CreateObservableGauge(
      "whizbang.maintenance.stream_disposition.oldest_waiting_age_seconds",
      _observeOldestWaitingStream,
      unit: "s",
      description: "How long ago the first of the waiting streams came due, when the step last ran; with capped=true, the first of those counted");
    // #2365: cleanup lag the seal gate holds back.
    meter.CreateObservableGauge(
      "whizbang.maintenance.eligible_not_yet_deleted",
      _observeCutsAwaitingSeal,
      description: "Streams due for a cut (task: truncate | archive) that the seal gate holds, this service's seal or a consumer's; counted up to a cap (capped=true: at least that many); reported by the maintainer duty's holder only");
    // #2667: the same reading, per origin whose seal holds the streams; read beside the origin's sealed_through and
    // verified_percent (whizbang.stream_integrity.*), which carry the same origin_service_id.
    meter.CreateObservableGauge(
      "whizbang.maintenance.eligible_not_yet_deleted_by_origin",
      _observeCutsHeldByOrigin,
      description: "Streams due for a cut that an origin's seal holds, per origin_service_id; counted up to a cap (capped=true: at least that many); a stream held only by a lane's open epoch or a consumer's seal is under no origin; reported by the maintainer duty's holder only");
    meter.CreateObservableGauge(
      "whizbang.ephemeral.history_walk_remaining",
      _observeHistoryWalkRemaining,
      description: "Events an incomplete ephemeral history walk has yet to visit; tagged by event_type");
  }

  /// <summary>
  /// Records one adoption: the backlog the newly opened window will drain, tagged by the
  /// perspective's CLR type name. A zero backlog still records, so the series marks the adoption.
  /// </summary>
  /// <param name="clrTypeName">The perspective model's CLR type name.</param>
  /// <param name="backlog">Rows past the window at adoption time.</param>
  public void RecordRetentionAdopted(string clrTypeName, long backlog) =>
    RetentionAdopted.Add(Math.Max(0, backlog), new KeyValuePair<string, object?>("perspective", clrTypeName));

  /// <summary>Replaces the pending-reclamation reading the gauges report (#2289).</summary>
  /// <param name="reading">The reading; <see cref="PendingReclamation.None"/> reports nothing.</param>
  /// <remarks>
  /// Replaced whole, never merged: a task the latest reading did not measure stops reporting rather than repeating a
  /// stale count, and an instance that did not take the window reports nothing.
  /// </remarks>
  /// <docs>operations/observability/metrics#pending-reclamation</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsPendingTests.cs:AReading_ReplacesThePreviousOne_SoAnUnmeasuredTaskStopsReportingAsync</tests>
  public void UpdatePendingReclamation(PendingReclamation reading) {
    ArgumentNullException.ThrowIfNull(reading);
    Volatile.Write(ref _pending, reading);
  }

  // The latest reading of the streams the seal gate holds (#2365), replaced whole by each one.
  private CutsAwaitingSeal _cutsAwaitingSeal = CutsAwaitingSeal.NotReported;

  /// <summary>
  /// Replaces the reading of the streams due for a cut that the seal gate holds (#2365), for
  /// <c>whizbang.maintenance.eligible_not_yet_deleted</c>; null withdraws it, so an instance without the maintainer duty
  /// reports no series.
  /// </summary>
  /// <param name="reading">The reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsEligibleTests.cs</tests>
  public void UpdateCutsAwaitingSeal(CutsAwaitingSeal? reading) =>
    Volatile.Write(ref _cutsAwaitingSeal, reading ?? CutsAwaitingSeal.NotReported);

  /// <summary>#3164: the reading the cut gauges report, for the integrity health report, which reads it and computes nothing.</summary>
  internal CutsAwaitingSeal CurrentCutsAwaitingSeal => Volatile.Read(ref _cutsAwaitingSeal);

  private IEnumerable<Measurement<long>> _observeCutsAwaitingSeal() {
    foreach (var (task, rows) in Volatile.Read(ref _cutsAwaitingSeal).Tasks) {
      yield return new Measurement<long>(
        rows.Rows, new KeyValuePair<string, object?>("task", task), new KeyValuePair<string, object?>(CAPPED_TAG, rows.Capped));
    }
  }

  private IEnumerable<Measurement<long>> _observeCutsHeldByOrigin() {
    foreach (var (origin, rows) in Volatile.Read(ref _cutsAwaitingSeal).Origins) {
      yield return new Measurement<long>(rows.Rows,
        new KeyValuePair<string, object?>("origin_service_id", origin.ToString()), new KeyValuePair<string, object?>(CAPPED_TAG, rows.Capped));
    }
  }

  private const string CATEGORY_TAG = "category";
  private const string CAPPED_TAG = "capped";

  /// <summary>Records the rows one retention batch removed from a category's table (#2354).</summary>
  /// <param name="category">The table's category.</param>
  /// <param name="expired">Rows removed.</param>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerOperationalRetentionTests.cs:TheCycle_ReportsRowsRemovedAndLeft_AndTheOldestAge_PerCategoryAsync</tests>
  public void RecordOperationalRowsExpired(Whizbang.Core.Workers.OperationalCategory category, long expired) {
    if (expired > 0) {
      OperationalRowsExpired.Add(expired, new KeyValuePair<string, object?>(CATEGORY_TAG, category.ToString()));
    }
  }

  /// <summary>
  /// Replaces the operational retention reading the per-category gauges report (#2354): a category's rows are the sum
  /// over its tables, and its oldest age the oldest table's.
  /// </summary>
  /// <param name="reading">The last batch's results.</param>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerOperationalRetentionTests.cs:TheCycle_ReportsRowsRemovedAndLeft_AndTheOldestAge_PerCategoryAsync</tests>
  public void UpdateOperationalRetention(IReadOnlyList<Whizbang.Core.Workers.OperationalRetentionSweepResult> reading) {
    ArgumentNullException.ThrowIfNull(reading);
    Volatile.Write(ref _operational, reading);
  }

  private IEnumerable<Measurement<long>> _observeOperationalRows() =>
    Volatile.Read(ref _operational)
      .GroupBy(r => r.Category)
      .Select(g => new Measurement<long>(g.Sum(r => r.Remaining), new KeyValuePair<string, object?>(CATEGORY_TAG, g.Key.ToString())));

  private IEnumerable<Measurement<double>> _observeOperationalOldestAge() =>
    Volatile.Read(ref _operational)
      .Where(r => r.OldestAge.HasValue)
      .GroupBy(r => r.Category)
      .Select(g => new Measurement<double>(
        g.Max(r => r.OldestAge!.Value.TotalSeconds), new KeyValuePair<string, object?>(CATEGORY_TAG, g.Key.ToString())));

  private IEnumerable<Measurement<long>> _observePendingRows() {
    foreach (var (task, rows) in Volatile.Read(ref _pending).Tasks) {
      yield return new Measurement<long>(
        rows.Rows, new KeyValuePair<string, object?>("task", task), new KeyValuePair<string, object?>(CAPPED_TAG, rows.Capped));
    }
  }

  private IEnumerable<Measurement<long>> _observeHistoryWalkRemaining() {
    foreach (var (eventType, remaining) in Volatile.Read(ref _pending).HistoryWalkRemaining) {
      yield return new Measurement<long>(remaining, new KeyValuePair<string, object?>("event_type", eventType));
    }
  }

  /// <summary>Counts a stream the end-of-life step disposed of, and its events (#3378).</summary>
  /// <param name="outcome">A <see cref="StreamDispositionOutcome"/>.</param>
  /// <param name="trigger">What made it due.</param>
  /// <param name="events">The events that left the hot store.</param>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsDispositionTests.cs</tests>
  public void RecordStreamDisposed(string outcome, string trigger, long events) {
    var tags = new TagList { { OUTCOME_TAG, outcome }, { TRIGGER_TAG, trigger } };
    StreamsDisposed.Add(1, tags);
    StreamEventsDisposed.Add(events, tags);
  }

  /// <summary>Counts a stream the end-of-life step put off or was refused (#3378).</summary>
  /// <param name="reason">A <see cref="StreamPutOffReason"/>, or the status the store or the truncate answered.</param>
  /// <param name="trigger">What made it due.</param>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsDispositionTests.cs</tests>
  public void RecordStreamPutOff(string reason, string trigger) =>
    StreamsPutOff.Add(1, new TagList { { REASON_TAG, reason }, { TRIGGER_TAG, trigger } });

  /// <summary>
  /// Replaces the reading of the streams that wait for the end-of-life step (#3378); null withdraws it, so an instance
  /// without the maintainer duty, or one whose last count failed, reports no series.
  /// </summary>
  /// <param name="reading">The reading; null withdraws it.</param>
  /// <param name="now">When it was taken, which the oldest stream's age is measured to.</param>
  /// <docs>operations/observability/metrics#stream-end-of-life</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsDispositionTests.cs:TheBacklog_IsOneSeriesWithItsCap_AndItsOldestAge_AndAWithdrawnOneIsNoneAsync</tests>
  public void UpdateStreamDispositionBacklog(StreamDispositionBacklog? reading, DateTimeOffset now) =>
    Volatile.Write(ref _dispositionBacklog, reading is null ? null : new DispositionBacklog(reading, now));

  private sealed record DispositionBacklog(StreamDispositionBacklog Reading, DateTimeOffset TakenAt);

  // The latest count of the streams that wait for the end-of-life step (#3378), replaced whole by each one.
  private DispositionBacklog? _dispositionBacklog;

  private IEnumerable<Measurement<long>> _observeWaitingStreams() {
    if (Volatile.Read(ref _dispositionBacklog) is { Reading.Waiting: var waiting }) {
      yield return new Measurement<long>(waiting.Rows, new KeyValuePair<string, object?>(CAPPED_TAG, waiting.Capped));
    }
  }

  private IEnumerable<Measurement<double>> _observeOldestWaitingStream() {
    if (Volatile.Read(ref _dispositionBacklog) is { Reading: { OldestDueAt: { } due, Waiting: var waiting }, TakenAt: var takenAt }) {
      yield return new Measurement<double>((takenAt - due).TotalSeconds, new KeyValuePair<string, object?>(CAPPED_TAG, waiting.Capped));
    }
  }

  /// <summary>Counts one maintenance pass by what started it and how the idle gate admitted it (#2752).</summary>
  /// <param name="trigger">What started the pass.</param>
  /// <param name="admission">How the idle gate let it through.</param>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceRunContextTests.cs:EachPass_IsCounted_TaggedByTriggerAndAdmissionAsync</tests>
  public void RecordPass(Whizbang.Core.Workers.MaintenanceRunTrigger trigger, Whizbang.Core.Workers.MaintenanceRunAdmission admission) =>
    Passes.Add(1, _passTags(trigger, admission));

  private static TagList _passTags(Whizbang.Core.Workers.MaintenanceRunTrigger trigger, Whizbang.Core.Workers.MaintenanceRunAdmission admission) =>
    new() { { TRIGGER_TAG, trigger.ToString() }, { ADMISSION_TAG, admission.ToString() } };

  /// <summary>Round 11 (#3068): counts a failed cycle of a task or step, and the run of failures it is in.</summary>
  /// <param name="taskName">The task's or step's name.</param>
  /// <param name="inARow">The cycles in a row it has failed, this one included.</param>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepFailingCycleAfterCycle_IsCountedEachCycle_AndReportedOnceAtTheConfiguredRunAsync</tests>
  public void RecordTaskFailed(string taskName, int inARow) {
    TaskFailures.Add(1, new KeyValuePair<string, object?>("task", taskName));
    _failedInARow[taskName] = inARow;
  }

  /// <summary>Round 11 (#3068): a task or step that had failed ran again, so its run of failures reads zero.</summary>
  /// <param name="taskName">The task's or step's name.</param>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/MaintenanceWorkerTaskIsolationTests.cs:AStepThatRecovers_ReportsItsRecovery_AndAFreshRunCountsFromOneAsync</tests>
  public void RecordTaskRan(string taskName) => _failedInARow[taskName] = 0;

  /// <summary>Records one task's cycle outcome. Duration always records; rows only when &gt; 0.</summary>
  /// <param name="taskName">The maintenance task name (e.g. <c>reap_expired_perspective_rows</c>).</param>
  /// <param name="rowsAffected">Rows the task affected this cycle.</param>
  /// <param name="durationMs">The task's wall time this cycle, in milliseconds.</param>
  public void Record(string taskName, long rowsAffected, double durationMs) {
    var tag = new KeyValuePair<string, object?>("task", taskName);
    TaskDuration.Record(durationMs, tag);
    if (rowsAffected > 0) {
      RowsAffected.Add(rowsAffected, tag);
    }
  }
}
