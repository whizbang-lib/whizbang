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
  /// The stand-in. <c>squeeze.behavior</c> says whether it honors a dropped column, as pg_squeeze does; whether it is busy
  /// and returns having done nothing, as pg_squeeze does while another squeeze runs in the database; and a statement to run
  /// once the damaged indexes are in place, as a write between the squeeze and the check is.
  /// </summary>
  private const string STAND_IN = """
    CREATE SCHEMA squeeze;
    CREATE TABLE squeeze.calls (tabname name);
    CREATE TABLE squeeze.behavior (honors_dropped boolean NOT NULL, busy boolean NOT NULL, afterwards text);
    INSERT INTO squeeze.behavior VALUES (true, false, NULL);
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
      IF b.busy THEN
        RETURN;
      END IF;
      IF b.honors_dropped AND EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = rel AND attisdropped) THEN
        EXECUTE format('CREATE TEMP TABLE copied ON COMMIT DROP AS SELECT * FROM %s', rel);
        EXECUTE format('TRUNCATE %s', rel);
        EXECUTE format('INSERT INTO %s SELECT * FROM copied', rel);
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
    await Assert.That(await host.Coordinator.GetDamagedIndexesAsync()).IsEmpty().Because("no index of a table squeezed safely is suspected");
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

  /// <summary>
  /// A squeeze that did nothing says nothing about the indexes: one an earlier squeeze may have damaged, and reading
  /// cannot judge, is not taken as sound.
  /// </summary>
  public static async Task ASqueezeThatDidNotRun_VouchesForNoIndexAsync(Host host) {
    await _createAsync(host, rows: 5);
    await _executeAsync(host, $"ALTER TABLE {TABLE} DROP CONSTRAINT {KEY}");
    await DamageAsync(host.ConnectionString, TABLE);
    await _executeAsync(host, "UPDATE squeeze.behavior SET busy = true");

    await _squeezeAsync(host);

    await Assert.That(await _callsAsync(host)).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<long>(host, "SELECT count(*) FROM wh_index_checks")).IsEqualTo(0L);

    await _executeAsync(host, "UPDATE squeeze.behavior SET busy = false");
    await _squeezeAsync(host);
    await Assert.That(await _scalarAsync<long>(host, "SELECT count(*) FROM wh_index_checks")).IsEqualTo(2L)
      .Because("this one rewrote the table with every column written out");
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

  /// <summary>
  /// Indexes an earlier squeeze damaged are found: the entries that read blank are counted, an index whose entries cannot
  /// tell is listed without a count, and one written anew and sound is read once and remembered.
  /// </summary>
  public static async Task DamagedIndexes_AreFound_AndASoundOneIsReadOnceAsync(Host host) {
    await _createAsync(host, rows: 50);
    await _executeAsync(host, """
      CREATE TABLE wh_sound (id uuid, v int);
      INSERT INTO wh_sound SELECT gen_random_uuid(), g FROM generate_series(1, 5) g;
      ALTER TABLE wh_sound ADD COLUMN k int NOT NULL DEFAULT 7;
      ALTER TABLE wh_sound ADD CONSTRAINT wh_sound_key PRIMARY KEY (id, k);
      """);
    await Assert.That(await host.Coordinator.GetDamagedIndexesAsync()).IsEmpty().Because("no index was written anew since it was created");

    await DamageAsync(host.ConnectionString, TABLE);
    await _executeAsync(host, "REINDEX TABLE wh_sound; INSERT INTO wh_index_checks VALUES ('wh_gone', 'wh_sound', 1, now())");
    var found = await host.Coordinator.GetDamagedIndexesAsync();

    await Assert.That(found).IsEquivalentTo([
      new DamagedIndex(TABLE, KEY) { BlankEntries = 50, KeyedByStream = true },
      new DamagedIndex(TABLE, "wh_squeezed_expression"),
      new DamagedIndex(TABLE, "wh_squeezed_partial"),
    ]);
    await Assert.That(found.Select(static d => d.Proven)).IsEquivalentTo([true, false, false]);
    await Assert.That(await _scalarAsync<string>(host, "SELECT string_agg(index_name, ',') FROM wh_index_checks")).IsEqualTo("wh_sound_key")
      .Because("the sound index is remembered by its file, and the record of an index that is gone is removed");

    // Were it read again it would now be found: only its file number says it was read.
    await DamageAsync(host.ConnectionString, "wh_sound");
    await _executeAsync(host, "UPDATE wh_index_checks SET filenode = (SELECT relfilenode::bigint FROM pg_class WHERE relname = 'wh_sound_key')");
    await Assert.That((await host.Coordinator.GetDamagedIndexesAsync()).Select(static d => d.TableName)).DoesNotContain("wh_sound");
  }

  /// <summary>An index the planner would not read by itself is rebuilt as a precaution rather than taken as sound.</summary>
  public static async Task AnIndexThePlannerPassesOver_IsNotTakenAsSoundAsync(Host host) {
    await _createAsync(host, rows: 50);
    await _executeAsync(host, $"CREATE INDEX wh_squeezed_wide ON {TABLE} (id, k) INCLUDE (v)");
    await DamageAsync(host.ConnectionString, TABLE);

    var found = await host.Coordinator.GetDamagedIndexesAsync();

    long?[] read = [.. found.Where(static d => d.IndexName is KEY or "wh_squeezed_wide").Select(static d => d.BlankEntries)];
    await Assert.That(read).IsEquivalentTo(new long?[] { 50L, null })
      .Because("both indexes answer the same read and the planner reads one of them, so what it finds is said of that one only");
  }

  /// <summary>Every damaged index is rebuilt and is then sound; one no longer owed a repair is left alone.</summary>
  public static async Task ADamagedIndex_IsRebuilt_AndIsNoLongerReportedAsync(Host host) {
    await _createAsync(host, rows: 50);
    await DamageAsync(host.ConnectionString, TABLE);

    foreach (var index in await host.Coordinator.GetDamagedIndexesAsync()) {
      var rebuilt = await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1));
      await Assert.That(rebuilt.SizeAfterBytes.HasValue).IsTrue();
      await Assert.That((await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1))).SizeAfterBytes).IsNull()
        .Because("it is sound now, so nothing runs");
    }

    await Assert.That(await BlankEntriesAsync(host.ConnectionString, KEY)).IsEqualTo(0L);
    await Assert.That(await host.Coordinator.GetDamagedIndexesAsync()).IsEmpty();
    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM {TABLE} WHERE k = 7 AND v > 0")).IsEqualTo(50L);
  }

  /// <summary>
  /// Two rows under one key keep the index from being rebuilt. The streams are listed a page at a time, and removing the
  /// older rows leaves the row written last.
  /// </summary>
  public static async Task RowsUnderOneKey_AreListed_AndTheRowWrittenLastIsLeftAsync(Host host) {
    await _createAsync(host, rows: 5);
    await DamageAsync(host.ConnectionString, TABLE);
    await _executeAsync(host, $"INSERT INTO {TABLE} (id, v) SELECT id, -v FROM {TABLE} WHERE v <= 3 ON CONFLICT (id, k) DO UPDATE SET v = -1");

    var index = (await host.Coordinator.GetDamagedIndexesAsync()).Single(static d => d.IndexName == KEY);

    await Assert.That(index.BlankEntries).IsEqualTo(5L);
    await Assert.That(index.DuplicateKeys).IsEqualTo(3L);
    await Assert.That((await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1))).SizeAfterBytes).IsNull();
    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM {TABLE}")).IsEqualTo(8L).Because("nothing is removed to rebuild it");

    var first = await host.Coordinator.GetDuplicatedStreamsAsync(index, Guid.Empty, 2);
    var rest = await host.Coordinator.GetDuplicatedStreamsAsync(index, first[^1], 2);
    await Assert.That(first).Count().IsEqualTo(2);
    await Assert.That(rest).Count().IsEqualTo(1);
    foreach (var stream in first.Concat(rest)) {
      await Assert.That(await host.Coordinator.RemoveDuplicateRowsAsync(index, stream)).IsEqualTo(1);
      await Assert.That(await _scalarAsync<int>(host, $"SELECT v FROM {TABLE} WHERE id = '{stream}'")).IsLessThan(0)
        .Because("the row written last stays");
    }
    await Assert.That((await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1))).SizeAfterBytes.HasValue).IsTrue();
    await Assert.That(await host.Coordinator.GetDuplicatedStreamsAsync(index, Guid.Empty, 2)).IsEmpty().Because("the index is sound");
    await Assert.That(await host.Coordinator.RemoveDuplicateRowsAsync(index, first[0])).IsEqualTo(0);
  }

  /// <summary>
  /// A unique partial index that is not keyed by the stream: its duplicate keys may be two records', so no stream is
  /// listed and no row is removed.
  /// </summary>
  public static async Task RowsOfDifferentRecordsUnderOneKey_AreNeverRemovedAsync(Host host) {
    await _createAsync(host, rows: 5);
    await _executeAsync(host, $"CREATE UNIQUE INDEX wh_squeezed_live ON {TABLE} (v) WHERE k = 7");
    await DamageAsync(host.ConnectionString, TABLE);
    await _executeAsync(host, $"INSERT INTO {TABLE} (id, v) VALUES (gen_random_uuid(), 1)");

    var index = (await host.Coordinator.GetDamagedIndexesAsync()).Single(static d => d.IndexName == "wh_squeezed_live");

    await Assert.That(index).IsEqualTo(new DamagedIndex(TABLE, "wh_squeezed_live") { DuplicateKeys = 1 });
    await Assert.That(index.Proven).IsTrue().Because("a unique index with two rows under one key is damaged, whatever it reads");
    await Assert.That(await host.Coordinator.GetDuplicatedStreamsAsync(index, Guid.Empty, 10)).IsEmpty();
    await Assert.That(await host.Coordinator.RemoveDuplicateRowsAsync(index, Guid.Empty)).IsEqualTo(0);
    await Assert.That((await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1))).SizeAfterBytes).IsNull();
    await Assert.That(await _scalarAsync<long>(host, $"SELECT count(*) FROM {TABLE}")).IsEqualTo(6L);
  }

  /// <summary>
  /// A rebuild PostgreSQL refuses for a key two rows hold, here one the count leaves out because it holds a NULL the index
  /// takes as equal, is not a failure: nothing was rebuilt, and the invalid copy is dropped.
  /// </summary>
  public static async Task ARebuildRefusedForARowStoredTwice_LeavesNoCopyBehindAsync(Host host) {
    await _createAsync(host, rows: 5);
    await _executeAsync(host, $"CREATE UNIQUE INDEX wh_squeezed_nulls ON {TABLE} (v, (k + 0)) NULLS NOT DISTINCT");
    await DamageAsync(host.ConnectionString, TABLE);
    await _executeAsync(host, """
      UPDATE pg_index SET indisready = false, indisvalid = false WHERE indexrelid = 'wh_squeezed_nulls'::regclass;
      """);
    await _executeAsync(host, $"INSERT INTO {TABLE} (id, v) SELECT gen_random_uuid(), NULL FROM generate_series(1, 2)");
    await _executeAsync(host, "UPDATE pg_index SET indisready = true, indisvalid = true WHERE indexrelid = 'wh_squeezed_nulls'::regclass");
    var index = (await host.Coordinator.GetDamagedIndexesAsync()).Single(static d => d.IndexName == "wh_squeezed_nulls");

    var outcome = await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1));

    await Assert.That(outcome.SizeAfterBytes).IsNull();
    await Assert.That(outcome.GaveUp).IsFalse();
    await Assert.That(await _invalidIndexesAsync(host)).IsEqualTo(0L);
  }

  /// <summary>
  /// A rebuild behind an open transaction gives up within the timeout, and so does the drop of the copy it left; the next
  /// one, with the transaction gone, drops that copy and rebuilds the index.
  /// </summary>
  public static async Task ARebuildBehindAnOpenTransaction_GivesUp_AndTheNextOneCleansUpAsync(Host host) {
    await _createAsync(host, rows: 5);
    await DamageAsync(host.ConnectionString, TABLE);
    var index = (await host.Coordinator.GetDamagedIndexesAsync()).Single(static d => d.IndexName == KEY);
    await using (var writer = new NpgsqlConnection(host.ConnectionString)) {
      await writer.OpenAsync();
      await using var open = await writer.BeginTransactionAsync();
      await _executeAsync(writer, $"INSERT INTO {TABLE} (id, v) VALUES (gen_random_uuid(), 6)");

      var outcome = await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMilliseconds(50));

      await Assert.That(outcome.GaveUp).IsTrue();
      await Assert.That(outcome.SizeAfterBytes).IsNull();
      await Assert.That(await _invalidIndexesAsync(host)).IsGreaterThan(0L).Because("dropping the copy waits on the same transaction");
    }

    await Assert.That((await host.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1))).SizeAfterBytes.HasValue).IsTrue();
    await Assert.That(await _invalidIndexesAsync(host)).IsEqualTo(0L);
    await Assert.That(await BlankEntriesAsync(host.ConnectionString, KEY)).IsEqualTo(0L);
  }

  /// <summary>An index on a table the role does not own is reported and not rebuilt.</summary>
  /// <param name="host">The coordinator, run as its usual role.</param>
  /// <param name="as">The same coordinator on a connection string of another role.</param>
  public static async Task ATableTheRoleDoesNotOwn_IsReportedAndLeftAsync(Host host, Func<string, Host> @as) {
    await _createAsync(host, rows: 5);
    await DamageAsync(host.ConnectionString, TABLE);
    var index = (await host.Coordinator.GetDamagedIndexesAsync()).Single(static d => d.IndexName == KEY);
    var role = "reader_" + Guid.NewGuid().ToString("N");
    await _executeAsync(host, $"CREATE ROLE {role} LOGIN PASSWORD 'reader'; GRANT SELECT ON ALL TABLES IN SCHEMA public TO {role}");
    try {
      var other = @as(new NpgsqlConnectionStringBuilder(host.ConnectionString) { Username = role, Password = "reader" }.ConnectionString);

      var outcome = await other.Coordinator.RebuildDamagedIndexAsync(index, TimeSpan.FromMinutes(1));

      await Assert.That(outcome.SizeAfterBytes).IsNull();
      await Assert.That(other.Messages).Contains(m => m.Contains($"role '{role}' does not own {TABLE}"));
      await Assert.That(await BlankEntriesAsync(host.ConnectionString, KEY)).IsEqualTo(5L);
    } finally {
      await _executeAsync(host, $"DROP OWNED BY {role}; DROP ROLE {role}");
    }
  }

  /// <summary>
  /// Leaves the table's indexes as a pg_squeeze run of an unguarded table does: built from the rows as they are stored, so
  /// a default PostgreSQL never wrote into them reads as NULL.
  /// </summary>
  /// <param name="connectionString">The database.</param>
  /// <param name="table">The table.</param>
  public static async Task DamageAsync(string connectionString, string table) {
    await using var db = new NpgsqlConnection(connectionString);
    await db.OpenAsync();
    await _executeAsync(db, $"""
      CREATE TEMP TABLE unwritten AS SELECT attnum FROM pg_attribute WHERE attrelid = '{table}'::regclass AND atthasmissing;
      UPDATE pg_attribute SET atthasmissing = false WHERE attrelid = '{table}'::regclass AND attnum IN (SELECT attnum FROM unwritten);
      REINDEX TABLE {table};
      UPDATE pg_attribute SET atthasmissing = true WHERE attrelid = '{table}'::regclass AND attnum IN (SELECT attnum FROM unwritten);
      DROP TABLE unwritten;
      """);
  }

  private static Task<long> _invalidIndexesAsync(Host host) =>
    _scalarAsync<long>(host, $"SELECT count(*) FROM pg_index WHERE indrelid = '{TABLE}'::regclass AND NOT indisvalid");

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
