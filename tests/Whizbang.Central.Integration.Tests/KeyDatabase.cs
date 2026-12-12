// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Npgsql;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Central.Integration.Tests;

/// <summary>A key database of the test's own on the shared PostgreSQL container, dropped after it.</summary>
internal sealed class KeyDatabase : IAsyncDisposable {
  private KeyDatabase(PerTestDatabase database) {
    Database = database;
  }

  internal PerTestDatabase Database { get; }

  internal string ConnectionString => Database.ConnectionString;

  internal string KeyEncryptionKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

  internal static async Task<KeyDatabase> CreateAsync() {
    await SharedPostgresContainer.InitializeOrSkipAsync();
    return new KeyDatabase(await PerTestDatabaseFactory.CreateAsync("central"));
  }

  internal void Configure(SubjectKeyDatabaseOptions options) {
    options.ConnectionString = ConnectionString;
    options.KeyEncryptionKey = KeyEncryptionKey;
  }

  internal async Task<long> CountAsync(string table) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand($"SELECT count(*) FROM public.{table}", connection);
    return (long)(await command.ExecuteScalarAsync())!;
  }

  internal async Task<T> ScalarAsync<T>(string sql) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  internal async Task ExecuteAsync(string sql) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
  }

  public async ValueTask DisposeAsync() {
    NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropAsync(Database.Name);
  }
}
