// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Core;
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
internal sealed class AzureKeyVaultCentralKeyVault(Uri keyId, TokenCredential credential, CryptographyClientOptions clientOptions) : ICentralKeyVault {
  /// <summary>This backend's name, as <c>Whizbang:Central:KeyBackend</c> names it.</summary>
  internal const string NAME = "azure-key-vault";

  public string Name => throw new NotImplementedException($"{keyId}{credential}{clientOptions}");

  public string KeyName => throw new NotImplementedException();

  public ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  public ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken) =>
    throw new NotImplementedException();
}
