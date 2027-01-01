// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Configuration options for Azure Service Bus transport.
/// </summary>
/// <docs>messaging/transports/azure-service-bus</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceCollectionExtensionsTests.cs</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:EnableSessions_DefaultsToTrueAsync</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:PublishMaxConcurrency_DefaultsTo200Async</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceCollectionExtensionsTests.cs:AddAzureServiceBusTransport_OptionsCallback_ReceivesFreshDefaultsAsync</tests>
public class AzureServiceBusOptions {
  /// <summary>
  /// If true, automatically create topics and subscriptions when subscribing.
  /// Requires IServiceBusAdminClient to be registered (auto-registered when true).
  /// Default: true (auto-provision infrastructure)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#auto-provisioning</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_AutoProvisionDisabled_DoesNotTouchAdminPlaneAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusProvisioningPathTests.cs:SubscribeAsync_RoutingPatternsWithAutoProvisionDisabled_SkipsFilterAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceCollectionExtensionsTests.cs:AddAzureServiceBusTransport_AutoProvisionDisabled_DoesNotRegisterAdminClientAsync</tests>
  public bool AutoProvisionInfrastructure { get; set; } = true;

  /// <summary>
  /// Maximum time a single SendMessageAsync may take before the transport reports a
  /// TimeoutException. Guards against the Azure Service Bus emulator's occasional
  /// first-send hang (a plain CancellationToken also hangs there). Default 30 seconds.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusErrorHandlingTests.cs</tests>
  public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// How many messages can be processed at the same time by a single consumer instance.
  /// This controls throughput — higher values process more messages in parallel but use more resources.
  /// Only applies when <see cref="EnableSessions"/> is false (non-session mode).
  /// When sessions are enabled, use <see cref="MaxConcurrentSessions"/> instead.
  /// <para>
  /// <b>Example:</b> With <c>MaxConcurrentCalls = 10</c>, if 50 messages arrive at once,
  /// 10 are processed in parallel and the remaining 40 wait in the subscription until a slot opens.
  /// </para>
  /// <para>
  /// <b>Not to be confused with:</b>
  /// <list type="bullet">
  ///   <item><see cref="MaxDeliveryAttempts"/> — how many times a <em>single failing message</em> is retried before dead-lettering</item>
  ///   <item><see cref="MaxConcurrentSessions"/> — how many <em>sessions/streams</em> are processed in parallel (session mode only)</item>
  /// </list>
  /// </para>
  /// Default: 200. The transport consumer uses batch receive (SubscribeBatchAsync) so higher
  /// values are safe and improve throughput by filling the batch collector faster.
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#concurrency</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceCollectionExtensionsTests.cs:AddAzureServiceBusTransport_OptionsCallback_ReceivesFreshDefaultsAsync</tests>
  public int MaxConcurrentCalls { get; set; } = 200;

