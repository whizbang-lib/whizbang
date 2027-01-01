// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// The time limit of a table a swap kept (#3358). A swap records each table it keeps in <c>wh_kept_perspective_tables</c>
/// (migration 1780) by its identity (its <c>oid</c>), so a table that merely has the name is never taken for one. A table
/// from before swaps recorded any is recorded when it is first found, and gets the whole retention from then; it counts as
/// the swap's own only when the swap's renames show on it: its name is a registered perspective table's previous name, its
/// primary key's index has the previous name of that table's, and so does every other index it has. A table renamed by hand
/// keeps its indexes' names, and one created with the name has indexes named after itself. Anything else is recorded as not
/// proven, reported, and never dropped.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#the-kept-table-has-a-time-limit</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/KeptPerspectiveTableRetentionTests.cs</tests>
public sealed partial class PostgresPerspectiveTableSwapper {
  private const string KEPT_TABLES = "wh_kept_perspective_tables";
  private const string RECORDED_BY_SWAP = "swap";
  private const string RECORDED_BY_MAINTENANCE = "maintenance";

  /// <inheritdoc />
  /// <remarks>
  /// Every time is the database's own, so a host's clock cannot shorten a retention. Each drop is a transaction of its own:
  /// it takes the table's lock within <paramref name="lockTimeout"/>, checks under it that the table is still the one
  /// recorded, removes the record and drops the table, without CASCADE. One that fails leaves its table and the others alone.
  /// </remarks>
  public async Task<IReadOnlyList<KeptPerspectiveTable>> DropExpiredPreviousTablesAsync(
      TimeSpan retention, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    await using var conn = await _openConnection(cancellationToken).ConfigureAwait(false);
    var firstSeen = await _recordFoundAsync(conn, cancellationToken).ConfigureAwait(false);
    var kept = await _keptAsync(conn, retention, firstSeen, cancellationToken).ConfigureAwait(false);
    for (var i = 0; i < kept.Count; i++) {
      if (kept[i].Expired) {
        kept[i] = kept[i] with { Table = await _dropKeptAsync(conn, kept[i], lockTimeout, cancellationToken).ConfigureAwait(false) };
      }
    }
    return [.. kept.Select(k => k.Table)];
  }

  // A kept table as recorded, with whether its retention has passed on the database's clock.
  private sealed record KeptRow(KeptPerspectiveTable Table, uint Oid, bool Expired);

