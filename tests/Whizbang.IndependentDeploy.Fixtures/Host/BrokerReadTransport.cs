// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.IndependentDeploy.Host;

/// <summary>
/// A transport that reads a delivery as the Azure Service Bus and RabbitMQ transports do: into the typed envelope its
/// type name resolves to here, and as received only when that fails. The harness's own wire always hands over raw JSON,
/// which hides what a typed read loses.
/// </summary>
public sealed class BrokerReadTransport(JsonSerializerOptions options) : ITransport {
  private Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? _handler;

  /// <inheritdoc />
  public bool IsInitialized => true;

  /// <inheritdoc />
  public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable;

  /// <inheritdoc />
  public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>Delivers one message's bytes under its envelope type name.</summary>
  public Task DeliverAsync(byte[] body, string envelopeType) {
    IMessageEnvelope? envelope = null;
    if (JsonContextRegistry.GetTypeInfoByName(envelopeType, options) is { } typeInfo) {
      try {
        envelope = JsonSerializer.Deserialize(body, typeInfo) as IMessageEnvelope;
      } catch (JsonException) {
        // Read as received below, as both transports do.
      }
    }
    envelope ??= JsonSerializer.Deserialize(body, (JsonTypeInfo<MessageEnvelope<JsonElement>>)options.GetTypeInfo(typeof(MessageEnvelope<JsonElement>)))!;
    return (_handler ?? throw new InvalidOperationException("Nothing subscribed."))([new TransportMessage(envelope, envelopeType)], CancellationToken.None);
  }

  /// <inheritdoc />
  public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination,
      TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
    _handler = batchHandler;
    return Task.FromResult<ISubscription>(new Subscription());
  }

  /// <inheritdoc />
  public Task PublishAsync(
      IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
      ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <inheritdoc />
  public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
      IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default)
      where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();

  private sealed class Subscription : ISubscription {
    public bool IsActive => true;
#pragma warning disable CS0067 // required by the interface; this transport never disconnects
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067
    public Task PauseAsync() => Task.CompletedTask;
    public Task ResumeAsync() => Task.CompletedTask;
    public void Dispose() {
      // Nothing to release: the process ends with the run.
    }
  }
}
