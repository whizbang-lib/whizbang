// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2606: a host or test harness resets its schema with one statement that names every table it keeps, such as
/// <c>TRUNCATE wh_event_store, ..., wh_origin_position_unknown, ... CASCADE</c>. The statement triggers on
/// <c>wh_event_store</c> fire while that statement still holds every table it names open, so a trigger function that
/// itself truncates one of them fails the reset (55006, "being used by active queries in this session"). The trigger
/// functions clear with <c>DELETE</c> instead (migration 880), and a catalog guard fails the build when any
/// <c>TRUNCATE</c> trigger function truncates, so the next table such a trigger clears cannot break resets again.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/880_AResetThatNamesTheTablesTheEventStoreClearsSucceeds.sql</code-under-test>
/// <docs>resilience/stream-integrity#the-held-fold-is-maintained-as-rows-change</docs>
[Category("Integration")]
[Category("Shard3")]
public class TruncateTriggerSqlTests : EFCoreTestBase {
  // The tables a TRUNCATE of wh_event_store empties through its statement triggers (452 and 561).
  private static readonly string[] _triggerClearedTables = [
    "wh_unsequenced_digest_totals",
    "wh_unsequenced_digest_changes",
    "wh_origin_position_unknown",
    "wh_origin_position_walk",
  ];

  // Every TRUNCATE trigger in the current schema whose function truncates. Trigger type bit 5 (32) is TRUNCATE. Line
  // comments are removed first, so a function that only mentions the word in a comment is not reported.
  private const string TRUNCATING_TRUNCATE_TRIGGERS = """
    SELECT c.relname || '.' || t.tgname || ' runs ' || p.proname
    FROM pg_trigger t
    JOIN pg_class c ON c.oid = t.tgrelid
    JOIN pg_namespace n ON n.oid = c.relnamespace
    JOIN pg_proc p ON p.oid = t.tgfoid
    WHERE NOT t.tgisinternal
      AND (t.tgtype & 32) <> 0
      AND n.nspname = current_schema()
      AND regexp_replace(p.prosrc, '--[^\n]*', '', 'g') ~* '\mtruncate\M'
    ORDER BY 1
    """;

  [Test]
  public async Task OneTruncate_NamingTheEventStoreAndTheTablesItsTriggersClear_SucceedsAsync() {
    await using var conn = await _openAsync();
    await _seedTriggerClearedTablesAsync(conn);

    await _execAsync(conn, $"TRUNCATE wh_event_store, {string.Join(", ", _triggerClearedTables)} CASCADE");

    foreach (var table in _triggerClearedTables) {
      await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM {table}")).IsEqualTo(0L)
        .Because($"{table} is named by the reset");
    }
  }

  [Test]
  public async Task OneTruncate_OfEveryTableInTheSchema_SucceedsAsync() {
    await using var conn = await _openAsync();
    await _seedTriggerClearedTablesAsync(conn);
    var tables = await _stringsAsync(conn, """
      SELECT quote_ident(c.relname)
      FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
      WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p') AND NOT c.relispartition
      ORDER BY 1
      """);

    await _execAsync(conn, $"TRUNCATE {string.Join(", ", tables)} CASCADE");

    await Assert.That(tables).Contains("wh_event_store");
    foreach (var table in _triggerClearedTables) {
      await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM {table}")).IsEqualTo(0L);
    }
  }

  [Test]
  public async Task ATruncateOfTheEventStoreAlone_StillEmptiesTheTablesItsTriggersClearAsync() {
    await using var conn = await _openAsync();
    await _seedTriggerClearedTablesAsync(conn);
    foreach (var table in _triggerClearedTables) {
      await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM {table}")).IsGreaterThan(0L)
        .Because($"{table} is seeded, so its emptying below is the trigger's doing");
    }

    // CASCADE reaches only tables with a foreign key to the event store; none of the trigger-cleared tables has one.
    await _execAsync(conn, "TRUNCATE wh_event_store CASCADE");

    foreach (var table in _triggerClearedTables) {
      await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM {table}")).IsEqualTo(0L)
        .Because($"a TRUNCATE of wh_event_store empties {table} through its trigger");
    }
  }

