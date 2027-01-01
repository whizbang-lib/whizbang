// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// 1352 to 1355 are reversible (#3028): their reverse scripts, run newest first, drop every table, sequence, column and
/// function they added, and put each function they redefined back to a body that no longer reads what they added, so a
/// release before stamping runs against the rolled-back schema.
/// </summary>
/// <docs>operations/infrastructure/migrations#how-a-migration-is-reversed</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1352_ACollectiveApplyStampsTheRecordsItReaches.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1353_ACollectiveApplyCatchesUpARecordThatWasAway.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1354_ACollectiveModelIsRegisteredWhenItsHostStarts.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1355_CollectiveHistoryChangesReadTheSharedRules.down.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class CollectiveStampingReversalTests : EFCoreTestBase {
  private static readonly string[] _reverseScripts = [
    "2002_ASettledFlagAsksForNoCatchUp",
    "1355_CollectiveHistoryChangesReadTheSharedRules",
    "1354_ACollectiveModelIsRegisteredWhenItsHostStarts",
    "1353_ACollectiveApplyCatchesUpARecordThatWasAway",
    "1352_ACollectiveApplyStampsTheRecordsItReaches",
  ];

  // Every function a reverse redefines must read nothing it dropped.
  private static readonly string[] _redefined = [
    "complete_perspective_cursor_work", "update_perspective_cursors", "store_perspective_events", "_wh_emit_received_events",
    "wh_resequence_stream_by_rule", "_wh_hand_on_cursors", "wh_complete_rebuilt_cursor", "wh_complete_rebuilt_cursors",
    "wh_complete_held_rebuilt_cursors", "wh_collective_snapshot_fence", "wh_archive_stream", "wh_delete_stream_archive",
    "_wh_start_new_generations", "_wh_evict_perspective_row_companions",
  ];

  [Test]
  public async Task TheReverseScripts_DropEverythingStampingAdded_AndRestoreTheFunctionsItRedefinedAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    foreach (var script in _reverseScripts) {
      var resource = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
        $"Whizbang.Data.Postgres.MigrationReversals.{script}.down.sql") ?? throw new InvalidOperationException($"{script} ships its reverse");
      using var reader = new StreamReader(resource);
      await _executeAsync(conn, Whizbang.Data.Postgres.MigrationConstants.Apply(
        (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
    }

    foreach (var table in new[] { "wh_collective_stamps", "wh_collective_models", "wh_collective_absences" }) {
      await Assert.That(await _countAsync(conn, "SELECT count(*) FROM pg_class WHERE relname = $1", table)).IsEqualTo(0L).Because(table);
    }
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM pg_class WHERE relname = $1", "wh_collective_stamp_seq")).IsEqualTo(0L);
    foreach (var (table, column) in new[] {
        ("wh_collective_apply_progress", "apply_id"), ("wh_collective_apply_progress", "stamped"),
        ("wh_collective_apply_progress", "payload_lost_at"), ("wh_perspective_snapshots", "stamp_mark"),
        ("wh_perspective_cursors", "history_changed_at"), ("wh_perspective_cursors", "catch_up_pending") }) {
      await Assert.That(await _countAsync(conn,
          "SELECT count(*) FROM information_schema.columns WHERE table_name = $1 AND column_name = $2", table, column))
        .IsEqualTo(0L).Because($"{table}.{column}");
    }
    foreach (var added in new[] { "_wh_collective_depart", "_wh_collective_return", "_wh_collective_depart_archived", "wh_collective_absence_prunable", "wh_collective_model_key",
        "wh_register_collective_models",
        "_wh_collective_flag_return", "_wh_collective_return_archived",
        "_wh_collective_stamps_when_applied" }) {
      await Assert.That(await _countAsync(conn, "SELECT count(*) FROM pg_proc WHERE proname = $1", added)).IsEqualTo(0L).Because(added);
    }
    foreach (var function in _redefined) {
      await Assert.That(await _textAsync(conn, READS_DROPPED, function)).IsEqualTo(string.Empty)
        .Because($"{function} is back to a body that reads nothing the reverse dropped");
      await Assert.That(await _countAsync(conn, "SELECT count(*) FROM pg_proc WHERE proname = $1", function))
        .IsGreaterThan(0L).Because($"{function} is restored, not dropped");
    }
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var command = new NpgsqlCommand(sql, conn);
    await command.ExecuteNonQueryAsync();
  }

  // Each overload of the function, by schema and arity, with the dropped names its body still reads; empty when none does.
  private const string READS_DROPPED =
    "SELECT COALESCE(string_agg(n.nspname || '.' || p.proname || '/' || p.pronargs || ': ' || r.names, '; '), '') "
    + "FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace "
    + "CROSS JOIN LATERAL (SELECT string_agg(d.name, ',') AS names FROM unnest(ARRAY['history_changed_at', 'catch_up_pending', "
    + "'wh_collective_stamps', 'stamp_mark', 'retired_at', '_wh_collective_depart', '_wh_collective_return', 'wh_collective_absences']) AS d(name) "
    + "WHERE position(d.name in p.prosrc) > 0) r "
    + "WHERE p.proname = $1 AND r.names IS NOT NULL";

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (string)(await command.ExecuteScalarAsync())!;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (long)(await command.ExecuteScalarAsync())!;
  }
}
