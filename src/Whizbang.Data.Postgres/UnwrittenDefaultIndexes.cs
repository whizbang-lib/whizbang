// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Keeps a pg_squeeze run from leaving blank index entries, and finds and repairs the ones an earlier run left (#3442).
/// </summary>
/// <remarks>
/// <para>
/// <c>ADD COLUMN ... DEFAULT</c> with a constant does not write the value into the rows already there. PostgreSQL keeps it
/// in the catalog (<c>pg_attribute.atthasmissing</c>) and fills it in on read. pg_squeeze copies such a row as it is and
/// builds the new table's indexes without that catalog entry, so the index holds NULL where the row reads the default: a
/// lookup by the full key misses the row, and an upsert stores a second one beside it.
/// </para>
/// <para>
/// pg_squeeze writes every column out when the table has a dropped column, so adding and dropping an empty one makes the
/// table safe. A dropped column stays in the catalog for good, through a squeeze and a <c>VACUUM FULL</c> alike, so once
/// per table is enough, and a default added later is covered too.
/// </para>
/// <para>
/// A damaged index is one PostgreSQL has written anew since it was created (its file number is no longer its object id)
/// and that reads such a column. Where the column is a required key column, the entries are read: a NULL there is
/// impossible in a sound index. An index that reads the column in an expression or in its predicate, or where the column
/// may be NULL, cannot be judged by reading it, so it is rebuilt once as a precaution.
/// <c>REINDEX CONCURRENTLY</c> makes a new index whose file number is its object id again, so a rebuilt index is not
/// looked at a second time; one found sound is remembered by its file number (<c>wh_index_checks</c>).
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/PgSqueezeUnwrittenDefaultTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Squeeze/UnwrittenDefaultIndexTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperUnwrittenDefaultIndexTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only identifiers the catalog answered are formatted in, quoted by PgIdentifier or by the server itself (quote_ident, pg_get_indexdef, pg_get_expr), and the schema prefix, quoted by the coordinator; every value is a bound parameter.")]
internal static partial class UnwrittenDefaultIndexes {
  /// <summary>The column added and dropped to make a table safe; the name is only ever seen inside that one transaction.</summary>
  private const string GUARD_COLUMN = "wh_squeeze_guard";

  /// <summary>
  /// Whether the table has a default PostgreSQL never wrote into the older rows, and no dropped column, which is what
  /// makes pg_squeeze write every column out.
  /// </summary>
  private const string GUARD_NEEDED = """
    SELECT COALESCE(bool_or(a.atthasmissing), false) AND NOT COALESCE(bool_or(a.attisdropped), false)
      FROM pg_catalog.pg_attribute a WHERE a.attrelid = to_regclass(@q) AND a.attnum > 0
    """;

