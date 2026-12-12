// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Whizbang.Core.Offloads;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// The key encryption key the key database wraps every key under (#3065), chosen from the configured backends: the key
/// database's own (<c>Whizbang:DataProtection:KeyDatabase:KeyEncryptionKey</c>, or a <c>KeyWrapper</c> set in code) and a
/// registered vault (<see cref="ICentralKeyVault"/>). <see cref="WhizbangCentralOptions.KeyBackend"/> names the one new keys
/// are wrapped under; every other configured backend stays readable, tried after it, so a backend migration's source keeps
/// serving the keys not yet re-wrapped.
/// </summary>
internal sealed class CentralKeyProtection {
  internal CentralKeyProtection(SubjectKeyDatabaseOptions keyDatabase, WhizbangCentralOptions options, ICentralKeyVault? vault,
      ICentralVaultKeyCatalog? catalog, TimeProvider timeProvider) {
    // #3089: the key database's own key encryption key, with every retired one still read.
    var local = keyDatabase.CreateKeyWrapper();
    Vault = vault;
    Catalog = catalog;
    Dictionary<string, IMessageBodyKeyWrapper> configured = new(StringComparer.Ordinal);
    if (vault is not null) {
      configured[vault.Name] = new VaultKeyWrapper(vault, catalog!, options.VaultKeyLifetime, timeProvider);
    }
    if (local is not null) {
      configured[WhizbangCentralOptions.KEY_DATABASE_BACKEND] = local;
    }
    // #3065: a vault holds the subject pepper when subject ids are pseudonymized and none is configured.
    if (vault is not null && keyDatabase.PseudonymizeSubjects && keyDatabase.PepperSource is null
        && string.IsNullOrWhiteSpace(keyDatabase.SubjectPepper?.Reveal())) {
      PepperSource = new VaultSubjectPepperSource(vault, catalog!, options.VaultKeyLifetime, timeProvider);
    }
    Backend = options.KeyBackend ?? vault?.Name ?? WhizbangCentralOptions.KEY_DATABASE_BACKEND;
    if (!configured.TryGetValue(Backend, out var target)) {
      if (Backend == WhizbangCentralOptions.KEY_DATABASE_BACKEND) {
        throw new InvalidOperationException(
          $"The central service has no key encryption key: set {SubjectKeyDatabaseOptions.SECTION}:KeyEncryptionKey (32 bytes in base64, "
          + "from a secret store), a KeyWrapper, or register a vault (for example AddWhizbangCentralAzureKeyVault). Keys are never stored unwrapped.");
      }
      var listed = configured.Count == 0 ? "none" : string.Join(", ", configured.Keys);
      throw new InvalidOperationException(
        $"The central service's key backend is '{Backend}' ({WhizbangCentralOptions.SECTION}:KeyBackend), which is not configured. Configured: {listed}.");
    }
    // At most one other backend: the key database's own key and one registered vault.
    List<string> sources = [.. configured.Keys.Where(name => name != Backend)];
    Sources = sources;
    Wrapper = sources.Count == 0 ? target : new FallbackKeyWrapper(target, configured[sources[0]]);
  }

  /// <summary>The registered vault, or <see langword="null"/> (#3089).</summary>
  internal ICentralKeyVault? Vault { get; }

  /// <summary>Where the keys the vault wraps are stored, or <see langword="null"/> with no vault (#3089).</summary>
  internal ICentralVaultKeyCatalog? Catalog { get; }

  /// <summary>The backend new keys are wrapped under.</summary>
  internal string Backend { get; }

  /// <summary>The vault's subject pepper, when it holds it (#3065); otherwise the key database's own settings give it, or none.</summary>
  internal ISubjectPepperSource? PepperSource { get; }

  /// <summary>The other configured backends, still read.</summary>
  internal IReadOnlyList<string> Sources { get; }

  /// <summary>Wraps under <see cref="Backend"/>; unwraps under it first, then under each of <see cref="Sources"/>.</summary>
  internal IMessageBodyKeyWrapper Wrapper { get; }
}

