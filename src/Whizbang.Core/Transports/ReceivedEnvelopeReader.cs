// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Transports;

/// <summary>
/// Reads a received body as an envelope as received: <see cref="MessageEnvelope{TMessage}"/> of <see cref="JsonElement"/>,
/// whatever its payload type, so a transport can hand on to be stored a valid envelope it cannot read as its typed form
/// (an unknown type, or a body the typed read rejects) instead of settling it with the broker unstored (#1720).
/// </summary>
/// <docs>messaging/transports/transports#transport-message</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Transports/ReceivedEnvelopeReaderTests.cs</tests>
public static class ReceivedEnvelopeReader {
  /// <summary>
  /// The body as an envelope as received, or <see langword="null"/> when it is not one: not JSON, JSON missing a
  /// member every envelope carries, no message id, or an id that is not a message id (MessageId validates it as it is
  /// read).
  /// </summary>
  /// <param name="body">The received body.</param>
  /// <param name="options">The transport's serializer options; the framework's own are used when they describe no
  /// envelope of <see cref="JsonElement"/>.</param>
  /// <returns>The envelope, or <see langword="null"/>.</returns>
  public static MessageEnvelope<JsonElement>? TryRead(string? body, JsonSerializerOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    if (string.IsNullOrWhiteSpace(body)) {
      return null;
    }
    var typeInfo = _ownTypeInfo(options)
      ?? Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
    try {
      // An envelope missing its id reads with the empty id, which nothing stores or gives custody under.
      return JsonSerializer.Deserialize(body, typeInfo) is MessageEnvelope<JsonElement> envelope
             && envelope.MessageId.Value != Guid.Empty
        ? envelope
        : null;
    } catch (Exception ex) when (ex is JsonException or ArgumentException) {
      return null;
    }
  }

  /// <summary>
  /// The body as the typed envelope <paramref name="typeInfo"/> describes, with its payload as it was sent. Every
  /// transport reads a typed envelope here: the typed payload has only the fields this build knows, so storing it would
  /// drop the rest for good (#3389).
  /// </summary>
  /// <param name="body">The received body.</param>
  /// <param name="typeInfo">The typed envelope's metadata.</param>
  /// <param name="payload">The payload as sent, for <see cref="TransportMessage.ReceivedPayload"/>; null when the envelope is.</param>
  /// <returns>The envelope, or <see langword="null"/> when the typed read rejects the body: not the type's JSON, or a
  /// message id that is not a UUIDv7 (an <see cref="ArgumentException"/> as it is read).</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Transports/ReceivedEnvelopeReaderTests.cs:TryReadTyped_AFieldThisBuildDoesNotHave_IsInTheReceivedPayloadAsync</tests>
  public static IMessageEnvelope? TryReadTyped(string body, JsonTypeInfo typeInfo, out JsonElement? payload) {
    ArgumentNullException.ThrowIfNull(body);
    ArgumentNullException.ThrowIfNull(typeInfo);
    payload = null;
    try {
      var utf8 = Encoding.UTF8.GetBytes(body);
      if (JsonSerializer.Deserialize(utf8, typeInfo) is not IMessageEnvelope envelope) {
        return null;
      }
      payload = PayloadOf(utf8, typeInfo.Options);
      return envelope;
    } catch (Exception ex) when (ex is JsonException or ArgumentException) {
      return null;
    }
  }

  /// <summary>
  /// The payload of a serialized envelope as it was written, without reading the rest of the envelope, or
  /// <see langword="null"/> when it has none.
  /// </summary>
  /// <param name="envelope">A serialized envelope a typed read already accepted.</param>
  /// <param name="options">The options that read used.</param>
  /// <returns>The payload, which holds no reference to <paramref name="envelope"/>.</returns>
  internal static JsonElement? PayloadOf(ReadOnlySpan<byte> envelope, JsonSerializerOptions options) {
    var reader = new Utf8JsonReader(envelope, new JsonReaderOptions {
      AllowTrailingCommas = options.AllowTrailingCommas,
      CommentHandling = options.ReadCommentHandling,
      MaxDepth = options.MaxDepth,
    });
    JsonElement? payload = null;
    reader.Read();
    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName) {
      var isPayload = reader.ValueTextEquals("p"u8);
      reader.Read();
      if (isPayload) {
        // The last one wins, as it does for the serializer.
        payload = JsonElement.ParseValue(ref reader);
      } else {
        reader.Skip();
      }
    }
    return payload;
  }

  /// <summary>
  /// The transport's own metadata for an envelope of <see cref="JsonElement"/>, or <see langword="null"/> when its
  /// options describe none: a resolver that returns nothing for the type, or one that throws or answers with metadata
  /// for another type (which the serializer reports as <see cref="InvalidOperationException"/>).
  /// </summary>
  private static JsonTypeInfo? _ownTypeInfo(JsonSerializerOptions options) {
    try {
      return options.TryGetTypeInfo(typeof(MessageEnvelope<JsonElement>), out var own) ? own : null;
    } catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) {
      return null;
    }
  }
}
