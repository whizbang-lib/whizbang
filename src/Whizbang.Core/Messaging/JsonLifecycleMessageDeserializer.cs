// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Messaging;

/// <summary>
/// JSON-based implementation of ILifecycleMessageDeserializer.
/// Uses JsonContextRegistry for AOT-safe deserialization with zero reflection.
/// </summary>
/// <docs>fundamentals/lifecycle/lifecycle-stages</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeCrossContextDispatchTests.cs</tests>
/// <remarks>
/// Creates a new JSON lifecycle message deserializer.
/// </remarks>
/// <param name="jsonOptions">The host's JSON serializer options. Every read uses them with every registered
/// context behind their resolver (see <c>JsonContextRegistry.WithCompleteChain</c>), so a host whose
/// options chain only some contexts still reads what the transport stored. If null, the registry alone.</param>
/// <param name="protectedPayloads">The keys protected payloads are read under, or null.</param>
/// <param name="upcasters">The registered converters, or null: every message read here goes through them (#2837).</param>
public sealed class JsonLifecycleMessageDeserializer(
    JsonSerializerOptions? jsonOptions = null, DataProtection.ProtectedPayloadLeases? protectedPayloads = null,
    EventUpcasterPipeline? upcasters = null) : ILifecycleMessageDeserializer {
  // Null without one, so a service that converts nothing pays one check.
  private readonly EventUpcasterPipeline? _upcasters = upcasters is { HasAny: true } ? upcasters : null;
  private readonly DataProtection.ProtectedPayloadLeases _protectedPayloads = protectedPayloads ?? DataProtection.ProtectedPayloadLeases.None;
  private readonly JsonSerializerOptions? _hostOptions = jsonOptions;

  /// <summary>
  /// Deserializes a message from an OutboxMessage or InboxMessage envelope.
  /// Extracts the message type from the EnvelopeType string and deserializes the JsonElement payload.
  /// Uses JsonContextRegistry for AOT-safe type resolution (zero reflection).
  /// </summary>
  /// <param name="envelope">The envelope containing the JsonElement payload.</param>
  /// <param name="envelopeTypeName">The assembly-qualified envelope type name (e.g., "MessageEnvelope`1[[MyApp.CreateProductCommand, MyApp]], Whizbang.Core").</param>
  /// <returns>The deserialized message object.</returns>
  public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) {
    ArgumentNullException.ThrowIfNull(envelope);

    if (string.IsNullOrWhiteSpace(envelopeTypeName)) {
      throw new ArgumentException("Envelope type name cannot be null or whitespace.", nameof(envelopeTypeName));
    }

    // Extract the message type name from the envelope type name
    // Pattern: "MessageEnvelope`1[[MyApp.CreateProductCommand, MyApp]], Whizbang.Core"
    // We need: "MyApp.CreateProductCommand, MyApp"
    var messageTypeName = _extractMessageTypeFromEnvelopeType(envelopeTypeName);

    // Deserialize the JsonElement payload to the message type
    return _deserialize(envelope.Payload, messageTypeName, envelope.Contract);
  }

  /// <inheritdoc />
  public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) {
    throw new InvalidOperationException(
      "DeserializeFromEnvelope requires the envelope type name to be provided. " +
      "Use DeserializeFromEnvelope(envelope, envelopeTypeName) overload with the EnvelopeType from OutboxMessage/InboxMessage."
    );
  }

  /// <summary>
  /// Extracts the message type name from an envelope type name.
  /// Parses "MessageEnvelope`1[[MyApp.CreateProductCommand, MyApp]], Whizbang.Core"
  /// and returns "MyApp.CreateProductCommand, MyApp".
  /// </summary>
  private static string _extractMessageTypeFromEnvelopeType(string envelopeTypeName) {
    // The one parser of envelope type names (issue #698): depth-aware, so nested generics inside
    // the payload type do not fool a first-"]]" scan.
    var messageTypeName = Whizbang.Core.Messaging.EnvelopeTypeNameHelper.ExtractInnerTypeName(envelopeTypeName)
      ?? throw new InvalidOperationException(
        $"Invalid envelope type name format: '{envelopeTypeName}'. " +
        "Expected format: 'MessageEnvelope`1[[MessageType, Assembly]], EnvelopeAssembly'"
      );

    if (string.IsNullOrWhiteSpace(messageTypeName)) {
      throw new InvalidOperationException(
        $"Failed to extract message type name from envelope type: '{envelopeTypeName}'"
      );
    }

    return messageTypeName;
  }

  /// <inheritdoc />
  public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) {
    ArgumentNullException.ThrowIfNull(jsonBytes);

    if (string.IsNullOrWhiteSpace(messageTypeName)) {
      throw new ArgumentException("Message type name cannot be null or whitespace.", nameof(messageTypeName));
    }

    // Parse bytes to JsonElement first (AOT-safe, no reflection)
    using var doc = JsonDocument.Parse(jsonBytes);
    var jsonElement = doc.RootElement.Clone(); // Clone to avoid disposal issues

    // Then deserialize to the target type
    return DeserializeFromJsonElement(jsonElement, messageTypeName);
  }

  /// <inheritdoc />
  public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => _deserialize(jsonElement, messageTypeName, contract: null);

  /// <inheritdoc />
  public object DeserializePayload(IMessageEnvelope<JsonElement> envelope, string messageTypeName) {
    ArgumentNullException.ThrowIfNull(envelope);
    return _deserialize(envelope.Payload, messageTypeName, envelope.Contract);
  }

  // Every stage's handlers get what is read here, so a message is converted here and nowhere after.
  private object _deserialize(JsonElement jsonElement, string messageTypeName, MessageContractStamp? contract) {
    var stored = _read(jsonElement, messageTypeName, contract);
    return _upcasters is not null && stored is IEvent @event ? _upcasters.Apply(@event, contract) : stored;
  }

  private object _read(JsonElement jsonElement, string messageTypeName, MessageContractStamp? contract) {
    if (string.IsNullOrWhiteSpace(messageTypeName)) {
      throw new ArgumentException("Message type name cannot be null or whitespace.", nameof(messageTypeName));
    }

    // Validate the JsonElement is in a valid state for deserialization
    if (jsonElement.ValueKind == JsonValueKind.Undefined) {
      throw new InvalidOperationException(
        $"Cannot deserialize message type '{messageTypeName}': JsonElement is Undefined. " +
        "This may indicate the payload was never set or was disposed.");
    }

    // Use JsonContextRegistry for AOT-safe type resolution (zero reflection), against the complete chain:
    // a stored row reads the way the transport read it inline, whatever the host registered, and a
    // discriminator a jsonb column moved out of first position is accepted (#938).
    var options = JsonContextRegistry.WithCompleteChain(_hostOptions);
    var jsonTypeInfo = StoredTypeResolver.TypeInfoOf(messageTypeName, options);
    if (jsonTypeInfo is null) {
      // Another service's message: read as the local type that represents it, when there is one (#3373).
      return RepresentedMessageReader.Read(messageTypeName, jsonElement, contract, options, _protectedPayloads)
        ?? throw new InvalidOperationException(
          $"Failed to resolve message type '{messageTypeName}'. " +
          "Ensure the assembly containing this type is loaded and registered via [ModuleInitializer]."
        );
    }

    // Deserialize the JsonElement to the target type
    try {
      // #2850: a protected payload is read under its keys, resolved here for every lifecycle and receive path.
      using var keys = _protectedPayloads.EnterForRead(jsonTypeInfo.Type, jsonElement);
      var message = jsonElement.Deserialize(jsonTypeInfo)
        ?? throw new InvalidOperationException(
          $"Deserialization of type '{messageTypeName}' returned null. " +
          "This may indicate invalid JSON or a serialization configuration issue."
        );

      return message;
    } catch (JsonException ex) {
      throw new InvalidOperationException(
        $"Failed to deserialize message of type '{messageTypeName}': {ex.Message}",
        ex
      );
    }
  }
}
