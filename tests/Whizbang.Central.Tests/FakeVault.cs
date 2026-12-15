// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Central.Tests;

/// <summary>
/// A vault in process: wraps with AES-GCM under a key of its own, counts its calls, and can be disabled, as a vault key is.
/// </summary>
internal sealed class FakeVault : ICentralKeyVault {
  // One key per vault key version, as a vault keeps every version of a key until it is disabled.
  private readonly Dictionary<int, byte[]> _keys = new() { [1] = RandomNumberGenerator.GetBytes(32) };
  private readonly HashSet<int> _disabledVersions = [];
  private int _current = 1;

  public string Name => "fake-vault";

  public string KeyName => "https://vault.example/keys/central";

  internal int Wraps { get; private set; }

  internal int Unwraps { get; private set; }

  internal bool Disabled { get; set; }

  /// <summary>The current version's identifier, as a wrap records it.</summary>
  internal string CurrentVersion => $"{KeyName}/v{_current}";

  /// <summary>Makes a new version of the vault key current (#3089); the earlier ones still unwrap until disabled.</summary>
  internal void Rotate() => _keys[++_current] = RandomNumberGenerator.GetBytes(32);

  /// <summary>Disables one version: what wraps under it no longer unwraps.</summary>
  internal void DisableVersion(int version) => _disabledVersions.Add(version);

  public ValueTask<string> GetCurrentKeyVersionAsync(CancellationToken cancellationToken) {
    _throwIfDisabled();
    return ValueTask.FromResult(CurrentVersion);
  }

  public ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken) {
    Wraps++;
    _throwIfDisabled();
    var nonce = RandomNumberGenerator.GetBytes(12);
    var sealedKey = new byte[12 + key.Length + 16];
    nonce.CopyTo(sealedKey, 0);
    using var aes = new AesGcm(_keys[_current], 16);
    aes.Encrypt(nonce, key.Span, sealedKey.AsSpan(12, key.Length), sealedKey.AsSpan(12 + key.Length));
    return ValueTask.FromResult(new CentralVaultWrappedKey(CurrentVersion, sealedKey));
  }

  public ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken) {
    Unwraps++;
    _throwIfDisabled();
    var version = int.Parse(wrapped.KeyVersion[(wrapped.KeyVersion.LastIndexOf("/v", StringComparison.Ordinal) + 2)..],
      System.Globalization.CultureInfo.InvariantCulture);
    if (_disabledVersions.Contains(version)) {
      throw new CryptographicException($"The vault key version {version} is disabled.");
    }
    var span = wrapped.WrappedKey.AsSpan();
    var key = new byte[span.Length - 28];
    using var aes = new AesGcm(_keys[version], 16);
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

  public ValueTask<IReadOnlyList<(string KeyId, CentralVaultWrappedKey Key)>> ListAsync(CancellationToken cancellationToken) =>
    ValueTask.FromResult<IReadOnlyList<(string KeyId, CentralVaultWrappedKey Key)>>([.. Stored.Select(static pair => (pair.Key, pair.Value))]);

  public ValueTask<bool> ReplaceAsync(string keyId, CentralVaultWrappedKey expected, CentralVaultWrappedKey replacement, CancellationToken cancellationToken) {
    if (!Stored.TryGetValue(keyId, out var stored) || !stored.WrappedKey.AsSpan().SequenceEqual(expected.WrappedKey)) {
      return ValueTask.FromResult(false);
    }
    Stored[keyId] = replacement;
    return ValueTask.FromResult(true);
  }
}
