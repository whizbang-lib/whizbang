// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for inbox receive, outbox publish, transport readiness, and event store.
/// Meter name: Whizbang.Transport
/// </summary>
/// <docs>operations/observability/metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TransportMetricsTests.cs</tests>
public sealed class TransportMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.Transport";
#pragma warning restore CA1707


  // Inbox (receive side)

  /// <summary>Full receive duration: receive, process, and complete.</summary>
  public Histogram<double> InboxReceiveDuration { get; }

  /// <summary>Duration of first FlushAsync deduplication (INSERT ... ON CONFLICT).</summary>
  public Histogram<double> InboxDedupDuration { get; }

  /// <summary>Duration of OrderedStreamProcessor.ProcessInboxWorkAsync.</summary>
  public Histogram<double> InboxProcessingDuration { get; }

  /// <summary>Duration of second FlushAsync to report completions.</summary>
  public Histogram<double> InboxCompletionDuration { get; }

  /// <summary>Duration of SecurityContextHelper.EstablishFullContextAsync.</summary>
  public Histogram<double> InboxSecurityContextDuration { get; }

  // Inbox counters

  /// <summary>Messages received from transport.</summary>
  public PassiveCounter<long> InboxMessagesReceived { get; }

  /// <summary>Successfully processed messages.</summary>
  public PassiveCounter<long> InboxMessagesProcessed { get; }

  /// <summary>Messages rejected as duplicates.</summary>
  public PassiveCounter<long> InboxMessagesDeduplicated { get; }

  /// <summary>
  /// Messages the consumer stored and settled without processing on receive, tagged <c>reason</c> (one of
  /// <see cref="Whizbang.Core.Messaging.InboxReceiveDiscard"/>) and <c>message_type</c> (#1720).
  /// </summary>
  /// <docs>operations/observability/metrics#transport</docs>
  public PassiveCounter<long> InboxMessagesDiscarded { get; }

  /// <summary>Processing failures.</summary>
  public PassiveCounter<long> InboxMessagesFailed { get; }

  /// <summary>Transport subscription retry attempts.</summary>
  public PassiveCounter<long> InboxSubscriptionRetries { get; }

  // Outbox (send side)

  /// <summary>Duration of _publishStrategy.PublishAsync to transport.</summary>
  public Histogram<double> OutboxPublishDuration { get; }

  /// <summary>Time waiting for transport readiness.</summary>
  public Histogram<double> OutboxReadinessWaitDuration { get; }

  // Outbox counters

  /// <summary>Messages published to transport.</summary>
  public PassiveCounter<long> OutboxMessagesPublished { get; }

  /// <summary>Publish failures by reason.</summary>
  public PassiveCounter<long> OutboxMessagesFailed { get; }

  /// <summary>Retry attempts.</summary>
  public PassiveCounter<long> OutboxPublishRetries { get; }

  /// <summary>
  /// Broker-side throttle events observed during publish, tagged by <c>transport</c>
  /// (e.g., <c>asb</c>, <c>rabbitmq</c>). Incremented once per detected throttle
  /// (Azure Service Bus <c>ServiceBusy</c>, RabbitMQ flow-control). Separate from
  /// <see cref="OutboxMessagesFailed"/> so dashboards can alert specifically on
  /// "broker is asking us to slow down" without false-positives from generic outages.
  /// </summary>
  public PassiveCounter<long> OutboxPublishThrottled { get; }

  // Concurrency and batching

  /// <summary>Time waiting for concurrency semaphore slot (ms).</summary>
  public Histogram<double> InboxConcurrencyWaitDuration { get; }

  /// <summary>Current number of messages being processed concurrently.</summary>
  public PassiveCounter<int> InboxConcurrentMessages { get; }

  /// <summary>Number of messages per inbox batch flush.</summary>
  public Histogram<double> InboxBatchSize { get; }

  /// <summary>Time first message in batch waited before flush (ms).</summary>
  public Histogram<double> InboxBatchWaitDuration { get; }

  /// <summary>Total inbox batch flushes.</summary>
  public PassiveCounter<long> InboxBatchFlushes { get; }

  /// <summary>
  /// Transport batch flushes that failed and were kept for a retry. Tagged by <c>error_type</c>, the failure's root
  /// exception type (the one carrying a SQLSTATE when there is one).
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#failed-flushes-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportBatchCollectorFailureTests.cs:FailedFlush_IsCountedByErrorTypeAsync</tests>
  public PassiveCounter<long> InboxBatchFlushFailures { get; }

  // Gauges

  /// <summary>Currently active transport subscriptions.</summary>
  public PassiveCounter<int> ActiveSubscriptions { get; }

  // Connection recovery

  /// <summary>
  /// Connection recoveries run: each replaces every live subscription of the consumer after its transport reported a
  /// lost connection (#2826).
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#subscription-resilience</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerRecoveryStormTests.cs:ManySimultaneousConnectionErrors_RunExactlyOneRecovery_AndKeepEachSubscriptionsRetryAttemptsAsync</tests>
  public PassiveCounter<long> ConnectionRecoveries { get; }

  /// <summary>
  /// Connection recoveries asked for and skipped, tagged by <c>reason</c>: <c>in_flight</c> while another recovery runs,
  /// <c>cooldown</c> within <see cref="Resilience.SubscriptionResilienceOptions.ConnectionRecoveryCooldown"/> of the
  /// last one (#2826). A steady rate means the transport keeps reporting connection errors.
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#subscription-resilience</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/TransportConsumerWorkerRecoveryStormTests.cs:ConnectionErrorWithinTheCooldown_IsSuppressed_AndOneAfterTheCooldownRunsAsync</tests>
  public PassiveCounter<long> ConnectionRecoveriesSuppressed { get; }

  // Broker filtering

  /// <summary>
  /// Event subscriptions whose excluded event types are not applied at the broker, counted once per subscription when
  /// the transport consumer builds its destinations (#2835). Tagged <c>transport</c>, <c>topic</c>, <c>subscription</c>
  /// and <c>reason</c> (<c>filter_too_long</c>, <c>absorbed_namespace</c>, <c>transport_has_no_broker_exclusion</c>).
  /// </summary>
  /// <docs>messaging/transports/transport-consumer#broker-filtering</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Routing/BrokerFilteringTests.cs</tests>
  public PassiveCounter<long> ExclusionsNotApplied { get; }

  // Event store

  /// <summary>AppendAsync latency.</summary>
  public Histogram<double> EventStoreAppendDuration { get; }

  /// <summary>GetEventsBetweenPolymorphicAsync latency.</summary>
  public Histogram<double> EventStoreQueryDuration { get; }

  /// <summary>Events appended.</summary>
  public PassiveCounter<long> EventsStored { get; }

  /// <summary>Event queries executed.</summary>
  public PassiveCounter<long> EventsQueried { get; }

  // Body offload (claim-check)

  /// <summary>Messages whose body was offloaded to a body store (claim-check tripped). Tagged by <c>message.type</c> + <c>message.namespace</c>.</summary>
  public PassiveCounter<long> BodyOffloadCount { get; }

  /// <summary>Original serialized size (bytes) that triggered an offload. Tagged by <c>message.type</c> + <c>message.namespace</c>.</summary>
  public Histogram<long> BodyOffloadBytes { get; }

  /// <summary>Claim envelopes rehydrated on the receive side. Tagged by <c>message.type</c> + <c>message.namespace</c>.</summary>
  public PassiveCounter<long> BodyClaimRehydratedCount { get; }

  /// <summary>Rehydrated body size (bytes) downloaded from the body store. Tagged by <c>message.type</c> + <c>message.namespace</c>.</summary>
  public Histogram<long> BodyClaimRehydratedBytes { get; }

  /// <summary>Initializes a new instance of the <see cref="TransportMetrics"/> class.</summary>
  /// <param name="whizbangMetrics">The shared metrics factory providing the meter.</param>
  public TransportMetrics(WhizbangMetrics whizbangMetrics) {
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    InboxReceiveDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.receive.duration", "ms", "Full _handleMessageAsync: receive → process → complete");
    InboxDedupDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.dedup.duration", "ms", "First FlushAsync (INSERT ... ON CONFLICT)");
    InboxProcessingDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.processing.duration", "ms", "OrderedStreamProcessor.ProcessInboxWorkAsync");
    InboxCompletionDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.completion.duration", "ms", "Second FlushAsync (report completions)");
    InboxSecurityContextDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.security_context.duration", "ms", "SecurityContextHelper.EstablishFullContextAsync");

    InboxMessagesReceived = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.messages_received", description: "Messages received from transport");
    InboxMessagesProcessed = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.messages_processed", description: "Successfully processed");
    InboxMessagesDeduplicated = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.messages_deduplicated", description: "Rejected as duplicates");
    InboxMessagesDiscarded = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.messages_discarded", description: "Stored and settled without processing on receive, by reason");
    InboxMessagesFailed = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.messages_failed", description: "Processing failures");
    InboxSubscriptionRetries = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.subscription_retries", description: "Transport subscription retry attempts");

    OutboxPublishDuration = meter.CreateHistogram<double>("whizbang.transport.outbox.publish.duration", "ms", "_publishStrategy.PublishAsync to transport");
    OutboxReadinessWaitDuration = meter.CreateHistogram<double>("whizbang.transport.outbox.readiness_wait.duration", "ms", "Time waiting for transport readiness");

    OutboxMessagesPublished = meter.CreatePassiveCounter<long>("whizbang.transport.outbox.messages_published", description: "Messages published to transport");
    OutboxMessagesFailed = meter.CreatePassiveCounter<long>("whizbang.transport.outbox.messages_failed", description: "Publish failures (tag by reason where available)");
    OutboxPublishRetries = meter.CreatePassiveCounter<long>("whizbang.transport.outbox.publish_retries", description: "Retry attempts");
    OutboxPublishThrottled = meter.CreatePassiveCounter<long>(
      "whizbang.transport.outbox.publish_throttled",
      description: "Broker-side throttle events observed during publish (tagged by transport)");

    InboxConcurrencyWaitDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.concurrency_wait.duration", "ms", "Time waiting for concurrency semaphore slot");
    InboxConcurrentMessages = meter.CreatePassiveUpDownCounter<int>("whizbang.transport.inbox.concurrent_messages", description: "Current concurrent message handlers");
    InboxBatchSize = meter.CreateHistogram<double>("whizbang.transport.inbox.batch.size", "{messages}", "Messages per inbox batch flush");
    InboxBatchWaitDuration = meter.CreateHistogram<double>("whizbang.transport.inbox.batch.wait.duration", "ms", "Time first message in batch waited before flush");
    InboxBatchFlushes = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.batch.flushes", description: "Total inbox batch flushes");
    InboxBatchFlushFailures = meter.CreatePassiveCounter<long>("whizbang.transport.inbox.batch.flush_failures", description: "Transport batch flushes that failed and were kept for a retry, tagged by error_type");

    ActiveSubscriptions = meter.CreatePassiveUpDownCounter<int>("whizbang.transport.active_subscriptions", description: "Currently active transport subscriptions");

    ConnectionRecoveries = meter.CreatePassiveCounter<long>(
      "whizbang.transport.connection_recoveries",
      description: "Connection recoveries run (every live subscription replaced)");
    ConnectionRecoveriesSuppressed = meter.CreatePassiveCounter<long>(
      "whizbang.transport.connection_recoveries_suppressed",
      description: "Connection recoveries skipped because one was running or had just finished (tagged by reason)");
    ExclusionsNotApplied = meter.CreatePassiveCounter<long>(
      "whizbang.transport.exclusion_not_applied",
      description: "Event subscriptions whose excluded event types are not applied at the broker (tagged by transport, topic, subscription and reason)");

    EventStoreAppendDuration = meter.CreateHistogram<double>("whizbang.event_store.append.duration", "ms", "AppendAsync latency");
    EventStoreQueryDuration = meter.CreateHistogram<double>("whizbang.event_store.query.duration", "ms", "GetEventsBetweenPolymorphicAsync latency");
    EventsStored = meter.CreatePassiveCounter<long>("whizbang.event_store.events_stored", description: "Events appended");
    EventsQueried = meter.CreatePassiveCounter<long>("whizbang.event_store.events_queried", description: "Event queries executed");

    BodyOffloadCount = meter.CreatePassiveCounter<long>("whizbang.transport.body_offload.count", description: "Messages whose body was offloaded (claim-check tripped); tagged by message.type + message.namespace");
    BodyOffloadBytes = meter.CreateHistogram<long>("whizbang.transport.body_offload.bytes", "By", "Original serialized size that triggered an offload");
    BodyClaimRehydratedCount = meter.CreatePassiveCounter<long>("whizbang.transport.body_claim.rehydrated.count", description: "Claim envelopes rehydrated on receive; tagged by message.type + message.namespace");
    BodyClaimRehydratedBytes = meter.CreateHistogram<long>("whizbang.transport.body_claim.rehydrated.bytes", "By", "Rehydrated body size downloaded from the body store");
  }
}
