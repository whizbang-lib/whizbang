// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Transports.RabbitMQ;

/// <summary>
/// RabbitMQ implementation of ITransport.
/// Provides reliable pub/sub messaging using RabbitMQ exchanges and queues.
/// RabbitMQ channels are NOT thread-safe, so this transport uses a channel pool.
/// </summary>
/// <docs>messaging/transports/rabbitmq</docs>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1848:Use the LoggerMessage delegates", Justification = "Transport implementation with diagnostic logging - I/O bound operations where LoggerMessage overhead isn't justified")]
public class RabbitMQTransport : ITransport, ITransportWithRecovery, IAsyncDisposable {
  private const string UNKNOWN_MESSAGE_ID = "unknown";
  private const string TRANSPORT_NOT_INITIALIZED_MESSAGE = "RabbitMQ transport is not initialized. Call InitializeAsync() first.";
  private const string ENVELOPE_TYPE_HEADER = "EnvelopeType";

  /// <summary>Transport identifier on poison-detection capability reports and quarantine metrics.</summary>
  private const string RABBITMQ_TRANSPORT_TAG = "rabbitmq";

  private readonly IConnection _connection;
  private readonly JsonSerializerOptions _jsonOptions;
  private readonly RabbitMQChannelPool _channelPool;
  private readonly RabbitMQOptions _options;
  private readonly ILogger<RabbitMQTransport>? _logger;
  private readonly ConcurrentDictionary<string, bool> _declaredExchanges = new();
  private readonly ConcurrentDictionary<string, byte> _declaredDeadLetterQueues = new();

  /// <summary>
  /// Snapshot of the dead-letter queue names this transport has declared — the fleet
  /// dead-letter drainer enumerates these on every drain pass so queues declared after
  /// container build still get their broker DLQs drained.
  /// </summary>
  internal IReadOnlyCollection<string> ActiveDeadLetterQueues => [.. _declaredDeadLetterQueues.Keys];
  private readonly IPoisonMessageDetector? _poisonDetector;
  private readonly TimeProvider _timeProvider;

  /// <summary>Last age-capability value reported per queue — see <c>TryQuarantinePoisonAsync</c>.</summary>
  private readonly ConcurrentDictionary<string, bool> _reportedAgeCapability = new(StringComparer.Ordinal);
  private Func<CancellationToken, Task>? _recoveryHandler;
  private bool _disposed;
  private bool _isInitialized;

  /// <summary>
  /// Initializes a new instance of RabbitMQTransport.
  /// </summary>
  /// <param name="connection">RabbitMQ connection (should be a singleton)</param>
  /// <param name="jsonOptions">JSON serialization options for AOT compatibility</param>
  /// <param name="channelPool">Thread-safe channel pool</param>
  /// <param name="options">Transport configuration options</param>
  /// <param name="logger">Optional logger instance</param>
  /// <param name="discardPolicy">No longer consulted on receive (#1720): every message is stored and the consumer decides
  /// any skip after storage. Kept so existing registrations compile.</param>
  /// <param name="poisonDetector">Topology arc phase 8.5 — Core's poison policy. Optional; null
  /// keeps pre-phase-8.5 behavior (the <c>IMessageDiscardPolicy</c> idiom — no new ITransport member).</param>
  /// <param name="timeProvider">Clock used for message-age evaluation and publish stamping.</param>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Dependency-injection constructor: every parameter is a registered service or an optional seam the container fills, and a parameter object would only move the list. Same reasoning as Dispatcher.")]
  public RabbitMQTransport(
    IConnection connection,
    JsonSerializerOptions jsonOptions,
    RabbitMQChannelPool channelPool,
    RabbitMQOptions options,
    ILogger<RabbitMQTransport>? logger = null,
    IMessageDiscardPolicy? discardPolicy = null,
    IPoisonMessageDetector? poisonDetector = null,
    TimeProvider? timeProvider = null
  ) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(jsonOptions);
    ArgumentNullException.ThrowIfNull(channelPool);
    ArgumentNullException.ThrowIfNull(options);

    _connection = connection;
    _jsonOptions = jsonOptions;
    _channelPool = channelPool;
    _options = options;
    _logger = logger;
    // #1720: the discard policy decided which received messages were acked unstored because nothing here consumes
    // them. Every message is stored now and the consumer decides any skip after storage, so it is no longer consulted
    // on receive; the parameter stays so existing registrations compile.
    _ = discardPolicy;
    _poisonDetector = poisonDetector;
    _timeProvider = timeProvider ?? TimeProvider.System;