/// <summary>Where the vault-wrapped keys live: the key database (<see cref="PostgresCentralVaultKeys"/>).</summary>
/// <docs>fundamentals/security/central-service#why-the-kek-is-in-the-vault</docs>
internal interface ICentralVaultKeyCatalog {
  /// <summary>The vault-wrapped key stored as <paramref name="keyId"/>, or <see langword="null"/>.</summary>
  ValueTask<CentralVaultWrappedKey?> FindAsync(string keyId, CancellationToken cancellationToken);

  /// <summary>Stores <paramref name="key"/> as <paramref name="keyId"/> unless one is stored already; returns the one stored.</summary>
  ValueTask<CentralVaultWrappedKey> AddIfAbsentAsync(string keyId, CentralVaultWrappedKey key, CancellationToken cancellationToken);

  /// <summary>Every vault-wrapped key stored (#3089): few, one per vault key and purpose.</summary>
  ValueTask<IReadOnlyList<(string KeyId, CentralVaultWrappedKey Key)>> ListAsync(CancellationToken cancellationToken);

  /// <summary>Replaces the key stored as <paramref name="keyId"/> when it is still <paramref name="expected"/> (#3089).</summary>
  ValueTask<bool> ReplaceAsync(string keyId, CentralVaultWrappedKey expected, CentralVaultWrappedKey replacement, CancellationToken cancellationToken);
}

/// <summary>
/// A key encryption key held by a vault (#3065), as the key database uses one: data keys are wrapped in process with
/// AES-256-GCM under a key the vault wrapped, which is stored in the key database and unwrapped by the vault once per
/// <see cref="WhizbangCentralOptions.VaultKeyLifetime"/>. A batch of keys costs no vault call, and disabling the vault key
/// stops the service within one lifetime.
/// </summary>
internal sealed class VaultKeyWrapper(ICentralKeyVault vault, ICentralVaultKeyCatalog catalog, TimeSpan lifetime, TimeProvider timeProvider)
    : IMessageBodyKeyWrapper, IDisposable {
  private readonly VaultHeldKey _held = new(vault, catalog, $"vault:{vault.Name}:{vault.KeyName}", lifetime, timeProvider);
  private (byte[] Material, LocalAesKeyWrapper Key)? _local;

  /// <summary>One key encryption key per vault key: <c>vault:{vault}:{key}</c>, the id every key it wraps records.</summary>
  public string KeyId => _held.Id;

  /// <inheritdoc />
  public string WrapAlgorithm => LocalAesKeyWrapper.WRAP_ALGORITHM;

  /// <summary>The in-process wrap is AES-GCM with random nonces under one key, so the same limit applies.</summary>
  public long? WrapLimit => LocalAesKeyWrapper.RANDOM_NONCE_WRAP_LIMIT;

  public async ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData,
      CancellationToken cancellationToken = default) =>
    await (await _keyAsync(cancellationToken).ConfigureAwait(false)).WrapAsync(dataKey, associatedData, cancellationToken).ConfigureAwait(false);

  public async ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData,
      CancellationToken cancellationToken = default) {
    // Another backend's key: refused before the vault is asked, so a migration's fallback costs no vault call.
    if (!string.Equals(keyId, KeyId, StringComparison.Ordinal)) {
      throw new CryptographicException($"The key was wrapped under '{keyId}', not this vault's key '{KeyId}'.");
    }
    return await (await _keyAsync(cancellationToken).ConfigureAwait(false)).UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken)
      .ConfigureAwait(false);
  }

  public void Dispose() => _held.Dispose();

  // The wrapper over the key the vault holds, made again when the vault has been asked again.
  private async ValueTask<LocalAesKeyWrapper> _keyAsync(CancellationToken cancellationToken) {
    var material = await _held.GetAsync(cancellationToken).ConfigureAwait(false);
    if (_local is { } local && ReferenceEquals(local.Material, material)) {
      return local.Key;
    }
    var key = new LocalAesKeyWrapper(KeyId, material);
    _local = (material, key);
    return key;
  }
}

