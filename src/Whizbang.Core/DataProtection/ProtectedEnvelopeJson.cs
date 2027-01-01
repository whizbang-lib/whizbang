// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The JSON form of a sealed value: <c>{"dek","ver","alg","nonce","ct"}</c> in a message, and the same with
/// <c>"sub"</c>, <c>"cls"</c> and <c>"pur"</c> in a perspective document, so a document's value names the key it needs
/// without the member that holds it (a document is read by readers that see one value at a time).
/// </summary>
internal static class ProtectedEnvelopeJson {
  private const string DEK = "dek";
  private const string VERSION = "ver";
  private const string ALGORITHM = "alg";
  private const string NONCE = "nonce";
  private const string CIPHERTEXT = "ct";
  private const string SUBJECT = "sub";
  private const string DATA_CLASS = "cls";
  private const string PURPOSE = "pur";
  private const string HASH = "h";

  /// <summary>Whether <paramref name="element"/> is a sealed value rather than a plaintext one.</summary>
  public static bool IsEnvelope(JsonElement element) =>
    element.ValueKind == JsonValueKind.Object
    && element.TryGetProperty(DEK, out _)
    && element.TryGetProperty(CIPHERTEXT, out _);

  /// <summary>The envelope <paramref name="element"/> holds.</summary>
  public static ProtectedFieldEnvelope Read(JsonElement element) => new(
    element.GetProperty(DEK).GetGuid(),
    element.GetProperty(VERSION).GetInt32(),
    element.GetProperty(ALGORITHM).GetString()!,
    element.GetProperty(NONCE).GetBytesFromBase64(),
    element.GetProperty(CIPHERTEXT).GetBytesFromBase64());

  /// <summary>The key a document's sealed value names, or <see langword="null"/> when it names none (a message's form).</summary>
  public static SubjectKeyRef? KeyOf(JsonElement element) {
    if (!element.TryGetProperty(SUBJECT, out var subject) || !element.TryGetProperty(DATA_CLASS, out var dataClass)) {
      return null;
    }
    var purpose = element.TryGetProperty(PURPOSE, out var named) ? named.GetString() : null;
    return new SubjectKeyRef(subject.GetGuid(), dataClass.GetString()!, purpose);
  }

  /// <summary>
  /// Writes <paramref name="envelope"/>, naming <paramref name="key"/> when it is a document's, and the keyed hash of an
  /// indexed document member.
  /// </summary>
  public static void Write(Utf8JsonWriter writer, ProtectedFieldEnvelope envelope, SubjectKeyRef? key, string? hash = null) {
    writer.WriteStartObject();
    writer.WriteString(DEK, envelope.DekId);
    writer.WriteNumber(VERSION, envelope.KeyVersion);
    writer.WriteString(ALGORITHM, envelope.Algorithm);
    writer.WriteBase64String(NONCE, envelope.Nonce);
    writer.WriteBase64String(CIPHERTEXT, envelope.Ciphertext);
    if (key is { } named) {
      writer.WriteString(SUBJECT, named.Subject);
      writer.WriteString(DATA_CLASS, named.DataClass);
      if (named.Purpose is { } purpose) {
        writer.WriteString(PURPOSE, purpose);
      }
    }
    if (hash is not null) {
      writer.WriteString(HASH, hash);
    }
    writer.WriteEndObject();
  }
}
