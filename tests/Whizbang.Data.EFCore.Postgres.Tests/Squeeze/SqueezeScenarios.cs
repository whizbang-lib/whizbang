// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres.Tests.Shared;

/// <summary>
/// What a coordinator does so that pg_squeeze never leaves blank index entries (#3442), against a real database. Shared by
/// the EF Core and Dapper test projects, each running the scenarios through its own coordinator.
/// </summary>
/// <remarks>
/// The test image has no pg_squeeze, so a stand-in <c>squeeze.squeeze_table</c> does to a table what the real one was
/// measured to do (<c>PgSqueezeUnwrittenDefaultTests</c> runs the real one): with a dropped column every column is written
/// out and the indexes are sound; without one the indexes are built from the rows as they are stored, so a default
/// PostgreSQL never wrote into them reads as NULL. The damage is real: the entries of a real index hold NULL.
/// </remarks>
internal static class SqueezeScenarios {
  /// <summary>The table the scenarios squeeze.</summary>
  public const string TABLE = "wh_squeezed";

  private const string KEY = "wh_squeezed_key";

  /// <summary>
  /// The stand-in. <c>squeeze.behavior</c> says whether it honors a dropped column, as pg_squeeze does, and a statement to
  /// run once the damaged indexes are in place, as a write between the squeeze and the check is.
  /// </summary>
  private const string STAND_IN = """
    CREATE SCHEMA squeeze;
    CREATE TABLE squeeze.calls (tabname name);
    CREATE TABLE squeeze.behavior (honors_dropped boolean NOT NULL, afterwards text);
    INSERT INTO squeeze.behavior VALUES (true, NULL);
    CREATE FUNCTION squeeze.squeeze_table(
        tabschema name, tabname name, clustering_index name DEFAULT NULL, rel_tablespace name DEFAULT NULL,
        ind_tablespaces name[] DEFAULT NULL)
      RETURNS void LANGUAGE plpgsql AS $$
    DECLARE
      rel regclass := format('%I.%I', tabschema, tabname)::regclass;
      unwritten int2[] := ARRAY(SELECT attnum FROM pg_attribute WHERE attrelid = rel AND atthasmissing);
      b squeeze.behavior;
    BEGIN
      INSERT INTO squeeze.calls VALUES (tabname);
      SELECT * INTO b FROM squeeze.behavior;
      IF b.honors_dropped AND EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = rel AND attisdropped) THEN
        EXECUTE format('UPDATE %s SET id = id', rel);
        EXECUTE format('REINDEX TABLE %s', rel);
      ELSE
        UPDATE pg_attribute SET atthasmissing = false WHERE attrelid = rel AND attnum = ANY (unwritten);
        EXECUTE format('REINDEX TABLE %s', rel);
        UPDATE pg_attribute SET atthasmissing = true WHERE attrelid = rel AND attnum = ANY (unwritten);
      END IF;
      IF b.afterwards IS NOT NULL THEN
        EXECUTE b.afterwards;
      END IF;
    END $$;
    """;

  /// <summary>A coordinator over the database, whose squeeze prerequisites are taken as met, and what it logged.</summary>
  /// <param name="ConnectionString">The database.</param>
  /// <param name="Coordinator">The driver's coordinator.</param>
  /// <param name="Messages">What it logged.</param>
  public sealed record Host(string ConnectionString, IWorkCoordinator Coordinator, IReadOnlyList<string> Messages);

