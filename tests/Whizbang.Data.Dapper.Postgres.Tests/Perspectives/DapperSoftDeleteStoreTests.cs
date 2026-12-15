// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// The Dapper driver's storage of framework-owned soft delete (#3063): a write lands on the life the runner names, a
/// read by stream reads the live record, the most recent deleted record is read for a stream that has no live one, and
/// deleted records are removed by key; a table that predates the life columns is written as before.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
public class DapperSoftDeleteStoreTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_lives__store";
  private const string LEGACY_TABLE = "wh_per_dapper_lives_legacy__store";
  private const string UNIQUE_TABLE = "wh_per_dapper_lives_unique__store";
  private static readonly Guid _live = PerspectiveLives.LiveKey;
  private JsonSerializerOptions _jsonOptions = null!;

  [Before(Test)]
  public async Task CreateTablesAsync() {
    await _executeAsync($"""
      CREATE TABLE {TABLE_NAME} (
        id UUID NOT NULL,
        deleted_id UUID NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
        deleted_at TIMESTAMPTZ,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL DEFAULT jsonb_build_object(),
        scope JSONB NOT NULL DEFAULT jsonb_build_object(),
        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        version INT NOT NULL DEFAULT 1,
        PRIMARY KEY (id, deleted_id))
      """);
    await _executeAsync($"""
      CREATE TABLE {LEGACY_TABLE} (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL DEFAULT jsonb_build_object(),
        scope JSONB NOT NULL DEFAULT jsonb_build_object(),
        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
        version INT NOT NULL DEFAULT 1)
      """);
    await _executeAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('perspective_lives', '1', 'integer', 'test: every live instance keeps perspective lives', NOW(), 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1'
      """);
    _jsonOptions = new JsonSerializerOptions {
      TypeInfoResolver = JsonTypeInfoResolver.Combine(
        DapperPerspectiveTestJsonContext.Default,
        global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
  }

  [Test]
  public async Task LifeWrites_MoveTheRecordBetweenLives_AndAReadByStreamReadsTheLiveOneAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions);
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    var at = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "live" });
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(_live, deleting, at))) {
      await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "deleted" });
    }
    var whileDeleted = await store.GetByStreamIdAsync(stream);
    var latest = await store.ReadLatestDeletedLifeAsync(stream);
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(deleting, _live, null))) {
      await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "restored" });
    }

    await Assert.That(whileDeleted).IsNull();
    await Assert.That(latest!.DeletedId).IsEqualTo(deleting);
    await Assert.That(latest.DeletedAt).IsEqualTo(at);
    await Assert.That(latest.Model.Name).IsEqualTo("deleted");
    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("restored");
    await Assert.That(await _countAsync(TABLE_NAME, stream)).IsEqualTo(1L).Because("an undelete moves the record back, not a copy");
  }

  [Test]
  public async Task ANewLife_IsInsertedBesideTheDeletedRecord_AndRemoveAndPurgeTakeTheLivesAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions);
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();

    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(null, deleting, DateTimeOffset.UnixEpoch))) {
      await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "first" });
    }
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(null, _live, null))) {
      await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "second" });
    }
    var both = await _countAsync(TABLE_NAME, stream);
    await store.RemoveDeletedLivesAsync(stream, [deleting]);
    var afterRemove = await _countAsync(TABLE_NAME, stream);
    await store.PurgeAsync(stream);

    await Assert.That(both).IsEqualTo(2L);
    await Assert.That(afterRemove).IsEqualTo(1L);
    await Assert.That(await _countAsync(TABLE_NAME, stream)).IsEqualTo(0L);
  }

  [Test]
  public async Task ATableThatPredatesTheLifeColumns_IsWrittenAndReadAsBeforeAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, LEGACY_TABLE, _jsonOptions);
    var stream = Guid.CreateVersion7();

    await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "first" });
    await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "second" });

    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("second");
    await Assert.That(await store.ReadLatestDeletedLifeAsync(stream)).IsNull();
    await Assert.That(await store.DeletedAmongAsync([stream])).IsEmpty().Because("a table with no life columns keeps no deleted records");
  }

  [Test]
  public async Task ALifeWrite_ToATableThatPredatesTheLifeColumns_LandsOnTheLiveRecordAsync() {
    // A table no schema pass gave deleted_id keeps no lives: the write lands where every release before lives wrote it,
    // rather than waiting for a key no step will ever add.
    var store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, LEGACY_TABLE, _jsonOptions);
    var stream = Guid.CreateVersion7();

    await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "live" });
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(_live, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch))) {
      await store.UpsertAsync(stream, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "deleted" });
    }

    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("deleted");
    await Assert.That(await _countAsync(LEGACY_TABLE, stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync() {
    IPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> store = new DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel>(ConnectionString, TABLE_NAME, _jsonOptions);
    var deleted = Guid.CreateVersion7();
    var live = Guid.CreateVersion7();
    var absent = Guid.CreateVersion7();
    await store.UpsertAsync(deleted, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "deleted" });
    using (PerspectiveRowLife.Begin(deleted, new PerspectiveLifeWrite(_live, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch))) {
      await store.UpsertAsync(deleted, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "deleted" });
    }
    await store.UpsertAsync(live, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "live" });

    var answer = await store.DeletedAmongAsync([deleted, live, absent]);

    await Assert.That(answer).IsEquivalentTo([deleted]);
    await Assert.That(await store.DeletedAmongAsync([])).IsEmpty();
  }

  [Test]
  public async Task AUniqueValue_IsHeldByTheLiveRecordOnly_NotByADeletedOneAsync() {
    // #3063: the index the Dapper schema builds for [PhysicalField(Unique = true)] on a table that keeps lives.
    await _executeAsync($"""
      CREATE TABLE {UNIQUE_TABLE} (
        id UUID NOT NULL, deleted_id UUID NOT NULL DEFAULT '{_live}', deleted_at TIMESTAMPTZ, sku TEXT,
        PRIMARY KEY (id, deleted_id));
      CREATE UNIQUE INDEX IF NOT EXISTS ix_{UNIQUE_TABLE}_sku_live ON {UNIQUE_TABLE}(sku) WHERE deleted_id = '{_live}';
      """);
    var deleted = Guid.CreateVersion7();
    await _executeAsync($"INSERT INTO {UNIQUE_TABLE} (id, deleted_id, deleted_at, sku) VALUES ('{deleted}', '{Guid.CreateVersion7()}', now(), 'A-1')");

    await _executeAsync($"INSERT INTO {UNIQUE_TABLE} (id, sku) VALUES ('{Guid.CreateVersion7()}', 'A-1')");
    var second = await Assert.ThrowsAsync<PostgresException>(() =>
      _executeAsync($"INSERT INTO {UNIQUE_TABLE} (id, sku) VALUES ('{Guid.CreateVersion7()}', 'A-1')"));

    await Assert.That(second!.SqlState).IsEqualTo(PostgresErrorCodes.UniqueViolation)
      .Because("two live records still cannot share the value; only a deleted record stops holding it");
  }

  private async Task<long> _countAsync(string table, Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE id = @id", conn);
    cmd.Parameters.AddWithValue("id", stream);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