    // Hook into connection recovery event to notify subscribers
    _connection.RecoverySucceededAsync += _onConnectionRecoverySucceededAsync;
  }

  /// <inheritdoc />
  public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) {
    _recoveryHandler = onRecovered;
  }

  /// <summary>
  /// Handles RabbitMQ connection recovery event by invoking the recovery handler.
  /// </summary>
  private async Task _onConnectionRecoverySucceededAsync(object sender, AsyncEventArgs args) {
    _logger?.LogInformation("RabbitMQ connection recovered — resetting channel pool and exchange cache");
    _channelPool.Reset();
    _declaredExchanges.Clear();

    if (_recoveryHandler != null) {
      try {
        await _recoveryHandler(CancellationToken.None);
      } catch (Exception ex) {
        _logger?.LogError(ex, "Error in recovery handler after connection recovery");
      }
    }
  }

  /// <summary>
  /// Declares an exchange if it hasn't been declared yet in this transport instance.
  /// Avoids redundant broker round-trips on every publish (~5s per call).
  /// Cache is cleared on connection recovery.
  /// </summary>
  private async ValueTask _ensureExchangeDeclaredAsync(IChannel channel, string exchangeName, CancellationToken cancellationToken) {
    if (_declaredExchanges.ContainsKey(exchangeName)) {
      return;
    }

    await channel.ExchangeDeclareAsync(
      exchange: exchangeName,
      type: "topic",
      durable: true,
      autoDelete: false,
      arguments: null,
      passive: false,
      noWait: false,
      cancellationToken: cancellationToken
    );
    _declaredExchanges.TryAdd(exchangeName, true);
  }

  /// <summary>
  /// Waits until the broker has confirmed <paramref name="publish"/> (#3369). A channel closed under it can mean that the
  /// exchange is gone, so its cached declaration is forgotten and the retry declares it, or verifies it, again.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPublisherConfirmTests.cs:ChannelClosedUnderAPublish_TheNextPublishDeclaresTheExchangeAgainAsync</tests>
  private async Task _untilConfirmedAsync(Task publish, PublisherConfirmWait confirms, string exchangeName) {
    try {
      await confirms.UntilConfirmedAsync(publish);
    } catch (OperationInterruptedException) {
      _declaredExchanges.TryRemove(exchangeName, out _);
      throw;
    }
  }

  /// <summary>
  /// Verifies a CONSUMER-provisioned exchange exists (per-namespace command inbox / system
  /// broadcast inbox — the <c>RequireProvisionedEntity</c> destination marker, topology arc
  /// phase 6) WITHOUT creating it: an active declare would create a bindingless exchange and
  /// the broker would silently drop every message. Probes passively on a DEDICATED rented
  /// channel (a failed passive declare closes the channel; the pool discards closed channels
  /// on return), caches the positive answer per process, never caches the negative one — an
  /// outbox retry succeeds the moment the handling service provisions the entity.
  /// </summary>
  /// <exception cref="UnroutableDestinationException">Thrown when the exchange does not
  /// exist — the LOUD publish-time failure the flip guarantees, carrying the entity name.</exception>
  private async ValueTask _ensureRequiredExchangeExistsAsync(string exchangeName, CancellationToken cancellationToken) {
    if (_declaredExchanges.ContainsKey(exchangeName)) {
      return;
    }

    using var probe = await _channelPool.RentAsync(cancellationToken);
    try {
      await probe.Channel.ExchangeDeclarePassiveAsync(exchangeName, cancellationToken);
    } catch (OperationInterruptedException ex) {
      throw new UnroutableDestinationException(exchangeName, ex);
    }

    _declaredExchanges.TryAdd(exchangeName, true);
  }

  /// <inheritdoc />
  public bool IsInitialized => _isInitialized;

  /// <inheritdoc />
  public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default)
    => ValueTask.FromResult(_connection.IsOpen);

  /// <inheritdoc />
  public TransportCapabilities Capabilities =>
    TransportCapabilities.PublishSubscribe |
    TransportCapabilities.Reliable |
    TransportCapabilities.BulkPublish |
    TransportCapabilities.MultiStreamBatch |
    (_options.EnableSingleActiveConsumer ? TransportCapabilities.Ordered : TransportCapabilities.None);
  // Note: Ordered only when SAC is enabled - RabbitMQ doesn't guarantee ordering in multi-consumer scenarios

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQTransportTests.cs:MaxMessageSizeBytes_ReturnsNull_NoEnforcedLimitAsync</tests>
  public long? MaxMessageSizeBytes => null;

  /// <inheritdoc />
  public Task InitializeAsync(CancellationToken cancellationToken = default) {
    ObjectDisposedException.ThrowIf(_disposed, this);

    if (_isInitialized) {
      _logger?.LogDebug("Transport already initialized, skipping");
      return Task.CompletedTask;
    }

    // Verify connection is open
    if (!_connection.IsOpen) {
      throw new InvalidOperationException("RabbitMQ connection is not open");
    }

    _isInitialized = true;
    _logger?.LogInformation("RabbitMQ transport initialized successfully");

    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task PublishAsync(
    IMessageEnvelope envelope,
    TransportDestination destination,
    string? envelopeType = null,
    ReadOnlyMemory<byte>? preSerializedBytes = null,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(envelope);
    ArgumentNullException.ThrowIfNull(destination);

    if (!_isInitialized) {
      throw new InvalidOperationException(TRANSPORT_NOT_INITIALIZED_MESSAGE);
    }

    return _publishCoreAsync(envelope, destination, envelopeType, preSerializedBytes, cancellationToken);
  }

  private async Task _publishCoreAsync(
    IMessageEnvelope envelope,
    TransportDestination destination,
    string? envelopeType,
    ReadOnlyMemory<byte>? preSerializedBytes,
    CancellationToken cancellationToken
  ) {
    var exchangeName = destination.Address;
    var routingKey = destination.RoutingKey ?? "#";

    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
      var messageId = envelope.MessageId;
      _logger.LogDebug(
        "Publishing message {MessageId} to exchange {ExchangeName} with routing key {RoutingKey}",
        messageId,
        exchangeName,
        routingKey
      );
    }

    // Consumer-provisioned entities (phase 6) are verified — never created — BEFORE the
    // publish channel is rented; a missing entity throws UnroutableDestinationException.
    var requiresProvisionedEntity = CommandInboxNaming.RequiresProvisionedEntity(destination);
    if (requiresProvisionedEntity) {
      await _ensureRequiredExchangeExistsAsync(exchangeName, cancellationToken);
    }

    try {
      // Rent channel from pool (RAII pattern - automatically returned on dispose)
      using var pooledChannel = await _channelPool.RentAsync(cancellationToken);
      var channel = pooledChannel.Channel;

      // Declare exchange (cached: only first call per exchange hits the broker; marked
      // destinations were already verified passively above and sit in the same cache)
      if (!requiresProvisionedEntity) {
        await _ensureExchangeDeclaredAsync(channel, exchangeName, cancellationToken);
      }

      // Get envelope type name - prefer provided envelopeType to preserve correct generic type
      // (envelope.GetType() may be MessageEnvelope<object> when loaded from outbox)
#pragma warning disable RS0030 // versioned on purpose: the envelope type the subscriber resolves the message body from (#2267)
      var envelopeTypeName = envelopeType ?? TypeNameFormatter.AssemblyQualifiedName(envelope.GetType());
#pragma warning restore RS0030

      var envelopeRuntimeType = envelope.GetType();

      // Honor the upstream pre-serialized hint when present. The publish-side
      // strategy serializes once (for size measurement + post-serialize hooks
      // like body offload) and hands us the final bytes; we MUST use them as-is
      // to preserve the hook chain's substitutions (e.g., claim envelope when
      // the body was offloaded).
      byte[] body;
      if (preSerializedBytes is { } hint) {
        body = hint.ToArray();
      } else {
        // Serialize envelope using AOT-compatible JsonContextRegistry, via the shared
        // WireEnvelopeSerializer so all wire serialization goes through one path.
        var typeInfo = _jsonOptions.GetTypeInfo(envelopeRuntimeType);

        var serialized = Whizbang.Core.Serialization.WireEnvelopeSerializer.Serialize(
          envelope, typeInfo, Whizbang.Core.Serialization.SerializationOptions.Default);
        body = serialized.Data.ToArray();
      }

      // Create message properties
      var properties = new BasicProperties {
        MessageId = envelope.MessageId.Value.ToString(),
        ContentType = "application/json",
        Persistent = true,
        // Topology arc phase 8.5 — first-enqueue stamp. RabbitMQ has no broker-set equivalent of
        // Azure Service Bus's EnqueuedTime, so the publisher must supply it; it then survives
        // every requeue and the dead-letter exchange, which is what makes age-based poison
        // detection possible on this transport at all.
        Timestamp = _publishTimestamp(),
        Headers = new Dictionary<string, object?>()
      };

      // Add envelope type for deserialization
      properties.Headers[ENVELOPE_TYPE_HEADER] = envelopeTypeName;

      // Add correlation and causation IDs if present
      _setCorrelationAndCausationHeaders(envelope, properties);

      // Control-class lifetime (topology arc phase 9): lift the minted TTL out of the metadata bag
      // into per-message expiry. Unlifted it would fall through to Headers below, where the broker
      // never looks — i.e. a control backlog that still queues forever.
      _applyControlClassTimeToLive(properties, ControlMessageTtl.FromMetadata(destination.Metadata));

      // Add custom metadata (convert JsonElement to RabbitMQ-compatible types)
      if (destination.Metadata != null) {
        foreach (var (key, value) in destination.Metadata) {
          if (string.Equals(key, ControlMessageTtl.METADATA_KEY, StringComparison.Ordinal)) {
            continue;  // lifted above
          }
          properties.Headers[key] = _convertJsonElementToRabbitMqValue(value);
        }
      }

      // Publish message to exchange; it is sent once the broker confirms it.
      using var confirms = new PublisherConfirmWait(_options.PublishConfirmTimeout, _timeProvider, cancellationToken);
      var publish = channel.BasicPublishAsync(
        exchange: exchangeName,
        routingKey: routingKey,
        mandatory: false,
        basicProperties: properties,
        body: body,
        cancellationToken: confirms.Token
      );
      await _untilConfirmedAsync(publish.AsTask(), confirms, exchangeName);

      if (_logger?.IsEnabled(LogLevel.Debug) == true) {
        var messageId = envelope.MessageId;
        _logger.LogDebug(
          "Successfully published message {MessageId} to exchange {ExchangeName}",
          messageId,
          exchangeName
        );
      }
    } catch (AlreadyClosedException ex) {
      // Channel/connection was closed - likely during shutdown or connection failure
      // The message is already persisted to the database (outbox pattern) and will be retried
      _logger?.LogWarning(
        ex,
        "RabbitMQ connection closed while publishing message {MessageId} - message will be retried from outbox",
        envelope.MessageId
      );
      throw new InvalidOperationException(
        $"RabbitMQ connection closed while publishing message {envelope.MessageId}. The message has been persisted and will be retried.",
        ex
      );
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // #1976: rethrown to the outbox, which retries the publish and dead-letters it at the bound, so a Warning.
      _logger?.LogWarning(
        ex,
        "Failed to publish message {MessageId} to exchange {ExchangeName} with routing key {RoutingKey}",
        envelope.MessageId,
        exchangeName,
        routingKey
      );
      throw new InvalidOperationException(
        $"Failed to publish message {envelope.MessageId} to RabbitMQ exchange '{exchangeName}'. See inner exception for details.",
        ex
      );
    }
  }

  /// <inheritdoc />
  public async Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
    IReadOnlyList<BulkPublishItem> items,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(destination);

    if (!_isInitialized) {
      throw new InvalidOperationException(TRANSPORT_NOT_INITIALIZED_MESSAGE);
    }

    if (items.Count == 0) {
      return [];
    }

    var exchangeName = destination.Address;
    var results = new List<BulkPublishItemResult>(items.Count);

    // Consumer-provisioned entities (phase 6) are verified — never created — up front; a
    // missing entity throws UnroutableDestinationException before anything is published.
    var requiresProvisionedEntity = CommandInboxNaming.RequiresProvisionedEntity(destination);
    if (requiresProvisionedEntity) {
      await _ensureRequiredExchangeExistsAsync(exchangeName, cancellationToken);
    }

    try {
      Exception?[] failures;
      using (var pooledChannel = await _channelPool.RentAsync(cancellationToken)) {
        // Declare exchange (cached: only first call per exchange hits the broker; marked
        // destinations were already verified passively above and sit in the same cache)
        if (!requiresProvisionedEntity) {
          await _ensureExchangeDeclaredAsync(pooledChannel.Channel, exchangeName, cancellationToken);
        }
        failures = await _publishPipelinedAsync(pooledChannel.Channel, items, destination, cancellationToken);
      }
      await _publishAloneWhatAClosedChannelLeftAsync(items, failures, destination, requiresProvisionedEntity, cancellationToken);

      for (var i = 0; i < items.Count; i++) {
        results.Add(failures[i] is not { } failure
          ? new BulkPublishItemResult { MessageId = items[i].MessageId, Success = true }
          : new BulkPublishItemResult {
            MessageId = items[i].MessageId,
            Success = false,
            Error = $"{TypeNameFormatter.ForLog(failure.GetType())}: {failure.Message}",
            Reason = TransportFailureClassifier.Classify(failure),
          });
      }
    } catch (AlreadyClosedException ex) {
      _failRemainingItems(items, results, $"AlreadyClosedException: {ex.Message}", TransportFailureClassifier.Classify(ex));
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      _failRemainingItems(items, results, $"{TypeNameFormatter.ForLog(ex.GetType())}: {ex.Message}", TransportFailureClassifier.Classify(ex));
    }

    return results;
  }

  /// <summary>
  /// Sends every item on the channel without waiting for any, then waits for each to be confirmed; null for a confirmed
  /// item, its failure otherwise. RabbitMQ channels are not thread-safe, so issuance stays single-threaded; only the
  /// broker-confirm round-trips overlap.
  /// </summary>
  private async Task<Exception?[]> _publishPipelinedAsync(
      IChannel channel, IReadOnlyList<BulkPublishItem> items, TransportDestination destination, CancellationToken cancellationToken) {
    using var confirms = new PublisherConfirmWait(_options.PublishConfirmTimeout, _timeProvider, cancellationToken);
    var publishes = new Task[items.Count];
    for (var i = 0; i < publishes.Length; i++) {
      publishes[i] = _publishSingleBatchItemAsync(channel, items[i], destination, confirms);
    }
    var failures = new Exception?[publishes.Length];
    try {
      for (var i = 0; i < publishes.Length; i++) {
        try {
          await _untilConfirmedAsync(publishes[i], confirms, destination.Address);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          failures[i] = ex;
        }
      }
      return failures;
    } finally {
      // A canceled call leaves the loop early: no publish may still use the channel once it is back in the pool.
      await Task.WhenAll(publishes).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }

  /// <summary>
  /// The broker refuses some messages (a malformed header, one over its size limit) by closing the channel, and does not say
  /// which. Every unconfirmed item of the batch then fails with it, those of other streams included, and would again on each
  /// retry. So each is sent again by itself, in order: the one at fault fails alone (#3369). One the broker had stored
  /// without confirming is stored twice, as a retry from the outbox would do. It stops when the connection is gone or the
  /// broker is silent, since every further item would fail the same way.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPublisherConfirmTests.cs:PublishBatchAsync_AnItemThatClosesTheChannel_FailsAloneAsync</tests>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/RabbitMQPublisherConfirmIntegrationTests.cs:PublishBatchAsync_AMessageTheBrokerClosesTheChannelFor_FailsAloneAsync</tests>
  private async Task _publishAloneWhatAClosedChannelLeftAsync(
      IReadOnlyList<BulkPublishItem> items, Exception?[] failures, TransportDestination destination, bool requiresProvisionedEntity,
      CancellationToken cancellationToken) {
    if (items.Count == 1) {
      return; // it was sent by itself already
    }
    for (var i = 0; i < failures.Length && _connection.IsOpen; i++) {
      if (failures[i] is not OperationInterruptedException) {
        continue;
      }
      try {
        if (requiresProvisionedEntity) {
          await _ensureRequiredExchangeExistsAsync(destination.Address, cancellationToken);
        }
        using var pooledChannel = await _channelPool.RentAsync(cancellationToken);
        if (!requiresProvisionedEntity) {
          await _ensureExchangeDeclaredAsync(pooledChannel.Channel, destination.Address, cancellationToken);
        }
        failures[i] = (await _publishPipelinedAsync(pooledChannel.Channel, [items[i]], destination, cancellationToken))[0];
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        failures[i] = ex;
      }
      if (failures[i] is TimeoutException) {
        return;
      }
    }
  }

  /// <summary>
  /// Publishes a single item within a batch, serializing and setting message properties.
  /// </summary>
  private async Task _publishSingleBatchItemAsync(
    IChannel channel,
    BulkPublishItem item,
    TransportDestination destination,
    PublisherConfirmWait confirms
  ) {
    var routingKey = item.RoutingKey ?? destination.RoutingKey ?? "#";
    var envelope = item.Envelope;
#pragma warning disable RS0030 // versioned on purpose: the envelope type the subscriber resolves the message body from (#2267)
    var envelopeTypeName = item.EnvelopeType ?? TypeNameFormatter.AssemblyQualifiedName(envelope.GetType());
#pragma warning restore RS0030
    var envelopeRuntimeType = envelope.GetType();

    // Honor per-item pre-serialized hint when present (avoids double-serialize
    // when the publish strategy ran the post-serialize hook chain).
    byte[] body;
    if (item.PreSerializedBytes is { } hint) {
      body = hint.ToArray();
    } else {
      var typeInfo = _jsonOptions.GetTypeInfo(envelopeRuntimeType);
      var serialized = Whizbang.Core.Serialization.WireEnvelopeSerializer.Serialize(
        envelope, typeInfo, Whizbang.Core.Serialization.SerializationOptions.Default);
      body = serialized.Data.ToArray();
    }

    var properties = new BasicProperties {
      MessageId = envelope.MessageId.Value.ToString(),
      ContentType = "application/json",
      Persistent = true,
      // Phase 8.5 first-enqueue stamp — see the single-publish path.
      Timestamp = _publishTimestamp(),
      Headers = new Dictionary<string, object?>()
    };

    properties.Headers[ENVELOPE_TYPE_HEADER] = envelopeTypeName;

    _setCorrelationAndCausationHeaders(envelope, properties);

    // Control-class lifetime (topology arc phase 9): per-item stamp wins over the shared
    // destination's, matching the collide-by-overwrite contract PerItemMetadata already documents.
    _applyControlClassTimeToLive(
      properties, ControlMessageTtl.Resolve(item.PerItemMetadata, destination.Metadata));

    if (destination.Metadata != null) {
      foreach (var (key, value) in destination.Metadata) {
        if (string.Equals(key, ControlMessageTtl.METADATA_KEY, StringComparison.Ordinal)) {
          continue;  // lifted above
        }
        properties.Headers[key] = _convertJsonElementToRabbitMqValue(value);
      }
    }

    // Per-item metadata overrides shared destination metadata for the same key
    // (e.g., whizbang.body-size, whizbang.is-claim) — that's the contract.
    if (item.PerItemMetadata != null) {
      foreach (var (key, value) in item.PerItemMetadata) {
        if (string.Equals(key, ControlMessageTtl.METADATA_KEY, StringComparison.Ordinal)) {
          continue;  // lifted above
        }
        properties.Headers[key] = _convertJsonElementToRabbitMqValue(value);
      }
    }

    await channel.BasicPublishAsync(
      exchange: destination.Address,
      routingKey: routingKey,
      mandatory: false,
      basicProperties: properties,
      body: body,
      cancellationToken: confirms.Token
    );
    confirms.Heard();
  }

  /// <summary>
  /// The AMQP first-enqueue stamp applied to every publish (topology arc phase 8.5). AMQP
  /// timestamps are whole unix seconds — sub-second precision is not available on the wire and is
  /// irrelevant to a threshold measured in tens of minutes.
  /// </summary>
  private AmqpTimestamp _publishTimestamp() => new(_timeProvider.GetUtcNow().ToUnixTimeSeconds());

  /// <summary>
  /// Applies a minted control-class lifetime as AMQP per-message expiry (topology arc phase 9).
  /// The wire encoding is a millisecond count as a string; a null or non-positive lifetime leaves
  /// <c>Expiration</c> unset, which is the pre-phase-9 wire shape exactly. Every lifetime fits:
  /// the longest <see cref="TimeSpan"/> is <see cref="long.MaxValue"/> ticks, which is ten thousand
  /// times fewer milliseconds, so the count is whole milliseconds with no saturation to decide.
  /// </summary>
  private static void _applyControlClassTimeToLive(BasicProperties properties, TimeSpan? timeToLive) {
    if (timeToLive is not { } lifetime || lifetime <= TimeSpan.Zero) {
      return;
    }

    var milliseconds = lifetime.Ticks / TimeSpan.TicksPerMillisecond;
    properties.Expiration = milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// Sets correlation and causation ID headers on message properties from the envelope.
  /// </summary>
  private static void _setCorrelationAndCausationHeaders(IMessageEnvelope envelope, BasicProperties properties) {
    var correlationId = envelope.GetCorrelationId();
    if (correlationId != null) {
      properties.CorrelationId = correlationId.Value.Value.ToString();
    }

    var causationId = envelope.GetCausationId();
    if (causationId != null) {
      properties.Headers!["CausationId"] = causationId.Value.Value.ToString();
    }
  }

  /// <summary>
  /// Adds failure results for all items not yet recorded in the results list.
  /// </summary>
  private static void _failRemainingItems(
    IReadOnlyList<BulkPublishItem> items,
    List<BulkPublishItemResult> results,
    string error,
    MessageFailureReason reason
  ) {
    var failedIds = items.Select(i => i.MessageId).Except(results.Select(r => r.MessageId)).ToList();
    foreach (var id in failedIds) {
      results.Add(new BulkPublishItemResult {
        MessageId = id,
        Success = false,
        Error = error,
        Reason = reason,
      });
    }
  }

  /// <inheritdoc />
  /// <inheritdoc />
  /// <docs>messaging/transports/rabbitmq#batch-subscribe</docs>
  public Task<ISubscription> SubscribeBatchAsync(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    TransportBatchOptions batchOptions,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(batchHandler);
    ArgumentNullException.ThrowIfNull(destination);
    ArgumentNullException.ThrowIfNull(batchOptions);

    if (!_isInitialized) {
      throw new InvalidOperationException(TRANSPORT_NOT_INITIALIZED_MESSAGE);
    }

    return _subscribeBatchCoreAsync(batchHandler, destination, batchOptions, cancellationToken);
  }

  /// <summary>
  /// Pending message with a COPIED body. BasicDeliverEventArgs.Body is a ReadOnlyMemory&lt;byte&gt;
  /// backed by a shared buffer that RabbitMQ recycles after ReceivedAsync returns Task.CompletedTask.
  /// We must copy the body before the buffer is recycled.
  /// </summary>
  internal readonly record struct PendingRabbitMessage(IChannel Channel, BasicDeliverEventArgs Args, byte[] BodyCopy, string QueueName);

  private async Task<ISubscription> _subscribeBatchCoreAsync(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    TransportDestination destination,
    TransportBatchOptions batchOptions,
    CancellationToken cancellationToken
  ) {
    var exchangeName = destination.Address;
    var queueName = _resolveQueueName(destination, exchangeName);
    var routingPatterns = _getRoutingPatterns(destination);

    _logSubscriptionCreation(exchangeName, queueName, routingPatterns);

    try {
      return await _createBatchSubscriptionAsync(batchHandler, exchangeName, queueName, routingPatterns, batchOptions, cancellationToken);
    } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
      return _throwTimeoutException(exchangeName, queueName, ex);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      return _throwSubscriptionException(exchangeName, queueName, ex);
    }
  }

  /// <summary>
  /// Creates a batch subscription: channel + infrastructure + batch collector + consumer.
  /// ReceivedAsync enqueues raw args and returns immediately (non-blocking).
  /// Flush callback: deserialize → handler → per-message ACK/NACK.
  /// </summary>
  private async Task<ISubscription> _createBatchSubscriptionAsync(
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    string exchangeName,
    string queueName,
    List<string> routingPatterns,
    TransportBatchOptions batchOptions,
    CancellationToken cancellationToken
  ) {
    var channel = await _setupChannelAndInfrastructureAsync(
      exchangeName, queueName, routingPatterns, cancellationToken);

    RabbitMQSubscription? subscription = null;

    var collector = new TransportBatchCollector<PendingRabbitMessage>(
      batchOptions,
      batch => FlushBatchAsync(batch, batchHandler, subscription, queueName),
      _timeProvider
    );

    var consumer = new AsyncEventingBasicConsumer(channel);

    consumer.ReceivedAsync += (_, args) => {
      if (subscription is { IsActive: false }) {
        return NackPausedMessageAsync(channel, args, queueName);
      }

      // Copy body BEFORE returning — RabbitMQ recycles the buffer after this handler returns
      var bodyCopy = args.Body.ToArray();
      collector.Enqueue(new PendingRabbitMessage(channel, args, bodyCopy, queueName));
      return Task.CompletedTask; // Non-blocking — lets ConsumerDispatchConcurrency=1 dispatch next immediately
    };

    var consumerTag = await _startConsumingOrReleaseAsync(channel, queueName, consumer, cancellationToken);

    // A pause cancels this consumer and a resume starts another on the same channel (#2406).
    subscription = new RabbitMQSubscription(channel, queueName, consumerTag, _logger) {
      RestartConsuming = () => _consumeAsync(channel, queueName, consumer, CancellationToken.None),
    };

    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
      _logger.LogDebug(
        "Created batch subscription for exchange {ExchangeName}, queue {QueueName} (BatchSize={BatchSize}, SlideMs={SlideMs}, MaxWaitMs={MaxWaitMs})",
        exchangeName, queueName, batchOptions.BatchSize, batchOptions.SlideMs, batchOptions.MaxWaitMs);
    }

    return subscription;
  }

  /// <summary>
  /// Flush callback for batch collector. Deserializes all messages, calls handler,
  /// then ACKs each message individually (multiple=false to avoid PRECONDITION_FAILED
  /// with AutorecoveringChannel).
  /// </summary>
  internal async Task FlushBatchAsync(
    IReadOnlyList<PendingRabbitMessage> pendingMessages,
    Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
    RabbitMQSubscription? subscription,
    string queueName
  ) {
    if (pendingMessages.Count == 0) {
      return;
    }

    // If subscription paused, NACK all with requeue
    if (subscription is { IsActive: false }) {
      await _nackAllPausedMessagesAsync(pendingMessages);
      return;
    }

    var (deserialized, successfulPending) = await _deserializePendingMessagesAsync(pendingMessages);
    if (deserialized.Count == 0) {
      return;
    }

    try {
      await batchHandler(deserialized, CancellationToken.None);
      await _ackSuccessfulMessagesAsync(successfulPending);

      if (_logger?.IsEnabled(LogLevel.Debug) == true) {
        _logger.LogDebug("Processed batch of {BatchSize} messages from queue {QueueName}", deserialized.Count, queueName);
      }
    } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
      _logger?.LogWarning(ex,
        "RabbitMQ channel closed while processing batch from queue {QueueName} — messages will be redelivered", queueName);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // #1976: the batch is requeued for redelivery, so the failed attempt is a Warning.
      _logger?.LogWarning(ex,
        "Error processing batch of {BatchSize} messages from queue {QueueName} — NACKing for redelivery", deserialized.Count, queueName);
      await _nackFailedBatchAsync(successfulPending, ex);
    }
  }

  /// <summary>Pausing subscription path: NACK every pending message with requeue. Channel-closed
  /// exceptions are swallowed — RabbitMQ redelivers automatically.</summary>
  private async Task _nackAllPausedMessagesAsync(IReadOnlyList<PendingRabbitMessage> pendingMessages) {
    foreach (var pending in pendingMessages) {
      try {
        await NackPausedMessageAsync(pending.Channel, pending.Args, pending.QueueName);
      } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
        // Channel closed — message will be redelivered automatically
      }
    }
  }

  /// <summary>
  /// Runs the receive decision (<see cref="_receiveAsync"/>) on each pending RabbitMQ message, the same one the
  /// single-message path runs (#3316). A message the decision settles (quarantined, or not a readable envelope) is left
  /// out of the batch; a message whose decision throws is nacked on its own, as a single failing message is, so it
  /// never fails its neighbors; channel-closed exceptions are logged and the message is dropped (RabbitMQ will
  /// redeliver). Returns the transport messages and their backing pending records for later ACK.
  /// </summary>
  private async Task<(List<TransportMessage> Deserialized, List<PendingRabbitMessage> SuccessfulPending)>
      _deserializePendingMessagesAsync(IReadOnlyList<PendingRabbitMessage> pendingMessages) {
    var deserialized = new List<TransportMessage>(pendingMessages.Count);
    var successfulPending = new List<PendingRabbitMessage>(pendingMessages.Count);

    foreach (var pending in pendingMessages) {
      try {
        if (await _receiveAsync(pending.Channel, pending.Args, pending.BodyCopy, pending.QueueName) is not { } received) {
          continue;
        }
        deserialized.Add(received);
        successfulPending.Add(pending);
      } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
        _logger?.LogWarning(ex,
          "RabbitMQ channel closed while deserializing message {MessageId} from queue {QueueName}",
          pending.Args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID, pending.QueueName);
      } catch (Exception ex) {
        // A flush that throws is re-queued whole by the batch collector, so one message whose decision throws (a
        // custom poison detector, say) would hold every neighbor in its batch unsettled forever.
        await _handleMessageFailureAsync(pending.Channel, pending.Args, pending.QueueName, ex);
      }
    }

    return (deserialized, successfulPending);
  }

  /// <summary>Per-message ACK with multiple=false (required for AutorecoveringChannel).
  /// Channel-closed exceptions are logged — RabbitMQ will redeliver the unacked message.</summary>
  private async Task _ackSuccessfulMessagesAsync(IReadOnlyList<PendingRabbitMessage> successfulPending) {
    foreach (var pending in successfulPending) {
      try {
        await pending.Channel.BasicAckAsync(pending.Args.DeliveryTag, multiple: false, CancellationToken.None);
      } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
        _logger?.LogWarning(ex,
          "RabbitMQ channel closed while ACKing message {MessageId} from queue {QueueName} — will be redelivered",
          pending.Args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID, pending.QueueName);
      }
    }
  }

  /// <summary>Error-path NACK for each previously successful pending message: requeued for another delivery, or, once
  /// it has reached <see cref="RabbitMQOptions.MaxDeliveryAttempts"/>, sent to the queue's dead-letter exchange, exactly
  /// as a single failing message is (#2871). Channel-closed exceptions are swallowed: RabbitMQ redelivers automatically.</summary>
  private async Task _nackFailedBatchAsync(IReadOnlyList<PendingRabbitMessage> successfulPending, Exception ex) {
    foreach (var pending in successfulPending) {
      var deliveryCount = _deliveryCount(pending.Args);
      var exhausted = deliveryCount >= _options.MaxDeliveryAttempts;
      if (exhausted) {
        _logger?.LogWarning(
          ex,
          "NACK reason: Batch handler exception after max delivery attempts ({DeliveryCount}/{MaxAttempts}) for message {MessageId} from queue {QueueName} - sending to dead letter queue",
          deliveryCount,
          _options.MaxDeliveryAttempts,
          pending.Args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
          pending.QueueName);
      }
      try {
        await pending.Channel.BasicNackAsync(pending.Args.DeliveryTag, multiple: false, requeue: !exhausted, CancellationToken.None);
      } catch (Exception nackEx) when (RabbitMQChannelClosure.IsChannelGone(nackEx)) {
        // Channel closed — message will be redelivered automatically
      }
    }
  }

  // Keep SubscribeAsync as internal for backward compat during migration
  internal Task<ISubscription> SubscribeAsync(
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    ArgumentNullException.ThrowIfNull(handler);
    ArgumentNullException.ThrowIfNull(destination);

    if (!_isInitialized) {
      throw new InvalidOperationException(TRANSPORT_NOT_INITIALIZED_MESSAGE);
    }

    return _subscribeCoreAsync(handler, destination, cancellationToken);
  }

  private async Task<ISubscription> _subscribeCoreAsync(
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    TransportDestination destination,
    CancellationToken cancellationToken
  ) {
    var exchangeName = destination.Address;
    var queueName = _resolveQueueName(destination, exchangeName);
    var routingPatterns = _getRoutingPatterns(destination);

    _logSubscriptionCreation(exchangeName, queueName, routingPatterns);

    try {
      return await _createSubscriptionAsync(handler, exchangeName, queueName, routingPatterns, cancellationToken);
    } catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) {
      return _throwTimeoutException(exchangeName, queueName, ex);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      return _throwSubscriptionException(exchangeName, queueName, ex);
    }
  }

  /// <summary>
  /// Resolves the queue name from options or destination metadata.
  /// </summary>
  private string _resolveQueueName(TransportDestination destination, string exchangeName) {
    var subscriberName = _getSubscriberName(destination);
    if (_options.DefaultQueueName is null && subscriberName is null) {
      throw new InvalidOperationException(
        "SubscriberName is required in destination metadata for deterministic queue naming. " +
        "Configure SubscriberName when building TransportDestination, or set RabbitMQOptions.DefaultQueueName. " +
        $"Exchange: '{exchangeName}'");
    }

    return _options.DefaultQueueName ?? $"{subscriberName}-{exchangeName}";
  }

  /// <summary>
  /// Logs subscription creation details if debug logging is enabled.
  /// </summary>
  private void _logSubscriptionCreation(string exchangeName, string queueName, List<string> routingPatterns) {
    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
      var routingPatternsStr = string.Join(", ", routingPatterns);
      _logger.LogDebug(
        "Creating subscription for exchange {ExchangeName}, queue {QueueName}, routing patterns [{RoutingPatterns}]",
        exchangeName,
        queueName,
        routingPatternsStr
      );
    }
  }

  /// <summary>
  /// Creates the subscription by setting up infrastructure, consumer, and starting consumption.
  /// </summary>
  private async Task<ISubscription> _createSubscriptionAsync(
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    string exchangeName,
    string queueName,
    List<string> routingPatterns,
    CancellationToken cancellationToken
  ) {
    var channel = await _setupChannelAndInfrastructureAsync(
      exchangeName, queueName, routingPatterns, cancellationToken);

    var consumer = new AsyncEventingBasicConsumer(channel);
    RabbitMQSubscription? subscription = null;

    consumer.ReceivedAsync += (_, args) =>
      _onMessageReceivedAsync(channel, args, handler, subscription, queueName, cancellationToken);

    var consumerTag = await _startConsumingOrReleaseAsync(channel, queueName, consumer, cancellationToken);

    // A pause cancels this consumer and a resume starts another on the same channel (#2406).
    subscription = new RabbitMQSubscription(channel, queueName, consumerTag, _logger) {
      RestartConsuming = () => _consumeAsync(channel, queueName, consumer, CancellationToken.None),
    };

    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
      _logger.LogDebug(
        "Created subscription for exchange {ExchangeName}, queue {QueueName}, consumer tag {ConsumerTag}",
        exchangeName,
        queueName,
        consumerTag
      );
    }

    return subscription;
  }

  /// <summary>
  /// Handles a received message: checks subscription state, deserializes, invokes handler, and acks/nacks.
  /// </summary>
  private async Task _onMessageReceivedAsync(
    IChannel channel,
    BasicDeliverEventArgs args,
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    RabbitMQSubscription? subscription,
    string queueName,
    CancellationToken cancellationToken
  ) {
    try {
      if (subscription is { IsActive: false }) {
        await NackPausedMessageAsync(channel, args, queueName);
        return;
      }

      await _processMessageAsync(channel, args, handler, queueName, cancellationToken);
    } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
      _logger?.LogWarning(
        ex,
        "RabbitMQ channel closed/disposed while processing message {MessageId} from queue {QueueName} - message will be redelivered",
        args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
        queueName
      );
    }
  }

  /// <summary>Starts <paramref name="consumer"/> on <paramref name="queueName"/> under a fresh consumer tag.</summary>
  private static Task<string> _consumeAsync(
      IChannel channel, string queueName, AsyncEventingBasicConsumer consumer, CancellationToken cancellationToken) =>
    channel.BasicConsumeAsync(
      queue: queueName,
      autoAck: false,
      consumerTag: $"{queueName}-{TrackedGuid.New().Value:N}",
      noLocal: false,
      exclusive: false,
      arguments: null,
      consumer: consumer,
      cancellationToken: cancellationToken
    );

  /// <summary>
  /// Nacks a message when the subscription is paused, requeueing for later delivery.
  /// Tolerates a closed/disposed channel — happens during shutdown when the consumer
  /// receives one last delivery between subscription pause and channel teardown. The
  /// broker's own redelivery mechanism handles the unacked message.
  /// </summary>
  internal async Task NackPausedMessageAsync(IChannel channel, BasicDeliverEventArgs args, string queueName) {
    _logger?.LogWarning(
      "NACK reason: Subscription paused - requeueing message {MessageId} from queue {QueueName}",
      args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
      queueName
    );
    try {
      await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true);
    } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
      _logger?.LogWarning(
        ex,
        "RabbitMQ channel closed/disposed while NACKing paused message {MessageId} from queue {QueueName} — broker will redeliver",
        args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
        queueName
      );
    }
  }

  /// <summary>
  /// Deserializes and processes a single message, acking on success and handling failures.
  /// </summary>
  private async Task _processMessageAsync(
    IChannel channel,
    BasicDeliverEventArgs args,
    Func<IMessageEnvelope, string?, CancellationToken, Task> handler,
    string queueName,
    CancellationToken cancellationToken
  ) {
    try {
      if (await _receiveAsync(channel, args, args.Body, queueName) is not { } received) {
        return;
      }

      // #1720: no ack-and-skip for a payload no local consumer takes. The handler stores it first and any skip is
      // decided after storage, where it is durable and inspectable; acking it here left no row anywhere.
      await handler(received.Envelope, received.EnvelopeType, cancellationToken);
      await channel.BasicAckAsync(args.DeliveryTag, multiple: false, CancellationToken.None);

      if (_logger?.IsEnabled(LogLevel.Debug) == true) {
        _logger.LogDebug(
          "Processed message {MessageId} from queue {QueueName}",
          args.BasicProperties.MessageId,
          queueName
        );
      }
    } catch (Exception ex) when (ex is not AlreadyClosedException) {
      await _handleMessageFailureAsync(channel, args, queueName, ex);
    }
  }

  /// <summary>
  /// The receive decision, run on every delivery by both subscription paths, the batch one production subscribes with
  /// and the single-message one (#3316), as Azure Service Bus runs its one decision on both of its paths. The poison
  /// gate runs FIRST, on broker metadata alone: a message held hostage by a redelivery storm may be perfectly
  /// well-formed, so it cannot sit behind deserialization or the no-consumer filter. Quarantine is
  /// <c>BasicNack(requeue: false)</c>, which routes to the queue's dead-letter exchange; requeueing would re-arm the
  /// loop. Then the body is read, and a body that is not a readable envelope is dead-lettered.
  /// <para>
  /// Each settlement here names its own delivery tag with <c>multiple: false</c>, so the later per-tag ACKs of the
  /// rest of a batch never settle a quarantined tag as well. The message that proceeds costs no broker round trip.
  /// </para>
  /// </summary>
  /// <param name="channel">The channel the message was delivered on, which settles it.</param>
  /// <param name="args">The delivery, for its tag and broker metadata.</param>
  /// <param name="body">The body: the delivery's own on the single-message path, the copy taken at receive on the
  /// batch path (the delivery's buffer is recycled once the receive callback returns).</param>
  /// <param name="queueName">The queue it was delivered from.</param>
  /// <returns>The message to hand to the handler, or <see langword="null"/> when the decision already settled it.</returns>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPoisonQuarantineTests.cs:DeliverBatch_OnePoisonedMessage_DeadLettersOnlyItAndHandsOnTheRestAsync</tests>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Component.Tests/RabbitMQPoisonQuarantineTests.cs:Deliver_DetectorQuarantines_NacksWithoutRequeueToTheDeadLetterExchangeAsync</tests>
  private async Task<TransportMessage?> _receiveAsync(
      IChannel channel, BasicDeliverEventArgs args, ReadOnlyMemory<byte> body, string queueName) {
    if (await TryQuarantinePoisonAsync(channel, args, queueName)) {
      return null;
    }

    var envelope = _deserializeBody(args, body.Span, out var envelopeTypeName, out var receivedPayload);
    if (envelope == null) {
      await NackDeserializationFailureAsync(channel, args, queueName);
      return null;
    }
    return new TransportMessage(envelope, envelopeTypeName) { ReceivedPayload = receivedPayload };
  }

  /// <summary>
  /// Topology arc phase 8.5 — asks Core's poison detector whether this delivery must be
  /// quarantined, and executes the verdict with RabbitMQ's native mechanism:
  /// <c>BasicNackAsync(requeue: false)</c>, which routes the message to the queue's dead-letter
  /// exchange (the per-namespace DLQ the existing dead-letter drainer replays).
  /// <para>
  /// <b>Capability honesty.</b> RabbitMQ's message timestamp is PUBLISHER-set, unlike Azure
  /// Service Bus's broker-set <c>EnqueuedTime</c>. Whizbang stamps its own publishes, so
  /// Whizbang-to-Whizbang traffic has a trustworthy first-enqueue time that survives requeue and
  /// the dead-letter exchange — but a message from a foreign publisher, or from a build predating
  /// this phase, arrives without one. On that surface layer 1 CANNOT work, so the transport
  /// declares the surface incapable (health-visible warning) and detection degrades to layer 2's
  /// durable observation counting. It never treats an absent stamp as an infinitely old message,
  /// and it never goes quietly inert — silence is precisely how the delivery-count valve failed.
  /// </para>
  /// <para>
  /// Since issue #1663 the default detector never quarantines on age: an aged message is accepted
  /// and reported with <see cref="IPoisonMessageDetector.RecordAgedOnReceive"/>, and a redelivery
  /// loop is bounded after storage by durable observations. A custom detector's quarantine verdict
  /// is still executed here.
  /// </para>
  /// </summary>
  /// <returns><c>true</c> when the message was quarantined and the caller must stop.</returns>
  internal async Task<bool> TryQuarantinePoisonAsync(
      IChannel channel, BasicDeliverEventArgs args, string queueName) {
    if (_poisonDetector is null) {
      return false;
    }

    var messageId = args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID;
    var unixSeconds = args.BasicProperties.Timestamp.UnixTime;
    var hasTrustworthyAge = unixSeconds > 0;

    // Report only on CHANGE. This runs per message on the receive hot path and the capability state
    // is a shared dictionary; an unconditional write per delivery would turn a diagnostic into a
    // contention point. A lock-free read keeps steady state to one lookup.
    if (!_reportedAgeCapability.TryGetValue(queueName, out var previousCapability)
        || previousCapability != hasTrustworthyAge) {
      _reportedAgeCapability[queueName] = hasTrustworthyAge;
      _poisonDetector.ReportAgeCapability(RABBITMQ_TRANSPORT_TAG, queueName, hasTrustworthyAge);
    }

    var context = new PoisonEvaluationContext(
      MessageId: messageId,
      FirstEnqueuedAt: hasTrustworthyAge ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds) : null,
      // RabbitMQ exposes no delivery counter on a classic queue — `redelivered` is a boolean, so
      // the best honest reading is 1 or 2. Carried for telemetry only: the default detector never
      // acts on it (that counter is exactly what this phase stopped trusting).
      BrokerDeliveryCount: args.Redelivered ? 2 : 1,
      DurableObservationCount: null,
      Now: _timeProvider.GetUtcNow());

    var verdict = _poisonDetector.Evaluate(context);
    if (!verdict.ShouldQuarantine) {
      // Issue #1663: an aged message is accepted, never quarantined on age; report it so a backlog
      // stays visible. No-op for every other proceed verdict.
      _poisonDetector.RecordAgedOnReceive(
        PoisonQuarantineGate.Receive, verdict, context,
        new Dictionary<string, object?> {
          ["transport"] = RABBITMQ_TRANSPORT_TAG,
          ["queue"] = queueName,
        });
      return false;
    }

    _poisonDetector.RecordQuarantine(
      PoisonQuarantineGate.Receive, verdict, context,
      new Dictionary<string, object?> {
        ["transport"] = RABBITMQ_TRANSPORT_TAG,
        ["queue"] = queueName,
      });

    _logger?.LogWarning(
      "NACK reason: Poison quarantine ({PoisonReason}) for message {MessageId} from queue {QueueName} "
      + "- sending to dead letter exchange. {Detail}",
      verdict.Reason, messageId, queueName, verdict.Detail);

    try {
      await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: false);
    } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
      _logger?.LogWarning(
        ex,
        "RabbitMQ channel closed/disposed while quarantining poison message {MessageId} from queue "
        + "{QueueName} — broker will redeliver and the quarantine re-evaluates",
        messageId, queueName);
    }
    return true;
  }

  /// <summary>
  /// Nacks a message that failed deserialization, sending it to the dead letter queue.
  /// Tolerates a closed/disposed channel — same shutdown-race rationale as
  /// <see cref="NackPausedMessageAsync"/>.
  /// </summary>
  internal async Task NackDeserializationFailureAsync(IChannel channel, BasicDeliverEventArgs args, string queueName) {
    _logger?.LogWarning(
      "NACK reason: Deserialization failed for message {MessageId} from queue {QueueName} - sending to dead letter queue",
      args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
      queueName
    );
    try {
      await channel.BasicNackAsync(args.DeliveryTag, false, false);
    } catch (Exception ex) when (RabbitMQChannelClosure.IsChannelGone(ex)) {
      _logger?.LogWarning(
        ex,
        "RabbitMQ channel closed/disposed while NACKing deserialization failure for message {MessageId} from queue {QueueName}",
        args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
        queueName
      );
    }
  }

  /// <summary>
  /// Throws an InvalidOperationException for RabbitMQ operation timeouts.
  /// </summary>
  private ISubscription _throwTimeoutException(string exchangeName, string queueName, OperationCanceledException ex) {
    _logger?.LogError(
      ex,
      "RabbitMQ operation timed out while creating subscription for exchange {ExchangeName}, queue {QueueName}",
      exchangeName,
      queueName
    );
    throw new InvalidOperationException(
      $"RabbitMQ operation timed out while creating subscription for exchange '{exchangeName}', queue '{queueName}'. This may indicate network issues or broker unavailability.",
      ex
    );
  }

  /// <summary>
  /// Throws an InvalidOperationException for subscription creation failures.
  /// </summary>
  private ISubscription _throwSubscriptionException(string exchangeName, string queueName, Exception ex) {
    _logger?.LogError(
      ex,
      "Failed to create subscription for exchange {ExchangeName}, queue {QueueName}",
      exchangeName,
      queueName
    );
    throw new InvalidOperationException(
      $"Failed to create RabbitMQ subscription for exchange '{exchangeName}', queue '{queueName}'. See inner exception for details.",
      ex
    );
  }

  /// <inheritdoc />
  public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
    IMessageEnvelope requestEnvelope,
    TransportDestination destination,
    CancellationToken cancellationToken = default
  ) where TRequest : notnull where TResponse : notnull {
    ObjectDisposedException.ThrowIf(_disposed, this);

    // Request/response not supported in initial implementation
    throw new NotSupportedException(
      "Request/response pattern is not supported by RabbitMQ transport in v0.1.0. " +
      "Use publish/subscribe pattern instead."
    );
  }

  /// <summary>
  /// Creates and configures a channel with exchange, queue declarations, and bindings.
  /// </summary>
  private async Task<IChannel> _setupChannelAndInfrastructureAsync(
    string exchangeName,
    string queueName,
    List<string> routingPatterns,
    CancellationToken cancellationToken
  ) {
    var channel = await _openConsumerChannelAsync(cancellationToken);

    // Delegates to RabbitMQEntityProvisioning — the ONE code path shared with the
    // manifest-driven DARK provisioning (phase 5) so exchange/queue arguments and binding
    // shapes can never drift between subscribe-time and boot-time provisioning.
    IChannel live;
    try {
      live = await RabbitMQEntityProvisioning.DeclareSubscriptionInfrastructureAsync(
        channel, _openConsumerChannelAsync, _options, exchangeName, queueName, routingPatterns, _logger, cancellationToken);
    } catch {
      // #3404: the consumer worker subscribes again after a failure, so a channel each failed attempt kept open would
      // pile up on the connection for as long as the broker stays slow.
      _releaseFailedAttemptChannel(channel, queueName);
      throw;
    }
    if (!ReferenceEquals(live, channel)) {
      // #2421: the broker closed the first channel when it refused a queue an earlier version declared; the queue was
      // declared again on a fresh consumer channel, which this subscription consumes on.
      channel.Dispose();
    }

    // The helper declares the DLQ under this same option; the transport still has to REMEMBER
    // the name, because ActiveDeadLetterQueues is what the fleet dead-letter drainer enumerates
    // on every pass. Extracting the declaration must not take the bookkeeping with it —
    // otherwise queues declared at subscribe time never get their broker DLQ drained.
    if (_options.AutoDeclareDeadLetterExchange) {
      _declaredDeadLetterQueues.TryAdd(RabbitMQEntityProvisioning.DeadLetterQueueName(queueName), 0);
    }

    return live;
  }

  /// <summary>A consumer channel: opened on the connection with this transport's prefetch.</summary>
  private async Task<IChannel> _openConsumerChannelAsync(CancellationToken cancellationToken) {
    var channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken);
    try {
      await channel.BasicQosAsync(
        prefetchSize: 0,
        prefetchCount: _options.PrefetchCount,
        global: false,
        cancellationToken: cancellationToken
      );
    } catch {
      // #3404: the channel is open; a failed prefetch must not leave it open on the connection.
      _releaseFailedAttemptChannel(channel, queueName: null);
      throw;
    }
    return channel;
  }

  /// <summary>
  /// Starts consuming on a channel a subscribe attempt opened, releasing the channel when the consume fails (#3404).
  /// </summary>
  private async Task<string> _startConsumingOrReleaseAsync(
      IChannel channel, string queueName, AsyncEventingBasicConsumer consumer, CancellationToken cancellationToken) {
    try {
      return await _consumeAsync(channel, queueName, consumer, cancellationToken);
    } catch {
      _releaseFailedAttemptChannel(channel, queueName);
      throw;
    }
  }

  /// <summary>
  /// Releases the channel of a subscribe attempt that failed (#3404). The attempt's own failure is what the caller must
  /// see, so a channel that cannot be released is logged by queue and the attempt's failure is rethrown by the caller.
  /// </summary>
  private void _releaseFailedAttemptChannel(IChannel channel, string? queueName) {
    try {
      channel.Dispose();
    } catch (Exception ex) {
      _logger?.LogWarning(ex,
        "Could not release the channel of a failed subscribe attempt for queue {QueueName}; the subscribe failure is reported instead",
        queueName ?? "(not yet named)");
    }
  }

  /// <summary>
  /// Extracts the routing patterns from destination metadata.
  /// Returns multiple patterns for creating multiple bindings.
  /// </summary>
  private static List<string> _getRoutingPatterns(TransportDestination destination) {
    // Try "RoutingPatterns" (plural) first - set by SharedTopicInboxStrategy
    if (destination.Metadata?.TryGetValue("RoutingPatterns", out var patternsValue) == true
        && patternsValue.ValueKind == System.Text.Json.JsonValueKind.Array) {
      var patterns = new List<string>();
      foreach (var item in patternsValue.EnumerateArray()) {
        var pattern = item.GetString();
        if (!string.IsNullOrEmpty(pattern)) {
          patterns.Add(pattern);
        }
      }
      if (patterns.Count > 0) {
        return patterns;
      }
    }

    // Fallback: Try "RoutingPattern" (singular)
    if (destination.Metadata?.TryGetValue("RoutingPattern", out var patternValue) == true) {
      var patternStr = patternValue.ToString();
      if (!string.IsNullOrEmpty(patternStr)) {
        return [patternStr];
      }
    }

    // Fallback: Check if RoutingKey contains comma-separated patterns
    if (!string.IsNullOrEmpty(destination.RoutingKey) && destination.RoutingKey.Contains(',')) {
      return [.. destination.RoutingKey.Split(',', StringSplitOptions.RemoveEmptyEntries)];
    }

    // Default: match all
    return ["#"];
  }

  /// <summary>
  /// Extracts the SubscriberName from destination metadata for deterministic queue naming.
  /// Returns null if not found or empty/whitespace.
  /// </summary>
  /// <param name="destination">The transport destination containing metadata</param>
  /// <returns>The subscriber name, or null if not found</returns>
  private static string? _getSubscriberName(TransportDestination destination) {
    if (destination.Metadata?.TryGetValue("SubscriberName", out var subscriberNameValue) == true
        && subscriberNameValue.ValueKind == System.Text.Json.JsonValueKind.String) {
      var name = subscriberNameValue.GetString();
      if (!string.IsNullOrWhiteSpace(name)) {
        return name;
      }
    }
    return null;
  }

  /// <summary>
  /// Reads a delivery's body as an envelope, for both subscription paths (<see cref="_receiveAsync"/>).
  /// </summary>
  private IMessageEnvelope? _deserializeBody(
      BasicDeliverEventArgs args, ReadOnlySpan<byte> body, out string? envelopeTypeName, out JsonElement? receivedPayload) {
    envelopeTypeName = null;
    receivedPayload = null;

    if (body.Length == 0) {
      _logger?.LogError("Message {MessageId} has an empty body; skipping",
        args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID);
      return null;
    }

    var json = Encoding.UTF8.GetString(body);

    if (string.IsNullOrWhiteSpace(json) || json[0] == '\0') {
      var hex = Convert.ToHexString(body[..Math.Min(8, body.Length)]);
      _logger?.LogError("Message {MessageId} body is not valid JSON (starts with 0x{Hex}); skipping",
        args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID, hex);
      return null;
    }

    // Get envelope type from headers
    if (args.BasicProperties.Headers?.TryGetValue(ENVELOPE_TYPE_HEADER, out var envelopeTypeObj) != true ||
        envelopeTypeObj is not byte[] envelopeTypeBytes) {
      _logger?.LogError("Message {MessageId} missing EnvelopeType header", args.BasicProperties.MessageId);
      // #1720: a valid envelope is still handed on as received; the consumer, which cannot store a row without its
      // type, gives it dead-letter custody with its body.
      return _readAsReceived(json, args.BasicProperties.MessageId, envelopeTypeName: null);
    }

    envelopeTypeName = Encoding.UTF8.GetString(envelopeTypeBytes);

    // Body-offload claim detection: when the producer's post-serialize hook
    // substituted the body, the wire bytes are MessageEnvelope<BodyClaimEnvelopePayload>
    // while ENVELOPE_TYPE_HEADER still names the original type (so transport-level
    // SqlFilter / routing keeps working). The receive-side worker rehydrates
    // from the claim by downloading the original body via the registered
    // IMessageBodyStore. Keeping ENVELOPE_TYPE_HEADER unchanged on the wire
    // is intentional — receivers learn the original type from there.
    var isClaimHeader = TryReadStringHeader(args.BasicProperties.Headers,
      Whizbang.Core.Offloads.BodyOffloadPostSerializeHook.IS_CLAIM_METADATA_KEY);
    var typeInfo = Whizbang.Core.Offloads.BodyClaimWireHelper.ResolveDeserializeTypeInfo(
      envelopeTypeName, isClaimHeader, _jsonOptions);
    if (typeInfo == null) {
      _logger?.LogError("No JsonTypeInfo found for envelope type {EnvelopeType} (claim={IsClaim})",
        envelopeTypeName, Whizbang.Core.Offloads.BodyClaimWireHelper.IsClaimHeader(isClaimHeader));
      return _readAsReceived(json, args.BasicProperties.MessageId, envelopeTypeName);
    }

    if (_logger?.IsEnabled(LogLevel.Debug) == true) {
      var typeInfoTypeName = TypeNameFormatter.DisplayName(typeInfo.Type);
      _logger.LogDebug(
        "DIAGNOSTIC [RabbitMQ]: Deserializing envelope. EnvelopeTypeName={EnvelopeTypeName}, TypeInfo={TypeInfoType}",
        envelopeTypeName,
        typeInfoTypeName
      );
    }

    var envelope = _readTypedOrAsReceived(json, typeInfo, args.BasicProperties.MessageId, envelopeTypeName, out receivedPayload);
    if (envelope is not null && _logger?.IsEnabled(LogLevel.Debug) == true) {
      var envelopeType = TypeNameFormatter.DisplayName(envelope.GetType());
      var payloadType = envelope.Payload is { } envelopePayload ? TypeNameFormatter.DisplayName(envelopePayload.GetType()) : "null";
      _logger.LogDebug(
        "DIAGNOSTIC [RabbitMQ]: Deserialized envelope. EnvelopeType={EnvelopeType}, PayloadType={PayloadType}, MessageId={MessageId}",
        envelopeType,
        payloadType,
        envelope.MessageId.Value
      );
    }
    return envelope;
  }

  /// <summary>
  /// Reads the body as the typed envelope, or as received when the typed read rejects it (#1720). A
  /// <see cref="JsonException"/> from the typed read, or the <see cref="ArgumentException"/> a message id that is not a
  /// UUIDv7 raises as it is read, is caught here: on the batch path it used to escape
  /// <see cref="FlushBatchAsync"/>, and the batch collector re-queues a batch whose flush throws, so the message and
  /// every neighbor in its batch were flushed again on every sliding window and never settled.
  /// </summary>
  /// <returns>The envelope, or <see langword="null"/> when the body is not a readable envelope.</returns>
  private IMessageEnvelope? _readTypedOrAsReceived(
      string json, JsonTypeInfo typeInfo, string? messageId, string envelopeTypeName, out JsonElement? receivedPayload) {
    var envelope = ReceivedEnvelopeReader.TryReadTyped(json, typeInfo, out receivedPayload);
    if (envelope is null) {
      _logger?.LogError("Failed to deserialize message {MessageId} as {EnvelopeType}", messageId, envelopeTypeName);
      return _readAsReceived(json, messageId, envelopeTypeName);
    }
    MessageParseDiagnostics.Record(envelope.MessageId.Value, MessageParseSource.TransportReceive, MessageParseKind.Envelope);
    return envelope;
  }

  /// <summary>
  /// A valid envelope this service cannot read as its typed form, handed on as received so the consumer stores it before
  /// the broker is told anything (#1720); <see langword="null"/> when the body is not a readable envelope, which the
  /// caller dead-letters.
  /// </summary>
  private MessageEnvelope<JsonElement>? _readAsReceived(string json, string? messageId, string? envelopeTypeName) {
    var received = ReceivedEnvelopeReader.TryRead(json, _jsonOptions);
    if (received is null) {
      return null;
    }
    MessageParseDiagnostics.Record(received.MessageId.Value, MessageParseSource.TransportReceive, MessageParseKind.Envelope);
    if (_logger?.IsEnabled(LogLevel.Information) == true) {
      _logger.LogInformation("Message {MessageId} ({EnvelopeType}) handed on to be stored as received", messageId, envelopeTypeName);
    }
    return received;
  }

  /// <summary>
  /// Reads a string-valued header from RabbitMQ properties. RabbitMQ stores
  /// strings as byte[] over AMQP; the value comes through as either byte[]
  /// or already-decoded string depending on client version.
  /// </summary>
  internal static string? TryReadStringHeader(IDictionary<string, object?>? headers, string key) {
    if (headers is null) {
      return null;
    }
    if (!headers.TryGetValue(key, out var raw) || raw is null) {
      return null;
    }
    return raw switch {
      byte[] b => Encoding.UTF8.GetString(b),
      string s => s,
      _ => raw.ToString()
    };
  }

  /// <summary>
  /// The deliveries of a message so far: the broker's <c>x-delivery-count</c> header (quorum queues), else 2 for a message
  /// the broker marks redelivered and 1 for a first delivery. Shared by the single-message and batch failure paths.
  /// </summary>
  private static int _deliveryCount(BasicDeliverEventArgs args) {
    var deliveryCount = args.Redelivered ? 2 : 1;
    if (args.BasicProperties.Headers?.TryGetValue("x-delivery-count", out var countObj) == true) {
      deliveryCount = Convert.ToInt32(countObj, CultureInfo.InvariantCulture);
    }
    return deliveryCount;
  }

  /// <summary>
  /// Handles message delivery failure with appropriate nack behavior.
  /// </summary>
  private async Task _handleMessageFailureAsync(
    IChannel channel,
    BasicDeliverEventArgs args,
    string queueName,
    Exception ex
  ) {
    // #1976: the message is requeued, or dead-lettered past its delivery count and recorded when the dead-letter drain
    // takes it into custody, so each attempt is a Warning carrying its exception.
    _logger?.LogWarning(
      ex,
      "Error processing message {MessageId} from queue {QueueName}",
      args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
      queueName
    );

    var deliveryCount = _deliveryCount(args);

    try {
      if (deliveryCount >= _options.MaxDeliveryAttempts) {
        _logger?.LogWarning(
          ex,
          "NACK reason: Handler exception after max delivery attempts ({DeliveryCount}/{MaxAttempts}) for message {MessageId} from queue {QueueName} - sending to dead letter queue",
          deliveryCount,
          _options.MaxDeliveryAttempts,
          args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
          queueName
        );
        await channel.BasicNackAsync(args.DeliveryTag, false, false);
      } else {
        _logger?.LogWarning(
          ex,
          "NACK reason: Handler exception (attempt {DeliveryCount}/{MaxAttempts}) for message {MessageId} from queue {QueueName} - requeueing for retry",
          deliveryCount,
          _options.MaxDeliveryAttempts,
          args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID,
          queueName
        );
        await channel.BasicNackAsync(args.DeliveryTag, false, true);
      }
    } catch (Exception channelEx) when (RabbitMQChannelClosure.IsChannelGone(channelEx)) {
      // Channel/connection was closed or disposed during shutdown - this is expected
      // The message will be redelivered when the consumer reconnects or another instance picks it up
      _logger?.LogWarning(
        channelEx,
        "RabbitMQ channel closed/disposed during failure handling for message {MessageId} - message will be redelivered on reconnection",
        args.BasicProperties.MessageId ?? UNKNOWN_MESSAGE_ID
      );
    }
  }

  /// <summary>
  /// Converts a JsonElement to a RabbitMQ-compatible header value.
  /// RabbitMQ headers support: string, int, long, bool, byte[], and nested tables.
  /// </summary>
  private static object? _convertJsonElementToRabbitMqValue(JsonElement element) {
    return element.ValueKind switch {
      JsonValueKind.String => element.GetString(),
      JsonValueKind.Number when element.TryGetInt32(out var i) => i,
      JsonValueKind.Number when element.TryGetInt64(out var l) => l,
      JsonValueKind.Number => element.GetDouble(),
      JsonValueKind.True => true,
      JsonValueKind.False => false,
      JsonValueKind.Null => null,
      JsonValueKind.Array => element.EnumerateArray()
        .Select(_convertJsonElementToRabbitMqValue)
        .ToList(),
      JsonValueKind.Object => element.EnumerateObject()
        .ToDictionary(p => p.Name, p => _convertJsonElementToRabbitMqValue(p.Value)),
      _ => element.GetRawText() // Fallback to string representation
    };
  }

  public async ValueTask DisposeAsync() {
    if (_disposed) {
      return;
    }

    _disposed = true;

    // Unhook recovery event to prevent memory leak
    _connection.RecoverySucceededAsync -= _onConnectionRecoverySucceededAsync;
    _recoveryHandler = null;

    // Dispose channel pool
    _channelPool.Dispose();

    // DON'T dispose connection - it's injected and managed externally
    _logger?.LogInformation("RabbitMQ transport disposed (connection managed externally)");

    GC.SuppressFinalize(this);

    await Task.CompletedTask;
  }
}
