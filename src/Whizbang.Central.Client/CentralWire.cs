// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Client;

// The central service's wire contracts (#2852), shared by the server and the client and serialized by the
// source-generated CentralJsonContext only (AOT-safe). Key material crosses as base64, over TLS, to authorized callers.

/// <summary>One key reference on the wire.</summary>
internal sealed record KeyRefWire(Guid Subject, string Class, string? Purpose) {
  internal static KeyRefWire From(SubjectKeyRef reference) => new(reference.Subject, reference.DataClass, reference.Purpose);

  internal SubjectKeyRef ToRef() => new(Subject, Class, Purpose);
}

/// <summary>A set of key references: get-or-create and get by references.</summary>
internal sealed record KeyRefsRequest(IReadOnlyList<KeyRefWire> Refs);

/// <summary>A get: by references, or by a selector (never both).</summary>
internal sealed record GetRequest(IReadOnlyList<KeyRefWire>? Refs, SelectorWire? Selector);

/// <summary>
/// A selector on the wire; a <see langword="null"/> axis matches every value. <paramref name="CreatedBefore"/> (#3009)
/// narrows it to keys created before a time, and <paramref name="Origin"/> names why an erasure runs (left out for one
/// asked for directly). A request that carries <paramref name="CreatedBefore"/> is sent on the aged routes
/// (<see cref="CentralRoutes.DESTROY_AGED"/> and its siblings), which only a central service that applies it serves.
/// </summary>
internal sealed record SelectorWire(
    IReadOnlyList<Guid>? Subjects, IReadOnlyList<string>? Classes, IReadOnlyList<string?>? Purposes,
    DateTimeOffset? CreatedBefore = null, string? Origin = null) {
  internal static SelectorWire From(SubjectKeySelector selector) =>
    new(selector.Subjects?.ToList(), selector.Classes?.ToList(), selector.Purposes?.ToList(), selector.CreatedBefore,
      selector.Origin == SubjectErasureOrigin.OnDemand ? null : SubjectErasureOrigins.NameOf(selector.Origin));

  internal SubjectKeySelector ToSelector() => new() {
    Subjects = Subjects,
    Classes = Classes,
    Purposes = Purposes,
    CreatedBefore = CreatedBefore,
    Origin = SubjectErasureOrigins.Parse(Origin),
  };
}

/// <summary>A get, describe or destroy by selector.</summary>
internal sealed record SelectorRequest(SelectorWire Selector, bool DryRun = false);

/// <summary>One unwrapped key.</summary>
internal sealed record KeyWire(KeyRefWire Ref, Guid DekId, int Version, byte[] Material);

/// <summary>
/// A key response that carries the erasure feed's head when it was answered (#2852), so a service learns of an erasure
/// with its next key call rather than at its next poll.
/// </summary>
internal interface IErasureSequenced {
  long ErasureSequence { get; }
}

/// <summary>Keys found or created, and the feed's head.</summary>
internal sealed record KeysResponse(IReadOnlyList<KeyWire> Keys, long ErasureSequence = 0) : IErasureSequenced;

/// <summary>References found, or destroyed, and the feed's head.</summary>
internal sealed record RefsResponse(IReadOnlyList<KeyRefWire> Refs, long ErasureSequence = 0) : IErasureSequenced;

/// <summary>One version of a key: what a retirement names (#3089).</summary>
internal sealed record KeyVersionWire(KeyRefWire Ref, int Version) {
  internal static KeyVersionWire From(SubjectKeyVersion version) => new(KeyRefWire.From(version.Key), version.Version);

  internal SubjectKeyVersion ToVersion() => new(Ref.ToRef(), Version);
}

/// <summary>One version of a key, unwrapped, and when it became current (#3089).</summary>
internal sealed record VersionedKeyWire(Guid DekId, int Version, byte[] Material, DateTimeOffset? CreatedAt) {
  internal static VersionedKeyWire From(SubjectKey key) => new(key.DekId, key.Version, key.Material.ToArray(), key.CreatedAt);

  internal SubjectKey ToKey() => new(DekId, Version, Material) { CreatedAt = CreatedAt };
}

/// <summary>Every version of one key, oldest first (#3089).</summary>
internal sealed record KeyVersionsWire(KeyRefWire Ref, IReadOnlyList<VersionedKeyWire> Versions);

/// <summary>Every version of the keys asked for, and the feed's head (#3089).</summary>
internal sealed record KeyVersionsResponse(IReadOnlyList<KeyVersionsWire> Keys, long ErasureSequence = 0) : IErasureSequenced;

/// <summary>The versions to retire, or preview (#3089).</summary>
internal sealed record RetireVersionsRequest(IReadOnlyList<KeyVersionWire> Versions, bool DryRun = false);

