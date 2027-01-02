// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for all 20 lifecycle stages, tag hooks, and receptor invocation.
/// Meter name: Whizbang.Lifecycle
/// </summary>
/// <docs>operations/observability/metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/LifecycleMetricsTests.cs</tests>
public sealed class LifecycleMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.Lifecycle";
#pragma warning restore CA1707


  // Stage timing

  /// <summary>Time executing all receptors for a stage.</summary>
  public Histogram<double> StageDuration { get; }

  /// <summary>
  /// Time in the receptors a lifecycle stage fires for one message, tagged <c>stage</c>, <c>message_type</c>. The
  /// receptor the dispatcher itself runs for a send or a local invoke is timed on
  /// <see cref="DispatcherMetrics.ReceptorDuration"/> instead; the two paths do not overlap.
  /// </summary>
  /// <docs>operations/observability/metrics#which-meter-times-a-receptor</docs>
  public Histogram<double> ReceptorDuration { get; }

  // Stage counters

  /// <summary>Total invocations per lifecycle stage.</summary>
  public PassiveCounter<long> StageInvocations { get; }

  /// <summary>Individual receptor invocations.</summary>
  public PassiveCounter<long> ReceptorInvocations { get; }

  /// <summary>Receptor failures per stage.</summary>
  public PassiveCounter<long> ReceptorErrors { get; }

  // Tag hook timing: recorded by the tag processor for every caller, the dispatcher's pass after a receptor included

  /// <summary>Time in one tag hook, recorded whether it returned or threw. Tagged <c>hook_type</c>, <c>stage</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:HookThatRuns_IsCountedAndTimed_TaggedByHookTypeAndStageAsync</tests>
  public Histogram<double> TagHookDuration { get; }

  /// <summary>
  /// One pass over a tagged message, every tag and every hook; a message with no tag records nothing. Tagged
  /// <c>stage</c>, <c>message_type</c>. This is the one measurement of tag processing: the dispatcher has none of its own.
  /// </summary>
  /// <docs>operations/observability/metrics#which-meter-times-a-receptor</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:TaggedMessage_ItsWholePassIsTimedOnce_TaggedByStageAndMessageTypeAsync</tests>
  public Histogram<double> TagProcessingDuration { get; }

  // Tag hook counters

  /// <summary>Tag hooks invoked, including one that then threw. Tagged <c>hook_type</c>, <c>stage</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:HookThatRuns_IsCountedAndTimed_TaggedByHookTypeAndStageAsync</tests>
  public PassiveCounter<long> TagHookInvocations { get; }

  /// <summary>Tag hooks that threw. Tagged <c>hook_type</c>, <c>stage</c>, <c>error_type</c>.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Tags/MessageTagProcessorMetricsTests.cs:HookThatThrows_IsCountedAsAnError_TimedAndRethrownAsync</tests>
  public PassiveCounter<long> TagHookErrors { get; }

  /// <summary>Initializes a new instance of the <see cref="LifecycleMetrics"/> class.</summary>
  /// <param name="whizbangMetrics">The shared metrics factory providing the meter.</param>
  public LifecycleMetrics(WhizbangMetrics whizbangMetrics) {
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    StageDuration = meter.CreateHistogram<double>("whizbang.lifecycle.stage.duration", "ms", "Time executing all receptors for a stage");
    ReceptorDuration = meter.CreateHistogram<double>("whizbang.lifecycle.receptor.duration", "ms", "Individual receptor invocation time");

    StageInvocations = meter.CreatePassiveCounter<long>("whizbang.lifecycle.stage.invocations", description: "Total invocations per lifecycle stage");
    ReceptorInvocations = meter.CreatePassiveCounter<long>("whizbang.lifecycle.receptor.invocations", description: "Individual receptor invocations");
    ReceptorErrors = meter.CreatePassiveCounter<long>("whizbang.lifecycle.receptor.errors", description: "Receptor failures per stage");

    TagHookDuration = meter.CreateHistogram<double>("whizbang.lifecycle.tag_hook.duration", "ms", "Per-hook execution time");
    TagProcessingDuration = meter.CreateHistogram<double>("whizbang.lifecycle.tag_processing.duration", "ms", "Total tag processing time (all hooks)");

    TagHookInvocations = meter.CreatePassiveCounter<long>("whizbang.lifecycle.tag_hook.invocations", description: "Hook invocations");
    TagHookErrors = meter.CreatePassiveCounter<long>("whizbang.lifecycle.tag_hook.errors", description: "Hook failures");

    // Issue #711: closed tag domains exist at zero from construction (see PassiveCounter).
    var stages = Enum.GetNames<Whizbang.Core.Messaging.LifecycleStage>();
    StageInvocations.Touch("stage", stages);
    ReceptorInvocations.Touch("stage", stages);
    ReceptorErrors.Touch("stage", stages);
  }
}