  [Test]
  public async Task NoTruncateTrigger_RunsAFunctionThatTruncatesAsync() {
    await using var conn = await _openAsync();

    var offenders = await _stringsAsync(conn, TRUNCATING_TRUNCATE_TRIGGERS);

    await Assert.That(offenders).IsEmpty()
      .Because("a TRUNCATE trigger fires while its statement holds every table it names open, so a nested TRUNCATE of "
        + "one of them fails a reset that names it (55006, #2606); clear with DELETE instead: "
        + string.Join("; ", offenders));
  }

  [Test]
  public async Task TheGuard_FindsATruncateTriggerWhoseFunctionTruncatesAsync() {
    await using var conn = await _openAsync();
    await using var tx = await conn.BeginTransactionAsync();
    await _execAsync(conn, """
      CREATE TABLE wh_guard_probe_source (id INT);
      CREATE TABLE wh_guard_probe_target (id INT);
      CREATE FUNCTION _wh_guard_probe_clear() RETURNS TRIGGER AS $$
      BEGIN
        -- a comment saying TRUNCATE alone is not reported; the statement below is
        TRUNCATE wh_guard_probe_target;
        RETURN NULL;
      END;
      $$ LANGUAGE plpgsql;
      CREATE FUNCTION _wh_guard_probe_mention() RETURNS TRIGGER AS $$
      BEGIN
        -- only mentions TRUNCATE in a comment
        DELETE FROM wh_guard_probe_target;
        RETURN NULL;
      END;
      $$ LANGUAGE plpgsql;
      CREATE TRIGGER wh_guard_probe_clear_trg AFTER TRUNCATE ON wh_guard_probe_source
        FOR EACH STATEMENT EXECUTE FUNCTION _wh_guard_probe_clear();
      CREATE TRIGGER wh_guard_probe_mention_trg AFTER TRUNCATE ON wh_guard_probe_source
        FOR EACH STATEMENT EXECUTE FUNCTION _wh_guard_probe_mention();
      CREATE TRIGGER wh_guard_probe_delete_trg AFTER DELETE ON wh_guard_probe_source
        FOR EACH STATEMENT EXECUTE FUNCTION _wh_guard_probe_clear();
      """);

    var offenders = await _stringsAsync(conn, TRUNCATING_TRUNCATE_TRIGGERS);
    await tx.RollbackAsync();

    List<string> expected = ["wh_guard_probe_source.wh_guard_probe_clear_trg runs _wh_guard_probe_clear"];
    await Assert.That(offenders.Where(o => o.StartsWith("wh_guard_probe_", StringComparison.Ordinal)).ToList())
      .IsEquivalentTo(expected);
  }

  // ── helpers ──

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>One row in each trigger-cleared table, written directly: what fills them in service is not under test.</summary>
  private static async Task _seedTriggerClearedTablesAsync(NpgsqlConnection conn) {
    var origin = TrackedGuid.New().Value;
    var eventId = TrackedGuid.New().Value;
    await _execAsync(conn, $"""
      INSERT INTO wh_unsequenced_digest_totals
        (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
      VALUES ('{origin}', '', 'Contracts.Probe, Contracts', 1, 2, 1);
      INSERT INTO wh_unsequenced_digest_changes
        (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
      VALUES ('{origin}', '', 'Contracts.Probe, Contracts', 1, 2, 1);
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id) VALUES ('{eventId}', '{origin}');
      INSERT INTO wh_origin_position_walk (origin_service_id) VALUES ('{origin}');
      """);
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    var value = await cmd.ExecuteScalarAsync();
    return Convert.ToInt64(value, CultureInfo.InvariantCulture);
  }

  private static async Task<List<string>> _stringsAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await using var reader = await cmd.ExecuteReaderAsync();
    var values = new List<string>();
    while (await reader.ReadAsync()) {
      values.Add(reader.GetString(0));
    }
    return values;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }
}
