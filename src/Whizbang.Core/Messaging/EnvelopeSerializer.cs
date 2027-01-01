// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Centralizes envelope serialization/deserialization between typed and JsonElement forms.
/// Ensures envelope type metadata is correctly captured before serialization.
/// </summary>
/// <docs>fundamentals/messages/envelope-serialization</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/BodyClaimRehydratorCrossContextTests.cs:OffloadedAndInline_SamePayload_StoreAndDispatchIdenticallyAsync</tests>
/// <param name="jsonOptions">The host's JSON serializer options. Every call uses them with every registered
/// context behind their resolver, so a host whose options chain only some contexts still writes and
/// reads what the transport can (#939). If null, the registry alone.</param>
/// <param name="protectedPayloads">Resolves the keys of a payload with protected members (#2850); without it such a payload
/// is refused, never written in plaintext.</param>
public sealed class EnvelopeSerializer(JsonSerializerOptions? jsonOptions = null, DataProtection.ProtectedPayloadLeases? protectedPayloads = null)
  : IEnvelopeSerializer {
  private readonly JsonSerializerOptions? _hostOptions = jsonOptions;
  private readonly DataProtection.ProtectedPayloadLeases _protectedPayloads = protectedPayloads ?? DataProtection.ProtectedPayloadLeases.None;

  private JsonSerializerOptions _jsonOptions() => Serialization.JsonContextRegistry.WithCompleteChain(_hostOptions);

  /// <inheritdoc />
  public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
    ArgumentNullException.ThrowIfNull(envelope);
    return _serialize(envelope, typeof(TMessage));
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_AnUntypedEnvelope_WritesThePayloadUnderItsRuntimeTypeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_AnUntypedEnvelopeOfAValueTypeMessage_WritesThePayloadAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_AnUntypedEnvelopeWithNoPayload_WritesNullAsObjectAsync</tests>
  public SerializedEnvelope SerializeEnvelope(IMessageEnvelope envelope) {
    ArgumentNullException.ThrowIfNull(envelope);
    return _serialize(envelope, typeof(object));
  }

  // Both members: the payload's runtime type decides everything; the declared type names a payload that is null, and
  // the double-serialization report. So no generic needs building for a type known only at run time (#3137).
  private SerializedEnvelope _serialize(IMessageEnvelope envelope, Type declaredType) {
    var payload = envelope.Payload;
    var payloadType = payload?.GetType() ?? declaredType;

    // DEFENSIVE: Detect if payload is JsonElement (should never happen!)
    // This indicates the envelope was already serialized and is being double-serialized
    if (payloadType == typeof(JsonElement)) {
      throw new InvalidOperationException(
        "DOUBLE SERIALIZATION DETECTED: Payload is JsonElement, which means the envelope was already serialized. " +
        $"MessageId: {envelope.MessageId}. " +
        $"Envelope type: {TypeNameFormatter.DisplayName(envelope.GetType())}. " +
        $"TMessage type parameter: {TypeNameFormatter.DisplayName(declaredType)}. " +
        $"Payload runtime type: {TypeNameFormatter.DisplayName(payloadType)}. " +
        "This is a bug - envelopes should only be serialized once before storage. " +
        "Check if Dispatcher is being passed a JsonElement instead of a strongly-typed message, or if SerializeEnvelope was called with JsonElement as its type parameter.");
    }

    // CRITICAL: Construct envelope type from PAYLOAD runtime type, not TMessage
    // When TMessage is an interface (e.g., IEvent from List<IEvent>), envelope.GetType() returns
    // MessageEnvelope<IEvent> instead of MessageEnvelope<ConcreteEvent>. The receiving service
    // won't have JsonTypeInfo for MessageEnvelope<IEvent>, only for concrete types.
    // FIX: Always use the payload's runtime type to construct the envelope type name.
    // A payload's runtime type is always closed, so it always has an assembly-qualified name.
#pragma warning disable RS0030 // versioned on purpose: the serialized envelope's message type, which a receiver resolves the payload from (#2267)
    var messageTypeName = TypeNameFormatter.AssemblyQualifiedName(payloadType);
#pragma warning restore RS0030
    var envelopeTypeName = EnvelopeTypeNameHelper.Format(messageTypeName);

    // Convert the envelope to MessageEnvelope<JsonElement> for AOT-compatible storage
    // Get type info to serialize the payload to JsonElement
    var payloadTypeInfo = _jsonOptions().GetTypeInfo(payloadType);

    // Serialize the payload to JsonElement
    // #2850: a protected payload is sealed under its keys, resolved here for every path that stores or sends an envelope.
    JsonElement payloadJson;
    using (_protectedPayloads.EnterForWrite(payload)) {
      payloadJson = JsonSerializer.SerializeToElement(payload, payloadTypeInfo);
    }

    return new SerializedEnvelope(
      JsonEnvelope: ToStorageForm(envelope, payloadJson, MessageContracts.Registered.StampOf(payload)),
      EnvelopeType: envelopeTypeName,
      MessageType: messageTypeName
    );
  }

  /// <summary>
  /// <paramref name="envelope"/> in the form it is stored in, with <paramref name="payloadJson"/> as its payload: the
  /// payload just serialized, or the one its sender wrote (#3389). Everything else is copied, in this one place.
  /// </summary>
  internal static MessageEnvelope<JsonElement> ToStorageForm(IMessageEnvelope envelope, JsonElement payloadJson) =>
    ToStorageForm(envelope, payloadJson, envelope.Contract);

  /// <summary>
  /// <see cref="ToStorageForm(IMessageEnvelope, JsonElement)"/>, with what <paramref name="payloadJson"/> was written as (#3372):
  /// this service's version of a payload it serialized, and the sender's, which may be unknown, for one it kept.
  /// </summary>
  internal static MessageEnvelope<JsonElement> ToStorageForm(IMessageEnvelope envelope, JsonElement payloadJson, MessageContractStamp? contract) =>
    new() {
      Contract = contract,
      MessageId = envelope.MessageId,
      Payload = payloadJson,
      Hops = envelope.CopyHops(),
      ReceptorInvocations = ReceptorInvocationLog.Snapshot(envelope.ReceptorInvocations),
      DispatchContext = envelope.DispatchContext,
      // A directed envelope stays directed through the conversion — dropping Target here would
      // broadcast a point-to-point message (stream-integrity R0).
      Target = envelope.Target,
      // State-only delivery survives the conversion too — losing it would re-fire triggers on
      // backfilled history (stream-integrity Phase S).
      StateOnly = envelope.StateOnly,
      // A repaired child keeps its receptor restriction through the conversion (#2273).
      Repaired = envelope.Repaired,
      Priority = envelope.Priority,   // priority step 1: the storage form carries the declaration
      Version = envelope.Version,
      // The producer's origin and the causality pair survive the conversion (#1029). A received typed
      // envelope is converted here before its inbox row is stored; dropping SourceServiceId stores the
      // row with the consumer's own id, and the event as locally originated.
      SourceServiceId = envelope.SourceServiceId,
      SourceCommitSequence = envelope.SourceCommitSequence,
      CausedByServiceId = envelope.CausedByServiceId,
      CausedByCommitSequence = envelope.CausedByCommitSequence,
      // #1627: an order-critical event's predecessor survives the conversion, or the receiver never waits for it.
      PredecessorCommitSequence = envelope.PredecessorCommitSequence,
      PredecessorType = envelope.PredecessorType,
      // #2800: the event's place in its origin's stream survives the conversion.
      SourceStreamVersion = envelope.SourceStreamVersion,
      // #2832: what the id was derived from: the envelope's own (a received envelope stored again), else the derivation
      // the dispatcher recorded for this payload under this id. Every stored and sent envelope is made here or in the
      // dispatcher's runtime-typed serialization, so no dispatch path has to remember it.
      DerivationFingerprint = envelope.DerivationFingerprint ?? DerivationFingerprints.Of(envelope.Payload, envelope.MessageId.Value),
      // #3216: an ordinary composite's child positions survive the conversion, or a typed receive stores every child
      // unpositioned.
      InnerSourceCommitSequences = envelope.InnerSourceCommitSequences.AsPositionList(),
      InnerSourceStreamVersions = envelope.InnerSourceStreamVersions.AsPositionList(),
    };

  /// <inheritdoc />
  public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) {
    ArgumentNullException.ThrowIfNull(jsonEnvelope);
    if (string.IsNullOrWhiteSpace(messageTypeName)) {
      throw new ArgumentException("Message type name cannot be null or whitespace.", nameof(messageTypeName));
    }

    var jsonElement = jsonEnvelope.Payload;

    // AOT-safe type resolution (zero reflection)
    var jsonTypeInfo = StoredTypeResolver.TypeInfoOf(messageTypeName, _jsonOptions());
    if (jsonTypeInfo is null) {
      // Another service's message: read as the local type that represents it, when there is one (#3373).
      return RepresentedMessageReader.Read(messageTypeName, jsonElement, jsonEnvelope.Contract, _jsonOptions(), _protectedPayloads)
        ?? throw new InvalidOperationException(
          $"Failed to resolve message type '{messageTypeName}'. " +
          "Ensure the assembly containing this type is loaded and registered via [ModuleInitializer]."
        );
    }

    using var keys = _protectedPayloads.EnterForRead(jsonTypeInfo.Type, jsonElement);
    var message = jsonElement.Deserialize(jsonTypeInfo)
      ?? throw new InvalidOperationException(
        $"Deserialization of type '{messageTypeName}' returned null. " +
        "This may indicate invalid JSON or a serialization configuration issue."
      );

    return message;
  }
}

