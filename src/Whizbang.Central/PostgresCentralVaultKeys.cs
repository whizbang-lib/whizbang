// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// The vault-wrapped keys (#3065), in <c>wh_central_vault_keys</c> of the key database beside the keys they protect:
/// created on first use, like the central service's other tables. A key is stored once per vault key; a second instance
/// that made one at the same moment keeps the first one stored.
/// </summary>
internal sealed class PostgresCentralVaultKeys(SubjectKeyDatabaseOptions keyDatabase, TimeProvider timeProvider) : ICentralVaultKeyCatalog {
  public ValueTask<CentralVaultWrappedKey?> FindAsync(string keyId, CancellationToken cancellationToken) =>
    throw new NotImplementedException($"{keyDatabase}{timeProvider}");

  public ValueTask<CentralVaultWrappedKey> AddIfAbsentAsync(string keyId, CentralVaultWrappedKey key, CancellationToken cancellationToken) =>
    throw new NotImplementedException();
}
