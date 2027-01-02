// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Workers;

/// <summary>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:Constructor_NullTransport_ThrowsArgumentNullExceptionAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:Constructor_NullReadinessCheck_ThrowsArgumentNullExceptionAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:IsReadyAsync_DefaultReadinessCheck_ReturnsTrueAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_SuccessfulPublish_ShouldReturnSuccessResultAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_TransportFailure_ShouldReturnFailureResultAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_WithNullScope_ShouldPublishSuccessfullyAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_WithStreamId_ShouldIncludeInEnvelopeAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_WithRoutingStrategy_CommandRoutedToInboxAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_WithoutRoutingStrategy_CommandStillRoutedToInboxAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_WithStreamId_AddsStreamIdToDestinationMetadataAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishAsync_WithNullStreamId_DoesNotAddStreamIdToMetadataAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_WithStreamId_PopulatesStreamIdOnBulkPublishItemAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_SameAddressDifferentStreams_GroupsByStreamIdAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_SameAddressSameStream_KeepsInSingleBatchAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_MixedNullAndNonNullStreamIds_GroupsCorrectlyAsync</tests>
/// Default implementation of IMessagePublishStrategy that publishes messages via ITransport.
/// AUTOMATICALLY routes commands to shared inbox topic to ensure delivery.
/// Events use their destination directly (already namespace topics).
/// </summary>
/// <remarks>
/// Creates a new TransportPublishStrategy with a custom inbox topic.
/// Commands are automatically routed to the specified inbox topic.
/// </remarks>
/// <param name="transport">The transport to publish messages to</param>
/// <param name="readinessCheck">Readiness check to verify transport is ready before publishing</param>
/// <param name="inboxTopic">The inbox topic name for commands (e.g., "whizbang" or "inbox")</param>
/// <param name="namespaceRouting">The publisher-flip seam (topology arc phase 6, widened to
/// the strategy-agnostic <see cref="ICommandInboxAddressResolver"/> interface in phase 7):
/// commands whose contract namespace the resolver FLIPS route to their per-namespace inbox
/// entity at publish time (resolved name-based — the outbox row carries the type-name
/// string, not the CLR type). Both built-in command-routing strategies implement the seam;
/// <see cref="SharedTopicOutboxStrategy"/> never flips, so wiring it here is byte-identical
/// to null. Null keeps today's behavior: every command to <paramref name="inboxTopic"/>.</param>
/// <param name="transportNamespaces">The TransportNamespace seam (topology arc phase 8, #424
/// increment 2): resolves the message type's tag-bound broker namespace and STAMPS the key on
/// destination metadata for the transport to map to a client. Entity naming is untouched — the
/// routing strategies stay TransportNamespace-unaware (plan resolution 5). Null, or a resolver
/// with no bindings, is byte-identical to today (the single-namespace no-op guarantee).</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
public partial class TransportPublishStrategy(
  ITransport transport,
  ITransportReadinessCheck readinessCheck,
  string inboxTopic,
  ILoggerFactory loggerFactory,
  ICommandInboxAddressResolver namespaceRouting,
  ThrottleRetryOptions? throttleRetryOptions = null,
  TransportMetrics? metrics = null,
  Whizbang.Core.Offloads.PostSerializeHookChain? postSerializeHookChain = null,
  System.Text.Json.JsonSerializerOptions? jsonOptions = null,
  Whizbang.Core.Tags.TransportNamespaceResolver? transportNamespaces = null
) : IMessagePublishStrategy {
  private const string LOG_CATEGORY = "Whizbang.Core.Transport";

  /// <summary>Destination metadata key carrying the on-wire envelope size in bytes — stamped by the publish strategy whenever serialization happens, regardless of offload outcome.</summary>
#pragma warning disable CA1707
  public const string BODY_SIZE_METADATA_KEY = "whizbang.body-size";
#pragma warning restore CA1707

  private readonly ITransport _transport = ArgumentGuard.NotNull(transport);
  private readonly ITransportReadinessCheck _readinessCheck = ArgumentGuard.NotNull(readinessCheck);
  private readonly string _inboxTopic = ArgumentGuard.NotNull(inboxTopic);
  private readonly ICommandInboxAddressResolver _namespaceRouting = namespaceRouting;
  private readonly Whizbang.Core.Tags.TransportNamespaceResolver? _transportNamespaces = transportNamespaces;

  /// <summary>The inbox topic commands ride when no resolver flips them; read by the registration tests.</summary>
  internal string InboxTopic => _inboxTopic;

  /// <summary>The command-inbox seam the factory handed through; read by the registration tests.</summary>
  internal ICommandInboxAddressResolver NamespaceRouting => _namespaceRouting;

  /// <summary>The transport-namespace resolver, when one was registered; read by the registration tests.</summary>
  internal Whizbang.Core.Tags.TransportNamespaceResolver? NamespaceResolver => _transportNamespaces;
  private readonly Whizbang.Core.Offloads.PostSerializeHookChain? _hookChain = postSerializeHookChain;
  private readonly System.Text.Json.JsonSerializerOptions? _jsonOptions = jsonOptions;
#pragma warning disable S4487 // Used by generated [LoggerMessage] partial methods
  private readonly ILogger _logger = loggerFactory.CreateLogger(LOG_CATEGORY);
#pragma warning restore S4487
  private readonly ThrottleRetryOptions _throttleRetry = throttleRetryOptions ?? new ThrottleRetryOptions();

  /// <summary>The throttle retry budget in force, so a registration can be checked against it.</summary>
  internal ThrottleRetryOptions ThrottleRetry => _throttleRetry;
  private readonly TransportMetrics? _metrics = metrics;

  // Derived once: short transport tag for OTEL dimensions. Maps "AzureServiceBusTransport"
  // → "asb", "RabbitMQTransport" → "rabbitmq", etc. Unknown transport types fall back to the
  // class name so the dashboard still shows *something* distinguishable.
  private string _transportTag => TypeNameFormatter.SimpleName(Whizbang.Core.OperatingMode.TransportDecorators.Innermost(_transport).GetType()) switch {
    "AzureServiceBusTransport" => "asb",
    "RabbitMQTransport" => "rabbitmq",
    "InMemoryTransport" => "inmemory",
    var name => name,
  };

  [LoggerMessage(Level = LogLevel.Debug, Message = "Skipping transport for event-store-only message: {MessageType}")]
  private partial void LogSkippingEventStoreOnly(string messageType);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Publishing message: MessageType={MessageType}, OutboxDestination={OutboxDestination}, ResolvedAddress={ResolvedAddress}, ResolvedRoutingKey={ResolvedRoutingKey}")]
  private partial void LogPublishingMessage(string messageType, string outboxDestination, string resolvedAddress, string? resolvedRoutingKey);

  [LoggerMessage(Level = LogLevel.Debug, Message = "Publishing batch of {Count} messages to {Address}")]
  private partial void LogPublishingBatch(int count, string address);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Message {MessageId} waits behind an earlier message of stream {StreamId} that could not be prepared for the transport")]
  private partial void LogHeldBehindFailure(Guid messageId, Guid streamId);

  [LoggerMessage(Level = LogLevel.Warning, Message = "Batch publish failed for group {Address}: {Error}")]
  private partial void LogBatchPublishGroupFailed(string address, string error);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Broker throttle on publish ({Transport}) — message {MessageId} attempt {Attempt}/{MaxAttempts}; sleeping {DelayMs:F0}ms before retry")]
  private partial void LogThrottleRetry(Guid messageId, int attempt, int maxAttempts, double delayMs, string transport);

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Broker throttle on batch publish ({Transport}) — batch of {Count} messages attempt {Attempt}/{MaxAttempts}; sleeping {DelayMs:F0}ms before retry")]
  private partial void LogThrottleRetryBatch(int count, int attempt, int maxAttempts, double delayMs, string transport);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Broker throttle budget exhausted ({Transport}) after {Attempts} attempts for message {MessageId} — returning Throttled to failure channel")]
  private partial void LogThrottleBudgetExhausted(Guid messageId, int attempts, string transport);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Broker throttle budget exhausted ({Transport}) after {Attempts} attempts for batch of {Count} — returning Throttled to failure channel")]
  private partial void LogThrottleBudgetExhaustedBatch(int count, int attempts, string transport);

  /// <summary>
  /// Creates a new TransportPublishStrategy with default inbox topic.
  /// Commands are automatically routed to shared inbox topic.
  /// </summary>
  /// <param name="transport">The transport to publish messages to</param>
  /// <param name="readinessCheck">Readiness check to verify transport is ready before publishing</param>
  public TransportPublishStrategy(ITransport transport, ITransportReadinessCheck readinessCheck, ILoggerFactory loggerFactory)
    : this(transport, readinessCheck, SharedTopicOutboxStrategy.DefaultInboxTopic, loggerFactory, NullCommandInboxAddressResolver.Instance) {
  }

  /// <summary>
  /// Checks if the transport is ready to accept messages by delegating to the readiness check.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>True if transport is ready, false otherwise</returns>
  /// <remarks>
  /// A relay the operating state holds (#2712) is not ready either: the outbox keeps its rows pending and charges no
  /// attempt, and sends them in order once the relay returns. A row is never reported published unless it was sent.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:OutboxRelay_Held_LeavesRowsPending_AndReleasesThemOnceOnLooseningAsync</tests>
  public async Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) {
    if (_transport is Whizbang.Core.OperatingMode.OperatingModeTransportGuard guard
        && !await guard.AllowsAsync(Whizbang.Core.OperatingMode.OperatingCapabilities.MESSAGING_RELAY, cancellationToken).ConfigureAwait(false)) {
      return false;
    }
    return await _readinessCheck.IsReadyAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Publishes a single outbox message to the configured transport.
  /// Envelope is already deserialized - publishes directly via ITransport.
  /// When routing strategy is available, transforms the destination using the strategy.
  /// </summary>
  /// <param name="work">The outbox work item containing the message to publish</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Result indicating success/failure and any error details</returns>
  /// <remarks>
  /// <para>
  /// When <paramref name="work"/> has a null/empty destination, the message is an event-store-only
  /// message (from Route.Local or Route.EventStoreOnly). These messages are stored in the event store
  /// when the outbox row is stored (store_outbox_messages, through _emit_event_store_chain) but should not
  /// be transported. Returns success immediately.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/dispatcher/message-cascade#event-store-only</docs>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Publishing one message resolves the destination (an empty one is an event-store-only message and succeeds without a transport call), pre-serializes when a hook needs it, and then retries on throttling up to the configured attempts. The retry loop and the preflight failure are the branches.")]
  public async Task<MessagePublishResult> PublishAsync(OutboxWork work, CancellationToken cancellationToken) {
    // Skip transport publishing for event-store-only messages (destination is null)
    // These messages reach the event store when the outbox row is stored (store_outbox_messages) but should not be transported
    if (string.IsNullOrEmpty(work.Destination)) {
      LogSkippingEventStoreOnly(work.MessageType);
      return new MessagePublishResult {
        MessageId = work.MessageId,
        Success = true,
        CompletedStatus = MessageProcessingStatus.Published,  // Mark as published (processed)
        Error = null
      };
    }

    // Resolve transport destination (constant across retries within a single publish call)
    // PRIMARY: Uses destination from outbox (set correctly by Dispatcher when IOutboxRoutingStrategy is configured)
    // FALLBACK: Applies routing transformation for messages stored before routing was properly configured
    var destination = _resolveDestination(work);

    // Carry StreamId in destination metadata for transport-level FIFO ordering
    // Transports that support ordering (e.g., ASB sessions) use this to set SessionId
    if (work.StreamId.HasValue) {
      destination = _addStreamIdToMetadata(destination, work.StreamId.Value);
    }

    // Pre-serialize + post-serialize hook chain integration.
    // Only fires when something needs the size before the transport gets it:
    //   - transport reports a wire ceiling (so we have to validate pre-flight), OR
    //   - at least one hook is registered (size measurement, body offload, etc.)
    // When neither applies (e.g., InProcessTransport with no hooks), skip the
    // serialization cost entirely — preserves the existing fast path.
    Whizbang.Core.Observability.IMessageEnvelope envelopeToPublish = work.Envelope;
    var envelopeTypeToPublish = work.EnvelopeType;
    ReadOnlyMemory<byte>? preSerializedBytes = null;

    var needsPreSerialize = _hookChain is not null
                            && _jsonOptions is not null
                            && (!_hookChain.IsEmpty || _transport.MaxMessageSizeBytes is not null);
    if (needsPreSerialize) {
      var preflight = await _runPostSerializeChainAsync(work, destination, cancellationToken);
      if (preflight.Failure is { } failure) {
        return failure;
      }
      envelopeToPublish = preflight.Envelope!;
      envelopeTypeToPublish = preflight.EnvelopeType;
      preSerializedBytes = preflight.Bytes;
      destination = preflight.Destination!;
    }

    // In-memory retry loop on broker-side throttling. Lease is already held; the broker
    // pause is typically sub-second to a few seconds; releasing the lease and waiting for
    // claim_orphaned_outbox would prematurely burn down the dead-letter budget AND add
    // tens of seconds of latency on transient pressure. See ThrottleRetryOptions docs.
    var attempt = 1;
    while (true) {
      try {
        LogPublishingMessage(work.MessageType, work.Destination, destination.Address, destination.RoutingKey);

        // Publish to transport - envelope is already deserialized
        // OutboxWork is non-generic, Envelope is IMessageEnvelope<object>
        // Pass EnvelopeType from OutboxWork to preserve original payload type information.
        // When the hook chain ran, the bytes hint carries whatever the chain produced
        // (potentially a substitute claim envelope when offload triggered).
        await _transport.PublishAsync(envelopeToPublish, destination, envelopeTypeToPublish, preSerializedBytes: preSerializedBytes, cancellationToken);

        return new MessagePublishResult {
          MessageId = work.MessageId,
          Success = true,
          CompletedStatus = MessageProcessingStatus.Published,
          Error = null
        };
      } catch (Exception ex) {
        var reason = TransportFailureClassifier.Classify(ex);
        if (reason == MessageFailureReason.Throttled && attempt < _throttleRetry.MaxAttempts) {
          // Per-NAMESPACE attribution (topology arc phase 10): each TransportNamespace brings its
          // own request quota, so "which pool ran out" is the question that decides whether to move
          // a class or raise a tier. A host-wide count cannot answer it.
          _metrics?.OutboxPublishThrottled.Add(1,
            new KeyValuePair<string, object?>("transport", _transportTag),
            new KeyValuePair<string, object?>(
              "transport_namespace", TransportNamespaces.FromMetadata(destination.Metadata)));
          var delay = _throttleRetry.ComputeDelay(attempt);
          LogThrottleRetry(work.MessageId, attempt, _throttleRetry.MaxAttempts, delay.TotalMilliseconds, _transportTag);
          await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
          attempt++;
          continue;
        }

        // Either non-throttle failure OR throttle budget exhausted. Return failure with the
        // classified reason so the worker / failure channel / dashboards can distinguish
        // broker throttling (raise tier) from outright outages (fix the outage).
        if (reason == MessageFailureReason.Throttled) {
          LogThrottleBudgetExhausted(work.MessageId, attempt, _transportTag);
        }
        return new MessagePublishResult {
          MessageId = work.MessageId,
          Success = false,
          CompletedStatus = work.Status, // Already stored, publish failed
          Error = $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}",
          Reason = reason,
        };
      }
    }
  }

  /// <summary>
  /// Whether this strategy supports bulk publishing.
  /// Returns true when the underlying transport declares the BulkPublish capability.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:SupportsBulkPublish_WithBulkCapableTransport_ReturnsTrueAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:SupportsBulkPublish_WithoutBulkCapableTransport_ReturnsFalseAsync</tests>
  public bool SupportsBulkPublish =>
    _transport.Capabilities.HasFlag(TransportCapabilities.BulkPublish);

  /// <summary>
  /// Publishes a batch of outbox messages to the configured transport.
  /// Groups messages by resolved destination address and calls PublishBatchAsync per group.
  /// Event-store-only messages (null/empty destination) are returned as immediate successes.
  /// Partial failures are handled per-group: if a group's transport call throws, all items in that group fail.
  /// An item that cannot be prepared for the transport fails alone, and the items behind it on its stream are neither sent
  /// nor given a result (#3469): they wait for its retry, and a failure result would cost each of them an attempt.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyHookChainTests.cs:PublishBatchAsync_AnItemThatCannotBePrepared_HoldsWhatIsBehindItOnItsStreamAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyHookChainTests.cs:PublishBatchAsync_AnEarlierItemAlsoFailsOnALaterDestination_HoldsWhatIsBehindTheEarlierOneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_SingleDestination_CallsTransportOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_MultipleDestinations_GroupsByAddressAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_EventStoreOnlyItems_ReturnSuccessWithoutCallingTransportAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_TransportThrowsForGroup_FailsOnlyThatGroupAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_PerItemRoutingKeys_SetCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_EmptyList_ReturnsEmptyResultsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_PartialItemResults_MapsCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/TransportPublishStrategyTests.cs:PublishBatchAsync_AllEventStoreOnly_NoTransportCallsAsync</tests>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "A batch is grouped by resolved destination, each group is pre-serialized and preflighted per item, published with the same throttle retry the singular path uses, and then one group outcome is mapped back onto every item in it. The per-item passes on both sides of the single call are what make a partial failure attributable.")]
  public async Task<IReadOnlyList<MessagePublishResult>> PublishBatchAsync(
    IReadOnlyList<OutboxWork> workItems,
    CancellationToken cancellationToken) {
    if (workItems.Count == 0) {
      return [];
    }

    var results = new List<MessagePublishResult>(workItems.Count);

    // Separate event-store-only items (null/empty destination) from transportable items
    var transportableItems = new List<(OutboxWork Work, TransportDestination Destination, int Position)>();

    // Where each stream stopped: the position, in the order given, of its first item that could not be prepared.
    var stoppedAt = new Dictionary<Guid, int>();

    for (var position = 0; position < workItems.Count; position++) {
      var work = workItems[position];
      if (string.IsNullOrEmpty(work.Destination)) {
        LogSkippingEventStoreOnly(work.MessageType);
        results.Add(new MessagePublishResult {
          MessageId = work.MessageId,
          Success = true,
          CompletedStatus = MessageProcessingStatus.Published,
          Error = null
        });
      } else {
        var destination = _resolveDestination(work);
        transportableItems.Add((work, destination, position));
      }
    }

    // Group by (destination address, stream ID, TransportNamespace) for batch transport calls.
    // Messages with the same StreamId stay together to preserve FIFO ordering.
    // Different StreamIds get separate batch calls so transports can handle sessions correctly.
    // The namespace key joins the key because a group lands on exactly ONE namespace's client:
    // a routed item and an unrouted item to the same address are two different brokers.
    // Unrouted traffic all resolves to the same default key, so single-namespace hosts group
    // exactly as they do today.
    // A transport that takes several streams in one call keeps the given order, so they all go in one group (#3369).
    var oneCallPerStream = !_transport.Capabilities.HasFlag(TransportCapabilities.MultiStreamBatch);
    var groups = transportableItems.GroupBy(item => (
      item.Destination.Address,
      StreamId: oneCallPerStream ? item.Work.StreamId : null,
      NamespaceKey: TransportNamespaces.FromMetadata(item.Destination.Metadata)));

    foreach (var group in groups) {
      var groupItems = group.ToList();
      // Use the first item's destination as the shared destination (address is the same for all)
      var sharedDestination = groupItems[0].Destination;

      // Run the post-serialize hook chain per item (when configured) — same
      // contract as single PublishAsync: serialize once, run chain, stamp
      // per-item whizbang.body-size, validate ceiling pre-flight. Oversized
      // items get an individual failure result; other items in the batch
      // proceed normally.
      var needsPreSerialize = _hookChain is not null
                              && _jsonOptions is not null
                              && (!_hookChain.IsEmpty || _transport.MaxMessageSizeBytes is not null);

      // Build BulkPublishItems with per-item routing keys (and per-item
      // pre-serialized bytes + metadata when the chain ran).
      var bulkItems = new List<BulkPublishItem>(groupItems.Count);
      foreach (var (work, destination, position) in groupItems) {
        // A stream's items can go to several destinations, so this looks at the order given and not at the group's.
        if (work.StreamId is Guid stream && stoppedAt.TryGetValue(stream, out var stopped) && position > stopped) {
          LogHeldBehindFailure(work.MessageId, stream);
          continue;
        }
        Whizbang.Core.Observability.IMessageEnvelope envelopeToPublish = work.Envelope;
        var envelopeTypeToPublish = work.EnvelopeType;
        ReadOnlyMemory<byte>? itemBytes = null;
        IReadOnlyDictionary<string, JsonElement>? itemMetadata = null;

        if (needsPreSerialize) {
          PostSerializeOutcome itemPreflight;
          try {
            itemPreflight = await _runPostSerializeChainAsync(work, destination, cancellationToken);
          } catch (Exception ex) when (ex is not OperationCanceledException) {
            // One item that cannot be prepared fails alone. Thrown on, it would also report as failed what the broker has
            // already confirmed in this call, and that would be sent twice (#3369).
            itemPreflight = new PostSerializeOutcome {
              Failure = new MessagePublishResult {
                MessageId = work.MessageId,
                Success = false,
                CompletedStatus = work.Status,
                Error = $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}",
                Reason = TransportFailureClassifier.Classify(ex),
              }
            };
          }
          if (itemPreflight.Failure is { } failure) {
            // Oversized + no offload: per-item failure, skip adding to bulk.
            results.Add(failure);
            if (work.StreamId is Guid failedStream && failedStream != Guid.Empty) {
              // Any earlier stop is behind this item, or it would have been held: this is now the first.
              stoppedAt[failedStream] = position;
            }
            continue;
          }
          envelopeToPublish = itemPreflight.Envelope!;
          envelopeTypeToPublish = itemPreflight.EnvelopeType;
          itemBytes = itemPreflight.Bytes;
          itemMetadata = itemPreflight.Destination!.Metadata;
        }

        bulkItems.Add(new BulkPublishItem {
          Envelope = envelopeToPublish,
          EnvelopeType = envelopeTypeToPublish,
          MessageId = work.MessageId,
          RoutingKey = destination.RoutingKey,
          StreamId = work.StreamId,
          PreSerializedBytes = itemBytes,
          PerItemMetadata = itemMetadata,
        });
      }

      if (bulkItems.Count == 0) {
        // Every item in this group failed pre-flight; nothing to send.
        continue;
      }

      // Built once: a group can hold every stream of an address.
      var statusByMessageId = groupItems.DistinctBy(g => g.Work.MessageId).ToDictionary(g => g.Work.MessageId, g => g.Work.Status);

      // In-memory throttle retry for the whole batch group. Broker throttling on bulk send
      // is namespace-wide (not per-item), so retrying the whole group is correct. We retry
      // either when the batch CALL itself throws a throttle exception OR when every returned
      // item carries Reason=Throttled. Mixed-success batches are not retried — they reflect
      // per-message conditions, not a uniform broker pause.
      var batchAttempt = 1;
      while (true) {
        Exception? caught = null;
        IReadOnlyList<BulkPublishItemResult>? batchResults = null;
        try {
          LogPublishingBatch(bulkItems.Count, sharedDestination.Address);
          batchResults = await _transport.PublishBatchAsync(bulkItems, sharedDestination, cancellationToken);
        } catch (Exception ex) {
          caught = ex;
        }

        var batchThrottled = caught is not null
          ? TransportFailureClassifier.Classify(caught) == MessageFailureReason.Throttled
          // The transport classifies each item from the exception it caught (#1167). An empty answer refused
          // nothing, so it is not a throttle.
          : batchResults!.Count > 0 && batchResults.All(r => !r.Success && r.Reason == MessageFailureReason.Throttled);

        if (batchThrottled && batchAttempt < _throttleRetry.MaxAttempts) {
          // The batch group is keyed by namespace already, so the shared destination names exactly
          // one broker — the whole group's throttles belong to that pool.
          _metrics?.OutboxPublishThrottled.Add(bulkItems.Count,
            new KeyValuePair<string, object?>("transport", _transportTag),
            new KeyValuePair<string, object?>(
              "transport_namespace", TransportNamespaces.FromMetadata(sharedDestination.Metadata)));
          var delay = _throttleRetry.ComputeDelay(batchAttempt);
          LogThrottleRetryBatch(bulkItems.Count, batchAttempt, _throttleRetry.MaxAttempts, delay.TotalMilliseconds, _transportTag);
          await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
          batchAttempt++;
          continue;
        }

        if (caught is not null) {
          LogBatchPublishGroupFailed(sharedDestination.Address, caught.Message);
          var reason = TransportFailureClassifier.Classify(caught);
          if (reason == MessageFailureReason.Throttled) {
            LogThrottleBudgetExhaustedBatch(bulkItems.Count, batchAttempt, _transportTag);
          }
          // What was handed over; an item that failed before that has its own result already.
          foreach (var messageId in bulkItems.Select(item => item.MessageId)) {
            results.Add(new MessagePublishResult {
              MessageId = messageId,
              Success = false,
              CompletedStatus = statusByMessageId[messageId],
              Error = $"{TypeNameFormatter.ForLog(caught.GetType())}: {caught.Message}",
              Reason = reason,
            });
          }
        } else {
          // Happy/mixed path — map per-item results.
          foreach (var batchResult in batchResults!) {
            results.Add(new MessagePublishResult {
              MessageId = batchResult.MessageId,
              Success = batchResult.Success,
              CompletedStatus = batchResult.Success ? MessageProcessingStatus.Published : statusByMessageId[batchResult.MessageId],
              Error = batchResult.Error,
              Reason = batchResult.Reason ?? MessageFailureReason.Unknown,
            });
          }
        }
        break;
      }
    }

    return results;
  }

  /// <summary>
  /// Resolves the transport destination for a message and applies the TransportNamespace
  /// post-process: the entity name comes from the routing strategies (which stay
  /// TransportNamespace-unaware — plan resolution 5), then the message type's tag-bound
  /// broker namespace is stamped onto destination metadata for the transport to map to a
  /// client. Only NON-default classes are stamped, so unrouted traffic keeps today's wire
  /// shape byte-identical (no extra broker application property).
  /// </summary>
  /// <param name="work">The outbox work item</param>
  /// <returns>The resolved transport destination</returns>
  private TransportDestination _resolveDestination(OutboxWork work) {
    var destination = ResolveEntityDestination(work);

    if (_transportNamespaces is not { HasBindings: true }) {
      return destination;
    }

    var namespaceKey = _transportNamespaces.ResolveNamespaceKey(work.MessageType);
    return TransportNamespaces.IsDefault(namespaceKey)
      ? destination
      : TransportNamespaces.Stamp(destination, namespaceKey);
  }

  /// <summary>
  /// Names the ENTITY for a message.
  /// ALWAYS routes commands to shared inbox topic - this is critical for message delivery.
  /// Events use their destination directly (already namespace topics).
  /// </summary>
  /// <param name="work">The outbox work item</param>
  /// <returns>The resolved transport destination, before TransportNamespace stamping</returns>
  /// <summary>
  /// Resolves the entity a work item publishes to. Internal so the event-destination invariant
  /// below can be asserted directly; both callers filter empty destinations out before this runs.
  /// </summary>
  internal TransportDestination ResolveEntityDestination(OutboxWork work) {
    // ALWAYS detect message kind - commands MUST go to inbox, not individual command topics
    // This is critical: without this, commands would be published to non-existent topics
    // and silently dropped by the message broker
    // An event row is an event whatever its type name looks like: the dispatcher already chose its topic. Only a
    // row that is not an event is classified by its name, which re-routing an event by would send it to a command
    // inbox no subscriber of the event reads
    var messageKind = work.IsEvent ? MessageKind.Event : _detectMessageKindFromTypeName(work.MessageType);

    // For commands, ALWAYS route to shared inbox topic
    // This applies whether or not WithRouting() was explicitly called
    if (messageKind == MessageKind.Command) {
      // Commands go to shared inbox topic (configured via constructor)
      // Parse the type name to get the routing key for filtering. A message is classified a
      // command only when it has a type name (_detectMessageKindFromTypeName), so it is there.
      var typeName = _extractTypeName(work.MessageType)!.ToLowerInvariant();
      var ns = _extractNamespace(work.MessageType)?.ToLowerInvariant() ?? "";
      var routingKey = string.IsNullOrEmpty(ns) ? typeName : $"{ns}.{typeName}";

      // Publisher flip (topology arc phase 6): a FLIPPED command namespace routes to its
      // per-namespace inbox entity instead of the shared inbox. Name-based on purpose —
      // the outbox row carries the type-name string, not the CLR type (AOT holds). The
      // destination is marked RequireProvisionedEntity so the transport fails LOUDLY
      // (UnroutableDestinationException) instead of silently dropping when the handling
      // service never dark-provisioned the entity. Unflipped namespaces keep TODAY'S wire
      // shape byte-identical (no metadata) — rollback is removing the flip.
      var flippedAddress = _namespaceRouting.ResolveFlippedCommandInboxAddress(ns);
      if (flippedAddress is not null) {
        return new TransportDestination(
          Address: flippedAddress,
          RoutingKey: routingKey,
          Metadata: new Dictionary<string, JsonElement> {
            [CommandInboxNaming.RequireProvisionedEntityMetadataKey] = JsonElement.Parse("true")
          }
        );
      }

      return new TransportDestination(
        Address: _inboxTopic,
        RoutingKey: routingKey
      );
    }

    // Events use destination directly (already resolved to namespace topic)
    // Null check should never trigger due to early return in PublishAsync, but be defensive
    if (string.IsNullOrEmpty(work.Destination)) {
      throw new InvalidOperationException(
        "Event destination cannot be null or empty at this point. " +
        "Event-store-only messages should be handled by early return in PublishAsync. " +
        $"MessageId: {work.MessageId}, MessageType: {work.MessageType}");
    }

    // IMPORTANT: For events, set RoutingKey to the event's subject, its lowercased CLR-form name
    // (e.g., "myapp.users.events.usercreated"). This is used as the Subject property in Azure Service Bus for SqlFilter
    // matching: without it the Subject defaults to "message" and no subject filter matches. The excluded-event-types rule
    // (#2175) filters on the same EventSubject rendering, so the two cannot disagree.
    var eventRoutingKey = string.IsNullOrWhiteSpace(work.MessageType) ? "" : EventSubject.For(work.MessageType);

    return new TransportDestination(
      Address: work.Destination,
      RoutingKey: eventRoutingKey
    );
  }

  /// <summary>
  /// Detects MessageKind from assembly-qualified type name string (AOT-safe).
  /// Uses namespace and type name conventions without loading the Type.
  /// </summary>
  /// <param name="typeFullName">Assembly-qualified type name (e.g., "MyApp.Commands.CreateTenantCommand, MyApp")</param>
  /// <returns>Detected MessageKind or Unknown</returns>
  /// <summary>Test seam for the runtime classifier, which must agree with the compile-time
  /// ladder in CompileTimeMessageClassification — a message that classifies one way at build
  /// time and another here routes inconsistently.</summary>
  internal static MessageKind DetectMessageKindForTest(string typeFullName)
    => _detectMessageKindFromTypeName(typeFullName);

  private static MessageKind _detectMessageKindFromTypeName(string typeFullName) {
    var ns = _extractNamespace(typeFullName);
    var typeName = _extractTypeName(typeFullName);

    if (typeName is null) {
      return MessageKind.Unknown;
    }

    var kindFromNamespace = _detectMessageKindFromNamespace(ns);
    if (kindFromNamespace != MessageKind.Unknown) {
      return kindFromNamespace;
    }

    return _detectMessageKindFromSuffix(typeName);
  }

  /// <summary>
  /// Detects MessageKind from namespace segments (e.g., "MyApp.Commands" returns Command).
  /// </summary>
  private static MessageKind _detectMessageKindFromNamespace(string? ns) {
    if (string.IsNullOrEmpty(ns)) {
      return MessageKind.Unknown;
    }

    var segments = ns.Split('.');
    foreach (var segment in segments) {
      if (string.Equals(segment, "Commands", StringComparison.OrdinalIgnoreCase)) {
        return MessageKind.Command;
      }
      if (string.Equals(segment, "Events", StringComparison.OrdinalIgnoreCase)) {
        return MessageKind.Event;
      }
      if (string.Equals(segment, "Queries", StringComparison.OrdinalIgnoreCase)) {
        return MessageKind.Query;
      }
    }

    return MessageKind.Unknown;
  }

  /// <summary>
  /// Detects MessageKind from type name suffix (e.g., "CreateTenantCommand" returns Command).
  /// </summary>
  private static MessageKind _detectMessageKindFromSuffix(string typeName) {
    if (typeName.EndsWith("Command", StringComparison.Ordinal)) {
      return MessageKind.Command;
    }
    if (typeName.EndsWith("Query", StringComparison.Ordinal)) {
      return MessageKind.Query;
    }
    if (typeName.EndsWith("Event", StringComparison.Ordinal) ||
        typeName.EndsWith("Created", StringComparison.Ordinal) ||
        typeName.EndsWith("Updated", StringComparison.Ordinal) ||
        typeName.EndsWith("Deleted", StringComparison.Ordinal)) {
      return MessageKind.Event;
    }

    return MessageKind.Unknown;
  }

  private static string? _extractNamespace(string typeFullName) =>
    TypeNameFormatter.GetNamespace(typeFullName);

  private static string? _extractTypeName(string typeFullName) =>
    TypeNameFormatter.GetSimpleName(typeFullName);

  /// <summary>
  /// Creates a new TransportDestination with StreamId added to the metadata dictionary.
  /// Used to carry stream ordering context to transports that support FIFO (e.g., ASB sessions).
  /// </summary>
  private static TransportDestination _addStreamIdToMetadata(TransportDestination destination, Guid streamId) {
    var metadata = new Dictionary<string, JsonElement>();

    // Preserve existing metadata entries
    if (destination.Metadata is not null) {
      foreach (var kvp in destination.Metadata) {
        metadata[kvp.Key] = kvp.Value;
      }
    }

    metadata["StreamId"] = JsonElement.Parse($"\"{streamId}\"");

    return destination with { Metadata = metadata };
  }

  /// <summary>
  /// Pre-flight: serialize the envelope once, run the post-serialize hook
  /// chain (size measurement, body offload, etc.), stamp
  /// <c>whizbang.body-size</c> on destination metadata, and validate that
  /// the final wire bytes fit the transport's ceiling. Returns either the
  /// chain's outcome (envelope/type/bytes/destination) for the publish
  /// step or a pre-flight failure result the caller returns directly.
  /// </summary>
  private async Task<PostSerializeOutcome> _runPostSerializeChainAsync(
      OutboxWork work,
      TransportDestination destination,
      CancellationToken cancellationToken) {
    var runtimeType = work.Envelope.GetType();
    // GetTypeInfo never returns null: a type with no registered metadata throws NotSupportedException.
    var typeInfo = _jsonOptions!.GetTypeInfo(runtimeType);

    // Single serialize-once pass. The body-path (inline vs offload) decision reads the size off
    // this result; no re-serialization downstream.
    var serialized = Whizbang.Core.Serialization.WireEnvelopeSerializer.Serialize(
      work.Envelope, typeInfo, Whizbang.Core.Serialization.SerializationOptions.Default);

    var envelopeTypeName = work.EnvelopeType;

    var context = new Whizbang.Core.Offloads.PostSerializeContext(
      Envelope: work.Envelope,
      EnvelopeType: envelopeTypeName,
      SerializedBytes: serialized.Data,
      ContentType: serialized.ContentType,
      TransportMaxMessageSizeBytes: _transport.MaxMessageSizeBytes,
      JsonOptions: _jsonOptions,
      Destination: destination);

    var outcome = await _hookChain!.RunAsync(context, cancellationToken);

    // Stamp whizbang.body-size based on the FINAL bytes (post-hook chain).
    var finalDestinationMetadata = new Dictionary<string, JsonElement>();
    if (outcome.MergedDestinationMetadata is not null) {
      foreach (var (k, v) in outcome.MergedDestinationMetadata) {
        finalDestinationMetadata[k] = v;
      }
    }
    var sizeJson = outcome.FinalSerializedBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
    finalDestinationMetadata[BODY_SIZE_METADATA_KEY] = JsonElement.Parse(sizeJson);

    var finalDestination = destination with { Metadata = finalDestinationMetadata };

    // Pre-flight ceiling check. If the chain didn't substitute the body and the
    // size still exceeds the transport's ceiling, fail BEFORE handing it to the
    // transport — the outbox row stays put with a clear reason code.
    if (_transport.MaxMessageSizeBytes is long max && outcome.FinalSerializedBytes.Length > max) {
      return new PostSerializeOutcome {
        Failure = new MessagePublishResult {
          MessageId = work.MessageId,
          Success = false,
          CompletedStatus = work.Status,
          Error = $"Serialized envelope is {outcome.FinalSerializedBytes.Length} bytes; transport ceiling is {max} bytes. Register a body-offload provider (services.AddWhizbangBodyOffload() + AddWhizbang*Offload(name) + Configure<MessageBodyOffloadOptions>(opts => opts.ProviderName = name)), raise the transport tier, or trim the payload.",
          Reason = MessageFailureReason.MessageBodyTooLarge,
        }
      };
    }

    return new PostSerializeOutcome {
      Envelope = outcome.FinalEnvelope,
      EnvelopeType = outcome.FinalEnvelopeType,
      Bytes = outcome.FinalSerializedBytes,
      Destination = finalDestination,
    };
  }

  /// <summary>Internal carrier from <see cref="_runPostSerializeChainAsync"/>. Either Failure is set (pre-flight rejection) or the four chain-outcome fields are.</summary>
  private sealed class PostSerializeOutcome {
    public Whizbang.Core.Observability.IMessageEnvelope? Envelope { get; init; }
    public string? EnvelopeType { get; init; }
    public ReadOnlyMemory<byte> Bytes { get; init; }
    public TransportDestination? Destination { get; init; }
    public MessagePublishResult? Failure { get; init; }
  }
}
