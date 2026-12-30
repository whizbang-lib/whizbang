// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Whizbang.Core.Security;

/// <summary>
/// Compact JSON Web Tokens (RFC 7519) as Whizbang's own packages use them: ES256 for what Whizbang signs (a service's
/// assertion and the central service's access tokens, #2852), and RS256 or ES256 to verify a trusted external issuer's token
/// (the central service's, and the one a storage provider's web request carries, #3241). Written over
/// <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/>, so no reflection is involved.
/// </summary>
/// <tests>tests/Whizbang.Central.Client.Tests/CompactJwtTests.cs</tests>
internal static class CompactJwt {
  internal const string ES256 = "ES256";
  internal const string RS256 = "RS256";

  /// <summary>Signs a token with ES256 (P-256, SHA-256, the signature as r || s).</summary>
  /// <param name="key">The private key.</param>
  /// <param name="keyId">The <c>kid</c> header.</param>
  /// <param name="writeClaims">Writes the claims into the payload object.</param>
  /// <returns>The compact token.</returns>
  internal static string SignEs256(ECDsa key, string keyId, Action<Utf8JsonWriter> writeClaims) =>
    SignEs256(key, Es256SigningInput(keyId, writeClaims));

  /// <summary>Signs what <see cref="Es256SigningInput"/> answered, for a caller that builds a token before it takes its key.</summary>
  /// <param name="key">The private key of the key id the input names.</param>
  /// <param name="signingInput">The token's header and payload.</param>
  /// <returns>The compact token.</returns>
  internal static string SignEs256(ECDsa key, string signingInput) {
    var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256,
      DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
  }

  /// <summary>The header and payload of an ES256 token, encoded: what its signature covers.</summary>
  /// <param name="keyId">The <c>kid</c> header.</param>
  /// <param name="writeClaims">Writes the claims into the payload object.</param>
  /// <returns>The signing input.</returns>
  internal static string Es256SigningInput(string keyId, Action<Utf8JsonWriter> writeClaims) {
    var header = _json(writer => {
      writer.WriteString("alg", ES256);
      writer.WriteString("typ", "JWT");
      writer.WriteString("kid", keyId);
    });
    var payload = _json(writeClaims);
    return $"{Base64Url.EncodeToString(header)}.{Base64Url.EncodeToString(payload)}";
  }

  /// <summary>Parses a compact token without verifying it; <see langword="null"/> when it is not one.</summary>
  /// <param name="token">The compact token.</param>
  /// <returns>The parsed token, or <see langword="null"/>.</returns>
  internal static JwtToken? Parse(string? token) {
    if (string.IsNullOrEmpty(token)) {
      return null;
    }
    var parts = token.Split('.');
    if (parts.Length != 3) {
      return null;
    }
    if (_bytes(parts[2]) is not { } signature || _document(parts[0]) is not { } header) {
      return null;
    }
    if (_document(parts[1]) is not { } payload) {
      header.Dispose();
      return null;
    }
    if (header.RootElement.ValueKind != JsonValueKind.Object || payload.RootElement.ValueKind != JsonValueKind.Object) {
      header.Dispose();
      payload.Dispose();
      return null;
    }
    return new JwtToken(header, payload, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature);
  }

  // A base64url part's bytes, or null when it is not base64url.
  private static byte[]? _bytes(string part) {
    try {
      return Base64Url.DecodeFromChars(part);
    } catch (FormatException) {
      return null;
    }
  }

  // A base64url part as JSON, or null when it is not base64url JSON.
  private static JsonDocument? _document(string part) {
    if (_bytes(part) is not { } bytes) {
      return null;
    }
    try {
      return JsonDocument.Parse(bytes);
    } catch (JsonException) {
      return null;
    }
  }

  /// <summary>Whether <paramref name="token"/> is signed with ES256 by <paramref name="key"/>.</summary>
  internal static bool VerifyEs256(JwtToken token, ECDsa key) =>
    token.Algorithm == ES256
    && key.VerifyData(token.SigningInput, token.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

  /// <summary>Whether <paramref name="token"/> is signed with RS256 by <paramref name="key"/>.</summary>
  internal static bool VerifyRs256(JwtToken token, RSA key) =>
    token.Algorithm == RS256 && key.VerifyData(token.SigningInput, token.Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

  /// <summary>The public half of a P-256 key as a JSON Web Key.</summary>
  internal static JwkWire PublicJwk(ECDsa key, string keyId) {
    var parameters = key.ExportParameters(includePrivateParameters: false);
    return new JwkWire("EC", keyId, ES256, "sig", "P-256",
      Base64Url.EncodeToString(parameters.Q.X), Base64Url.EncodeToString(parameters.Q.Y), null, null);
  }

  /// <summary>Whether <paramref name="token"/> is signed by <paramref name="jwk"/>, an EC P-256 or RSA public key.</summary>
  internal static bool Verify(JwtToken token, JwkWire jwk) {
    if (jwk is { Kty: "EC", Crv: "P-256", X: { } x, Y: { } y }) {
      using var ec = ECDsa.Create(new ECParameters {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = Base64Url.DecodeFromChars(x), Y = Base64Url.DecodeFromChars(y) },
      });
      return VerifyEs256(token, ec);
    }
    if (jwk is { Kty: "RSA", N: { } n, E: { } e }) {
      using var rsa = RSA.Create(new RSAParameters { Modulus = Base64Url.DecodeFromChars(n), Exponent = Base64Url.DecodeFromChars(e) });
      return VerifyRs256(token, rsa);
    }
    return false;
  }

  private static byte[] _json(Action<Utf8JsonWriter> write) {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartObject();
      write(writer);
      writer.WriteEndObject();
    }
    return buffer.WrittenSpan.ToArray();
  }
}

/// <summary>A parsed, not yet verified, compact token.</summary>
internal sealed class JwtToken : IDisposable {
  private readonly JsonDocument _header;
  private readonly JsonDocument _payload;

  internal JwtToken(JsonDocument header, JsonDocument payload, byte[] signingInput, byte[] signature) {
    _header = header;
    _payload = payload;
    SigningInput = signingInput;
    Signature = signature;
  }

  internal byte[] SigningInput { get; }

  internal byte[] Signature { get; }

  /// <summary>The <c>alg</c> header.</summary>
  internal string? Algorithm => _string(_header.RootElement, "alg");

  /// <summary>The <c>kid</c> header.</summary>
  internal string? KeyId => _string(_header.RootElement, "kid");

  /// <summary>A string claim, or <see langword="null"/>.</summary>
  internal string? Claim(string name) => _string(_payload.RootElement, name);

  /// <summary>A numeric date claim (seconds since the epoch), or <see langword="null"/>.</summary>
  internal DateTimeOffset? Time(string name) =>
    _payload.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds)
      ? DateTimeOffset.FromUnixTimeSeconds(seconds)
      : null;

  /// <summary>A claim that is a string or an array of strings, as a list.</summary>
  internal IReadOnlyList<string> Claims(string name) {
    if (!_payload.RootElement.TryGetProperty(name, out var value)) {
      return [];
    }
    return value.ValueKind switch {
      JsonValueKind.String => [value.GetString()!],
      JsonValueKind.Array => [.. value.EnumerateArray().Where(static v => v.ValueKind == JsonValueKind.String).Select(static v => v.GetString()!)],
      _ => [],
    };
  }

  public void Dispose() {
    _header.Dispose();
    _payload.Dispose();
  }

  private static string? _string(JsonElement element, string name) =>
    element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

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
