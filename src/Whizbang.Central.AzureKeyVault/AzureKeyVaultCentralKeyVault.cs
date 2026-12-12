// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Azure.Core;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

namespace Whizbang.Central.AzureKeyVault;

/// <summary>
/// The central service's key encryption key in Azure Key Vault (#3065): an RSA key that wraps, with RSA-OAEP-256, the one
/// key each central instance wraps data keys under in process. It is asked to unwrap once per instance and
/// <c>Whizbang:Central:VaultKeyLifetime</c>, never per data key, so the drain's batched key reads cost no vault call, and a
/// key disabled or an access policy removed in the vault stops the central service within one lifetime. No subject key is
/// a vault object: a destroy deletes the key's row in the key database, never anything in the vault, so soft delete and
/// purge protection apply to the key encryption key alone (keep purge protection on: losing it loses every key).
/// </summary>
internal sealed class AzureKeyVaultCentralKeyVault(Uri keyId, TokenCredential credential, KeyClientOptions keyClientOptions,
    CryptographyClientOptions clientOptions) : ICentralKeyVault {
  /// <summary>This backend's name, as <c>Whizbang:Central:KeyBackend</c> names it.</summary>
  internal const string NAME = "azure-key-vault";

  private readonly ConcurrentDictionary<string, CryptographyClient> _clients = new(StringComparer.Ordinal);

  public string Name => NAME;

  public string KeyName { get; } = keyId.AbsoluteUri.TrimEnd('/');

  public async ValueTask<string> GetCurrentKeyVersionAsync(CancellationToken cancellationToken) {
    // A key named without a version is read for its current one; a key named with one stays on it.
    var identifier = new KeyVaultKeyIdentifier(keyId);
    return string.IsNullOrEmpty(identifier.Version)
      ? (await new KeyClient(identifier.VaultUri, credential, keyClientOptions).GetKeyAsync(identifier.Name, cancellationToken: cancellationToken)
        .ConfigureAwait(false)).Value.Id.AbsoluteUri
      : identifier.SourceId.AbsoluteUri;
  }

  public async ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken) {
    // Wrapped under an exact version, recorded with the key, so a rotation in the vault never orphans it: a key named
    // without one is read first for its current version (once per instance and lifetime, like the wrap itself).
    var version = await GetCurrentKeyVersionAsync(cancellationToken).ConfigureAwait(false);
    var result = await _client(version).WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, key.ToArray(), cancellationToken).ConfigureAwait(false);
    return new CentralVaultWrappedKey(result.KeyId, result.EncryptedKey);
  }

  public async ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken) {
    // The exact version that wrapped it: a key rotated in the vault since still unwraps what its earlier version wrapped.
    var result = await _client(wrapped.KeyVersion).UnwrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, wrapped.WrappedKey, cancellationToken)
      .ConfigureAwait(false);
    return result.Key;
  }

  private CryptographyClient _client(string key) =>
    _clients.GetOrAdd(key, static (id, state) => new CryptographyClient(new Uri(id, UriKind.Absolute), state.credential, state.clientOptions),
      (credential, clientOptions));
}
