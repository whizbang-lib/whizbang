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

  /// <summary>
  /// Every place a subject id appears in the key database, in any form (#3065): each row of every table, read as text, is
  /// searched for each id hyphenated, without hyphens, and as the bytes .NET writes for it (bytea reads as hex). Answers
  /// "table: form" for each hit.
  /// </summary>
  internal async Task<List<string>> FindSubjectsAsync(IEnumerable<Guid> subjects) {
    List<(string Form, string Text)> forms = [];
    foreach (var subject in subjects) {
      forms.Add(("uuid", subject.ToString("D")));
      forms.Add(("hex", subject.ToString("N")));
      forms.Add(("bytes", Convert.ToHexString(subject.ToByteArray()).ToLowerInvariant()));
    }
    List<string> tables = [];
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using (var list = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public'", connection)) {
      await using var reader = await list.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        tables.Add(reader.GetString(0));
      }
    }
    List<string> found = [];
    foreach (var table in tables) {
      await using var rows = new NpgsqlCommand($"SELECT lower(t::text) FROM public.\"{table}\" t", connection);
      await using var reader = await rows.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        var text = reader.GetString(0);
        found.AddRange(forms.Where(f => text.Contains(f.Text, StringComparison.Ordinal)).Select(f => $"{table}: {f.Form}"));
      }
    }
    return [.. found.Distinct()];
  }

  public async ValueTask DisposeAsync() {
    NpgsqlConnection.ClearAllPools();
    await PerTestDatabaseFactory.DropAsync(Database.Name);
  }
}
