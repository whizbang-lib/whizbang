// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Addressing;

/// <summary>
/// Stamps every message published through the transport with its addressed-delivery properties (#2847, C7): the
/// recipients the consumer directory names for its type, or the broadcast flag. A decorator rather than a step of the
/// outbox's publish strategy, because several paths publish to the transport directly (the integrity workers, the
/// operating-mode control topic, the dispatcher's bridge, the transport manager, the signal bus); the one transport
/// registration puts it under the operating-mode guard, so no path can bypass it.
/// </summary>
/// <remarks>
/// The stamps travel in the destination's metadata (a batch item's own metadata for a batch), which both transports
/// already turn into Service Bus application properties and RabbitMQ headers, as boolean values. A destination's own
/// metadata is kept; the stamps are laid over it in a view (<see cref="StampedMetadata"/>), never copied.
/// </remarks>
/// <docs>messaging/addressed-delivery#what-a-publisher-stamps</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedStampingTransportTests.cs</tests>
internal sealed class AddressedStampingTransport : ITransport, ITransportWithRecovery, ITransportDecorator, IAsyncDisposable {
  private readonly ConsumerDirectory _directory;

  /// <summary>Creates the decorator.</summary>
  /// <param name="inner">The transport it stamps for.</param>
  /// <param name="directory">The consumer directory.</param>
  public AddressedStampingTransport(ITransport inner, ConsumerDirectory directory) {
    ArgumentNullException.ThrowIfNull(inner);
    ArgumentNullException.ThrowIfNull(directory);
    Inner = inner;
    _directory = directory;
  }

  /// <inheritdoc />
  public ITransport Inner { get; }

  /// <inheritdoc />
  public bool IsInitialized => Inner.IsInitialized;

  /// <inheritdoc />
  public TransportCapabilities Capabilities => Inner.Capabilities;

  /// <inheritdoc />
  public long? MaxMessageSizeBytes => Inner.MaxMessageSizeBytes;

  /// <inheritdoc />
  public Task InitializeAsync(CancellationToken cancellationToken = default) => Inner.InitializeAsync(cancellationToken);

  /// <inheritdoc />
  public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default) => Inner.CheckConnectivityAsync(cancellationToken);

  /// <inheritdoc />
  public Task PublishAsync(
      IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
      ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) =>
    Inner.PublishAsync(envelope, _stamped(destination, envelopeType, envelope), envelopeType, preSerializedBytes, cancellationToken);

  /// <inheritdoc />
  public Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
      IReadOnlyList<BulkPublishItem> items, TransportDestination destination, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(items);
    if (_directory.State == ConsumerDirectoryState.Disabled || _isAddressed(destination.Metadata)) {
      return Inner.PublishBatchAsync(items, destination, cancellationToken);
    }
    var stamped = new BulkPublishItem[items.Count];
    for (var i = 0; i < items.Count; i++) {
      var item = items[i];
      if (_isAddressed(item.PerItemMetadata)) {
        stamped[i] = item;
        continue;
      }
      var stamp = _directory.Stamp(item.EnvelopeType, item.Envelope);
      stamped[i] = item with { PerItemMetadata = _merge(item.PerItemMetadata, stamp.Properties!) };
    }
    return Inner.PublishBatchAsync(stamped, destination, cancellationToken);
  }

  /// <inheritdoc />
  public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
      IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull where TResponse : notnull =>
    Inner.SendAsync<TRequest, TResponse>(requestEnvelope, _stamped(destination, null, requestEnvelope), cancellationToken);

  /// <inheritdoc />
  public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination,
      TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
    Inner.SubscribeBatchAsync(batchHandler, destination, batchOptions, cancellationToken);

  /// <inheritdoc />
  public Task<ISubscription> SubscribeToDeadLetterAsync(
      Func<TransportMessage, CancellationToken, Task> handler, TransportDestination destination, CancellationToken cancellationToken = default) =>
    Inner.SubscribeToDeadLetterAsync(handler, destination, cancellationToken);

  /// <inheritdoc />
  public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) {
    if (Inner is ITransportWithRecovery recoverable) {
      recoverable.SetRecoveryHandler(onRecovered);
    }
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (Inner is IAsyncDisposable asyncDisposable) {
      await asyncDisposable.DisposeAsync().ConfigureAwait(false);
    } else if (Inner is IDisposable disposable) {
      disposable.Dispose();
    }
  }

  private TransportDestination _stamped(TransportDestination destination, string? envelopeType, IMessageEnvelope? envelope) {
    if (_isAddressed(destination.Metadata)) {
      return destination;
    }
    var stamp = _directory.Stamp(envelopeType, envelope);
    return stamp.Properties is { } properties
      ? destination with { Metadata = _merge(destination.Metadata, properties) }
      : destination;
  }

  /// <summary>Whether the caller already addressed the message (the handshake addresses its own replies): its stamps
  /// stand, since a broadcast flag laid over a reply would deliver it to every service.</summary>
  private static bool _isAddressed(IReadOnlyDictionary<string, JsonElement>? metadata) =>
    metadata?.ContainsKey(AddressedDeliveryHeaders.MARKER) == true;

  private static IReadOnlyDictionary<string, JsonElement> _merge(
      IReadOnlyDictionary<string, JsonElement>? metadata, IReadOnlyDictionary<string, JsonElement> stamps) =>
    metadata is null || metadata.Count == 0 ? stamps : new StampedMetadata(metadata, stamps);
}