  /// <summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:PublishMaxConcurrency_DefaultsTo200Async</tests>
  /// How many stream groups are sent to Azure Service Bus in parallel during a batch publish.
  /// Azure Service Bus requires all messages in a single <c>ServiceBusMessageBatch</c> to share
  /// the same <c>SessionId</c>, so <see cref="ITransport.BulkPublishAsync"/> groups outgoing
  /// messages by <c>StreamId</c> and sends one batch per group. This option controls how many
  /// of those per-stream batches are flight-sent concurrently.
  /// <para>
  /// <b>Example:</b> With <c>PublishMaxConcurrency = 200</c> and a fan-out burst of 7,894 messages
  /// across 7,894 unique StreamIds, 200 batches are sent in parallel. At ~250 ms per batch
  /// round-trip, the burst drains in ~10 seconds (40 sequential cycles × 250 ms). A value of 8
  /// would drain the same burst in ~4 minutes (987 cycles × 250 ms).
  /// </para>
  /// <para>
  /// <b>Tuning guidance:</b>
  /// <list type="bullet">
  ///   <item><b>Fan-out workloads</b> (many unique StreamIds, one or few messages each): 200–500. Each stream is a separate batch round-trip, so parallelism directly multiplies throughput <em>up to the broker's ingest rate</em>.</item>
  ///   <item><b>Bulk imports</b> (few streams, many messages each): 50–100 is sufficient. Batches fill up within a stream, so the batch size + <see cref="MaxDeliveryAttempts"/> do most of the work.</item>
  ///   <item><b>ASB Standard tier:</b> the broker itself is typically the bottleneck before client parallelism saturates. Measured ceiling on fan-out under Standard is ~50–60 events/s sustained regardless of client MaxDOP; extra concurrency above ~16–32 produces <c>ServiceCommunicationProblem</c> / <c>SessionLockLost</c> retries rather than more throughput. A value of 200 is still safe (namespace caps connections at 1,000 across producers+consumers) but won't buy additional throughput beyond the TU limit. Consider 32–64 if retry churn is visible in your logs.</item>
  ///   <item><b>ASB Premium tier:</b> much higher throughput units and connection caps; 200–500 is where the value of this option materializes.</item>
  /// </list>
  /// </para>
  /// <para>
  /// <b>Not to be confused with:</b>
  /// <list type="bullet">
  ///   <item><see cref="MaxConcurrentCalls"/> — consumer parallelism in non-session mode (receive-side)</item>
  ///   <item><see cref="MaxConcurrentSessions"/> — consumer parallelism in session mode (receive-side)</item>
  /// </list>
  /// </para>
  /// <para>
  /// <b>Future work:</b> auto-tuning (adaptive sizing based on observed latency / broker
  /// backpressure, Little's Law sizing) is not yet supported. .NET has no built-in
  /// "auto-tune parallelism for I/O" API — <see cref="System.Threading.Tasks.ParallelOptions.MaxDegreeOfParallelism"/>
  /// = -1 defaults to <see cref="System.Environment.ProcessorCount"/> which is a CPU-bound
  /// heuristic unsuitable for AMQP sends. See the Whizbang plans/ directory for the design
  /// sketch of an adaptive implementation.
  /// </para>
  /// Default: 200 (matches <see cref="MaxConcurrentSessions"/> for producer/consumer parity)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#publish-concurrency</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/ServiceCollectionExtensionsTests.cs:AddAzureServiceBusTransport_OptionsCallback_ReceivesFreshDefaultsAsync</tests>
  public int PublishMaxConcurrency { get; set; } = 200;

