// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
    throw new NotImplementedException();
  }

  /// <summary>The backend new keys are wrapped under.</summary>
  internal string Backend { get; } = string.Empty;

  /// <summary>The other configured backends, still read.</summary>
  internal IReadOnlyList<string> Sources { get; } = [];

  /// <summary>Wraps under <see cref="Backend"/>; unwraps under it first, then under each of <see cref="Sources"/>.</summary>
  internal IMessageBodyKeyWrapper Wrapper { get; } = null!;
}

/// <summary>Where the vault-wrapped keys live: the key database (<see cref="PostgresCentralVaultKeys"/>).</summary>
internal interface ICentralVaultKeyCatalog {
  /// <summary>The vault-wrapped key stored as <paramref name="keyId"/>, or <see langword="null"/>.</summary>
  ValueTask<CentralVaultWrappedKey?> FindAsync(string keyId, CancellationToken cancellationToken);

  /// <summary>Stores <paramref name="key"/> as <paramref name="keyId"/> unless one is stored already; returns the one stored.</summary>
  ValueTask<CentralVaultWrappedKey> AddIfAbsentAsync(string keyId, CentralVaultWrappedKey key, CancellationToken cancellationToken);
}

/// <summary>
/// A key encryption key held by a vault (#3065), as the key database uses one: data keys are wrapped in process with
/// AES-256-GCM under a key the vault wrapped, which is stored in the key database and unwrapped by the vault once per
/// <see cref="WhizbangCentralOptions.VaultKeyLifetime"/>. A batch of keys costs no vault call, and disabling the vault key
/// stops the service within one lifetime.
/// </summary>
internal sealed class VaultKeyWrapper : IMessageBodyKeyWrapper, IDisposable {
  internal VaultKeyWrapper(ICentralKeyVault vault, ICentralVaultKeyCatalog catalog, TimeSpan lifetime, TimeProvider timeProvider) {
    throw new NotImplementedException();
  }

  public string KeyId => throw new NotImplementedException();

  public string WrapAlgorithm => throw new NotImplementedException();

  public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData,
      CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();

  public void Dispose() {
  }
}

/// <summary>Wraps under a target key encryption key; unwraps under it first, then under the source (#3065).</summary>
internal sealed class FallbackKeyWrapper(IMessageBodyKeyWrapper target, IMessageBodyKeyWrapper source) : IMessageBodyKeyWrapper {
  public string KeyId => throw new NotImplementedException();

  public string WrapAlgorithm => throw new NotImplementedException();

  public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException($"{target}{source}");

  public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData,
      CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();
}