/// <summary>
/// A secret a vault holds for the central service (#3065): 32 random bytes made on first use, wrapped by the vault key and
/// stored wrapped in the key database under <see cref="Id"/>, unwrapped by the vault once per instance and lifetime. Another
/// instance that made one at the same moment keeps the first one stored.
/// </summary>
internal sealed class VaultHeldKey(ICentralKeyVault vault, ICentralVaultKeyCatalog catalog, string id, TimeSpan lifetime, TimeProvider timeProvider)
    : IDisposable {
  private const int KEY_BYTES = 32;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private (byte[] Material, DateTimeOffset Until)? _held;

  /// <summary>Where the wrapped secret is stored, and what names it.</summary>
  internal string Id => id;

  /// <summary>The secret: the one held until its lifetime runs out, then the vault is asked again.</summary>
  internal async ValueTask<byte[]> GetAsync(CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      var now = timeProvider.GetUtcNow();
      if (_held is { } current && now < current.Until) {
        return current.Material;
      }
      var stored = await catalog.FindAsync(id, cancellationToken).ConfigureAwait(false);
      byte[]? material = null;
      if (stored is null) {
        var made = RandomNumberGenerator.GetBytes(KEY_BYTES);
        var wrapped = await vault.WrapKeyAsync(made, cancellationToken).ConfigureAwait(false);
        stored = await catalog.AddIfAbsentAsync(id, wrapped, cancellationToken).ConfigureAwait(false);
        // Another instance may have stored its secret first: then that one is the secret, and this one is discarded.
        if (stored.WrappedKey.AsSpan().SequenceEqual(wrapped.WrappedKey)) {
          material = made;
        } else {
          CryptographicOperations.ZeroMemory(made);
        }
      }
      material ??= (await vault.UnwrapKeyAsync(stored, cancellationToken).ConfigureAwait(false)).ToArray();
      _held = (material, now + lifetime);
      return material;
    } finally {
      _gate.Release();
    }
  }

  public void Dispose() => _gate.Dispose();
}

/// <summary>Wraps under a target key encryption key; unwraps under it first, then under the source (#3065).</summary>
internal sealed class FallbackKeyWrapper(IMessageBodyKeyWrapper target, IMessageBodyKeyWrapper source) : IMessageBodyKeyWrapper {
  public string KeyId => target.KeyId;

  public string WrapAlgorithm => target.WrapAlgorithm;

  public long? WrapLimit => target.WrapLimit;

  public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) =>
    target.WrapAsync(dataKey, associatedData, cancellationToken);

  public async ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData,
      CancellationToken cancellationToken = default) {
    try {
      return await target.UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken).ConfigureAwait(false);
    } catch (CryptographicException) {
      // Not the target's: a key a migration has not re-wrapped yet, read under the source. Its refusal is the answer.
    }
    return await source.UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken).ConfigureAwait(false);
  }
}

/// <summary>
/// The key database's subject pepper held by a vault (#3065): 32 random bytes made once, wrapped by the vault key and
/// stored wrapped in <c>wh_central_vault_keys</c>, unwrapped once per instance and lifetime, like the key that wraps the
/// data keys. A copy of the key database holds it wrapped only.
/// </summary>
internal sealed class VaultSubjectPepperSource(ICentralKeyVault vault, ICentralVaultKeyCatalog catalog, TimeSpan lifetime, TimeProvider timeProvider)
    : ISubjectPepperSource, IDisposable {
  private readonly VaultHeldKey _held = new(vault, catalog, $"vault-pepper:{vault.Name}:{vault.KeyName}", lifetime, timeProvider);

  /// <summary><c>vault-pepper:{vault}:{key}</c>: one pepper per vault key, recorded with every identity hashed under it.</summary>
  public string CurrentId => _held.Id;

  public IReadOnlyList<string> Ids => [_held.Id];

  public async ValueTask<ReadOnlyMemory<byte>> GetAsync(string pepperId, CancellationToken cancellationToken) =>
    string.Equals(pepperId, CurrentId, StringComparison.Ordinal)
      ? await _held.GetAsync(cancellationToken).ConfigureAwait(false)
      : throw new CryptographicException($"The vault holds the subject pepper '{CurrentId}', not '{pepperId}'.");

  public void Dispose() => _held.Dispose();
}
