// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// #3028 (owner decision 2026-12-15): a collective model is registered in <c>wh_collective_models</c> when a host starts,
/// from the handlers it declares, and an eviction records an absence only for a registered model. A model no collective
/// covers writes none, so the absences of records that never wake stay bounded. A model whose handlers are all removed is
/// retired by a host that folds it and declares none: its absences stay until pruned and an eviction records no new one.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1354_ACollectiveModelIsRegisteredWhenItsHostStarts.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class CollectiveModelRegistrationSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_per_collective_registration";
  private const string SERVICE = "svc-collective-registration";
  private const string MODEL = "TestApp.Registration+CollectiveModel";
  private const string SERVED_NAME = "TestApp.Registration.CollectiveModel";
  private const string PERSPECTIVE = "TestApp.Registration+CollectivePerspective";
  private const string EVENT_TYPE = "Contracts.CollectiveRegistrationEvent";

  [Test]
  public async Task AnEvictedRecord_OfAModelNoCollectiveCovers_RecordsNoAbsenceAsync() {
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var record = await _seedFoldedRecordAsync(conn);

    await _evictAsync(conn, record);

    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_perspective_evictions WHERE stream_id = @r", record))
      .IsEqualTo(1L).Because("the control: the record was evicted, so its cursor became an eviction record");
    await Assert.That(await _absencesAsync(conn, record)).IsEqualTo(0L)
      .Because("no collective covers the model, so nothing can be pending when the record wakes");
  }

  [Test]
  public async Task AnEvictedRecord_OfAModelRegisteredBeforeItsFirstApply_RecordsItsAbsenceAsync() {
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var record = await _seedFoldedRecordAsync(conn);
    await _registerAsync(conn, [MODEL], []);

    await _evictAsync(conn, record);

    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_collective_apply_progress")).IsEqualTo(0L)
      .Because("the premise: no apply of the model has run, so only the host's start registered it");
    await Assert.That(await _textAsync(conn,
        "SELECT string_agg(kind::text || ':' || model_name, ',') FROM wh_collective_absences WHERE row_id = @r", record))
      .IsEqualTo("4:" + MODEL).Because("a registered model's evicted record records its absence (kind 4)");
  }

  [Test]
  public async Task Registration_IsIdempotent_AcrossRestarts_AndKeepsEveryKeyAsync() {
    await using var conn = await _openAsync();

    var first = await _registerAsync(conn, [MODEL, MODEL + "2"], []);
    var keys = await _textAsync(conn, "SELECT string_agg(model_name || '=' || model_key, ',' ORDER BY model_name) FROM wh_collective_models");
    var second = await _registerAsync(conn, [MODEL + "2", MODEL], []);

    await Assert.That(first).IsEqualTo((2, 0));
    await Assert.That(second).IsEqualTo((0, 0)).Because("a restart registers nothing it registered before");
    await Assert.That(await _textAsync(conn, "SELECT string_agg(model_name || '=' || model_key, ',' ORDER BY model_name) FROM wh_collective_models"))
      .IsEqualTo(keys).Because("a key once handed out names the model's stamps and never changes");
  }

  [Test]
  public async Task AModelWhoseHandlersAreAllRemoved_KeepsItsAbsences_AndRecordsNoNewOnes_UntilAHandlerReturnsAsync() {
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var before = await _seedFoldedRecordAsync(conn);
    var whileRetired = await _seedFoldedRecordAsync(conn);
    var afterReturn = await _seedFoldedRecordAsync(conn);
    await _registerAsync(conn, [MODEL], []);
    var key = await _textAsync(conn, "SELECT model_key::text FROM wh_collective_models WHERE model_name = @m", MODEL);
    await _evictAsync(conn, before);

    // A host that folds the model (its perspective names it, nested types dotted) and declares no handler for it.
    var retiring = await _registerAsync(conn, [], [SERVED_NAME, "TestApp.Registration.NeverACollective"]);
    await _evictAsync(conn, whileRetired);
    var returning = await _registerAsync(conn, [MODEL], [SERVED_NAME]);
    await _evictAsync(conn, afterReturn);

    await Assert.That(retiring).IsEqualTo((0, 1)).Because("the served model with no handler is retired; a served model never registered is not added");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_collective_models WHERE model_name = 'TestApp.Registration+NeverACollective'")).IsEqualTo(0L);
    await Assert.That(await _absencesAsync(conn, before)).IsEqualTo(1L).Because("an absence recorded before stays until it is pruned");
    await Assert.That(await _absencesAsync(conn, whileRetired)).IsEqualTo(0L).Because("a retired model records no new absence");
    await Assert.That(returning).IsEqualTo((1, 0)).Because("a handler declared again brings the model back");
    await Assert.That(await _absencesAsync(conn, afterReturn)).IsEqualTo(1L);
    await Assert.That(await _textAsync(conn, "SELECT model_key::text FROM wh_collective_models WHERE model_name = @m", MODEL))
      .IsEqualTo(key).Because("retiring and bringing back a model keeps its key, which its stamps name");
  }

  // ---------------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<(int Registered, int Retired)> _registerAsync(NpgsqlConnection conn, string[] declared, string[] served) {
    await using var cmd = new NpgsqlCommand("SELECT registered, retired FROM wh_register_collective_models(@d, @s)", conn);
    cmd.Parameters.AddWithValue("d", declared);
    cmd.Parameters.AddWithValue("s", served);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.GetInt32(1));
  }

  private static Task<long> _absencesAsync(NpgsqlConnection conn, Guid record) =>
    _scalarAsync(conn, "SELECT count(*) FROM wh_collective_absences WHERE row_id = @r AND model_name = '" + MODEL + "'", record);

  private static async Task _evictAsync(NpgsqlConnection conn, Guid record) {
    await using var delete = new NpgsqlCommand($"DELETE FROM {TABLE} WHERE id = @r", conn);
    delete.Parameters.AddWithValue("r", record);
    await delete.ExecuteNonQueryAsync();
    await using var companions = new NpgsqlCommand("SELECT _wh_evict_perspective_row_companions(@t, ARRAY[@r]::uuid[])", conn);
    companions.Parameters.AddWithValue("t", TABLE);
    companions.Parameters.AddWithValue("r", record);
    await companions.ExecuteNonQueryAsync();
  }

  private static async Task _arrangeAsync(NpgsqlConnection conn) {
    await using (var create = new NpgsqlCommand($"""
      CREATE TABLE {TABLE} (
        id UUID NOT NULL PRIMARY KEY,
        data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, version INTEGER NOT NULL)
      """, conn)) {
      await create.ExecuteNonQueryAsync();
    }
    await using var reconcile = new NpgsqlCommand("SELECT * FROM reconcile_perspective_registry(@p::jsonb, @svc)", conn);
    reconcile.Parameters.AddWithValue("p",
      $$"""[{"ClrTypeName":"{{MODEL}}","TableName":"{{TABLE}}","SchemaJson":{},"SchemaHash":"h","ServiceName":"{{SERVICE}}","PerspectiveName":"{{PERSPECTIVE}}"}]""");
    reconcile.Parameters.AddWithValue("svc", SERVICE);
    await reconcile.ExecuteNonQueryAsync();
  }

  /// <summary>A record of the model that folded one event, with its cursor on it.</summary>
  private static async Task<Guid> _seedFoldedRecordAsync(NpgsqlConnection conn) {
    var record = TrackedGuid.New().Value;
    var eventId = TrackedGuid.New().Value;
    await using var cmd = new NpgsqlCommand($$"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      VALUES (@e, @r, @r, 'TestAggregate', @t, '{"t":"tenant-a"}'::jsonb, 1, nextval('wh_commit_seq'), 0, NOW());
      INSERT INTO {{TABLE}} (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@r, '{}'::jsonb, '{}'::jsonb, '{}'::jsonb, NOW(), NOW(), 1);
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@r, @p, @e, 0, NOW());
      """, conn);
    cmd.Parameters.AddWithValue("e", eventId);
    cmd.Parameters.AddWithValue("r", record);
    cmd.Parameters.AddWithValue("t", EVENT_TYPE);
    cmd.Parameters.AddWithValue("p", PERSPECTIVE);
    await cmd.ExecuteNonQueryAsync();
    return record;
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, Guid record) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("r", record);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string?> _textAsync(NpgsqlConnection conn, string sql, Guid record) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("r", record);
    return await cmd.ExecuteScalarAsync() as string;
  }

  private static async Task<string?> _textAsync(NpgsqlConnection conn, string sql, string model) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("m", model);
    return await cmd.ExecuteScalarAsync() as string;
  }

  private static async Task<string?> _textAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return await cmd.ExecuteScalarAsync() as string;
  }
}
