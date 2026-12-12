// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// The vault-wrapped keys (#3065), in <c>wh_central_vault_keys</c> of the key database beside the keys they protect:
/// created on first use, like the central service's other tables. A key is stored once per vault key; a second instance
/// that made one at the same moment keeps the first one stored. Its times come from its <see cref="TimeProvider"/>.
/// </summary>
internal sealed class PostgresCentralVaultKeys : ICentralVaultKeyCatalog, IAsyncDisposable {
  private readonly NpgsqlDataSource _dataSource;
  private readonly string _table;
  private readonly TimeProvider _timeProvider;

  internal PostgresCentralVaultKeys(SubjectKeyDatabaseOptions keyDatabase, TimeProvider timeProvider) {
    _timeProvider = timeProvider;
    _table = "\"" + keyDatabase.Schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\".wh_central_vault_keys";
    _dataSource = NpgsqlDataSource.Create(keyDatabase.ConnectionString!.Reveal());
  }

  public async ValueTask<CentralVaultWrappedKey?> FindAsync(string keyId, CancellationToken cancellationToken) {
    // Asked once per instance and vault key lifetime, so the table is made sure of here rather than at startup.
    await using (var create = _dataSource.CreateCommand($"""
      CREATE TABLE IF NOT EXISTS {_table} (
        key_id TEXT PRIMARY KEY,
        key_version TEXT NOT NULL,
        wrapped_key BYTEA NOT NULL,
        created_at TIMESTAMPTZ NOT NULL)
      """)) {
      await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await using var command = _dataSource.CreateCommand($"SELECT key_version, wrapped_key FROM {_table} WHERE key_id = $1");
    command.Parameters.Add(new NpgsqlParameter { Value = keyId });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? new CentralVaultWrappedKey(reader.GetString(0), (byte[])reader[1])
      : null;
  }

  public async ValueTask<CentralVaultWrappedKey> AddIfAbsentAsync(string keyId, CentralVaultWrappedKey key, CancellationToken cancellationToken) {
    // The insert is a no-op when another instance stored one first; the select reads whichever is stored.
    await using var batch = _dataSource.CreateBatch();
    batch.BatchCommands.Add(new NpgsqlBatchCommand(
      $"INSERT INTO {_table} (key_id, key_version, wrapped_key, created_at) VALUES ($1, $2, $3, $4) ON CONFLICT (key_id) DO NOTHING") {
      Parameters = {
        new NpgsqlParameter { Value = keyId },
        new NpgsqlParameter { Value = key.KeyVersion },
        new NpgsqlParameter { Value = key.WrappedKey },
        new NpgsqlParameter { Value = _timeProvider.GetUtcNow() },
      },
    });
    batch.BatchCommands.Add(new NpgsqlBatchCommand($"SELECT key_version, wrapped_key FROM {_table} WHERE key_id = $1") {
      Parameters = { new NpgsqlParameter { Value = keyId } },
    });
    await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new CentralVaultWrappedKey(reader.GetString(0), (byte[])reader[1]);
  }

  public ValueTask<IReadOnlyList<(string KeyId, CentralVaultWrappedKey Key)>> ListAsync(CancellationToken cancellationToken) =>
    throw new NotSupportedException(_table);

  public ValueTask<bool> ReplaceAsync(string keyId, CentralVaultWrappedKey expected, CentralVaultWrappedKey replacement, CancellationToken cancellationToken) =>
    throw new NotSupportedException(_table);

  public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