  /// <summary>A table with a column added by a constant default is squeezed again and again and stays sound.</summary>
  public static async Task ATableWithAnUnwrittenDefault_StaysSoundThroughEverySqueezeAsync(Host host) {
    await _createAsync(host, rows: 50);

    await _squeezeAsync(host);
    await _squeezeAsync(host);

    await Assert.That(await _callsAsync(host)).IsEqualTo(2L);
    await Assert.That(await BlankEntriesAsync(host.ConnectionString, KEY)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attisdropped"))
      .IsEqualTo(1L).Because("the table is made safe once, not before every squeeze");
    await _executeAsync(host, $"INSERT INTO {TABLE} (id, v) SELECT id, -1 FROM {TABLE} WHERE v = 1 ON CONFLICT (id, k) DO UPDATE SET v = -1");
    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM {TABLE}")).IsEqualTo(50L)
      .Because("an upsert still finds the older row");
    await Assert.That(host.Messages).DoesNotContain(static m => m.Contains("was not rewritten"));
  }

  /// <summary>A table with no such column is squeezed as it is, with no lock taken to change it.</summary>
  public static async Task ATableWithEveryValueWritten_IsSqueezedAsItIsAsync(Host host) {
    await _executeAsync(host, STAND_IN + $"CREATE TABLE {TABLE} (id uuid PRIMARY KEY, v int, k int NOT NULL DEFAULT 7)");

    await _squeezeAsync(host);

    await Assert.That(await _callsAsync(host)).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM pg_attribute WHERE attrelid = '{TABLE}'::regclass AND attisdropped"))
      .IsEqualTo(0L);
  }

  /// <summary>When the lock is not had in time nothing is squeezed; the next cycle, with the lock free, squeezes the table.</summary>
  public static async Task ATableWhoseLockIsNotHad_IsLeftForALaterCycleAsync(Host host) {
    await _createAsync(host, rows: 5);
    await using (var reader = new NpgsqlConnection(host.ConnectionString)) {
      await reader.OpenAsync();
      await using var open = await reader.BeginTransactionAsync();
      await _executeAsync(reader, $"SELECT count(*) FROM {TABLE}");

      var ratio = await host.Coordinator.SqueezeTableAsync(TABLE, new SqueezeLockTimeouts(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(30)));

      await Assert.That(ratio).IsNull();
      await Assert.That(await _callsAsync(host)).IsEqualTo(0L).Because("a table that could not be made safe is never squeezed");
      await Assert.That(host.Messages).Contains(static m =>
        m.Contains($"Table {TABLE} was not rewritten") && m.Contains("Whizbang:Workers:Maintenance:SqueezeLockTimeout"));
    }

    await _squeezeAsync(host);

    await Assert.That(await _callsAsync(host)).IsEqualTo(1L);
    await Assert.That(await BlankEntriesAsync(host.ConnectionString, KEY)).IsEqualTo(0L);
  }

  /// <summary>
  /// A squeeze that damages an index although the table had been made safe: the index is rebuilt at once, and the table is
  /// not squeezed again until an operator allows it.
  /// </summary>
  public static async Task ASqueezeThatStillDamagesAnIndex_IsRepaired_AndNotRepeatedAsync(Host host) {
    await _createAsync(host, rows: 50);
    await _executeAsync(host, "UPDATE squeeze.behavior SET honors_dropped = false");

    var first = await host.Coordinator.SqueezeTableAsync(TABLE);
    var second = await host.Coordinator.SqueezeTableAsync(TABLE);

    await Assert.That(first).IsNull();
    await Assert.That(second).IsNull();
    await Assert.That(await _callsAsync(host)).IsEqualTo(1L).Because("the table is not squeezed again");
    await Assert.That(await BlankEntriesAsync(host.ConnectionString, KEY)).IsEqualTo(0L).Because("the index was rebuilt");
    await Assert.That(await _scalarAsync<long>(host, "SELECT blank_entries FROM wh_squeeze_stops WHERE table_name = 'wh_squeezed'")).IsEqualTo(50L);
    await Assert.That(host.Messages).Contains(static m => m.Contains($"{KEY} (50 blank entries, rebuilt)"));
    await Assert.That(host.Messages).Contains(static m => m.Contains("delete its row in wh_squeeze_stops"));

    await _executeAsync(host, "DELETE FROM wh_squeeze_stops; UPDATE squeeze.behavior SET honors_dropped = true");
    await _squeezeAsync(host);
    await Assert.That(await _callsAsync(host)).IsEqualTo(2L).Because("an operator allowed it again");
  }

  /// <summary>A row stored twice before the check leaves the index as it is, for the maintenance cycle to repair.</summary>
  public static async Task ASqueezeThatDamagesAnIndex_WithARowStoredTwice_LeavesTheRepairToTheCycleAsync(Host host) {
    await _createAsync(host, rows: 5);
    await _executeAsync(host, $"""
      UPDATE squeeze.behavior SET honors_dropped = false,
        afterwards = 'INSERT INTO {TABLE} (id, v) SELECT id, -1 FROM {TABLE} WHERE v = 1 ON CONFLICT (id, k) DO UPDATE SET v = -1'
      """);

    await Assert.That(await host.Coordinator.SqueezeTableAsync(TABLE)).IsNull();

    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM {TABLE}")).IsEqualTo(6L).Because("no row is removed");
    await Assert.That(host.Messages).Contains(static m => m.Contains($"{KEY} (5 blank entries, waiting for the maintenance cycle to repair it)"));
  }

  /// <summary>How many entries of the index on <see cref="TABLE"/> hold no <c>k</c>, read from the index alone.</summary>
  /// <param name="connectionString">The database.</param>
  /// <param name="index">The index, which the plan must read.</param>
  /// <param name="column">The key column to read.</param>
  /// <param name="table">The table the index is on.</param>
  public static async Task<long> BlankEntriesAsync(string connectionString, string index, string column = "k", string table = TABLE) {
    await using var db = new NpgsqlConnection(connectionString);
    await db.OpenAsync();
    await _executeAsync(db, "SET enable_seqscan = off; SET enable_bitmapscan = off; SET enable_sort = off");
    var read = $"SELECT count(*) FILTER (WHERE num_nulls(e.v) > 0) FROM (SELECT {column} AS v FROM {table} ORDER BY id, {column} OFFSET 0) e";
    await using (var explain = new NpgsqlCommand("EXPLAIN (COSTS OFF) " + read, db)) {
      await using var plan = await explain.ExecuteReaderAsync();
      var lines = new List<string>();
      while (await plan.ReadAsync()) {
        lines.Add(plan.GetString(0));
      }
      await Assert.That(string.Join('\n', lines)).Contains($"Index Only Scan using {index} ")
        .Because("a plan that reads the rows would find them sound");
    }
    await using var count = new NpgsqlCommand(read, db);
    return (long)(await count.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// The stand-in, and a table whose rows are older than <c>k</c>, which its key, an expression index and a partial index's
  /// predicate read.
  /// </summary>
  private static Task _createAsync(Host host, int rows) => _executeAsync(host, STAND_IN + $"""
    CREATE TABLE {TABLE} (id uuid, v int);
    INSERT INTO {TABLE} SELECT gen_random_uuid(), g FROM generate_series(1, {rows}) g;
    ALTER TABLE {TABLE} ADD COLUMN k int NOT NULL DEFAULT 7;
    ALTER TABLE {TABLE} ADD CONSTRAINT {KEY} PRIMARY KEY (id, k);
    CREATE INDEX wh_squeezed_expression ON {TABLE} ((k + 1));
    CREATE INDEX wh_squeezed_partial ON {TABLE} (v) WHERE k = 7;
    """);

  private static async Task _squeezeAsync(Host host) =>
    await host.Coordinator.SqueezeTableAsync(TABLE, SqueezeLockTimeouts.Default);

  private static Task<long> _callsAsync(Host host) => _scalarAsync<long>(host, "SELECT count(*) FROM squeeze.calls");

  private static async Task<T> _scalarAsync<T>(Host host, string sql) {
    await using var db = new NpgsqlConnection(host.ConnectionString);
    await db.OpenAsync();
    await using var command = new NpgsqlCommand(sql, db);
    return (T)(await command.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(Host host, string sql) {
    await using var db = new NpgsqlConnection(host.ConnectionString);
    await db.OpenAsync();
    await _executeAsync(db, sql);
  }

  private static async Task _executeAsync(NpgsqlConnection db, string sql) {
    await using var command = new NpgsqlCommand(sql, db);
    _ = await command.ExecuteNonQueryAsync();
  }
}