  /// <summary>
  /// How long the client automatically renews the lock on a message while it is being processed.
  /// If processing takes longer than this duration, the lock expires and the broker may redeliver
  /// the message to another consumer (causing a duplicate).
  /// <para>
  /// <b>Example:</b> With <c>MaxAutoLockRenewalDuration = 5 minutes</c> and a message that takes
  /// 3 minutes to process, the lock is renewed automatically and processing completes normally.
  /// But if processing takes 7 minutes, the lock expires at 5 minutes, the broker considers
  /// the message abandoned, and redelivers it — resulting in duplicate processing.
  /// </para>
  /// <para>
  /// <b>Rule of thumb:</b> Set this to at least 2x your longest expected message processing time.
  /// </para>
  /// Default: 5 minutes
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#lock-renewal</docs>
  public TimeSpan MaxAutoLockRenewalDuration { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// The broker-side lock duration provisioned onto subscriptions this transport creates —
  /// and reconciled (raise-only) onto existing subscriptions on the ensure path.
  /// Default: <b>5 minutes</b>, the ASB maximum.
  /// </summary>
  /// <remarks>
  /// <para>
  /// ASB's own default of 1 minute proved a hair-trigger on a live fleet: with many concurrent
  /// sessions, lock renewals arriving seconds late killed session locks ~90 seconds after
  /// accept, completions failed, and messages redelivered until they dead-lettered — the
  /// receive side froze while tens of thousands of messages queued. Every renewal margin
  /// scales with the lock duration, so the widest lock is the turnkey-safe default.
  /// </para>
  /// <para>
  /// The reconcile only ever RAISES an existing subscription's value, so a deliberate
  /// broker-side override above this setting is never churned by deploys.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#lock-renewal</docs>
  public TimeSpan SubscriptionLockDuration { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// How many times a single failing message is redelivered before being moved to the dead-letter queue.
  /// Each time a message handler throws an exception, the broker increments the delivery count
  /// and redelivers the message. Once this limit is reached, the message is dead-lettered instead.
  /// This value is set on the Azure Service Bus subscription at creation time.
  /// <para>
  /// <b>Example:</b> With <c>MaxDeliveryAttempts = 10</c>, a message that always fails is retried
  /// 10 times total (1 initial delivery + 9 retries). On the 10th failure, it moves to the
  /// dead-letter sub-queue where it can be inspected or reprocessed manually.
  /// </para>
  /// <para>
  /// <b>Not to be confused with:</b>
  /// <list type="bullet">
  ///   <item><see cref="MaxConcurrentCalls"/> — how many <em>different messages</em> are processed in parallel (throughput)</item>
  ///   <item><see cref="InitialRetryAttempts"/> — how many times the <em>transport connection</em> is retried on startup (not per-message)</item>
  /// </list>
  /// </para>
  /// Default: 10
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#dead-lettering</docs>
  public int MaxDeliveryAttempts { get; set; } = 10;

  /// <summary>
  /// Default subscription name to use when none is specified in the destination routing key.
  /// Default: "default"
  /// </summary>
  public string DefaultSubscriptionName { get; set; } = "default";

  #region Session / FIFO Ordering

  /// <summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:EnableSessions_DefaultsToTrueAsync</tests>
  /// When true, subscriptions are created with RequiresSession = true and messages with
  /// a StreamId will have their SessionId set for FIFO ordering within a stream.
  /// Existing subscriptions without sessions are auto-migrated (delete + recreate).
  /// Default: true (FIFO ordering works out of the box)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#sessions</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:SubscribeAsync_WithEnableSessions_CreatesSessionProcessorAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:SubscribeAsync_WithoutEnableSessions_CreatesStandardProcessorAsync</tests>
  public bool EnableSessions { get; set; } = true;

  /// <summary>
  /// How many sessions (streams) can be processed at the same time by a single consumer instance.
  /// Each session maintains strict FIFO ordering internally — messages within one session are
  /// always processed one at a time, in order. This setting controls how many <em>different</em>
  /// sessions are handled in parallel. Only applies when <see cref="EnableSessions"/> is true.
  /// <para>
  /// <b>With adaptive acceptors (the default), this value is the CEILING, not a standing pool.</b>
  /// When <see cref="EnableAdaptiveAcceptors"/> is true the processor starts at
  /// <see cref="AcceptorFloor"/> acceptor slots and grows toward this ceiling only under observed
  /// session pressure, decaying back when demand subsides — so the idle accept churn of the
  /// receive machinery follows the floor, not this number. Disable adaptive acceptors to make
  /// this a fixed standing concurrency again.
  /// </para>
  /// <para>
  /// <b>Example:</b> With <c>MaxConcurrentSessions = 200</c> and 2,000 active streams, 200 sessions
  /// are processed in parallel. Each session processes its messages one at a time in order.
  /// The remaining 1,800 sessions wait until a slot opens.
  /// </para>
  /// <para>
  /// <b>Fan-out workloads (one event per stream × many streams):</b> session processors open a
  /// connection and lock per session. When each session has only one or two messages, session-open
  /// overhead dominates. A high session cap lets many streams be served in parallel so the overhead
  /// amortizes across more throughput. 200 matches <see cref="MaxConcurrentCalls"/> for parity.
  /// </para>
  /// <para>
  /// <b>Memory:</b> each session holds up to <see cref="PrefetchCount"/> buffered messages. Default
  /// pairing is tuned for fan-out — high concurrency (200), modest prefetch (50) — bounds in-flight
  /// buffer to ~10,000 messages per consumer while keeping per-session-open overhead low.
  /// </para>
  /// <para>
  /// <b>Not to be confused with:</b>
  /// <list type="bullet">
  ///   <item><see cref="MaxConcurrentCalls"/> — parallel message processing in non-session mode (ignored when sessions are enabled)</item>
  ///   <item><see cref="MaxDeliveryAttempts"/> — how many times a <em>single failing message</em> is retried (per-message, not per-session)</item>
  /// </list>
  /// </para>
  /// Default: 200
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#sessions</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:MaxConcurrentSessions_DefaultsTo200Async</tests>
  public int MaxConcurrentSessions { get; set; } = 200;

  /// <summary>
  /// Maximum time a session processor will wait for a new message in the currently-held session
  /// before releasing the session and accepting a different one. Only applies when
  /// <see cref="EnableSessions"/> is true.
  /// <para>
  /// <b>Why the default is long:</b> a waiting accept is push-completed by the broker the moment
  /// a message arrives, so a long idle timeout adds <em>no</em> pickup latency — it only removes
  /// empty re-accept churn. Every expiry is a broker operation: each idle concurrency slot costs
  /// <c><see cref="MaxConcurrentSessions"/> / SessionIdleTimeout</c> accept ops/sec per
  /// subscription, per consumer instance, <em>at idle</em>. A short timeout (this option once
  /// defaulted to 1 s) lets a modest fleet saturate an ASB Standard namespace's shared request
  /// quota while completely idle — starving connection keepalives and session-lock renewals so
  /// that live traffic redelivers indefinitely. The receive machinery itself can consume the
  /// entire namespace quota while zero messages flow, and it logs nothing when healthy.
  /// </para>
  /// <para>
  /// The trade-off: during a fan-out burst with more pending sessions than
  /// <see cref="MaxConcurrentSessions"/> slots, an idle-held session delays the excess sessions
  /// by up to this timeout. That cost is bounded and self-clears in waves; the idle-churn cost
  /// is unbounded and takes the whole namespace down. Tune lower only when sustained fan-out
  /// bursts exceed the session concurrency cap AND the namespace has request quota to burn
  /// (Premium tier), and watch the idle ops-rate self-check warning when you do.
  /// </para>
  /// Default: 60 seconds (matches the Azure SDK default; ≈3.3 idle ops/sec per subscription at
  /// the default 200 sessions)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#session-idle-timeout</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:SessionIdleTimeout_DefaultsToSixtySecondsAsync</tests>
  public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

  /// <summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:PrefetchCount_DefaultsTo50Async</tests>
  /// Number of messages the client buffers locally ahead of processing, <b>per session receiver</b>
  /// (session mode) or per processor (non-session mode). Without prefetch (count = 0), every message
  /// requires a synchronous AMQP round-trip — typically the dominant bottleneck at scale.
  /// <para>
  /// <b>Tuning for fan-out (one event per stream × many streams):</b> most sessions carry only one
  /// or two messages. Prefetch beyond 10 adds no throughput but multiplies in-flight memory:
  /// <c>MaxConcurrentSessions × PrefetchCount</c> is the max buffered message count. Prefer high
  /// session concurrency + modest prefetch. Default pairing: 200 × 50 = 10,000 buffered msgs max.
  /// </para>
  /// <para>
  /// <b>Tuning for bulk import (many events per stream):</b> raise to match typical per-stream burst
  /// size (100–200). With few concurrent streams the total buffer stays bounded.
  /// </para>
  /// <para>
  /// <b>Crash-recovery trade-off:</b> prefetched-but-unprocessed messages wait for session-lock
  /// expiry before redelivery if the consumer dies. Keep bounded.
  /// </para>
  /// Default: 50
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#prefetch</docs>
  public int PrefetchCount { get; set; } = 50;

  #endregion

  #region Adaptive Session Acceptors

  /// <summary>
  /// When true (the default), session acceptors scale with observed active-session demand
  /// instead of standing up <see cref="MaxConcurrentSessions"/> acceptors permanently: the
  /// session processor starts at <see cref="AcceptorFloor"/> concurrent sessions, DOUBLES
  /// (capped at <see cref="MaxConcurrentSessions"/> — the ceiling) at once when active sessions
  /// fill the current pool, or when they hold at or above 80% of it for one
  /// <see cref="AcceptorEvaluationInterval"/>, and steps DOWN by a quarter (floored) once
  /// occupancy has stayed below 25% for <see cref="AcceptorShrinkHoldTime"/> and no session is
  /// held, one step per interval. Concurrency changes apply to the RUNNING processor (no
  /// stop/recreate) via the SDK's dynamic concurrency update; a shrink cancels acceptors of the
  /// SDK's choosing, so it waits for held sessions to close rather than cancel one that is
  /// draining its receive link after an idle timeout. Session events only ever grow the pool;
  /// shrinks come from the periodic sweep alone, and a processor that has orphaned more than
  /// <see cref="AcceptorOrphanBudget"/> receivers is recycled at a quiet moment.
  /// <para>
  /// <b>Why:</b> every idle acceptor slot re-issues a broker accept each
  /// <see cref="SessionIdleTimeout"/> — a billable namespace request with zero messages flowing.
  /// A standing army's idle cost scales with the ceiling; an adaptive pool's idle cost trends to
  /// the floor by construction, so fleets stop spending a namespace's shared request quota on
  /// receive machinery that is doing nothing.
  /// </para>
  /// <para>
  /// Only applies when <see cref="EnableSessions"/> is true. When false, the processor is
  /// created with a fixed <see cref="MaxConcurrentSessions"/> exactly as before.
  /// </para>
  /// Default: true
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:EnableAdaptiveAcceptors_DefaultsToTrueAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorAdaptiveWiringTests.cs</tests>
  public bool EnableAdaptiveAcceptors { get; set; } = true;

  /// <summary>
  /// The minimum number of concurrent session acceptors when <see cref="EnableAdaptiveAcceptors"/>
  /// is true — the pool starts here and never decays below it, so a quiet service still picks up
  /// the first message of a burst instantly. Clamped to <see cref="MaxConcurrentSessions"/> when
  /// configured above the ceiling.
  /// Default: 4 (≈0.07 idle ops/sec per subscription at the default 60s idle timeout)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:AcceptorFloor_DefaultsToFourAsync</tests>
  public int AcceptorFloor { get; set; } = 4;

  /// <summary>
  /// How long a pressure (≥ 80% occupancy, pool not yet full) or quiet (&lt; 25% occupancy)
  /// condition must hold before the adaptive acceptor pool grows or decays, and the cadence of
  /// the periodic evaluation tick. A pool that is completely full grows on the accept that fills
  /// it, without this wait. Shorter reacts faster to near-saturation but risks thrashing
  /// concurrency on noisy occupancy; longer smooths at the cost of up to one extra interval of
  /// queued sessions in the near-saturation band.
  /// Default: 30 seconds
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:AcceptorEvaluationInterval_DefaultsToThirtySecondsAsync</tests>
  public TimeSpan AcceptorEvaluationInterval { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// How long the adaptive acceptor pool must stay quiet (below 25% occupancy) before it first
  /// steps down. Once it has, it keeps stepping down by a quarter per
  /// <see cref="AcceptorEvaluationInterval"/> while it stays quiet. Shrinks happen only on the
  /// periodic sweep, never on a session event.
  /// <para>
  /// <b>Why:</b> every concurrency decrease leaves the Service Bus SDK holding the surplus
  /// receivers until the processor closes (see <see cref="AcceptorOrphanBudget"/>). A pool that
  /// shrinks the moment a burst ends and grows again when the next one starts orphans receivers
  /// on every burst; holding the pool through a short lull avoids most of those shrinks. Longer
  /// keeps more idle acceptors (and their idle broker requests) after a burst; shorter shrinks
  /// sooner and orphans more. Zero shrinks on the first quiet sweep; a negative value is treated
  /// as zero.
  /// </para>
  /// Default: 5 minutes
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:AcceptorShrinkHoldTime_DefaultsToFiveMinutesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs:Sweep_QuietShorterThanTheHoldTime_KeepsThePoolAsync</tests>
  public TimeSpan AcceptorShrinkHoldTime { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// How many orphaned receivers one session processor may accumulate before the transport
  /// recycles it (closes it and starts a fresh processor at the same concurrency). The count is
  /// the sum of the concurrency decreases applied to that processor since it was created, and it
  /// is exported as the <c>whizbang.transport.asb.orphaned_receivers</c> gauge.
  /// <para>
  /// <b>Why:</b> the Service Bus SDK keeps every receiver a concurrency decrease removes in a list
  /// it releases only when the processor closes, at roughly 1.2 KB each. Without a bound that is
  /// a slow leak for the life of the process. The recycle waits for a quiet moment: an evaluation
  /// sweep with no session held, the subscription not paused and no throttle pause in progress,
  /// so it hands back no session and interrupts no handler. Zero or a negative value turns
  /// recycling off (the count is still exported).
  /// </para>
  /// Default: 500 (about 0.6 MB per processor)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:AcceptorOrphanBudget_DefaultsToFiveHundredAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs:RepeatedGrowShrinkCycles_NoProcessorAccumulatesOrphansBeyondTheBudgetAsync</tests>
  public int AcceptorOrphanBudget { get; set; } = 500;

  #endregion

  #region Idle Ops-Rate Self-Check

  /// <summary>
  /// When true, the transport projects its worst-case idle broker-operation rate every time a
  /// session-enabled subscription starts (<code>subscriptions × MaxConcurrentSessions /
  /// SessionIdleTimeout</code>) and logs a structured warning when the projection crosses
  /// <see cref="OpsRateWarningThresholdPerSecond"/>. This catches configurations whose receive
  /// machinery alone can exhaust a namespace's shared request quota at idle — a failure mode
  /// that is invisible to message-level metrics and logs nothing when healthy.
  /// Default: true
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#ops-rate-self-check</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:EnableOpsRateSelfCheck_DefaultsToTrueAsync</tests>
  public bool EnableOpsRateSelfCheck { get; set; } = true;

  /// <summary>
  /// Projected idle operations per second above which the self-check warns. An ASB Standard
  /// namespace's request quota is on the order of 1,000 ops/sec shared by every producer and
  /// consumer in the namespace, so a single instance projecting more than 100 ops/sec of pure
  /// idle churn is spending over a tenth of a Standard namespace doing nothing — and fleets
  /// multiply per-instance spend. The turnkey defaults project ≈3.3 ops/sec per subscription;
  /// the old hair-trigger configuration (200 sessions / 1 s idle timeout) projects 200 ops/sec
  /// per subscription and is exactly what this threshold flags.
  /// Default: 100
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#ops-rate-self-check</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:OpsRateWarningThreshold_DefaultsTo100Async</tests>
  public double OpsRateWarningThresholdPerSecond { get; set; } = 100;

  #endregion

  #region Receive Liveness Watchdog

  /// <summary>
  /// When true, the transport runs a receive-liveness watchdog that detects a subscription
  /// whose receiver has silently stopped delivering messages and triggers subscription
  /// recovery automatically.
  /// <para>
  /// <b>Failure mode this guards against:</b> a receiver's underlying AMQP link can drop
  /// without surfacing any error — no <c>ProcessErrorAsync</c> callback, nothing dead-lettered,
  /// process-level health checks stay green — while messages accumulate unconsumed on the
  /// subscription ("alive but deaf"). Session receivers are particularly exposed: a dropped
  /// session receiver strands every message routed to its subscription until the process is
  /// restarted.
  /// </para>
  /// <para>
  /// <b>Detection:</b> every <see cref="ReceiveLivenessProbeInterval"/>, subscriptions that
  /// have not received a message for <see cref="ReceiveLivenessSilenceThreshold"/>, and the others
  /// once per <see cref="ReceiveLivenessBusyCheckInterval"/>, are checked
  /// against the admin plane. An empty backlog is healthy. A message that is
  /// waiting is suspected, because the message may have just arrived or another instance may be
  /// handling it; it is a stall when the same message is still the oldest one waiting after
  /// <see cref="ReceiveLivenessStallConfirmation"/>. The transport then replaces that subscription
  /// only: the others keep the messages they are handling.
  /// </para>
  /// <para>
  /// <b>Requires an admin client</b> (<see cref="IServiceBusAdminClient"/>) to query backlog —
  /// without one the watchdog is disabled, because silence alone cannot distinguish a stalled
  /// receiver from a genuinely idle service.
  /// </para>
  /// Default: true
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:EnableReceiveLivenessWatchdog_DefaultsToTrueAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AzureServiceBusTransportLivenessWiringTests.cs</tests>
  public bool EnableReceiveLivenessWatchdog { get; set; } = true;

  /// <summary>
  /// How often the receive-liveness watchdog sweeps tracked subscriptions.
  /// A stall is recovered at the latest two intervals after <see cref="ReceiveLivenessSilenceThreshold"/> plus
  /// <see cref="ReceiveLivenessStallConfirmation"/> and <see cref="ReceiveLivenessRecoverySpread"/>, counted from the last
  /// message received: 19 minutes with the defaults.
  /// Default: 60 seconds
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:ReceiveLivenessProbeInterval_DefaultsToSixtySecondsAsync</tests>
  public TimeSpan ReceiveLivenessProbeInterval { get; set; } = TimeSpan.FromSeconds(60);

  /// <summary>
  /// How long a subscription may go without receiving a message before the watchdog checks
  /// its backlog. Set well above normal inter-message gaps: the threshold only gates the
  /// (cheap) admin-plane backlog query. Recovery additionally requires the same message to stay
  /// waiting for <see cref="ReceiveLivenessStallConfirmation"/>, so quiet-but-healthy services are never restarted.
  /// Default: 5 minutes
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:ReceiveLivenessSilenceThreshold_DefaultsToFiveMinutesAsync</tests>
  public TimeSpan ReceiveLivenessSilenceThreshold { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// How long the same message must stay the oldest one waiting on a subscription before the watchdog judges the
  /// subscription stalled and replaces it.
  /// Default: not set, which uses the longest a receiver can hold a message:
  /// <see cref="MaxAutoLockRenewalDuration"/> + <see cref="SubscriptionLockDuration"/>, 10 minutes with their defaults.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A message another instance is handling stays on the subscription, and in its active count, until it is settled, and
  /// the broker does not show that it is locked. Waiting longer than any receiver can hold it is what tells a message
  /// being handled from one nobody is receiving. A backlog that another instance keeps moving is never a stall: its
  /// oldest message changes.
  /// </para>
  /// <para>
  /// <b>Detection delay:</b> a stalled receiver is replaced once <see cref="ReceiveLivenessSilenceThreshold"/> plus this
  /// time has passed since the last message received, and at most <see cref="ReceiveLivenessRecoverySpread"/> and two
  /// <see cref="ReceiveLivenessProbeInterval"/>s later: 15 to 19 minutes with the defaults. Set this to a shorter time, no less than your longest message
  /// handling time, to detect a stall sooner.
  /// </para>
  /// <para>
  /// Only time during which this instance had room to take the message counts. While all of its
  /// <see cref="MaxConcurrentSessions"/> (or, without sessions, <see cref="MaxConcurrentCalls"/>) are in use the message is
  /// waiting for a slot, and the count starts again when one frees. A slot with no new delivery for this time no longer
  /// counts as in use, so handlers that hang on every slot delay the recovery by this time and do not prevent it.
  /// </para>
  /// <para>
  /// When <see cref="MaxAutoLockRenewalDuration"/> is unlimited there is no longest hold to use, so a stall is suspected
  /// and logged but never recovered until this is set.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:ReceiveLivenessStallConfirmation_DefaultsToTheLongestHoldAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_BacklogStaysPastTheConfirmationTime_RecoversAtTheDocumentedDelayAsync</tests>
  public TimeSpan? ReceiveLivenessStallConfirmation { get; set; }

  /// <summary>
  /// How often the watchdog checks the oldest waiting message of a subscription that keeps receiving, so a message that
  /// is stuck while others are received is found too.
  /// Default: 5 minutes
  /// </summary>
  /// <remarks>
  /// <para>
  /// A subscription that is never silent for <see cref="ReceiveLivenessSilenceThreshold"/> would otherwise never be
  /// checked. Each check costs one admin-plane count and one peek. It is made by the first sweep
  /// (<see cref="ReceiveLivenessProbeInterval"/>) after this interval, so a busy, healthy subscription is read about 12
  /// times an hour with the defaults, as an idle one is.
  /// </para>
  /// <para>
  /// <b>Detection delay:</b> a message that is stuck while others are received has its subscription replaced at the latest
  /// this interval plus <see cref="ReceiveLivenessStallConfirmation"/>, <see cref="ReceiveLivenessRecoverySpread"/> and two
  /// probe intervals after it became the oldest one waiting: 19 minutes with the defaults.
  /// </para>
  /// <para>Must be more than zero. To check receiving subscriptions less often, set a longer time.</para>
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:ReceiveLivenessBusyCheckInterval_DefaultsToFiveMinutesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_NeverSilentWithAStuckMessage_RecoversAtTheDocumentedDelayAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_BusyHealthySubscription_ReadsTheBrokerOncePerBusyCheckIntervalAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:Constructor_BusyCheckIntervalNotPositive_ThrowsNamingTheOptionAsync</tests>
  public TimeSpan ReceiveLivenessBusyCheckInterval { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>
  /// The longest the watchdog waits before it recovers a subscription again over the same message.
  /// Default: 1 hour
  /// </summary>
  /// <remarks>
  /// A recovery that leaves the same message the oldest one waiting did not help, and each one interrupts the messages the
  /// subscription is handling. So each further recovery over that message waits twice as long as the one before, starting
  /// from <see cref="ReceiveLivenessStallConfirmation"/>, up to this time, and a Warning says that the last one did not
  /// help. Receiving the message, or finding another one the oldest, starts over. Must be more than zero; a value below
  /// the confirmation time keeps the confirmation time.
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:ReceiveLivenessMaxRecoveryDelay_DefaultsToOneHourAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_RecoveryDoesNotHelp_WaitsTwiceAsLongBeforeEachFurtherOneAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:Constructor_MaxRecoveryDelayNotPositive_ThrowsNamingTheOptionAsync</tests>
  public TimeSpan ReceiveLivenessMaxRecoveryDelay { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The time over which instances that share a subscription spread the recovery of the same stall.
  /// Default: 2 minutes
  /// </summary>
  /// <remarks>
  /// Every instance sees the same stuck message, and the broker does not say whose receiver holds it back. Each instance
  /// draws a share of this time when it starts and waits that much longer than
  /// <see cref="ReceiveLivenessStallConfirmation"/>, so one recovery can free the message before the next instance acts.
  /// It adds up to this time to the detection delay. Zero has every instance recover as soon as it confirms the stall; a
  /// negative value is refused.
  /// </remarks>
  /// <docs>messaging/transports/azure-service-bus#receive-liveness</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusTransportUnitTests.cs:ReceiveLivenessRecoverySpread_DefaultsToTwoMinutesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:ProbeAsync_TwoInstancesConfirmTheSameStall_OnlyTheFirstRecoversAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/ReceiveLivenessWatchdogTests.cs:Constructor_RecoverySpreadNegative_ThrowsNamingTheOptionAsync</tests>
  public TimeSpan ReceiveLivenessRecoverySpread { get; set; } = TimeSpan.FromMinutes(2);

  #endregion

  #region Connection Retry Options

  /// <summary>
  /// Number of initial retry attempts before switching to indefinite retry mode.
  /// During initial retries, each failure is logged as a warning.
  /// After initial retries, the system continues retrying indefinitely but logs less frequently.
  /// Set to 0 to skip initial warning phase and go directly to indefinite retry.
  /// Default: 5
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#connection-retry</docs>
  public int InitialRetryAttempts { get; set; } = 5;

  /// <summary>
  /// Initial delay before the first retry attempt.
  /// Default: 1 second
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#connection-retry</docs>
  public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

  /// <summary>
  /// Maximum delay between retry attempts (caps the exponential backoff).
  /// Once this delay is reached, retries continue at this interval indefinitely.
  /// Default: 120 seconds
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#connection-retry</docs>
  public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(120);

  /// <summary>
  /// Multiplier for exponential backoff between retries.
  /// Each retry delay = previous delay * multiplier (capped at MaxRetryDelay).
  /// Default: 2.0
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#connection-retry</docs>
  public double BackoffMultiplier { get; set; } = 2.0;

  /// <summary>
  /// If true, retry indefinitely until connection succeeds or cancellation is requested.
  /// If false, throw after InitialRetryAttempts.
  /// Default: true (critical transport - always retry)
  /// </summary>
  /// <docs>messaging/transports/azure-service-bus#connection-retry</docs>
  public bool RetryIndefinitely { get; set; } = true;

  #endregion
}
