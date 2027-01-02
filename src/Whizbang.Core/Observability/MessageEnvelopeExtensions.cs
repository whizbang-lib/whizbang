// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Observability;

/// <summary>
/// Extension methods for working with message envelopes.
/// </summary>
/// <docs>fundamentals/persistence/observability</docs>
public static class MessageEnvelopeExtensions {
  /// <summary>
  /// Reconstructs a message envelope with a deserialized payload while preserving all envelope metadata.
  /// Used when workers deserialize JSON payloads and need to pass the full envelope to invokers.
  /// </summary>
  /// <param name="jsonEnvelope">The original envelope containing a JsonElement payload.</param>
  /// <param name="deserializedPayload">The deserialized strongly-typed payload.</param>
  /// <returns>A new envelope with the deserialized payload and all original metadata preserved.</returns>
  /// <remarks>
  /// <para>
  /// This method is critical for maintaining security context through the message pipeline.
  /// Workers receive envelopes with <see cref="JsonElement"/> payloads from serialized messages.
  /// After deserializing the payload, they need to reconstruct the envelope to pass to
  /// <see cref="Whizbang.Core.Messaging.IReceptorInvoker"/> so security context can be established.
  /// </para>
  /// <para>
  /// The reconstructed envelope preserves:
  /// <list type="bullet">
  /// <item><description>MessageId - unique identifier for tracing</description></item>
  /// <item><description>Hops - routing history, security context, policy decisions</description></item>
  /// </list>
  /// </para>
  /// </remarks>
  /// <example>
  /// <code>
  /// // Worker receives envelope with JsonElement payload
  /// var jsonPayload = work.Envelope.Payload; // JsonElement
  /// var deserializedMessage = deserializer.Deserialize(jsonPayload, messageType);
  ///
  /// // Reconstruct envelope with typed payload for invoker
  /// var typedEnvelope = work.Envelope.ReconstructWithPayload(deserializedMessage);
  /// await invoker.InvokeAsync(typedEnvelope, stage, context, ct);
  /// </code>
  /// </example>
  /// <docs>fundamentals/security/message-security#envelope-reconstruction</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeExtensionsTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeExtensionsTests.cs:ReconstructWithPayload_NonGeneric_SetsDeserializedPayloadAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeExtensionsTests.cs:ReconstructWithPayload_NonGeneric_PreservesHopsAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeExtensionsTests.cs:ReconstructWithPayload_Generic_SharesHopsReferenceAsync</tests>
  public static IMessageEnvelope ReconstructWithPayload(
      this IMessageEnvelope<JsonElement> jsonEnvelope,
      object deserializedPayload) =>
    ReconstructWithPayload(jsonEnvelope, deserializedPayload, handlerName: null);

  /// <summary>
  /// Reconstructs the envelope for one handler row of an inbound message, stamping the handler's name on
  /// the dispatch context so emissions made while handling it derive an identity that names the handler
  /// (see <see cref="Messaging.EmissionIdentity"/>). Everything else is preserved as in
  /// <see cref="ReconstructWithPayload(IMessageEnvelope{JsonElement}, object)"/>.
  /// </summary>
  /// <param name="jsonEnvelope">The original envelope containing a JsonElement payload.</param>
  /// <param name="deserializedPayload">The deserialized message object.</param>
  /// <param name="handlerName">The inbox handler this reconstruction is for, or null to leave the context untouched.</param>
  /// <returns>An envelope with the deserialized payload and, when given, the handler name on its dispatch context.</returns>
  /// <docs>fundamentals/security/message-security#envelope-reconstruction</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeHandlerNameTests.cs</tests>
  public static IMessageEnvelope ReconstructWithPayload(
      this IMessageEnvelope<JsonElement> jsonEnvelope,
      object deserializedPayload,
      string? handlerName) =>
    ReconstructWithPayload(jsonEnvelope, deserializedPayload, handlerName, derivationScheme: null);

  /// <summary>
  /// Reconstructs the envelope for one handler row of an inbound message, as
  /// <see cref="ReconstructWithPayload(IMessageEnvelope{JsonElement}, object, string?)"/> does, also stamping the scheme the
  /// row records (#2633) on the dispatch context, so a receptor its handling invokes locally derives its ids under the
  /// scheme the row first ran under.
  /// </summary>
  /// <param name="jsonEnvelope">The original envelope containing a JsonElement payload.</param>
  /// <param name="deserializedPayload">The deserialized message object.</param>
  /// <param name="handlerName">The inbox handler this reconstruction is for, or null to leave the context's untouched.</param>
  /// <param name="derivationScheme">The scheme the row records, or null to leave the context's untouched.</param>
  /// <returns>An envelope with the deserialized payload and, when given, the handler name and scheme on its dispatch context.</returns>
  /// <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeHandlerNameTests.cs</tests>
  public static IMessageEnvelope ReconstructWithPayload(
      this IMessageEnvelope<JsonElement> jsonEnvelope,
      object deserializedPayload,
      string? handlerName,
      Messaging.HandlingDerivationScheme? derivationScheme) {
    ArgumentNullException.ThrowIfNull(jsonEnvelope);
    ArgumentNullException.ThrowIfNull(deserializedPayload);

    var context = jsonEnvelope.DispatchContext;
    if (handlerName is not null) {
      context = context with { HandlerName = handlerName };
    }
    if (derivationScheme is not null) {
      context = context with { DerivationScheme = derivationScheme };
    }

    return new MessageEnvelope<object> {
      MessageId = jsonEnvelope.MessageId,
      Payload = deserializedPayload,
      Hops = jsonEnvelope.Hops,
      DispatchContext = context,
      Priority = jsonEnvelope.Priority,   // the handler and the inheritance rule read the typed envelope's number
      Version = jsonEnvelope.Version,
      SourceServiceId = jsonEnvelope.SourceServiceId,   // the producer's origin survives reconstruction (#1029)
      SourceCommitSequence = jsonEnvelope.SourceCommitSequence,
      SourceStreamVersion = jsonEnvelope.SourceStreamVersion,   // #2800
      DerivationFingerprint = jsonEnvelope.DerivationFingerprint,   // #2832
      Contract = Messaging.ConvertedOriginals.ContractOf(deserializedPayload, jsonEnvelope.Contract),   // #3372: the version the payload was written as
      // #3216: an ordinary composite's child positions, which its fan-out reads from this envelope.
      InnerSourceCommitSequences = jsonEnvelope.InnerSourceCommitSequences.AsPositionList(),
      InnerSourceStreamVersions = jsonEnvelope.InnerSourceStreamVersions.AsPositionList(),
      CausedByServiceId = jsonEnvelope.CausedByServiceId,
      CausedByCommitSequence = jsonEnvelope.CausedByCommitSequence,
    };
  }

