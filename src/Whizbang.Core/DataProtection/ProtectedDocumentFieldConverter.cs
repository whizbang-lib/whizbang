// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The converter the generator attaches to each protected member of a perspective model (#2918). Writing stores the value
/// in the storage it resolves to (<see cref="ProtectedMember.StorageUnder"/>): sealed under its subject's key as
/// <c>{"dek","ver","alg","nonce","ct","sub","cls","pur"}</c>, or plaintext. Reading accepts both forms
/// (<see cref="ProtectedDocuments.Read{T}"/>). A sealed write outside the perspective pipeline throws, never writing
/// plaintext.
/// </summary>
/// <typeparam name="T">The member's type.</typeparam>
/// <param name="member">The member, as registered.</param>
/// <param name="inner">The metadata the value itself is written and read with.</param>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedDocumentFieldConverterTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ProtectedDocumentFieldConverter<T>(ProtectedMember member, JsonTypeInfo<T> inner) : JsonConverter<T>, IProtectedDocumentMember, IProtectedMemberConverter {
  /// <inheritdoc />
  public ProtectedMember Member { get; } = member ?? throw new ArgumentNullException(nameof(member));
  private readonly JsonTypeInfo<T> _inner = inner ?? throw new ArgumentNullException(nameof(inner));

  /// <inheritdoc />
  public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
    ProtectedDocuments.Read(JsonElement.ParseValue(ref reader), _inner);

  /// <inheritdoc />
  public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
    ProtectedDocuments.Write(writer, Member, value, _inner);
}

/// <summary>
/// The protected model member a document converter stores (#2980): how the erasure cascade learns the name a member is
/// stored under, from the serializer metadata, without reflection.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedDocumentFieldConverterTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IProtectedDocumentMember {
  /// <summary>The member, as registered.</summary>
  ProtectedMember Member { get; }
}