  /// <summary>
  /// Records every table with a kept table's name that is not recorded as proven under its identity, and forgets each
  /// record whose table is gone. Answers the names recorded for the first time.
  /// </summary>
  private async Task<HashSet<string>> _recordFoundAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
    var previousOf = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var live in await _namesAsync(conn, tx,
        $"SELECT DISTINCT table_name::text FROM {PgIdentifier.Qualify(schema, "wh_perspective_registry")}", [], cancellationToken).ConfigureAwait(false)) {
      previousOf[PreviousName(live)] = live;
    }
    var known = new HashSet<string>(await _namesAsync(conn, tx,
      $"SELECT k.table_name FROM {_table(KEPT_TABLES)} k WHERE k.table_oid = to_regclass({_qualified("k.table_name")})::oid", [], cancellationToken)
      .ConfigureAwait(false), StringComparer.Ordinal);
    var first = new HashSet<string>(StringComparer.Ordinal);
    foreach (var name in await _namesAsync(conn, tx, UNPROVEN_TABLES.Replace("{kept}", _table(KEPT_TABLES), StringComparison.Ordinal),
        [("schema", (object?)schema ?? DBNull.Value)], cancellationToken).ConfigureAwait(false)) {
      var note = previousOf.TryGetValue(name, out var live)
        ? await _whyNotTheSwapsAsync(conn, tx, name, live, cancellationToken).ConfigureAwait(false)
        : "no registered perspective table has this previous name";
      if (!known.Contains(name)) {
        first.Add(name);
      } else if (note is not null) {
        continue;
      }
      await _executeAsync(conn, tx, _recordKept, cancellationToken,
        (nameof(name), name), ("table", _table(name)), ("live", (object?)live ?? DBNull.Value), ("by", RECORDED_BY_MAINTENANCE),
        ("proven", note is null), (nameof(note), (object?)note ?? DBNull.Value)).ConfigureAwait(false);
    }
    await _executeAsync(conn, tx,
      $"DELETE FROM {_table(KEPT_TABLES)} k WHERE to_regclass({_qualified("k.table_name")})::oid IS DISTINCT FROM k.table_oid", cancellationToken)
      .ConfigureAwait(false);
    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    return first;
  }

  /// <summary>Why <paramref name="name"/> cannot be shown to be the table the swap of <paramref name="live"/> kept; null when it can.</summary>
  private async Task<string?> _whyNotTheSwapsAsync(
      NpgsqlConnection conn, NpgsqlTransaction tx, string name, string live, CancellationToken cancellationToken) {
    var primaryKeys = await _namesAsync(conn, tx, INDEX_NAMES + " AND x.indisprimary", [("table", _table(live))], cancellationToken).ConfigureAwait(false);
    var indexes = await _namesAsync(conn, tx, INDEX_NAMES, [("table", _table(name))], cancellationToken).ConfigureAwait(false);
    if (primaryKeys.Count == 0 || !indexes.Contains(PreviousName(primaryKeys[0]), StringComparer.Ordinal)) {
      return $"its primary key does not have the name a swap of {live} gives it";
    }
    return indexes.Find(static i => !i.EndsWith(PREVIOUS_SUFFIX, StringComparison.Ordinal)) is { } foreign
      ? $"its index {foreign} does not have a name a swap of {live} gives"
      : null;
  }

  /// <summary>Every recorded table, its time limit set from <paramref name="retention"/>, oldest first.</summary>
  private async Task<List<KeptRow>> _keptAsync(
      NpgsqlConnection conn, TimeSpan retention, HashSet<string> firstSeen, CancellationToken cancellationToken) {
    // Written only when it changes, so what an operator reads is the retention in force.
    await using (var limit = new WhizbangNpgsqlCommand(
      $"UPDATE {_table(KEPT_TABLES)} SET drop_after = CASE WHEN proven THEN kept_at + @retention END " +
      "WHERE drop_after IS DISTINCT FROM CASE WHEN proven THEN kept_at + @retention END", conn)) {
      limit.Parameters.AddWithValue(nameof(retention), retention);
      await limit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    await using var read = new WhizbangNpgsqlCommand(
      $"SELECT k.table_name, k.table_oid, k.kept_at, k.drop_after, k.note, {KEPT_BYTES}, k.drop_after <= now() IS TRUE " +
      $"FROM {_table(KEPT_TABLES)} k ORDER BY k.kept_at, k.table_name", conn);
    var kept = new List<KeptRow>();
    await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      var name = reader.GetString(0);
      DateTimeOffset? dropAfter = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetFieldValue<DateTimeOffset>(3);
      var note = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4);
      kept.Add(new KeptRow(
        new KeptPerspectiveTable(name, reader.GetInt64(5), reader.GetFieldValue<DateTimeOffset>(2), dropAfter,
          dropAfter is null ? KeptPerspectiveTableOutcome.NotProven : KeptPerspectiveTableOutcome.Kept, firstSeen.Contains(name), note),
        reader.GetFieldValue<uint>(1), reader.GetBoolean(6)));
    }
    return kept;
  }

  /// <summary>Drops one table whose retention has passed, if it is still the one recorded.</summary>
  private async Task<KeptPerspectiveTable> _dropKeptAsync(
      NpgsqlConnection conn, KeptRow row, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    var table = _table(row.Table.Table);
    try {
      await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
      var timeoutMs = ((long)lockTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
      await _executeAsync(conn, tx, "SELECT set_config('lock_timeout', @ms, true)", cancellationToken, ("ms", timeoutMs)).ConfigureAwait(false);
      await _executeAsync(conn, tx, $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
      // Under the lock the name cannot change hands: a swap that kept a newer table meanwhile recorded another identity.
      await using (var claim = new WhizbangNpgsqlCommand(
        $"DELETE FROM {_table(KEPT_TABLES)} WHERE table_name = @name AND table_oid = @oid AND to_regclass(@table)::oid = @oid " +
        "AND proven AND drop_after <= now()", conn, tx)) {
        claim.Parameters.AddWithValue("name", row.Table.Table);
        claim.Parameters.Add(new NpgsqlParameter("oid", NpgsqlTypes.NpgsqlDbType.Oid) { Value = row.Oid });
        claim.Parameters.AddWithValue(nameof(table), table);
        if (await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0) {
          return row.Table;
        }
      }
      await _executeAsync(conn, tx, $"DROP TABLE {table}", cancellationToken).ConfigureAwait(false);
      await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
      return row.Table with { Outcome = KeptPerspectiveTableOutcome.Dropped };
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) {
      return row.Table with { Outcome = KeptPerspectiveTableOutcome.LockTimedOut };
    } catch (PostgresException ex) {
      // Reported by the caller, with the database's own words: a view someone built on the table, say.
      return row.Table with { Outcome = KeptPerspectiveTableOutcome.DropFailed, Note = ex.MessageText };
    }
  }

  /// <summary>Records a kept table under its identity: a new row, or the row of an earlier table of that name replaced.</summary>
  private string _recordKept =>
    $"INSERT INTO {_table(KEPT_TABLES)} (table_name, table_oid, live_table, kept_at, recorded_by, proven, note) " +
    "VALUES (@name, to_regclass(@table)::oid, @live::text, clock_timestamp(), @by, @proven, @note::text) " +
    "ON CONFLICT (table_name) DO UPDATE SET table_oid = EXCLUDED.table_oid, live_table = EXCLUDED.live_table, kept_at = EXCLUDED.kept_at, " +
    "recorded_by = EXCLUDED.recorded_by, proven = EXCLUDED.proven, note = EXCLUDED.note, drop_after = NULL";

  // A recorded name as to_regclass reads it: in this swapper's schema, or in the search path's.
  private string _qualified(string column) =>
    schema is null ? $"quote_ident({column})" : $"quote_ident('{schema.Replace("'", "''", StringComparison.Ordinal)}') || '.' || quote_ident({column})";

  /// <summary>The tables with a kept table's name that are not recorded as proven under their own identity.</summary>
  private const string UNPROVEN_TABLES = """
    SELECT c.relname::text
    FROM pg_class c
    JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname = COALESCE(@schema::text, current_schema()) AND c.relkind = 'r' AND c.relname LIKE '%\_bg\_old'
      AND NOT EXISTS (SELECT 1 FROM {kept} k WHERE k.table_oid = c.oid AND k.table_name = c.relname AND k.proven)
    ORDER BY c.relname
    """;

  /// <summary>
  /// A kept table's size with its indexes and TOAST, as the catalog last recorded it. <c>pg_total_relation_size</c> would be
  /// exact and takes the table's lock, so it would wait, for as long as it takes, behind a swap or a drop that holds it.
  /// </summary>
  private const string KEPT_BYTES =
    "(SELECT COALESCE(SUM(GREATEST(c.relpages, 0)::bigint), 0)::bigint * current_setting('block_size')::bigint FROM pg_class c WHERE c.oid IN (" +
    "SELECT k.table_oid UNION ALL SELECT t.reltoastrelid FROM pg_class t WHERE t.oid = k.table_oid " +
    "UNION ALL SELECT x.indexrelid FROM pg_index x WHERE x.indrelid = k.table_oid))";

  private const string INDEX_NAMES =
    "SELECT i.relname::text FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid WHERE x.indrelid = to_regclass(@table)";

  private static async Task<List<string>> _namesAsync(
      NpgsqlConnection conn, NpgsqlTransaction tx, string sql, (string Name, object Value)[] parameters, CancellationToken cancellationToken) {
    await using var cmd = new WhizbangNpgsqlCommand(sql, conn, tx);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
    }
    var names = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      names.Add(reader.GetString(0));
    }
    return names;
  }
}