/// <summary>
/// Interface for envelope serialization/deserialization service.
/// </summary>
/// <docs>fundamentals/messages/envelope-serialization</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_WithValidEnvelope_ReturnsSerializedEnvelopeAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_CapturesCorrectTypeMetadataAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_PreservesMessageIdAsync</tests>
public interface IEnvelopeSerializer {
  /// <summary>
  /// Serializes a typed envelope to JsonElement form for storage.
  /// Captures envelope and message type names before serialization.
  /// </summary>
  /// <typeparam name="TMessage">The message payload type</typeparam>
  /// <param name="envelope">The typed envelope to serialize</param>
  /// <returns>Serialized envelope with type metadata</returns>
  SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope);

  /// <summary>
  /// Serializes an envelope whose payload type is known only at run time (a transport consumer reads the envelope by
  /// the wire type name), with no generic method built for that type at run time, which native AOT cannot guarantee
  /// (#3137). The payload's runtime type is written, exactly as <see cref="SerializeEnvelope{TMessage}"/> writes it.
  /// </summary>
  /// <remarks>
  /// The default serves a serializer that implements only the typed member: a reference-type message's envelope is an
  /// envelope of <see cref="object"/> by covariance, and is handed to <c>SerializeEnvelope&lt;object&gt;</c>. A
  /// value-type message's is not, so it is refused; <see cref="EnvelopeSerializer"/> serves both.
  /// </remarks>
  /// <param name="envelope">The envelope to serialize.</param>
  /// <returns>Serialized envelope with type metadata.</returns>
  /// <exception cref="NotSupportedException">This serializer implements only the typed member and the payload is a value type.</exception>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_UntypedThroughASerializerWithOnlyTheTypedMember_ForwardsAReferenceTypeEnvelopeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_UntypedThroughASerializerWithOnlyTheTypedMember_RefusesAValueTypeEnvelopeAsync</tests>
  SerializedEnvelope SerializeEnvelope(IMessageEnvelope envelope) {
    ArgumentNullException.ThrowIfNull(envelope);
    return envelope is IMessageEnvelope<object> referenceTyped
      ? SerializeEnvelope<object>(referenceTyped)
      : throw new NotSupportedException(
        $"{TypeNameFormatter.DisplayName(GetType())} serializes only typed envelopes, and " +
        $"{TypeNameFormatter.DisplayName(envelope.GetType())} (a value-type message) is not an envelope of object. Implement " +
        "SerializeEnvelope(IMessageEnvelope), as EnvelopeSerializer does.");
  }

  /// <summary>
  /// Deserializes a message payload from a JsonElement envelope.
  /// </summary>
  /// <param name="jsonEnvelope">The JsonElement envelope</param>
  /// <param name="messageTypeName">The assembly-qualified message type name</param>
  /// <returns>The deserialized message object</returns>
  object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName);
}

/// <summary>
/// Result of envelope serialization containing JsonElement envelope and type metadata.
/// </summary>
/// <param name="JsonEnvelope">The serialized envelope with JsonElement payload</param>
/// <param name="EnvelopeType">Assembly-qualified name of the original typed envelope (e.g., "MessageEnvelope`1[[MyMessage, MyAssembly]], Whizbang.Core")</param>
/// <param name="MessageType">Assembly-qualified name of the message payload type</param>
/// <docs>fundamentals/messages/envelope-serialization</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializedEnvelope_RecordEquality_WorksCorrectlyAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EnvelopeSerializerTests.cs:SerializeEnvelope_WithValidEnvelope_ReturnsSerializedEnvelopeAsync</tests>
public sealed record SerializedEnvelope(
  MessageEnvelope<JsonElement> JsonEnvelope,
  string EnvelopeType,
  string MessageType
);
