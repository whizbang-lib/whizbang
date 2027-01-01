// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Globalization;
using Npgsql;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The table-maintenance statements both Postgres work coordinators run: the rewrite queue and its measurements, the
/// bloat estimate and the approximate measurement, <c>VACUUM (FULL)</c>, <c>ANALYZE</c> and <c>VACUUM ANALYZE</c>, the
/// pg_squeeze call, the ownership check that decides whether the connection's role may run them, and the queue-index
/// survey, lookup, drop and rebuild.
/// </summary>
/// <remarks>
/// <para>
/// One copy, so the drivers cannot drift. The Dapper coordinator used to inherit the interface's inert defaults for every
/// one of them, so on that driver the maintenance cycle reported nothing to rewrite, vacuum or rebuild (#2051).
/// </para>
/// <para>
/// Which connection a statement runs on is the caller's decision: the EF Core coordinator uses the schema-initialization
/// connection when one is configured and its own otherwise; the Dapper coordinator, whose schema is created on the
/// application connection, uses its own. Every table and index name that reaches DDL is either a framework constant, a
/// name checked by <see cref="RequireFrameworkTable"/>, or one the catalog has confirmed, and it is quoted.
/// </para>
/// </remarks>
/// <docs>data/drivers#dapper-coordinator-parity</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTableMaintenanceTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableRewriteRequestSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TableBloatMeasurementSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WorkTableVacuumTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueueIndexReindexSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OnlineTableRewriteSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Identifiers cannot be parameterized: the schema prefix is built by PgIdentifier, table names are checked against the framework's naming rule and index names are confirmed by the catalog and quoted. Every value is a bound parameter.")]
internal static class TableMaintenanceSql {
  /// <summary>How long one work-table <c>VACUUM ANALYZE</c> may run before the vacuum gives up on it.</summary>
  internal const int WORK_TABLE_VACUUM_TIMEOUT_SECONDS = 120;

  /// <summary>The work tables vacuumed when an instance acquires the maintainer duty (#1351), unqualified, in order.</summary>
  internal static readonly string[] VACUUMED_WORK_TABLES = ["wh_outbox", "wh_inbox", "wh_perspective_events", "wh_message_deduplication"];

  /// <summary>Refuses a name that is not one of the framework's own tables: it is interpolated into DDL.</summary>
  internal static void RequireFrameworkTable(string tableName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
    if (!IsFrameworkTableName(tableName)) {
      throw new ArgumentException(
        $"Refusing to rewrite '{tableName}': only framework tables matching wh_[a-z0-9_] may be rewritten.",
        nameof(tableName));
    }
  }

  /// <summary>
  /// Whether a name is one of the framework's own tables, checked character by character rather than by regex: this is
  /// the only thing between a caller-supplied name and interpolated DDL, and a plain scan has no backtracking to reason about.
  /// </summary>
  internal static bool IsFrameworkTableName(string name) {
    if (name.Length <= 3 || name.Length > 63 || !name.StartsWith("wh_", StringComparison.Ordinal)) {
      return false;
    }
    foreach (var c in name) {
      var ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
      if (!ok) {
        return false;
      }
    }
    return true;
  }