/// <summary>The versions retired, or that would be, and the feed's head (#3089).</summary>
internal sealed record VersionsResponse(IReadOnlyList<KeyVersionWire> Versions, long ErasureSequence = 0) : IErasureSequenced;

/// <summary>One (class, purpose) an index key belongs to.</summary>
internal sealed record IndexSliceWire(string Class, string? Purpose);

/// <summary>The index keys asked for.</summary>
internal sealed record IndexKeysRequest(IReadOnlyList<IndexSliceWire> Slices);

/// <summary>One index key.</summary>
internal sealed record IndexKeyWire(IndexSliceWire Slice, Guid DekId, int Version, byte[] Material);

/// <summary>The index keys found or created, and the feed's head.</summary>
internal sealed record IndexKeysResponse(IReadOnlyList<IndexKeyWire> Keys, long ErasureSequence = 0) : IErasureSequenced;

/// <summary>The erasure feed's head: the sequence of the last erasure appended, 0 before any.</summary>
internal sealed record ErasureSequenceResponse(long ErasureSequence) : IErasureSequenced;

/// <summary>One erasure of the feed.</summary>
internal sealed record ErasureWire(long Sequence, SelectorWire Selector, IReadOnlyList<KeyRefWire> Removed, DateTimeOffset ErasedAt) {
  internal static ErasureWire From(SubjectErasure erasure) =>
    new(erasure.Sequence, SelectorWire.From(erasure.Selector), [.. erasure.Removed.Select(KeyRefWire.From)], erasure.ErasedAt);

  internal SubjectErasure ToErasure() => new(Sequence, Selector.ToSelector(), [.. Removed.Select(static r => r.ToRef())], ErasedAt);
}

/// <summary>The erasures after a cursor, in sequence order, and the feed's head.</summary>
internal sealed record ErasuresResponse(IReadOnlyList<ErasureWire> Erasures, long ErasureSequence) : IErasureSequenced;

/// <summary>
/// A token exchange: either a service's assertion signed with its credential's private key, or a token from a trusted
/// external issuer (a cloud identity).
/// </summary>
internal sealed record TokenRequest(string? Assertion, string? ExternalToken);

/// <summary>An access token and how many seconds it lives.</summary>
internal sealed record TokenResponse(string AccessToken, int ExpiresIn, string TokenType);

/// <summary>Why a request was refused.</summary>
internal sealed record ErrorResponse(string Error, string Message);

/// <summary>An enrollment: a service and the public half of its credential, with the grants it asks for.</summary>
internal sealed record EnrollmentRequest(string Service, string PublicKey, IReadOnlyList<string>? Grants);

/// <summary>An enrolled credential.</summary>
internal sealed record EnrollmentResponse(string Service, Guid CredentialId, IReadOnlyList<string> Grants);

/// <summary>An external identity mapped to an enrolled service.</summary>
internal sealed record ExternalIdentityRequest(string Issuer, string Subject, string Service);

/// <summary>The public signing keys, as a JSON Web Key Set.</summary>
internal sealed record JwksResponse([property: JsonPropertyName("keys")] IReadOnlyList<JwkWire> Keys);

/// <summary>One public key of a JSON Web Key Set (EC P-256 or RSA).</summary>
internal sealed record JwkWire(
  [property: JsonPropertyName("kty")] string Kty,
  [property: JsonPropertyName("kid")] string? Kid,
  [property: JsonPropertyName("alg")] string? Alg,
  [property: JsonPropertyName("use")] string? Use,
  [property: JsonPropertyName("crv")] string? Crv,
  [property: JsonPropertyName("x")] string? X,
  [property: JsonPropertyName("y")] string? Y,
  [property: JsonPropertyName("n")] string? N,
  [property: JsonPropertyName("e")] string? E);

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
  DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KeyRefsRequest))]
[JsonSerializable(typeof(GetRequest))]
[JsonSerializable(typeof(SelectorRequest))]
[JsonSerializable(typeof(SelectorWire))]
[JsonSerializable(typeof(KeysResponse))]
[JsonSerializable(typeof(RefsResponse))]
[JsonSerializable(typeof(IndexKeysRequest))]
[JsonSerializable(typeof(IndexKeysResponse))]
[JsonSerializable(typeof(TokenRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(EnrollmentRequest))]
[JsonSerializable(typeof(EnrollmentResponse))]
[JsonSerializable(typeof(ExternalIdentityRequest))]
[JsonSerializable(typeof(JwksResponse))]
[JsonSerializable(typeof(ErasureSequenceResponse))]
[JsonSerializable(typeof(ErasuresResponse))]
[JsonSerializable(typeof(KeyVersionsResponse))]
[JsonSerializable(typeof(RetireVersionsRequest))]
[JsonSerializable(typeof(VersionsResponse))]
internal sealed partial class CentralJsonContext : JsonSerializerContext;
