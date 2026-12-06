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
  public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
    throw new NotImplementedException();
}