  /// <summary>
  /// The rewrite candidates: every table the scan estimates bloated, and every queued one, with the size an online
  /// rewrite copies (the heap and its TOAST relation, <c>pg_table_size</c>, #2319), a queued table's measurement and method when it was measured before it was queued (#1807), and the
  /// threshold the scan compared with; then every queued table owed a rewrite for a lowered fillfactor that the scan
  /// did not offer, as <see cref="TableRewriteReason.FillFactorDecrease"/> (#2300). Largest ratio first.
  /// </summary>
  internal static async Task<IReadOnlyList<TableRewriteCandidate>> TablesNeedingRewriteAsync(
      DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText = $"WITH b AS MATERIALIZED (SELECT * FROM {prefix}wh_tables_needing_rewrite()), "
      + "r AS (SELECT b.table_name, b.bloat_ratio, b.requested, FALSE AS decrease FROM b "
      + $"UNION ALL SELECT f.table_name, f.bloat_ratio, TRUE, TRUE FROM {prefix}wh_tables_owed_fillfactor_rewrite() f "
      + "WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.table_name = f.table_name)) "
      + "SELECT r.table_name, COALESCE(m.bloat_ratio, r.bloat_ratio), r.requested, "
      + "COALESCE(pg_table_size(to_regclass(@prefix || quote_ident(r.table_name))), 0), m.method, "
      + $"COALESCE((SELECT s.setting_value FROM {prefix}wh_settings s WHERE s.setting_key = 'table_rewrite_bloat_threshold'), '3.0')::NUMERIC, "
      + "r.decrease "
      + $"FROM r LEFT JOIN {prefix}wh_table_rewrite_measurements m ON r.requested AND m.table_name = r.table_name "
      + "ORDER BY 2 DESC, 1";
    cmd.Parameters.Add(new NpgsqlParameter(nameof(prefix), prefix));
    var results = new List<TableRewriteCandidate>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      results.Add(new TableRewriteCandidate(reader.GetString(0), (double)reader.GetDecimal(1), reader.GetBoolean(2)) {
        SizeBytes = reader.GetInt64(3),
        Method = BloatMeasurementMethods.Parse(reader.IsDBNull(4) ? null : reader.GetString(4)),
        RewriteThreshold = (double)reader.GetDecimal(5),
        Reason = reader.GetBoolean(6) ? TableRewriteReason.FillFactorDecrease : TableRewriteReason.Bloat,
      });
    }
    return results;
  }

  /// <summary>
  /// The queue's length, the threshold and how many tables the post-rewrite floor held back
  /// (<c>wh_table_rewrite_queue_status</c>, #2319).
  /// </summary>
  internal static async Task<TableRewriteQueueStatus> QueueStatusAsync(DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT requested, threshold, held_back FROM {prefix}wh_table_rewrite_queue_status()";
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return new TableRewriteQueueStatus(reader.GetInt32(0), (double)reader.GetDecimal(1), reader.GetInt32(2));
  }

  /// <summary>A framework table's <c>pg_total_relation_size</c>, or null when it is not there.</summary>
  internal static async Task<long?> TotalBytesAsync(DbCommand cmd, string prefix, string tableName, CancellationToken cancellationToken) {
    RequireFrameworkTable(tableName);
    cmd.CommandText = "SELECT pg_total_relation_size(to_regclass(@q))";
    cmd.Parameters.Add(new NpgsqlParameter("q", prefix + tableName));
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?;
  }

  /// <summary>Queues a rewrite of the table (<c>wh_request_table_rewrite</c>); queuing it again is absorbed.</summary>
  internal static Task RequestRewriteAsync(DbCommand cmd, string prefix, string tableName, CancellationToken cancellationToken) =>
    _tableFunctionAsync(cmd, prefix + "wh_request_table_rewrite", tableName, cancellationToken);

  /// <summary>
  /// Records a completed rewrite in the history and clears its request (<c>wh_complete_table_rewrite</c>, #2301).
  /// </summary>
  internal static async Task CompleteRewriteAsync(DbCommand cmd, string prefix, TableRewriteOutcome outcome, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}wh_complete_table_rewrite(@t, @strategy, @reason, @before::NUMERIC, @after::NUMERIC)";
    cmd.Parameters.Add(new NpgsqlParameter("t", outcome.TableName));
    cmd.Parameters.Add(new NpgsqlParameter("strategy", outcome.Strategy));
    cmd.Parameters.Add(new NpgsqlParameter("reason", outcome.Reason.ToString()));
    cmd.Parameters.Add(new NpgsqlParameter("before", outcome.BloatBefore));
    cmd.Parameters.Add(new NpgsqlParameter("after", outcome.BloatAfter));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Clears the table's rewrite request and its measurement (<c>wh_clear_table_rewrite</c>).</summary>
  internal static Task ClearRewriteRequestAsync(DbCommand cmd, string prefix, string tableName, CancellationToken cancellationToken) =>
    _tableFunctionAsync(cmd, prefix + "wh_clear_table_rewrite", tableName, cancellationToken);

  /// <summary>Queues a rewrite with the measurement that confirmed it and the estimate it confirmed (<c>wh_request_measured_table_rewrite</c>).</summary>
  internal static async Task RequestMeasuredRewriteAsync(
      DbCommand cmd, string prefix, string tableName, BloatMeasurement measurement, double estimatedRatio, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}wh_request_measured_table_rewrite(@t, @ratio::NUMERIC, @method, @estimate::NUMERIC)";
    cmd.Parameters.Add(new NpgsqlParameter("t", tableName));
    cmd.Parameters.Add(new NpgsqlParameter("ratio", measurement.Ratio));
    cmd.Parameters.Add(new NpgsqlParameter("method", measurement.Method.ToValue()));
    cmd.Parameters.Add(new NpgsqlParameter("estimate", estimatedRatio));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The approximate measurement (<c>wh_measure_table_bloat_approx</c>, <c>pgstattuple_approx</c>), or null for a table
  /// that is not there. Raises when pgstattuple is not installed.
  /// </summary>
  internal static async Task<double?> MeasureApproxAsync(DbCommand cmd, string prefix, string tableName, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}wh_measure_table_bloat_approx(@t)";
    cmd.Parameters.Add(new NpgsqlParameter("t", tableName));
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is decimal ratio ? (double)ratio : null;
  }

  /// <summary>
  /// The table's bloat ratio, measured as <c>wh_tables_needing_rewrite</c> measures it (<c>wh_estimate_table_bloat</c>,
  /// the worse of the heap and its TOAST relation, #2319), in <paramref name="schema"/>, or through the connection's
  /// <c>search_path</c> when it is null.
  /// </summary>
  /// <remarks>
  /// One SQL function answers for the scan and for this re-measure, so the effectiveness comparison after a rewrite
  /// compares like with like: it reads <c>pg_class.reltuples</c>, which VACUUM and ANALYZE write transactionally, never
  /// the asynchronous statistics collector, and it rounds as the scan rounds.
  /// </remarks>
  internal static async Task<double?> MeasureRatioAsync(
      DbConnection conn, string tableName, string? schema, CancellationToken cancellationToken) {
    await using var measure = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    var function = schema is null ? "wh_estimate_table_bloat" : $"{PgIdentifier.Quote(schema)}.wh_estimate_table_bloat";
    measure.CommandText = $"SELECT {function}(@t)";
    measure.Parameters.Add(new NpgsqlParameter("t", tableName));
    return await measure.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is decimal d ? (double)d : null;
  }

  /// <summary>The remedy the EF Core coordinator names for a table its role does not own.</summary>
  internal const string INIT_CONNECTION_REMEDY =
    "no schema-initialization (-init) connection is configured; configure one so the table owner runs it";

  /// <summary>
  /// Null when the connection's role owns <paramref name="qualified"/> (is a member of its owner, as <c>VACUUM</c>
  /// requires); otherwise why the table cannot be maintained on it, naming the table, the role and
  /// <paramref name="remedy"/> (by default <see cref="INIT_CONNECTION_REMEDY"/>).
  /// </summary>
  internal static async Task<string?> NotOwnedReasonAsync(
      DbConnection conn, string qualified, string table, CancellationToken cancellationToken, string remedy = INIT_CONNECTION_REMEDY) {
    await using var check = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    check.CommandText = """
      SELECT current_user::TEXT, (SELECT pg_has_role(current_user, c.relowner, 'MEMBER') FROM pg_class c WHERE c.oid = to_regclass(@q))
      """;
    check.Parameters.Add(new NpgsqlParameter("q", qualified));
    await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var role = reader.GetString(0);
    if (reader.IsDBNull(1)) {
      return $"{table} does not exist";
    }
    return reader.GetBoolean(1)
      ? null
      : $"role '{role}' does not own {table} and {remedy}";
  }

  /// <summary>
  /// The rewrite itself, then <c>ANALYZE</c> so the caller's re-measure sees what the rewrite did. <c>VERBOSE</c> makes
  /// the server report the dead rows the rewrite had to keep (<see cref="UnremovableDeadRowNotices"/>, #3368).
  /// </summary>
  /// <returns>The dead rows the rewrite could not remove yet, because an older transaction was still open.</returns>
  internal static async Task<long> VacuumFullAndAnalyzeAsync(NpgsqlConnection conn, string qualified, CancellationToken cancellationToken) {
    long unremovable;
    using (var watch = UnremovableDeadRowNotices.Start(conn)) {
      await using var vacuum = conn.CreateWhizbangCommand();
      vacuum.CommandText = $"VACUUM (FULL, VERBOSE) {qualified}";
      vacuum.CommandTimeout = 0;   // a large table can take minutes; the operator opted into this
      await vacuum.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      unremovable = watch.DeadRows;
    }
    await AnalyzeAsync(conn, qualified, cancellationToken).ConfigureAwait(false);
    return unremovable;
  }

  /// <summary><c>ANALYZE</c>, so a re-measure reads the row count the rewrite left rather than the one before it.</summary>
  internal static async Task AnalyzeAsync(DbConnection conn, string qualified, CancellationToken cancellationToken) {
    await using var analyze = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    analyze.CommandText = $"ANALYZE {qualified}";
    await analyze.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// <c>VACUUM ANALYZE</c> of every work table on <paramref name="conn"/>, the one loop both coordinators run (#1351,
  /// #2140). A table <paramref name="notOwned"/> names a reason for is reported and left alone; a table the database
  /// records as vacuumed (manually or by autovacuum, by any instance) within <paramref name="skipVacuumedWithin"/> is
  /// reported as <see cref="WorkTableVacuum.RecentlyVacuumed"/> and left alone, so a hand-off shortly after a takeover
  /// does not vacuum again.
  /// </summary>
  /// <param name="conn">An open connection outside any transaction.</param>
  /// <param name="qualify">Qualifies a work table's name with the coordinator's schema.</param>
  /// <param name="skipVacuumedWithin">How recent a vacuum makes another unnecessary; zero vacuums every table.</param>
  /// <param name="notOwned">The ownership check, or null when the connection owns the tables.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>One outcome per work table.</returns>
  internal static async Task<IReadOnlyList<WorkTableVacuum>> VacuumWorkTablesAsync(
      DbConnection conn, Func<string, string> qualify, TimeSpan skipVacuumedWithin,
      Func<DbConnection, string, string, CancellationToken, Task<string?>>? notOwned, CancellationToken cancellationToken) {
    var outcomes = new List<WorkTableVacuum>(VACUUMED_WORK_TABLES.Length);
    foreach (var table in VACUUMED_WORK_TABLES) {
      var qualified = qualify(table);
      if (notOwned is not null && await notOwned(conn, qualified, table, cancellationToken).ConfigureAwait(false) is { } reason) {
        outcomes.Add(new WorkTableVacuum(table, false, reason));
        continue;
      }
      if (skipVacuumedWithin > TimeSpan.Zero
          && await _vacuumedSecondsAgoAsync(conn, qualified, qualify(VACUUM_LEDGER), table, skipVacuumedWithin, cancellationToken)
            .ConfigureAwait(false) is { } ago) {
        outcomes.Add(new WorkTableVacuum(table, false, string.Create(System.Globalization.CultureInfo.InvariantCulture,
          $"{table} was vacuumed {ago:F0} s ago, within the {skipVacuumedWithin.TotalSeconds:F0} s window")) { RecentlyVacuumed = true });
        continue;
      }
      await VacuumAnalyzeAsync(conn, qualified, cancellationToken).ConfigureAwait(false);
      await _recordVacuumAsync(conn, qualify(VACUUM_LEDGER), table, cancellationToken).ConfigureAwait(false);
      outcomes.Add(new WorkTableVacuum(table, true, null));
    }
    return outcomes;
  }

  /// <summary>The framework's own record of its work-table vacuums (#2914, migration 1007).</summary>
  internal const string VACUUM_LEDGER = "wh_work_table_vacuums";

  /// <summary>
  /// How many seconds ago the table was last vacuumed, when that is inside <paramref name="window"/>; null otherwise
  /// (never vacuumed, or longer ago). The later of the statistics view's record (manual or autovacuum) and the
  /// framework's own (#2914): crash recovery resets the statistics, and the framework's record survives it, so a
  /// restart after a crash does not vacuum every work table of every database again.
  /// </summary>
  private static async Task<double?> _vacuumedSecondsAgoAsync(
      DbConnection conn, string qualified, string ledger, string table, TimeSpan window, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = $"""
      SELECT EXTRACT(EPOCH FROM now() - v.at)::DOUBLE PRECISION
        FROM (SELECT GREATEST(
                (SELECT GREATEST(s.last_vacuum, s.last_autovacuum) FROM pg_stat_user_tables s WHERE s.relid = to_regclass(@q)::OID),
                (SELECT l.vacuumed_at FROM {ledger} l WHERE l.table_name = @table)) AS at) v
       WHERE v.at > now() - @window
      """;
    cmd.Parameters.Add(new NpgsqlParameter("q", qualified));
    cmd.Parameters.Add(new NpgsqlParameter(nameof(table), table));
    cmd.Parameters.Add(new NpgsqlParameter(nameof(window), window));
    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as double?;
  }

  /// <summary>Records that the framework vacuumed <paramref name="table"/> now (#2914).</summary>
  private static async Task _recordVacuumAsync(DbConnection conn, string ledger, string table, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = $"""
      INSERT INTO {ledger} (table_name, vacuumed_at) VALUES (@table, now())
      ON CONFLICT (table_name) DO UPDATE SET vacuumed_at = EXCLUDED.vacuumed_at
      """;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(table), table));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary><c>VACUUM ANALYZE</c> of one work table, bounded by <see cref="WORK_TABLE_VACUUM_TIMEOUT_SECONDS"/>.</summary>
  internal static async Task VacuumAnalyzeAsync(DbConnection conn, string qualified, CancellationToken cancellationToken) {
    await using var vacuum = conn.CreateWhizbangCommand();
    vacuum.CommandText = $"VACUUM ANALYZE {qualified}";
    vacuum.CommandTimeout = WORK_TABLE_VACUUM_TIMEOUT_SECONDS;
    await vacuum.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Checks the prerequisites a squeeze needs on the connection, then squeezes and analyzes the table; returns the first
  /// unmet prerequisite instead, having run nothing. <c>squeeze_table</c> waits for its background worker, so it has no timeout.
  /// </summary>
  /// <remarks>
  /// Every squeeze takes this path, so a table is never squeezed while a column default PostgreSQL never wrote into its
  /// older rows could leave blank index entries (#3442): the table is made safe first
  /// (<see cref="UnwrittenDefaultIndexes.MakeSafeAsync"/>), or left for a later cycle when the lock that takes is not free
  /// within <paramref name="lockTimeouts"/>, and its indexes are read afterwards.
  /// </remarks>
  internal static async Task<string?> SqueezeAndAnalyzeAsync(
      DbConnection conn, string prefix, string tableName, SqueezeLockTimeouts lockTimeouts,
      Func<PgSqueezePrerequisiteFacts, string, string?> prerequisitesUnmet, CancellationToken cancellationToken) {
    var qualified = prefix + tableName;
    var facts = await PgSqueezePrerequisites.ReadAsync(conn, qualified, cancellationToken).ConfigureAwait(false);
    if (prerequisitesUnmet(facts, tableName) is { } unmet) {
      return unmet;
    }
    if ((await UnwrittenDefaultIndexes.StoppedReasonAsync(conn, prefix, tableName, cancellationToken).ConfigureAwait(false)
         ?? await UnwrittenDefaultIndexes.MakeSafeAsync(conn, qualified, lockTimeouts.Guard, cancellationToken).ConfigureAwait(false)) is { } unsafeReason) {
      return unsafeReason;
    }
    var before = await _fileNodeAsync(conn, qualified, cancellationToken).ConfigureAwait(false);
    await using (var squeeze = conn.CreateWhizbangCommand()) {
      squeeze.CommandText = """
        SELECT squeeze.squeeze_table(n.nspname, c.relname, NULL, NULL, NULL)
        FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid = to_regclass(@q)
        """;
      squeeze.Parameters.Add(new NpgsqlParameter("q", qualified));
      squeeze.CommandTimeout = 0;   // the worker copies the whole table; the budget bounds how much per cycle
      try {
        await squeeze.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      } catch (PostgresException ex) when (PgSqueezePrerequisites.IsPluginRefused(ex)) {
        return PgSqueezePrerequisites.PluginNotAllowed(null);
      }
    }
    // squeeze_table returns as if it had run when another squeeze is running in the database, having only warned.
    if (await _fileNodeAsync(conn, qualified, cancellationToken).ConfigureAwait(false) == before) {
      return "pg_squeeze returned without rewriting it, as it does while another squeeze is running in this database; it is tried again on a later cycle";
    }
    await AnalyzeAsync(conn, qualified, cancellationToken).ConfigureAwait(false);
    return await UnwrittenDefaultIndexes.VerifySqueezedAsync(
      conn, prefix, tableName, lockTimeouts.Rebuild, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The number of the table's current file, which every rewrite replaces.</summary>
  private static async Task<long> _fileNodeAsync(DbConnection conn, string qualified, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = "SELECT pg_relation_filenode(to_regclass(@q))::BIGINT";
    cmd.Parameters.Add(new NpgsqlParameter("q", qualified));
    return (long)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  /// <summary>The queue-index survey (<see cref="QueueIndexSql.SURVEY"/>): one catalog read, nothing scans an index.</summary>
  internal static async Task<IReadOnlyList<QueueIndexBloat>> QueueIndexSurveyAsync(
      DbCommand cmd, string prefix, CancellationToken cancellationToken) {
    cmd.CommandText = QueueIndexSql.SURVEY;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(prefix), prefix));
    cmd.Parameters.Add(new NpgsqlParameter("tables", QueueIndexSql.TABLES));
    var results = new List<QueueIndexBloat>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      results.Add(new QueueIndexBloat(
          reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3)) {
        Valid = reader.GetBoolean(4),
        BuildInProgress = reader.GetBoolean(5),
        Method = BloatMeasurementMethod.Estimate,
      });
    }
    return results;
  }

  /// <summary>The queue table <paramref name="indexName"/> indexes and whether it is valid; a null table when it is not one.</summary>
  internal static async Task<(string? Table, bool Valid)> QueueIndexLookupAsync(
      DbConnection conn, string prefix, string indexName, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = QueueIndexSql.LOOKUP;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(prefix), prefix));
    cmd.Parameters.Add(new NpgsqlParameter("tables", QueueIndexSql.TABLES));
    cmd.Parameters.Add(new NpgsqlParameter("index", indexName));
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
      ? (reader.GetString(0), reader.GetBoolean(1))
      : (null, false);
  }

  /// <summary>Why the index may not be touched, or null when it may: it must be on a queue table and of the validity wanted.</summary>
  internal static string? QueueIndexRefusal(string? table, bool valid, bool wantValid) => (table, valid, wantValid) switch {
    (null, _, _) => "it is not an index on a queue table",
    _ when valid == wantValid => null,
    (_, _, true) => "it is invalid; it is dropped, not rebuilt",
    _ => "it is valid; only an invalid leftover is dropped",
  };

  /// <summary>
  /// <c>DROP INDEX CONCURRENTLY</c> of an index the catalog confirmed. It waits for the transactions using the table to
  /// finish, as a concurrent drop must, for at most <paramref name="lockTimeout"/> per lock (#2611): past it the drop throws
  /// (<c>55P03</c>) and the leftover stays for a later cycle. The command itself has no timeout.
  /// </summary>
  internal static async Task<bool> DropIndexConcurrentlyAsync(
      DbConnection conn, string qualified, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    var before = await _boundLockWaitsAsync(conn, lockTimeout, cancellationToken).ConfigureAwait(false);
    try {
      await using var drop = conn.CreateWhizbangCommand();
      drop.CommandText = $"DROP INDEX CONCURRENTLY IF EXISTS {qualified}";
      drop.CommandTimeout = 0;
      await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      return true;
    } finally {
      await _restoreLockTimeoutAsync(conn, before).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// <c>REINDEX INDEX CONCURRENTLY</c> of an index the catalog confirmed, then its size. It builds a copy while the table
  /// stays readable and writable, so the command has no timeout, but each lock it waits for, the waits for every
  /// transaction older than it included, is bounded by <paramref name="lockTimeout"/> (#2611). Past the bound it gives up
  /// and names the sessions it was waiting on (<see cref="QueueIndexBlockersAsync"/>); the invalid copy it leaves is the
  /// caller's to drop.
  /// </summary>
  internal static async Task<QueueIndexRebuild> ReindexConcurrentlyAsync(
      DbConnection conn, string qualified, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    DateTime started;
    await using (var now = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand())) {
      now.CommandText = "SELECT clock_timestamp()";
      started = (DateTime)(await now.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }
    var before = await _boundLockWaitsAsync(conn, lockTimeout, cancellationToken).ConfigureAwait(false);
    try {
      await using var reindex = conn.CreateWhizbangCommand();
      reindex.CommandText = $"REINDEX INDEX CONCURRENTLY {qualified}";
      reindex.CommandTimeout = 0;
      await reindex.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) {
      return await QueueIndexBlockersAsync(conn, qualified, started, cancellationToken).ConfigureAwait(false);
    } finally {
      await _restoreLockTimeoutAsync(conn, before).ConfigureAwait(false);
    }
    await using var size = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    size.CommandText = "SELECT pg_relation_size(to_regclass(@q))";
    size.Parameters.Add(new NpgsqlParameter("q", qualified));
    return new QueueIndexRebuild((long)(await size.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!);
  }

  /// <summary>
  /// The given-up outcome of a rebuild that started at <paramref name="started"/>: the sessions it was waiting on, oldest
  /// transaction first, and how many sessions in the database this role may not read.
  /// </summary>
  /// <remarks>
  /// <c>pg_blocking_pids</c> answers only while the wait is in progress, and the wait ends with the lock timeout's error,
  /// so the sessions are found by the rule PostgreSQL waited by: a concurrent rebuild waits for every session of the
  /// database whose transaction is older than it and still holds a snapshot or a transaction id, and for every session
  /// holding a lock on the table. Their transaction's age is readable only to the same role or one granted
  /// <c>pg_read_all_stats</c>; a session this role may not read is counted in <see cref="QueueIndexRebuild.HiddenSessions"/>.
  /// </remarks>
  internal static async Task<QueueIndexRebuild> QueueIndexBlockersAsync(
      DbConnection conn, string qualified, DateTime started, CancellationToken cancellationToken) {
    await using var cmd = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    cmd.CommandText = QueueIndexSql.BLOCKERS;
    cmd.Parameters.Add(new NpgsqlParameter("q", qualified));
    cmd.Parameters.Add(new NpgsqlParameter(nameof(started), started));
    var blockers = new List<QueueIndexBlocker>();
    var hidden = 0;
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      if (reader.IsDBNull(0)) {
        hidden = reader.GetInt32(2);
        continue;
      }
      blockers.Add(new QueueIndexBlocker(
        reader.GetInt32(0), reader.IsDBNull(1) ? null : TimeSpan.FromSeconds(reader.GetDouble(1))));
    }
    return new QueueIndexRebuild(null) { GaveUp = true, Blockers = blockers, HiddenSessions = hidden };
  }

  /// <summary>Sets the session's <c>lock_timeout</c> to <paramref name="lockTimeout"/> and returns the value it replaced.</summary>
  private static async Task<string> _boundLockWaitsAsync(DbConnection conn, TimeSpan lockTimeout, CancellationToken cancellationToken) {
    await using var set = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    set.CommandText = "SELECT current_setting('lock_timeout'), set_config('lock_timeout', @v, false)";
    set.Parameters.Add(new NpgsqlParameter("v",
      Math.Max(1L, (long)Math.Ceiling(lockTimeout.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture) + "ms"));
    await using var reader = await set.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return reader.GetString(0);
  }

  /// <summary>Puts the session's <c>lock_timeout</c> back, even when the caller is being canceled.</summary>
  private static async Task _restoreLockTimeoutAsync(DbConnection conn, string before) {
    await using var restore = CoordinatorCommandTimeout.Apply(conn.CreateWhizbangCommand());
    restore.CommandText = "SELECT set_config('lock_timeout', @v, false)";
    restore.Parameters.Add(new NpgsqlParameter("v", before));
    await restore.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
  }

  /// <summary>Bounds the session's lock waits to <paramref name="lockTimeout"/> until the result is disposed.</summary>
  /// <param name="conn">An open connection.</param>
  /// <param name="lockTimeout">The longest to wait for any one lock.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What puts the session's own <c>lock_timeout</c> back.</returns>
  internal static async Task<IAsyncDisposable> WithBoundLockWaitsAsync(
      DbConnection conn, TimeSpan lockTimeout, CancellationToken cancellationToken) =>
    new BoundLockWaits(conn, await _boundLockWaitsAsync(conn, lockTimeout, cancellationToken).ConfigureAwait(false));

  private sealed class BoundLockWaits(DbConnection conn, string before) : IAsyncDisposable {
    public ValueTask DisposeAsync() => new(_restoreLockTimeoutAsync(conn, before));
  }

  private static async Task _tableFunctionAsync(DbCommand cmd, string function, string tableName, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {function}(@t)";
    cmd.Parameters.Add(new NpgsqlParameter("t", tableName));
    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }
}