  /// <summary>
  /// The valid indexes on framework tables that read a column whose default was never written into the older rows and have
  /// been written anew since they were created, less those already found sound in their current file. The blank column is
  /// null for an index that cannot be judged by reading its entries.
  /// </summary>
  private const string SUSPECTS = """
    SELECT c.relname::TEXT, ic.relname::TEXT, quote_ident(ic.relname), ic.relfilenode::BIGINT, i.indisunique,
           ARRAY(SELECT pg_get_indexdef(i.indexrelid, k, true) FROM generate_series(1, i.indnkeyatts) k ORDER BY k),
           pg_get_expr(i.indpred, i.indrelid, true),
           (SELECT quote_ident(a.attname) FROM pg_catalog.pg_attribute a
             WHERE a.attrelid = c.oid AND a.atthasmissing AND a.attnotnull AND a.attnum = ANY (i.indkey::INT2[])
               AND am.amname = 'btree' AND i.indexprs IS NULL AND i.indpred IS NULL
             ORDER BY a.attnum LIMIT 1),
           COALESCE((SELECT a.attnum = ANY ((i.indkey::INT2[])[0:i.indnkeyatts - 1]) FROM pg_catalog.pg_attribute a
                      WHERE a.attrelid = c.oid AND a.attname = 'id'), false)
      FROM pg_catalog.pg_index i
      JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
      JOIN pg_catalog.pg_am am ON am.oid = ic.relam
      JOIN pg_catalog.pg_class c ON c.oid = i.indrelid
     WHERE c.relnamespace = (SELECT s.relnamespace FROM pg_catalog.pg_class s WHERE s.oid = to_regclass(@prefix || 'wh_settings'))
       AND c.relkind = 'r' AND c.relname LIKE 'wh\_%'
       AND (@table::TEXT IS NULL OR c.relname = @table)
       AND (@index::TEXT IS NULL OR ic.relname = @index)
       AND i.indisvalid AND ic.relfilenode <> ic.oid
       AND EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                    WHERE a.attrelid = c.oid AND a.atthasmissing
                      AND (a.attnum = ANY (i.indkey::INT2[])
                           OR EXISTS (SELECT 1 FROM pg_catalog.pg_depend d
                                       WHERE d.classid = 'pg_catalog.pg_class'::regclass AND d.objid = i.indexrelid
                                         AND d.refclassid = 'pg_catalog.pg_class'::regclass AND d.refobjid = c.oid
                                         AND d.refobjsubid = a.attnum)))
    """;

  /// <summary>One suspect index, as <see cref="SUSPECTS"/> read it.</summary>
  /// <param name="Table">The table, unqualified.</param>
  /// <param name="Index">The index, unqualified.</param>
  /// <param name="PlanName">The index as <c>EXPLAIN</c> prints it.</param>
  /// <param name="FileNode">The number of its current file.</param>
  /// <param name="Unique">Whether it is unique.</param>
  /// <param name="Keys">Its key columns and expressions, as SQL.</param>
  /// <param name="Predicate">Its predicate as SQL, or null.</param>
  /// <param name="BlankColumn">The required key column to read for blank entries, or null when reading cannot tell.</param>
  /// <param name="KeyedByStream">Whether its key holds the <c>id</c> column, so equal keys are the same stream.</param>
  private sealed record Suspect(
      string Table, string Index, string PlanName, long FileNode, bool Unique, string[] Keys, string? Predicate, string? BlankColumn,
      bool KeyedByStream);

