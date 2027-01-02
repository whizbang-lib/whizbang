// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for the dispatcher: Send, Publish, LocalInvoke, cascade, perspective sync.
/// Meter name: Whizbang.Dispatcher
/// </summary>
/// <docs>operations/observability/metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/DispatcherMetricsTests.cs</tests>
public sealed class DispatcherMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.Dispatcher";

  /// <summary>The tag that says which perspective wait a timeout on <see cref="PerspectiveSyncTimeouts"/> belongs to.</summary>
  internal const string WAIT_TAG = "wait";

  /// <summary>An <c>[AwaitPerspectiveSync]</c> wait, before a receptor runs.</summary>
  internal const string WAIT_BEFORE_RECEPTOR = "before_receptor";

  /// <summary>A <c>WaitForPerspectives</c> wait, after a dispatch.</summary>
  internal const string WAIT_AFTER_DISPATCH = "after_dispatch";
#pragma warning restore CA1707

  // Dispatch timing (end-to-end per dispatch pattern)

  /// <summary>SendAsync duration: envelope creation, receptor, cascade, and lifecycle.</summary>
  public Histogram<double> SendDuration { get; }

  /// <summary>PublishAsync duration: local handlers, outbox queue, and flush.</summary>
  public Histogram<double> PublishDuration { get; }

  /// <summary>LocalInvokeAsync duration: receptor invocation only.</summary>
  public Histogram<double> LocalInvokeDuration { get; }

  /// <summary>LocalInvokeAndSyncAsync duration: invoke plus perspective wait.</summary>
  public Histogram<double> LocalInvokeAndSyncDuration { get; }

  /// <summary>CascadeMessageAsync duration: extraction, routing, outbox/local.</summary>
  public Histogram<double> CascadeDuration { get; }

  /// <summary>SendManyAsync batch dispatch total duration.</summary>
  public Histogram<double> SendManyDuration { get; }

  // Sub-operation timing

  /// <summary>
  /// Time in the receptor the dispatcher runs for a send or a local invoke, recorded when it returns and tagged
  /// <c>message_type</c>. A receptor fired at a lifecycle stage is timed on <see cref="LifecycleMetrics.ReceptorDuration"/>
  /// instead; the two paths do not overlap.
  /// </summary>
  /// <docs>operations/observability/metrics#which-meter-times-a-receptor</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherObservabilityTests.cs:ReceptorInvoked_ItsTimeIsRecordedOnce_TaggedByMessageTypeAsync</tests>
  public Histogram<double> ReceptorDuration { get; }

  /// <summary>
  /// The wait a receptor's <c>[AwaitPerspectiveSync]</c> asks for before it runs, once per perspective waited for,
  /// tagged <c>perspective</c> and <c>outcome</c>.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherCoverageSweepSyncRpcTests.cs:LocalInvokeAsync_SyncAttributeSynced_RecordsTheWait_AndNoTimeoutAsync</tests>
  public Histogram<double> PerspectiveSyncDuration { get; }

  /// <summary>The wait for every perspective to process what a dispatch emitted (<c>WaitForPerspectives</c>); untagged.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherOptionsAndRoutingTests.cs:LocalInvokeAsync_WithWaitForPerspectives_RecordsTheWait_AndCountsATimeoutAsync</tests>
  public Histogram<double> PerspectiveWaitDuration { get; }

  /// <summary>Time serializing one message's envelope for its outbox row; untagged.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherCoverageSweepOutboxTests.cs:PublishAsync_ToTheOutbox_CountsTheSerializedMessage_AndTimesItsSerializationAsync</tests>
  public Histogram<double> SerializationDuration { get; }

  /// <summary>
  /// How long a receptor handling held its outbox writes before releasing them (#2782), tagged by receptor and handled
  /// message type: a handling's writes are written only when its receptor returns.
  /// </summary>
  /// <docs>operations/observability/metrics#held-writes</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeldWritesWarningTests.cs:InvokeAsync_HoldReleased_RecordsTheHoldAndCountsALongOneAsync</tests>
  public Histogram<double> HeldWritesDuration { get; }

  // Throughput counters

  /// <summary>Re-emission cascade signature (#587): events published that this service also consumes, tagged by type.</summary>
  public PassiveCounter<long> ReEmissions { get; }

  /// <summary>Total messages dispatched.</summary>
  public PassiveCounter<long> MessagesDispatched { get; }

  /// <summary>Events cascaded from receptor results.</summary>
  public PassiveCounter<long> EventsCascaded { get; }

  /// <summary>Messages serialized for the outbox, one per outbox row built; untagged.</summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherCoverageSweepOutboxTests.cs:PublishAsync_ToTheOutbox_CountsTheSerializedMessage_AndTimesItsSerializationAsync</tests>
  public PassiveCounter<long> MessagesSerialized { get; }

  /// <summary>
  /// Perspective waits that ran out, tagged <c>wait</c>: <c>before_receptor</c> (an <c>[AwaitPerspectiveSync]</c> wait)
  /// or <c>after_dispatch</c> (a <c>WaitForPerspectives</c> wait).
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherCoverageSweepSyncRpcTests.cs:LocalInvokeAsync_SyncAttributeTimedOut_CountsTheTimeoutAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherOptionsAndRoutingTests.cs:LocalInvokeAsync_WithWaitForPerspectives_RecordsTheWait_AndCountsATimeoutAsync</tests>
  public PassiveCounter<long> PerspectiveSyncTimeouts { get; }

  /// <summary>Dispatch-level errors.</summary>
  public PassiveCounter<long> Errors { get; }

  /// <summary>
  /// Receptor handlings that held their outbox writes past the warning threshold (#2782), tagged by receptor and handled
  /// message type; each one also logged a warning. Alert on its rate.
  /// </summary>
  /// <docs>operations/observability/metrics#held-writes</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/HeldWritesWarningTests.cs:InvokeAsync_HoldReleased_RecordsTheHoldAndCountsALongOneAsync</tests>
  public PassiveCounter<long> LongHeldWrites { get; }

  /// <summary>
  /// PublishOnceAsync calls that won the claim and proceeded to PublishAsync.
  /// Pairs with <see cref="PublishOnceClaimsLost"/>; <c>lost / (won + lost)</c>
  /// is the observed race rate for the gated emission.
  /// </summary>
  public PassiveCounter<long> PublishOnceClaimsWon { get; }

  /// <summary>
  /// PublishOnceAsync calls that lost the claim and intentionally no-opped.
  /// A persistently nonzero value indicates concurrent emitters competing for
  /// the same claim key — expected for saga completion under N concurrent
  /// terminal handlers; investigate if the rate suddenly spikes.
  /// </summary>
  public PassiveCounter<long> PublishOnceClaimsLost { get; }

  /// <summary>
  /// Outbox writes made after the handling that held them had released its writes (#2944): writes from work a receptor
  /// started that outlived it (a <c>Task.Run</c>, a timer, a singleton built in the body). Each is written through, to
  /// the unit of work still open around the handling or to the outbox; tagged by <c>holder</c>, the receptor and the
  /// message it handled. A steady count names a receptor whose long work should be one handling per item.
  /// </summary>
  public PassiveCounter<long> WritesAfterRelease { get; }

  // Batch metrics

  /// <summary>
  /// Messages extracted from one receptor result and cascaded, for a receptor the dispatcher ran and for one a worker
  /// ran; a result that holds no message records nothing. Untagged.
  /// </summary>
  /// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
  /// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/Dispatcher/DispatcherObservabilityTests.cs:ResultWithTwoEvents_RecordsACascadeOfTwoAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DispatcherEventCascaderTests.cs:CascadeFromResultAsync_RecordsTheNumberOfMessagesItCascadedAsync</tests>
  public Histogram<int> CascadeEventCount { get; }

  /// <summary>Messages per SendMany call.</summary>
  public Histogram<int> SendManyBatchSize { get; }

  /// <summary>Initializes a new instance of the <see cref="DispatcherMetrics"/> class.</summary>
  /// <param name="whizbangMetrics">The shared metrics factory providing the meter.</param>
  public DispatcherMetrics(WhizbangMetrics whizbangMetrics) {
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    SendDuration = meter.CreateHistogram<double>("whizbang.dispatcher.send.duration", "ms", "SendAsync: envelope creation → receptor → cascade → lifecycle");
    PublishDuration = meter.CreateHistogram<double>("whizbang.dispatcher.publish.duration", "ms", "PublishAsync: local handlers → outbox queue → flush");
    LocalInvokeDuration = meter.CreateHistogram<double>("whizbang.dispatcher.local_invoke.duration", "ms", "LocalInvokeAsync: receptor invocation only");
    LocalInvokeAndSyncDuration = meter.CreateHistogram<double>("whizbang.dispatcher.local_invoke_and_sync.duration", "ms", "LocalInvokeAndSyncAsync: invoke + perspective wait");
    CascadeDuration = meter.CreateHistogram<double>("whizbang.dispatcher.cascade.duration", "ms", "CascadeMessageAsync: extraction → routing → outbox/local");
    SendManyDuration = meter.CreateHistogram<double>("whizbang.dispatcher.send_many.duration", "ms", "SendManyAsync: batch dispatch total");

    ReceptorDuration = meter.CreateHistogram<double>("whizbang.dispatcher.receptor.duration", "ms", "Time in the receptor the dispatcher runs for a send or a local invoke");
    PerspectiveSyncDuration = meter.CreateHistogram<double>("whizbang.dispatcher.perspective_sync.duration", "ms", "The wait an [AwaitPerspectiveSync] receptor asks for before it runs");
    PerspectiveWaitDuration = meter.CreateHistogram<double>("whizbang.dispatcher.perspective_wait.duration", "ms", "The wait for every perspective after a dispatch (WaitForPerspectives)");
    SerializationDuration = meter.CreateHistogram<double>("whizbang.dispatcher.serialization.duration", "ms", "Serializing one message's envelope for its outbox row");
    HeldWritesDuration = meter.CreateHistogram<double>("whizbang.dispatcher.held_writes.duration", "ms", "How long a receptor handling held its outbox writes before releasing them");

    MessagesDispatched = meter.CreatePassiveCounter<long>("whizbang.dispatcher.messages_dispatched", description: "Total messages dispatched");
    EventsCascaded = meter.CreatePassiveCounter<long>("whizbang.dispatcher.events_cascaded", description: "Events cascaded from receptor results");
    MessagesSerialized = meter.CreatePassiveCounter<long>("whizbang.dispatcher.messages_serialized", description: "Messages serialized for outbox");
    PerspectiveSyncTimeouts = meter.CreatePassiveCounter<long>("whizbang.dispatcher.perspective_sync_timeouts", description: "Perspective sync wait timeouts");
    Errors = meter.CreatePassiveCounter<long>("whizbang.dispatcher.errors", description: "Dispatch-level errors");
    LongHeldWrites = meter.CreatePassiveCounter<long>("whizbang.dispatcher.held_writes.long_holds", description: "Receptor handlings that held their outbox writes past the warning threshold");
    PublishOnceClaimsWon = meter.CreatePassiveCounter<long>("whizbang.dispatcher.publish_once.claims_won", description: "PublishOnceAsync calls that won the claim and emitted the event");
    PublishOnceClaimsLost = meter.CreatePassiveCounter<long>("whizbang.dispatcher.publish_once.claims_lost", description: "PublishOnceAsync calls that lost the claim and intentionally no-opped");
    ReEmissions = meter.CreatePassiveCounter<long>(
      "whizbang.dispatcher.re_emissions",
      description: "Events published that this service also consumes — the re-emission cascade signature (#587)");

    WritesAfterRelease = meter.CreatePassiveCounter<long>(
      "whizbang.dispatcher.writes_after_release",
      description: "Outbox writes made after the receptor handling that held them had released its writes; written through (#2944)");

    CascadeEventCount = meter.CreateHistogram<int>("whizbang.dispatcher.cascade.event_count", description: "Messages extracted from one receptor result and cascaded");
    SendManyBatchSize = meter.CreateHistogram<int>("whizbang.dispatcher.send_many.batch_size", description: "Messages per SendMany call");

    // Issue #711: a closed tag domain exists at zero from construction (see PassiveCounter).
    PerspectiveSyncTimeouts.Touch(WAIT_TAG, [WAIT_BEFORE_RECEPTOR, WAIT_AFTER_DISPATCH]);
  }
}
