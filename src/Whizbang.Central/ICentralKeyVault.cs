// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central;

/// <summary>
/// A vault that holds the central service's key encryption key (#3065): Azure Key Vault, and later HashiCorp Vault or AWS
/// KMS, each in a companion package. The central service never asks it for a subject key. It asks it to wrap and unwrap one
/// key of its own, the vault-wrapped key that wraps every data key in the key database, once per instance and then again
/// each time <see cref="WhizbangCentralOptions.VaultKeyLifetime"/> runs out. Subject keys, the erasure feed, the destroy
/// audit and the key catalog stay in the key database, so a destroy never waits on the vault and the feed stays gap-free.
/// </summary>
/// <remarks>
/// A companion package registers its implementation as a singleton; <c>AddWhizbangCentral()</c> then makes it the key
/// backend (or the source of a backend migration, see <see cref="WhizbangCentralOptions.KeyBackend"/>).
/// </remarks>
/// <docs>fundamentals/security/central-service#key-backends</docs>
/// <tests>tests/Whizbang.Central.Tests/CentralKeyProtectionTests.cs</tests>
public interface ICentralKeyVault {
  /// <summary>The backend's name, as <see cref="WhizbangCentralOptions.KeyBackend"/> names it (for example <c>azure-key-vault</c>).</summary>
  string Name { get; }

  /// <summary>
  /// The vault key this instance wraps with, without a version (for Azure Key Vault, the key's identifier). Recorded with
  /// the key it wraps, so a different vault key is a different key encryption key.
  /// </summary>
  string KeyName { get; }

  /// <summary>
  /// The vault key's current version, as a wrap records it (#3089): what the keys the vault holds are re-wrapped under when
  /// the vault key is rotated, so its earlier version can be disabled.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The exact current version (for Azure Key Vault, the versioned key identifier).</returns>
  /// <docs>fundamentals/security/central-service#key-rotation</docs>
  /// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyRotationTests.cs</tests>
  ValueTask<string> GetCurrentKeyVersionAsync(CancellationToken cancellationToken);

  /// <summary>Wraps <paramref name="key"/> under the vault key's current version.</summary>
  /// <param name="key">The key to wrap (32 bytes).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The wrapped key and the exact vault key version that wrapped it.</returns>
  ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken);

  /// <summary>Unwraps a key this vault wrapped, with the vault key version that wrapped it.</summary>
  /// <param name="wrapped">The wrapped key.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The key.</returns>
  ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken);
}

/// <summary>A key wrapped by a vault: the vault key version that wrapped it, and the wrapped bytes.</summary>
/// <param name="KeyVersion">The exact vault key version (for Azure Key Vault, the versioned key identifier).</param>
/// <param name="WrappedKey">The wrapped key.</param>
/// <docs>fundamentals/security/central-service#key-backends</docs>
/// <tests>tests/Whizbang.Central.Tests/CentralKeyProtectionTests.cs</tests>
public sealed record CentralVaultWrappedKey(string KeyVersion, byte[] WrappedKey);