  /// <summary>
  /// Generic overload for compile-time type preservation.
  /// Use when the payload type is known at compile time.
  /// </summary>
  /// <typeparam name="T">The message type.</typeparam>
  /// <param name="jsonEnvelope">The original envelope containing a JsonElement payload.</param>
  /// <param name="deserializedPayload">The deserialized strongly-typed payload.</param>
  /// <returns>A strongly-typed envelope with the deserialized payload and all original metadata preserved.</returns>
  /// <remarks>
  /// <para>
  /// This generic overload provides compile-time type safety when the message type is known.
  /// Use this when deserializing to a specific type:
  /// </para>
  /// <code>
  /// var order = JsonSerializer.Deserialize&lt;CreateOrder&gt;(jsonPayload);
  /// var envelope = jsonEnvelope.ReconstructWithPayload(order);
  /// // envelope is MessageEnvelope&lt;CreateOrder&gt;
  /// </code>
  /// <para>
  /// For runtime-typed scenarios (e.g., workers that deserialize based on type names),
  /// use the non-generic overload which returns <c>MessageEnvelope&lt;object&gt;</c>.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/security/message-security#envelope-reconstruction</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeExtensionsTests.cs</tests>
  public static MessageEnvelope<T> ReconstructWithPayload<T>(
      this IMessageEnvelope<JsonElement> jsonEnvelope,
      T deserializedPayload) where T : notnull {
    ArgumentNullException.ThrowIfNull(jsonEnvelope);
    ArgumentNullException.ThrowIfNull(deserializedPayload);

    return new MessageEnvelope<T> {
      MessageId = jsonEnvelope.MessageId,
      Payload = deserializedPayload,
      Hops = jsonEnvelope.Hops,
      DispatchContext = jsonEnvelope.DispatchContext,
      Priority = jsonEnvelope.Priority,
      Version = jsonEnvelope.Version,
      SourceServiceId = jsonEnvelope.SourceServiceId,   // the producer's origin survives reconstruction (#1029)
      SourceCommitSequence = jsonEnvelope.SourceCommitSequence,
      SourceStreamVersion = jsonEnvelope.SourceStreamVersion,   // #2800
      DerivationFingerprint = jsonEnvelope.DerivationFingerprint,   // #2832
      Contract = Messaging.ConvertedOriginals.ContractOf(deserializedPayload, jsonEnvelope.Contract),   // #3372: the version the payload was written as
      // #3216: an ordinary composite's child positions, which its fan-out reads from this envelope.
      InnerSourceCommitSequences = jsonEnvelope.InnerSourceCommitSequences.AsPositionList(),
      InnerSourceStreamVersions = jsonEnvelope.InnerSourceStreamVersions.AsPositionList(),
      CausedByServiceId = jsonEnvelope.CausedByServiceId,
      CausedByCommitSequence = jsonEnvelope.CausedByCommitSequence,
    };
  }

  /// <summary>
  /// Sets the envelope's priority and returns the same envelope, so a builder can declare and keep constructing.
  /// The dispatcher's producer hooks keep an explicit number; see <see cref="Whizbang.Core.Priority.WorkPriority"/>.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#the-c-api</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeExtensionsTests.cs:WithPriority_SetsTheNumber_AndReturnsTheSameEnvelopeAsync</tests>
  public static MessageEnvelope<TPayload> WithPriority<TPayload>(this MessageEnvelope<TPayload> envelope, int priority) {
    ArgumentNullException.ThrowIfNull(envelope);
    envelope.Priority = priority;
    return envelope;
  }

  /// <summary>
  /// #3216: a list of child positions an envelope carries, as the concrete list the envelope stores: the same list when it
  /// is one, a copy otherwise, null for none.
  /// </summary>
  /// <param name="positions">The positions, or null.</param>
  /// <returns>The list, or null.</returns>
  internal static List<long>? AsPositionList(this IReadOnlyList<long>? positions) =>
    positions is null ? null : positions as List<long> ?? [.. positions];
}
