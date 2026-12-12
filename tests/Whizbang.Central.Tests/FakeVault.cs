// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Central.Tests;

/// <summary>
/// A vault in process: wraps with AES-GCM under a key of its own, counts its calls, and can be disabled, as a vault key is.
/// </summary>
internal sealed class FakeVault : ICentralKeyVault {
  private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
  private int _version;

  public string Name => "fake-vault";

  public string KeyName => "https://vault.example/keys/central";

  internal int Wraps { get; private set; }

  internal int Unwraps { get; private set; }

  internal bool Disabled { get; set; }

  public ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken) {
    Wraps++;
    _throwIfDisabled();
    var nonce = RandomNumberGenerator.GetBytes(12);
    var sealedKey = new byte[12 + key.Length + 16];
    nonce.CopyTo(sealedKey, 0);
    using var aes = new AesGcm(_key, 16);
    aes.Encrypt(nonce, key.Span, sealedKey.AsSpan(12, key.Length), sealedKey.AsSpan(12 + key.Length));
    return ValueTask.FromResult(new CentralVaultWrappedKey($"{KeyName}/v{++_version}", sealedKey));
  }

  public ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken) {
    Unwraps++;
    _throwIfDisabled();
    var span = wrapped.WrappedKey.AsSpan();
    var key = new byte[span.Length - 28];
    using var aes = new AesGcm(_key, 16);
    aes.Decrypt(span[..12], span[12..^16], span[^16..], key);
    return ValueTask.FromResult<ReadOnlyMemory<byte>>(key);
  }

  private void _throwIfDisabled() {
    if (Disabled) {
      throw new CryptographicException("The vault key is disabled.");
    }
  }
}

/// <summary>The key database's vault-wrapped keys, in memory; can store another instance's key just before an insert.</summary>
internal sealed class FakeVaultCatalog : ICentralVaultKeyCatalog {
  internal Dictionary<string, CentralVaultWrappedKey> Stored { get; } = [];

  internal (string KeyId, CentralVaultWrappedKey Key)? StoredBeforeAdd { get; set; }

  public ValueTask<CentralVaultWrappedKey?> FindAsync(string keyId, CancellationToken cancellationToken) =>
    ValueTask.FromResult(Stored.GetValueOrDefault(keyId));

  public ValueTask<CentralVaultWrappedKey> AddIfAbsentAsync(string keyId, CentralVaultWrappedKey key, CancellationToken cancellationToken) {
    if (StoredBeforeAdd is { } first) {
      Stored.TryAdd(first.KeyId, first.Key);
    }
    Stored.TryAdd(keyId, key);
    return ValueTask.FromResult(Stored[keyId]);
  }
}
