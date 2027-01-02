// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Whizbang.Core.Observability;

namespace Whizbang.Sagas.Observability;

/// <summary>
/// Saga-level metrics tagged with <c>saga_name</c>. Adopters get the
/// industry-standard observability surface (initiated, completed,
/// failed, duration, items-per-saga, hook outcomes) out of the box
/// without each consumer wiring its own counters.
/// </summary>
/// <remarks>
/// <para>
/// Meter name: <c>Whizbang.Sagas</c>. Add to OpenTelemetry exporters
/// alongside <c>Whizbang.Dispatcher</c>.
/// </para>
/// </remarks>
public sealed class SagaMetrics {
#pragma warning disable CA1707
  /// <summary>OpenTelemetry meter name.</summary>
  public const string METER_NAME = "Whizbang.Sagas";
#pragma warning restore CA1707

  /// <summary>Runs started (an initiation or a start over), counted once the initiation event is published. Tagged <c>saga_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:Initiate_CountsTheRun_TaggedBySagaNameAsync</tests>
  public PassiveCounter<long> SagasInitiated { get; }

  /// <summary>
  /// Runs that ended Completed or CompletedWithFailures, counted by the completion that won the run's finality claim.
  /// Tagged <c>saga_name</c>, <c>final_status</c>.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:Completion_ThatWinsTheRun_IsCountedOnce_TaggedByItsFinalStatusAsync</tests>
  public PassiveCounter<long> SagasCompleted { get; }

  /// <summary>Runs that ended Failed (a fail fast), counted by the completion that won the finality claim. Tagged <c>saga_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:FailFast_ThatWinsTheRun_IsCountedAsFailed_NotAsCompletedAsync</tests>
  public PassiveCounter<long> SagasFailed { get; }

  /// <summary>
  /// Seconds from a run's initiation to its ending, recorded once as its books close, for every ending; not recorded
  /// when the initiation time is unknown. Tagged <c>saga_name</c>, <c>final_status</c>.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:ClosingTheBooks_RecordsTheRunsDurationAndItemCountsAsync</tests>
  public Histogram<double> SagaDurationSeconds { get; }

  /// <summary>Items completed in a run, recorded once as its books close. Tagged <c>saga_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:ClosingTheBooks_RecordsTheRunsDurationAndItemCountsAsync</tests>
  public Histogram<int> ItemsCompletedPerSaga { get; }

  /// <summary>Items failed in a run, recorded once as its books close. Tagged <c>saga_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:ClosingTheBooks_RecordsTheRunsDurationAndItemCountsAsync</tests>
  public Histogram<int> ItemsFailedPerSaga { get; }

  /// <summary>Hooks whose work ran to the end; a hook skipped as already finished is not counted. Tagged <c>saga_name</c>, <c>hook_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:Hook_ThatRuns_IsCountedAsCompleted_TaggedBySagaAndHookAsync</tests>
  public PassiveCounter<long> HooksCompleted { get; }

  /// <summary>Hooks whose work threw. Tagged <c>saga_name</c>, <c>hook_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:Hook_ThatThrows_IsCountedAsFailed_AndStillThrowsAsync</tests>
  public PassiveCounter<long> HooksFailed { get; }

  /// <summary>Items reset (<c>ResetItemAsync</c>), counted once the reset event is published. Tagged <c>saga_name</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaMetricsRecordingTests.cs:ResetItem_IsCounted_TaggedBySagaNameAsync</tests>
  public PassiveCounter<long> ItemsReset { get; }

  /// <summary>
  /// Items that reported (started, completed or failed) after their run was final, and were refused. Tagged
  /// <c>saga_name</c>.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#canceling-a-run</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaCancelTests.cs:LateItem_AfterCancel_IsCountedAndLoggedAsync</tests>
  public PassiveCounter<long> ItemsAfterFinal { get; }

  /// <summary>
  /// Runs abandoned because their declared abandon timeframe elapsed with no outcome. Tagged <c>saga_name</c>. A
  /// timeframe declared too short shows here as a saga whose runs are abandoned that would have finished.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync</tests>
  public PassiveCounter<long> RunsAbandoned { get; }

  /// <summary>Initializes a new instance using the shared <see cref="WhizbangMetrics"/> factory.</summary>
  public SagaMetrics(WhizbangMetrics whizbangMetrics) {
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    SagasInitiated = meter.CreatePassiveCounter<long>("whizbang.sagas.initiated", description: "Sagas initiated");
    SagasCompleted = meter.CreatePassiveCounter<long>("whizbang.sagas.completed", description: "Sagas reached a terminal completed state");
    SagasFailed = meter.CreatePassiveCounter<long>("whizbang.sagas.failed", description: "Sagas that fail-fasted");
    SagaDurationSeconds = meter.CreateHistogram<double>("whizbang.sagas.duration", "s", "End-to-end saga duration in seconds");
    ItemsCompletedPerSaga = meter.CreateHistogram<int>("whizbang.sagas.items_completed", description: "Items completed per saga");
    ItemsFailedPerSaga = meter.CreateHistogram<int>("whizbang.sagas.items_failed", description: "Items failed per saga");
    HooksCompleted = meter.CreatePassiveCounter<long>("whizbang.sagas.hooks_completed", description: "Saga hooks that succeeded");
    HooksFailed = meter.CreatePassiveCounter<long>("whizbang.sagas.hooks_failed", description: "Saga hooks that failed");
    ItemsReset = meter.CreatePassiveCounter<long>("whizbang.sagas.items_reset", description: "Saga items reset via SagaResetEvent");
    ItemsAfterFinal = meter.CreatePassiveCounter<long>("whizbang.sagas.items_after_final", description: "Saga items that reported after their run was final, and were refused");
    RunsAbandoned = meter.CreatePassiveCounter<long>("whizbang.sagas.runs_abandoned", description: "Saga runs abandoned because their declared abandon timeframe elapsed with no outcome");
  }
}
