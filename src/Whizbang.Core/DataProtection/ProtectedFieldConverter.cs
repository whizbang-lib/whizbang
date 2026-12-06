// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The converter the generator attaches to each protected member. Writing seals the value's JSON under its subject key from
/// the entered lease (<see cref="SubjectKeyLeaseScope"/>) as <c>{"dek","ver","alg","nonce","ct"}</c>; with no lease it
/// throws, never writing plaintext. Reading opens the envelope with the key the lease holds under its id; a key the lease
/// does not hold (destroyed) reads as the type's default, so the message still materializes with the value redacted.
/// </summary>
/// <typeparam name="T">The member's type.</typeparam>
/// <param name="member">The member, as registered.</param>
/// <param name="inner">The metadata the value itself is written and read with.</param>
/// <docs>fundamentals/security/subject-data-protection#the-field-envelope</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedFieldConverterTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ProtectedFieldConverter<T>(ProtectedMember member, JsonTypeInfo<T> inner) : JsonConverter<T> {
  private readonly ProtectedMember _member = member ?? throw new ArgumentNullException(nameof(member));
  private readonly JsonTypeInfo<T> _inner = inner ?? throw new ArgumentNullException(nameof(inner));

  /// <inheritdoc />
  public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
    var element = JsonElement.ParseValue(ref reader);
    if (!_isEnvelope(element)) {
      // Written before the member was protected: read as it was written.
      return element.Deserialize(_inner);
    }
    var frame = SubjectKeyLeaseScope.Current ?? throw _noLease("read");
    var envelope = new ProtectedFieldEnvelope(
      element.GetProperty(DEK).GetGuid(),
      element.GetProperty(VERSION).GetInt32(),
      element.GetProperty(ALGORITHM).GetString()!,
      element.GetProperty(NONCE).GetBytesFromBase64(),
      element.GetProperty(CIPHERTEXT).GetBytesFromBase64());
    // A key the lease does not hold was destroyed: the value is erased, and reads as the type's default.
    if (frame.Lease.FindByDekId(envelope.DekId) is not { } key) {
      return default;
    }
    return JsonSerializer.Deserialize(frame.Cipher.Decrypt(key, envelope), _inner);
  }

  /// <inheritdoc />
  public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) {
    var frame = SubjectKeyLeaseScope.Current ?? throw _noLease("written");
    if (!frame.Objects.TryPeek(out var owner) || owner.Subjects is not { } subjects) {
      throw new ProtectedDataException(
        $"Protected member '{_member.Name}' was written outside the message that declares it, so its subject is unknown.");
    }
    var subject = ProtectedTypes.SubjectAt(subjects, _member.SubjectIndex) ?? throw ProtectedTypes.SubjectMissing(owner.Value.GetType(), _member.Name);
    var reference = new SubjectKeyRef(subject, _member.DataClass, _member.Purpose);
    var key = frame.Lease[reference] ?? throw new ProtectedDataException(
      $"Protected member '{_member.Name}' needs the {reference.DataClass} key of subject {subject}, which the entered lease "
      + "does not hold: the pipeline resolves every key a message needs before it serializes it.");
    var envelope = frame.Cipher.Encrypt(key, JsonSerializer.SerializeToUtf8Bytes(value, _inner));
    writer.WriteStartObject();
    writer.WriteString(DEK, envelope.DekId);
    writer.WriteNumber(VERSION, envelope.KeyVersion);
    writer.WriteString(ALGORITHM, envelope.Algorithm);
    writer.WriteBase64String(NONCE, envelope.Nonce);
    writer.WriteBase64String(CIPHERTEXT, envelope.Ciphertext);
    writer.WriteEndObject();
  }

  private const string DEK = "dek";
  private const string VERSION = "ver";
  private const string ALGORITHM = "alg";
  private const string NONCE = "nonce";
  private const string CIPHERTEXT = "ct";

  private static bool _isEnvelope(JsonElement element) =>
    element.ValueKind == JsonValueKind.Object
    && element.TryGetProperty(DEK, out _)
    && element.TryGetProperty(CIPHERTEXT, out _);

  private ProtectedDataException _noLease(string action) =>
    new($"Protected member '{_member.Name}' was {action} outside a subject key lease. Protected values are never written in "
      + "plaintext: the dispatcher and the event stores resolve a message's keys before they serialize or read it, so this "
      + "is a serializer call that bypassed the pipeline.");
}
