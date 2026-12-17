// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// A row written through <see cref="IPerspectiveStore{TModel}"/> by anything other than a perspective's runner (a seed, a
/// migration, a test) fills its promoted columns as the runner does (#3179): a filter on a promoted column finds it, and
/// a Split model's document leaves the promoted fields out. Before, those writes left the columns NULL.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
public class DapperPerspectiveStorePromotedColumnTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_split_reload__store";
  private static readonly DateTimeOffset _placedAt = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

  private static readonly JsonSerializerOptions _jsonOptions = new() {
    TypeInfoResolver = JsonTypeInfoResolver.Combine(
      DapperSplitReloadJsonContext.Default,
      global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
  };

  /// <summary>One plain write of the store, named for the test's display.</summary>
  public sealed record StoreWrite(string Name, Func<IPerspectiveStore<DapperSplitReloadModel>, Guid, DapperSplitReloadModel, Task> Write) {
    /// <inheritdoc />
    public override string ToString() => Name;
  }

  /// <summary>Each plain write of the store, which before #3179 wrote no promoted column.</summary>
  public static IEnumerable<Func<StoreWrite>> Writes() {
    yield return () => new("UpsertAsync", static (store, id, model) => store.UpsertAsync(id, model));
    yield return () => new("UpsertAsync(scope)", static (store, id, model) => store.UpsertAsync(id, model, new PerspectiveScope()));
    yield return () => new("UpsertAsync(scope, force)", static (store, id, model) => store.UpsertAsync(id, model, new PerspectiveScope(), true));
    yield return () => new("UpsertAsync(metadata)", static (store, id, model) =>
      store.UpsertAsync(id, model, new PerspectiveScope(), false, new PerspectiveMetadata()));
    yield return () => new("UpsertAsync(version)", static (store, id, model) =>
      store.UpsertAsync(id, model, new PerspectiveScope(), false, new PerspectiveMetadata(), PerspectiveRowVersion.Unchecked));
    yield return () => new("TryUpsertAsync", static (store, id, model) =>
      store.TryUpsertAsync(id, model, new PerspectiveScope(), false, new PerspectiveMetadata(), PerspectiveRowVersion.Unchecked));
    yield return () => new("UpsertByPartitionKeyAsync", static (store, id, model) => store.UpsertByPartitionKeyAsync(id, model));
    yield return () => new("UpsertByPartitionKeyAsync(scope)", static (store, id, model) => store.UpsertByPartitionKeyAsync(id, model, new PerspectiveScope()));
    yield return () => new("UpsertByPartitionKeyAsync(scope, force)", static (store, id, model) =>
      store.UpsertByPartitionKeyAsync(id, model, new PerspectiveScope(), true));
  }

  [Before(Test)]
  public async Task CreateTableAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand($"""
      CREATE TABLE {TABLE_NAME} (
        id UUID PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, version INTEGER NOT NULL,
        status TEXT, priority INTEGER, tier INTEGER, placed_at TIMESTAMPTZ);
      """, connection);
    await command.ExecuteNonQueryAsync();
  }

  [Test]
  [MethodDataSource(nameof(Writes))]
  public async Task AWriteOutsideTheRunner_FillsThePromotedColumns_SoAFilterOnOneFindsTheRowAsync(
      StoreWrite write) {
    IPerspectiveStore<DapperSplitReloadModel> store = new DapperPostgresPerspectiveStore<DapperSplitReloadModel>(ConnectionString, TABLE_NAME, _jsonOptions);
    var id = Guid.CreateVersion7();

    await write.Write(store, id, new DapperSplitReloadModel {
      Id = id,
      Status = "open",
      Priority = 7,
      Tier = DapperSplitReloadTier.Gold,
      PlacedAt = _placedAt,
      Note = "n",
    });

    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      $"SELECT id, priority, tier, placed_at, (data ->> 'Status') IS NULL FROM {TABLE_NAME} WHERE status = 'open'", connection);
    await using var reader = await command.ExecuteReaderAsync();
    await Assert.That(await reader.ReadAsync()).IsTrue().Because($"{write.Name} wrote the promoted column the filter reads");
    await Assert.That(reader.GetGuid(0)).IsEqualTo(id);
    await Assert.That(reader.GetInt32(1)).IsEqualTo(7);
    await Assert.That(reader.GetInt32(2)).IsEqualTo((int)DapperSplitReloadTier.Gold);
    await Assert.That(reader.GetFieldValue<DateTimeOffset>(3)).IsEqualTo(_placedAt);
    await Assert.That(reader.GetBoolean(4)).IsTrue().Because("a Split model's document leaves its promoted fields to their columns");
  }
}
