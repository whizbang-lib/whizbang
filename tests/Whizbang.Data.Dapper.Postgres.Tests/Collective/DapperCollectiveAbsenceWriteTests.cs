// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// A record's absence is recorded in the Dapper store's own row statement (#3028 addendum A.7): a write that makes a record
/// again where it had been away from its table records its return at the event it left on, with its cursor flagged (H38);
/// a write that carries decisions and an absence writes both (H43); and a purge takes the record's stamps and absences
/// with it (H48).
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveAbsenceSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectivePurgeSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
public class DapperCollectiveAbsenceWriteTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_absence_test__store";
  private const string PERSPECTIVE = "Tests.AbsencePerspective";
  private static readonly string _model =
    Whizbang.Core.TypeNameFormatter.FormatClrTypeName(typeof(DapperPostgresPerspectiveStoreTests.TestModel));

  [Test]
  public async Task AWriteThatMakesTheRecordAgain_ReturnsItsEvictedAbsence_AtTheEventItLeftOn_WithItsCursorFlaggedAsync() {
    await using var conn = await _openAsync();
    var row = Guid.CreateVersion7();
    var left = Guid.CreateVersion7();
    await _executeAsync(conn,
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark, left_event_id) VALUES ($1, $2, $2, 4, 0, $3)",
      _model, row, left);
    var change = new CollectiveRowAbsenceChange(_model, ["Tests.Collective"], PERSPECTIVE) { Recreates = true };

    using (CollectiveRowAbsences.Begin(row, change)) {
      await _store().UpsertAsync(row, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "woken" });
    }

    await Assert.That(await _scalarAsync<Guid>(conn,
        "SELECT return_event_id FROM wh_collective_absences WHERE row_id = $1 AND returned_mark IS NOT NULL", row))
      .IsEqualTo(left).Because("a record made again returns at the event it left on, before what woke it");
    await Assert.That(await _scalarAsync<string>(conn,
        "SELECT (status & 32)::text || ':' || catch_up_pending || ':' || (rewind_trigger_event_id = $2) || ':' || (last_event_id = $2) "
        + "FROM wh_perspective_cursors WHERE stream_id = $1 AND perspective_name = $3", row, left, PERSPECTIVE))
      .IsEqualTo("32:true:true:true").Because("its cursor went with the eviction, so the return makes one, flagged for the catch-up");
  }

  [Test]
  public async Task ASoftDeletedAbsence_NeverReturnsByTheRecordBeingMadeAgainAsync() {
    await using var conn = await _openAsync();
    var row = Guid.CreateVersion7();
    await _executeAsync(conn,
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark, left_event_id) VALUES ($1, $2, $2, 1, 0, $3)",
      _model, row, Guid.CreateVersion7());
    var change = new CollectiveRowAbsenceChange(_model, ["Tests.Collective"], PERSPECTIVE) { Recreates = true };

    using (CollectiveRowAbsences.Begin(row, change)) {
      await _store().UpsertAsync(row, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "made" });
    }

    await Assert.That(await _scalarAsync<long>(conn,
        "SELECT count(*) FROM wh_collective_absences WHERE row_id = $1 AND returned_mark IS NULL", row))
      .IsEqualTo(1L).Because("a soft-deleted record comes back only at its undelete event, never by being made again");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_cursors WHERE stream_id = $1", row))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task AWriteCarryingDecisionsAndADeferral_DeletesTheStamp_AndRecordsTheDeferredApplyOnTheAbsenceAsync() {
    await using var conn = await _openAsync();
    var row = Guid.CreateVersion7();
    var collective = Guid.CreateVersion7();
    var model = await _scalarAsync<int>(conn, "SELECT wh_collective_model_key($1)", _model);
    var apply = await _scalarAsync<long>(conn,
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, completed, applied_at, stamped) "
      + "VALUES ($1, 'H.Apply:M', true, now(), true) RETURNING apply_id", collective);
    await _executeAsync(conn,
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id) VALUES ($1, $2, $3, $4, NULL)",
      model, row, Guid.Empty, apply);
    var closing = Guid.CreateVersion7();
    var decisions = new CollectiveRowDecisionSet(_model, PERSPECTIVE, null, [
      new CollectiveRowDecision(apply, Reached: false, WasReached: true, null, null),
    ]);
    var change = new CollectiveRowAbsenceChange(_model, ["Tests.Collective"], PERSPECTIVE) {
      Departure = new CollectiveAbsenceDeparture(CollectiveAbsenceKind.SoftDeleted, Guid.Empty, "tenant-a", closing, null),
      Deferred = [collective],
    };

    using (CollectiveRowDecisions.Begin(row, decisions))
    using (CollectiveRowAbsences.Begin(row, change)) {
      await _store().UpsertAsync(row, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "deleted" });
    }

    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_collective_stamps WHERE row_id = $1", row))
      .IsEqualTo(0L).Because("deferred is not reached: the stamp goes");
    await Assert.That(await _scalarAsync<string>(conn,
        "SELECT kind || ':' || ($2 = ANY(unfinished)) || ':' || (left_event_id = $3) || ':' || tenant "
        + "FROM wh_collective_absences WHERE row_id = $1 AND returned_mark IS NULL", row, collective, closing))
      .IsEqualTo("1:true:true:tenant-a").Because("the deferred apply is pending at the record's undelete");
  }

  [Test]
  public async Task ADeferralOnARecordAlreadyAway_JoinsItsOpenAbsence_AndADepartureWithNoneKeepsItAsItIsAsync() {
    await using var conn = await _openAsync();
    var row = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _executeAsync(conn,
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark, unfinished) VALUES ($1, $2, $2, 1, 7, $3)",
      _model, row, new[] { first });

    await _executeAsync(conn,
      "SELECT _wh_collective_depart($1, $2, $2, 1::smallint, NULL, NULL, NULL, ARRAY['T']::text[], ARRAY[$3]::uuid[])", _model, row, second);
    await _executeAsync(conn, "SELECT _wh_collective_depart($1, $2, $2, 1::smallint, NULL, NULL, NULL, ARRAY['T']::text[])", _model, row);

    await Assert.That(await _scalarAsync<string>(conn,
        "SELECT left_mark || ':' || cardinality(unfinished) || ':' || ($2 = ANY(unfinished)) || ':' || ($3 = ANY(unfinished)) "
        + "FROM wh_collective_absences WHERE row_id = $1", row, first, second))
      .IsEqualTo("7:2:true:true").Because("one open absence per record: a deferral adds to it, and its mark stays where the record left");
  }

  [Test]
  public async Task APurge_TakesTheRecordsStampsAndAbsencesWithItAsync() {
    await using var conn = await _openAsync();
    var row = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    var store = _store();
    await store.UpsertAsync(row, new DapperPostgresPerspectiveStoreTests.TestModel { Name = "purged" });
    var model = await _scalarAsync<int>(conn, "SELECT wh_collective_model_key($1)", _model);
    var apply = await _scalarAsync<long>(conn,
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, completed, applied_at, stamped) "
      + "VALUES ($1, 'H.Apply:M', true, now(), true) RETURNING apply_id", Guid.CreateVersion7());
    await _executeAsync(conn,
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id) VALUES ($1, $2, $2, $4, NULL), ($1, $3, $3, $4, NULL)",
      model, row, other, apply);
    await _executeAsync(conn,
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark) VALUES ($1, $2, $2, 1, 0), ($1, $3, $3, 1, 0)",
      _model, row, other);

    await store.PurgeAsync(row);

    await Assert.That(await _scalarAsync<long>(conn,
        "SELECT (SELECT count(*) FROM wh_collective_stamps WHERE row_id = $1) + (SELECT count(*) FROM wh_collective_absences WHERE row_id = $1)", row))
      .IsEqualTo(0L).Because("a purged record is out of its dataset for good");
    await Assert.That(await _scalarAsync<long>(conn,
        "SELECT (SELECT count(*) FROM wh_collective_stamps WHERE row_id = $1) + (SELECT count(*) FROM wh_collective_absences WHERE row_id = $1)", other))
      .IsEqualTo(2L).Because("another record keeps its own");
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _executeAsync(conn, $"CREATE TABLE IF NOT EXISTS {TABLE_NAME} (id UUID PRIMARY KEY, data JSONB NOT NULL, "
      + "metadata JSONB NOT NULL DEFAULT '{}'::jsonb, scope JSONB NOT NULL DEFAULT '{}'::jsonb, "
      + "created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(), version INT NOT NULL DEFAULT 1)");
    return conn;
  }

  private DapperPostgresPerspectiveStore<DapperPostgresPerspectiveStoreTests.TestModel> _store() =>
    new(ConnectionString, TABLE_NAME, _jsonOptions());

  private static JsonSerializerOptions _jsonOptions() => new() {
    TypeInfoResolver = JsonTypeInfoResolver.Combine(
      DapperPerspectiveTestJsonContext.Default, global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