  /// <summary>
  /// Makes the table safe to squeeze: adds and drops an empty column when it has a default that was never written into the
  /// older rows and no dropped column yet. Both statements run in one transaction, so no other session sees the column.
  /// </summary>
  /// <param name="conn">An open connection as the table's owner, outside any transaction.</param>
  /// <param name="qualified">The table, qualified.</param>
  /// <param name="lockTimeout">The longest to wait for the table's exclusive lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Null when the table is safe to squeeze; otherwise why it is not yet.</returns>
  internal static async Task<string?> MakeSafeAsync(
      DbConnection conn, string qualified, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    await using (var needed = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand())) {
      needed.CommandText = GUARD_NEEDED;
      needed.Parameters.Add(new NpgsqlParameter("q", qualified));
      if (!BooleanScalar.Read(await needed.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), "squeeze guard")) {
        return null;
      }
    }
    await using var bounded = await TableMaintenanceSql.WithBoundLockWaitsAsync(conn, lockTimeout, cancellationToken).ConfigureAwait(false);
    try {
      await using var guard = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
      guard.CommandText = GuardSql(qualified);
      await guard.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      return null;
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) {
      return "it has a column default PostgreSQL never wrote into its older rows, and the brief exclusive lock that makes it safe to squeeze "
        + $"was not free within {PgSqueezeTableRewriter.LOCK_TIMEOUT_KEY} ({lockTimeout:c}); it is tried again on a later cycle (#3442)";
    }
  }

  /// <summary>
  /// Adds and drops the empty column, unless the table has a dropped column already. It looks once it holds the lock, so
  /// two instances that both saw none add one between them: a dropped column counts toward the 1,600 a table may have.
  /// </summary>
  /// <param name="qualified">The table, qualified and quoted.</param>
  /// <returns>One statement, which takes the table's exclusive lock.</returns>
  internal static string GuardSql(string qualified) => $"""
    DO $whizbang_squeeze_guard$
    BEGIN
      LOCK TABLE {qualified} IN ACCESS EXCLUSIVE MODE;
      IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a
                      WHERE a.attrelid = '{qualified.Replace("'", "''", StringComparison.Ordinal)}'::regclass AND a.attnum > 0 AND a.attisdropped) THEN
        ALTER TABLE {qualified} ADD COLUMN {GUARD_COLUMN} INT;
        ALTER TABLE {qualified} DROP COLUMN {GUARD_COLUMN};
      END IF;
    END $whizbang_squeeze_guard$
    """;

  /// <summary>Why the framework no longer squeezes the table, or null when it may (<c>wh_squeeze_stops</c>).</summary>
  /// <param name="conn">An open connection.</param>
  /// <param name="prefix">The framework schema's prefix.</param>
  /// <param name="table">The table, unqualified.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  internal static async Task<string?> StoppedReasonAsync(
      DbConnection conn, string prefix, string table, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = $"SELECT s.index_name FROM {prefix}wh_squeeze_stops s WHERE s.table_name = @t";
    cmd.Parameters.Add(new NpgsqlParameter("t", table));
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string index
      ? $"an earlier squeeze left blank entries in its index {index} although it had been made safe first, so it is no longer squeezed; "
        + "delete its row in wh_squeeze_stops to allow it again (#3442)"
      : null;
  }

  /// <summary>
  /// Reads the table's indexes after a squeeze that ran with the table made safe. An index that reads blank stops every
  /// later squeeze of the table and is rebuilt at once when it holds no duplicate keys; one that cannot be judged by
  /// reading is taken as sound, because the squeeze that wrote it wrote every column out. Call only when the squeeze
  /// replaced the table's file.
  /// </summary>
  /// <param name="conn">An open connection as the table's owner, outside any transaction.</param>
  /// <param name="prefix">The framework schema's prefix.</param>
  /// <param name="table">The table, unqualified.</param>
  /// <param name="lockTimeout">The longest a rebuild waits for any one lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Null when every index is sound; otherwise what was found and done.</returns>
  internal static async Task<string?> VerifySqueezedAsync(
      DbConnection conn, string prefix, string table, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    var blank = new List<string>();
    foreach (var suspect in await _suspectsAsync(conn, prefix, table, null, cancellationToken).ConfigureAwait(false)) {
      var entries = await _blankEntriesAsync(conn, prefix, suspect, cancellationToken).ConfigureAwait(false);
      if (entries is null or 0) {
        await _recordSoundAsync(conn, prefix, suspect, cancellationToken).ConfigureAwait(false);
        continue;
      }
      await _stopSqueezingAsync(conn, prefix, suspect, entries.Value, cancellationToken).ConfigureAwait(false);
      var rebuilt = (await _rebuildAsync(conn, prefix, suspect, lockTimeout, cancellationToken).ConfigureAwait(false)).SizeAfterBytes is not null;
      blank.Add($"{suspect.Index} ({entries} blank entries, {(rebuilt ? "rebuilt" : "waiting for the maintenance cycle to repair it")})");
    }
    return blank.Count == 0
      ? null
      : $"pg_squeeze rewrote it and left blank index entries although it had been made safe first: {string.Join(", ", blank)}; "
        + "it is no longer squeezed (#3442)";
  }

  private static async Task<List<Suspect>> _suspectsAsync(
      DbConnection conn, string prefix, string? table, string? index, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = $"""
      {SUSPECTS}
         AND NOT EXISTS (SELECT 1 FROM {prefix}wh_index_checks k WHERE k.index_name = ic.relname AND k.filenode = ic.relfilenode::BIGINT)
       ORDER BY c.relname, ic.relname
      """;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(prefix), prefix));
    cmd.Parameters.Add(new NpgsqlParameter(nameof(table), (object?)table ?? DBNull.Value));
    cmd.Parameters.Add(new NpgsqlParameter(nameof(index), (object?)index ?? DBNull.Value));
    var suspects = new List<Suspect>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      suspects.Add(new Suspect(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetBoolean(4),
        reader.GetFieldValue<string[]>(5), reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetBoolean(8)));
    }
    return suspects;
  }

  /// <summary>
  /// How many of the index's entries hold NULL where the column is required, read from the index alone; null when that
  /// cannot be told: the column is not a required key column, or the planner would not read this index.
  /// </summary>
  /// <remarks>
  /// The column is read behind <c>OFFSET 0</c> and counted through a function, so the planner cannot use the column's NOT
  /// NULL to answer without reading. The plan is checked first: any other plan reads the rows, which are sound.
  /// </remarks>
  private static async Task<long?> _blankEntriesAsync(DbConnection conn, string prefix, Suspect suspect, CancellationToken cancellationToken) {
    if (suspect.BlankColumn is not { } column) {
      return null;
    }
    await using var transaction = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await _setAsync(conn, "SET LOCAL enable_seqscan = off; SET LOCAL enable_bitmapscan = off; SET LOCAL enable_sort = off; "
      + "SET LOCAL enable_indexscan = on; SET LOCAL enable_indexonlyscan = on", cancellationToken).ConfigureAwait(false);
    var read = $"SELECT count(*) FILTER (WHERE num_nulls(e.v) > 0) FROM (SELECT {column} AS v FROM {prefix}{PgIdentifier.Quote(suspect.Table)} "
      + $"ORDER BY {_keys(suspect)} OFFSET 0) e";
    await using (var explain = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand())) {
      explain.CommandText = $"EXPLAIN (COSTS OFF) {read}";
      await using var plan = await explain.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      var readsTheIndex = false;
      while (await plan.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        readsTheIndex |= plan.GetString(0).Contains($"Index Only Scan using {suspect.PlanName} on ", StringComparison.Ordinal);
      }
      if (!readsTheIndex) {
        return null;
      }
    }
    await using var count = conn.CreateWhizbangCommand();
    count.CommandText = read;
    count.CommandTimeout = 0;   // reads the whole index, once per rewrite
    return (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>How many keys of a unique index two or more rows hold, read from the table; 0 for an index that is not unique.</summary>
  private static async Task<long> _duplicateKeysAsync(DbConnection conn, string prefix, Suspect suspect, CancellationToken cancellationToken) {
    if (!suspect.Unique) {
      return 0;
    }
    await using var transaction = await _readingTheTableAsync(conn, cancellationToken).ConfigureAwait(false);
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = $"SELECT count(*) FROM ({_duplicates(prefix, suspect, "1")}) d";
    cmd.CommandTimeout = 0;
    return (long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  private static async Task<QueueIndexRebuild> _rebuildAsync(
      DbConnection conn, string prefix, Suspect suspect, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    if (await _duplicateKeysAsync(conn, prefix, suspect, cancellationToken).ConfigureAwait(false) > 0) {
      return new QueueIndexRebuild(null);
    }
    // What an earlier rebuild that did not finish left: written on every insert, and never read.
    await _dropLeftoversAsync(conn, prefix, suspect, lockTimeout, cancellationToken).ConfigureAwait(false);
    QueueIndexRebuild outcome;
    try {
      outcome = await TableMaintenanceSql.ReindexConcurrentlyAsync(
        conn, prefix + PgIdentifier.Quote(suspect.Index), lockTimeout, cancellationToken).ConfigureAwait(false);
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) {
      // A write stored a second row under one key after the count above: the next cycle counts it.
      outcome = new QueueIndexRebuild(null);
    }
    if (outcome.SizeAfterBytes is null) {
      await _dropLeftoversAsync(conn, prefix, suspect, lockTimeout, cancellationToken).ConfigureAwait(false);
    }
    return outcome;
  }

  /// <summary>Drops the invalid copies a rebuild of the index left (<c>_ccnew</c>). One whose lock is not had stays for the next cycle.</summary>
  private static async Task _dropLeftoversAsync(
      DbConnection conn, string prefix, Suspect suspect, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    var leftovers = new List<string>();
    await using (var find = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand())) {
      find.CommandText = """
        SELECT l.relname::TEXT FROM pg_catalog.pg_index i JOIN pg_catalog.pg_class l ON l.oid = i.indexrelid
         WHERE i.indrelid = to_regclass(@table) AND NOT i.indisvalid AND l.relname LIKE '%\_ccnew%'
        """;
      find.Parameters.Add(new NpgsqlParameter("table", prefix + PgIdentifier.Quote(suspect.Table)));
      await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        leftovers.Add(reader.GetString(0));
      }
    }
    foreach (var leftover in leftovers) {
      try {
        await TableMaintenanceSql.DropIndexConcurrentlyAsync(
          conn, prefix + PgIdentifier.Quote(leftover), lockTimeout, cancellationToken).ConfigureAwait(false);
      } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) {
        return;
      }
    }
  }

  private static async Task _recordSoundAsync(DbConnection conn, string prefix, Suspect suspect, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = $"""
      INSERT INTO {prefix}wh_index_checks (index_name, table_name, filenode, checked_at) VALUES (@index, @table, @filenode, now())
      ON CONFLICT (index_name) DO UPDATE SET table_name = EXCLUDED.table_name, filenode = EXCLUDED.filenode, checked_at = EXCLUDED.checked_at
      """;
    cmd.Parameters.Add(new NpgsqlParameter("index", suspect.Index));
    cmd.Parameters.Add(new NpgsqlParameter("table", suspect.Table));
    cmd.Parameters.Add(new NpgsqlParameter("filenode", suspect.FileNode));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  private static async Task _stopSqueezingAsync(
      DbConnection conn, string prefix, Suspect suspect, long blankEntries, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = $"""
      INSERT INTO {prefix}wh_squeeze_stops (table_name, index_name, blank_entries, stopped_at) VALUES (@table, @index, @blank, now())
      ON CONFLICT (table_name) DO NOTHING
      """;
    cmd.Parameters.Add(new NpgsqlParameter("table", suspect.Table));
    cmd.Parameters.Add(new NpgsqlParameter("index", suspect.Index));
    cmd.Parameters.Add(new NpgsqlParameter("blank", blankEntries));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>A transaction in which no index is read, so a damaged one cannot answer for the table.</summary>
  private static async Task<DbTransaction> _readingTheTableAsync(DbConnection conn, CancellationToken cancellationToken) {
    var transaction = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    await _setAsync(conn, "SET LOCAL enable_indexscan = off; SET LOCAL enable_indexonlyscan = off; SET LOCAL enable_bitmapscan = off; "
      + "SET LOCAL enable_seqscan = on", cancellationToken).ConfigureAwait(false);
    return transaction;
  }

  private static async Task _setAsync(DbConnection conn, string settings, CancellationToken cancellationToken) {
    await using var set = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    set.CommandText = settings;
    await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>One row, holding <paramref name="select"/>, for each key two or more rows of the table hold. A key with a NULL never collides.</summary>
  private static string _duplicates(string prefix, Suspect suspect, string select) =>
    $"SELECT {select} FROM {prefix}{PgIdentifier.Quote(suspect.Table)} WHERE num_nulls({_keys(suspect)}) = 0{_and(suspect)} "
    + $"GROUP BY {_keys(suspect)} HAVING count(*) > 1";

  private static string _keys(Suspect suspect) => string.Join(", ", suspect.Keys.Select(static k => $"({k})"));

  private static string _and(Suspect suspect) => suspect.Predicate is null ? "" : $" AND ({suspect.Predicate})";
}
