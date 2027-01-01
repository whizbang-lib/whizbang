// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// #3156: whether a collective's apply has passed a record is asked in three places, and they give one answer for every
/// apply and record: the replay's reach (<see cref="CollectiveApplyReach.Reaches"/>), the catch-up's pending applies at a
/// record's return (<see cref="CollectiveStamps.PendingSql"/>), and a departure's unfinished collectives
/// (<c>_wh_collective_depart</c>). Generated applies (completed or partway, reaching a record's own id or none) meet
/// generated records, ids drawn so that their in-memory byte order and the uuid text order disagree, and every pair
/// is asked of each.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveApplyReach.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStamps.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1440_ACollectiveApplysReachIsDecidedOnce.sql</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveApplyPassedAgreementTests : EFCoreTestBase {
  private const string MODEL = "Tests.PassedModel";
  private const string ENTRY = "H.Apply:Passed";
  private const string TENANT = "tenant-passed";
  private const int RECORDS = 24;

  [Test]
  public async Task ThePassedRule_InTheReachTheCatchUpAndTheDeparture_AgreesOverGeneratedRecordsAsync() {
    var random = new Random(3156);
    var rows = Enumerable.Range(0, RECORDS).Select(_ => _guid(random)).ToList();
    var applies = Enumerable.Range(0, RECORDS).Select(i => new Apply(
      _guid(random),
      Completed: i % 5 == 0,
      // A third reach a record's own id exactly (the boundary), a third an id of their own, a third nothing yet.
      Through: (i % 3) switch { 0 => rows[random.Next(RECORDS)], 1 => _guid(random), _ => null })).ToList();
    await Assert.That(rows.Any(r => applies.Any(a => a.Through is Guid t
        && Math.Sign(_byteOrder(r, t)) != Math.Sign(string.CompareOrdinal(r.ToString("D"), t.ToString("D"))))))
      .IsTrue().Because("precondition: some pair orders differently by its bytes in memory than as uuid text, so a rule "
        + "comparing the bytes is told apart from the one rule");

    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var model = await _scalarAsync<int>(connection, "SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var applyIds = new Dictionary<Guid, long>();
    foreach (var apply in applies) {
      await _executeAsync(connection,
        "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence) "
        + "VALUES (@e, @e, @e, 'Collective', 'Tests.Passed, Tests', 1, nextval('wh_commit_seq'))", ("e", apply.CollectiveId));
      applyIds[apply.CollectiveId] = await _scalarAsync<long>(connection,
        "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
        + "VALUES (@e, @k, @t, @c, '2026-01-01T00:00:00Z', true, @tenant, @m, 2) RETURNING apply_id",
        ("e", apply.CollectiveId), ("k", ENTRY), ("t", (object?)apply.Through ?? DBNull.Value), ("c", apply.Completed),
        ("tenant", TENANT), ("m", model));
    }

    // The departure: the collectives whose apply has not passed the record are unfinished.
    var unfinished = new Dictionary<Guid, Guid[]>();
    foreach (var row in rows) {
      await _executeAsync(connection,
        "SELECT _wh_collective_depart(@n, @r, @r, 1::smallint, @tenant, NULL::uuid, NULL::bigint, NULL::text[])",
        ("n", MODEL), ("r", row), ("tenant", TENANT));
      unfinished[row] = await _scalarAsync<Guid[]>(connection,
        "SELECT unfinished FROM wh_collective_absences WHERE model_name = @n AND row_id = @r", ("n", MODEL), ("r", row));
    }
    // The catch-up: back from an absence spanning every collective, the applies that passed the record are pending.
    await _executeAsync(connection, "UPDATE wh_collective_absences SET left_mark = 0, returned_mark = 9223372036854775807, unfinished = '{}'");
    var pending = new Dictionary<Guid, HashSet<long>>();
    var database = new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);
    foreach (var row in rows) {
      var absence = await _scalarAsync<long>(connection,
        "SELECT absence_id FROM wh_collective_absences WHERE model_name = @n AND row_id = @r", ("n", MODEL), ("r", row));
      pending[row] = [.. (await CollectiveStamps.PendingAsync(database, absence, RECORDS * 2, CancellationToken.None)).Select(p => p.ApplyId)];
    }
    // The reach: the record the replay folds into.
    var reaches = CollectiveApplyReach.From(applies.Select(a =>
      (a.CollectiveId, (string?)ENTRY, a.Through, a.Completed, Abandoned: false, Queued: false)));

    var disagreements = new List<string>();
    foreach (var row in rows) {
      foreach (var apply in applies) {
        var byReach = reaches[apply.CollectiveId].Reaches(ENTRY, row);
        var byCatchUp = pending[row].Contains(applyIds[apply.CollectiveId]);
        var byDeparture = !unfinished[row].Contains(apply.CollectiveId);
        var byFunction = await _scalarAsync<bool>(connection, "SELECT wh_collective_apply_passed(@c, @t, @r)",
          ("c", apply.Completed), ("t", (object?)apply.Through ?? DBNull.Value), ("r", row));
        if (byReach != byCatchUp || byReach != byDeparture || byReach != byFunction) {
          disagreements.Add($"row {row} apply {apply}: reach {byReach}, catch-up {byCatchUp}, departure {byDeparture}, function {byFunction}");
        }
      }
    }

    await Assert.That(disagreements).IsEmpty()
      .Because($"the three ask one rule over {RECORDS * RECORDS} pairs: " + string.Join(" | ", disagreements.Take(5)));
  }

  [Test]
  public async Task TheRule_IsInlined_NeverCalledByTheDepartureOrTheCatchUpAsync() {
    var random = new Random(31560);
    var (row, collective) = (_guid(random), _guid(random));
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var model = await _scalarAsync<int>(connection, "SELECT wh_collective_model_key(@m)", ("m", MODEL));
    await _executeAsync(connection,
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence) "
      + "VALUES (@e, @e, @e, 'Collective', 'Tests.Passed, Tests', 1, nextval('wh_commit_seq'))", ("e", collective));
    await _executeAsync(connection,
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
      + "VALUES (@e, @k, @t, false, '2026-01-01T00:00:00Z', true, @tenant, @m, 2)",
      ("e", collective), ("k", ENTRY), ("t", row), ("tenant", TENANT), ("m", model));
    await using var transaction = await InlinedFunctionCalls.BeginAsync(connection);

    await using (var depart = new NpgsqlCommand(
        "SELECT _wh_collective_depart(@n, @r, @r, 1::smallint, @tenant, NULL::uuid, NULL::bigint, NULL::text[])", connection, transaction)) {
      depart.Parameters.AddWithValue("n", MODEL);
      depart.Parameters.AddWithValue("r", row);
      depart.Parameters.AddWithValue("tenant", TENANT);
      await depart.ExecuteNonQueryAsync();
    }
    await using (var pending = new NpgsqlCommand(CollectiveStamps.PendingSql(null), connection, transaction)) {
      pending.Parameters.AddWithValue("absence", 0L);
      pending.Parameters.AddWithValue("limit", 10);
      await pending.ExecuteNonQueryAsync();
    }
    // Every argument a constant, as a statement's first plans bind them: the planner would call an IMMUTABLE function to fold it.
    await using (var constant = new NpgsqlCommand(
        $"SELECT wh_collective_apply_passed(false, '{row}'::uuid, '{collective}'::uuid)", connection, transaction)) {
      await constant.ExecuteScalarAsync();
    }
    var calls = await InlinedFunctionCalls.CountAsync(connection, transaction, "wh_collective_apply_passed", "_wh_collective_depart");

    await Assert.That(calls["_wh_collective_depart"]).IsGreaterThan(0L).Because("precondition: calls are tracked");
    await Assert.That(calls["wh_collective_apply_passed"]).IsEqualTo(0L)
      .Because("the rule is inlined into the departure and the catch-up: its expression is in the plan, never a call");
  }

  /// <summary>One generated apply: its collective, whether it completed, and the greatest record id it reached.</summary>
  private sealed record Apply(Guid CollectiveId, bool Completed, Guid? Through);

  // The order of two ids' bytes as .NET lays them out (the first three fields little-endian): not uuid order.
  private static int _byteOrder(Guid a, Guid b) => a.ToByteArray().AsSpan().SequenceCompareTo(b.ToByteArray());

  private static Guid _guid(Random random) {
    var bytes = new byte[16];
    random.NextBytes(bytes);
    return new Guid(bytes);
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    await using var command = _command(connection, sql, parameters);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    await using var command = _command(connection, sql, parameters);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  private static NpgsqlCommand _command(NpgsqlConnection connection, string sql, (string Name, object Value)[] parameters) {
    var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      // A null here is always a through id.
      command.Parameters.Add(value is DBNull
        ? new NpgsqlParameter(name, NpgsqlDbType.Uuid) { Value = DBNull.Value }
        : new NpgsqlParameter(name, value));
    }
    return command;
  }
}
