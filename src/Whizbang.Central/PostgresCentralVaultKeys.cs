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

  public async ValueTask<IReadOnlyList<(string KeyId, CentralVaultWrappedKey Key)>> ListAsync(CancellationToken cancellationToken) {
    // Made sure of as a first read is: a vault that has wrapped nothing yet has an empty table.
    await FindAsync(string.Empty, cancellationToken).ConfigureAwait(false);
    await using var command = _dataSource.CreateCommand($"SELECT key_id, key_version, wrapped_key FROM {_table} ORDER BY key_id");
    List<(string KeyId, CentralVaultWrappedKey Key)> keys = [];
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      keys.Add((reader.GetString(0), new CentralVaultWrappedKey(reader.GetString(1), (byte[])reader[2])));
    }
    return keys;
  }

  public async ValueTask<bool> ReplaceAsync(string keyId, CentralVaultWrappedKey expected, CentralVaultWrappedKey replacement, CancellationToken cancellationToken) {
    // Only the wrap that was read: another instance's re-wrap meanwhile wins, and this one changes nothing.
    await using var command = _dataSource.CreateCommand(
      $"UPDATE {_table} SET key_version = $3, wrapped_key = $4 WHERE key_id = $1 AND wrapped_key = $2");
    command.Parameters.Add(new NpgsqlParameter { Value = keyId });
    command.Parameters.Add(new NpgsqlParameter { Value = expected.WrappedKey });
    command.Parameters.Add(new NpgsqlParameter { Value = replacement.KeyVersion });
    command.Parameters.Add(new NpgsqlParameter { Value = replacement.WrappedKey });
    return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
  }

  public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
