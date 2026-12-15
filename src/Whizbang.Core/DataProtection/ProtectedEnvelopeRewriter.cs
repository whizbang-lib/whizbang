// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Every version of one key an eager re-encryption holds (#3089): the current one, which values are re-sealed under, and the
/// earlier ones still kept, whose values it opens.
/// </summary>
/// <param name="Current">The key's current version.</param>
/// <param name="Previous">The earlier versions the key store still keeps, by version.</param>
internal sealed record SubjectKeyVersions(SubjectKey Current, IReadOnlyDictionary<int, SubjectKey> Previous);

/// <summary>What re-sealing one stored document found: how many values it re-sealed and how many it could not open.</summary>
/// <param name="Json">The document with every value re-sealed, or <see langword="null"/> when it re-sealed none.</param>
/// <param name="Resealed">The values re-sealed under the current version.</param>
/// <param name="Unreadable">The values under an earlier version the key store no longer keeps: left as they are.</param>
internal sealed record ResealedDocument(string? Json, int Resealed, int Unreadable);

/// <summary>
/// Re-seals the sealed values of a stored document, an event's payload, a read model's document or a snapshot, under the
/// current version of their key (#3089). A sealed value describes itself (<c>{"dek","ver","alg","nonce","ct"}</c>, with a
/// document's <c>"sub"</c>, <c>"cls"</c>, <c>"pur"</c> and <c>"h"</c> beside them), so no type is consulted: every value
/// whose key is held at an earlier version than its current one is opened with the version it pins and sealed again under
/// the current one. Whatever else a value or the document holds is kept as it was, the keyed hash included, since an index
/// key is not a subject key and is not rotated.
/// </summary>
internal static class ProtectedEnvelopeRewriter {
  private const string DEK = "dek";
  private const string VERSION = "ver";
  private const string ALGORITHM = "alg";
  private const string NONCE = "nonce";
  private const string CIPHERTEXT = "ct";

  /// <summary>Re-seals <paramref name="json"/>'s values under the keys <paramref name="keys"/> holds, by key id.</summary>
  /// <param name="json">The stored document.</param>
  /// <param name="keys">The versions of each key being re-encrypted, by key id.</param>
  /// <param name="cipher">The cipher values are opened and sealed with.</param>
  /// <returns>The re-sealed document, or what was found when nothing was re-sealed.</returns>
  internal static ResealedDocument Reseal(string json, IReadOnlyDictionary<Guid, SubjectKeyVersions> keys, IFieldCipher cipher) {
    var root = JsonNode.Parse(json);
    var tally = new int[2];
    _visit(root, keys, cipher, tally);
    return new ResealedDocument(tally[0] > 0 ? root!.ToJsonString() : null, tally[0], tally[1]);
  }

  private static void _visit(JsonNode? node, IReadOnlyDictionary<Guid, SubjectKeyVersions> keys, IFieldCipher cipher, int[] tally) {
    switch (node) {
      case JsonObject sealedValue when _isEnvelope(sealedValue):
        _reseal(sealedValue, keys, cipher, tally);
        break;
      case JsonObject container:
        foreach (var (_, child) in container) {
          _visit(child, keys, cipher, tally);
        }
        break;
      case JsonArray array:
        foreach (var child in array) {
          _visit(child, keys, cipher, tally);
        }
        break;
    }
  }

  // The shape every reader recognizes a sealed value by (ProtectedEnvelopeJson.IsEnvelope).
  private static bool _isEnvelope(JsonObject value) => value.ContainsKey(DEK) && value.ContainsKey(CIPHERTEXT);

  private static void _reseal(JsonObject value, IReadOnlyDictionary<Guid, SubjectKeyVersions> keys, IFieldCipher cipher, int[] tally) {
    var envelope = new ProtectedFieldEnvelope(
      value[DEK]!.GetValue<Guid>(), value[VERSION]!.GetValue<int>(), value[ALGORITHM]!.GetValue<string>(),
      Convert.FromBase64String(value[NONCE]!.GetValue<string>()), Convert.FromBase64String(value[CIPHERTEXT]!.GetValue<string>()));
    // Another key's value, or one under the current version already: left as it is.
    if (!keys.TryGetValue(envelope.DekId, out var versions) || envelope.KeyVersion == versions.Current.Version) {
      return;
    }
    if (!versions.Previous.TryGetValue(envelope.KeyVersion, out var pinned)) {
      tally[1]++;
      return;
    }
    var plaintext = cipher.Decrypt(pinned, envelope);
    try {
      var resealed = cipher.Encrypt(versions.Current, plaintext);
      value[VERSION] = resealed.KeyVersion;
      value[ALGORITHM] = resealed.Algorithm;
      value[NONCE] = Convert.ToBase64String(resealed.Nonce);
      value[CIPHERTEXT] = Convert.ToBase64String(resealed.Ciphertext);
      tally[0]++;
    } finally {
      System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext);
    }
  }
}
