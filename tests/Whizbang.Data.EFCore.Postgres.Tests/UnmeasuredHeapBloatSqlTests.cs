// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3363, against real Postgres: a heap whose column statistics are missing is not measured. VACUUM sets a table's row
/// count and ANALYZE its column widths, so between the two a table has rows and no expected row width. The estimate took
/// 28 bytes for that row, the tuple overhead alone, and read a healthy table as several times bloated, so it was
/// rewritten for nothing. Such a heap is now measured once its statistics exist, as a TOAST relation with an unknown
/// chunk count is.
/// </summary>
/// <remarks>
/// Autovacuum is off on every table here, so the state is made by the test's own VACUUM and stays until its ANALYZE.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1820_AHeapWithoutColumnStatisticsIsNotMeasured.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Observability/PostgresTableStatisticsProvider.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
[Category("Shard5")]
public class UnmeasuredHeapBloatSqlTests : EFCoreTestBase {
  /// <summary>Waits for deleted rows to become removable, so it needs a cleanup horizon no other test holds (#3257).</summary>
  protected internal override bool UsesTheCleanupHorizonServer => true;

  private const string PROBE = "wh_unanalyzed_probe";
  private const double THRESHOLD = 3.0;

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) =>
    new(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task _executeAsync(string sql, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>One value, or null for a SQL NULL.</summary>
  private async Task<object?> _valueAsync(string sql, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    var value = await cmd.ExecuteScalarAsync(cancellationToken);
    return value is DBNull ? null : value;
  }

  private Task<object?> _estimateAsync(CancellationToken cancellationToken) =>
    _valueAsync($"SELECT wh_estimate_table_bloat('{PROBE}')", cancellationToken);

  private async Task<TableRewriteCandidate?> _offeredAsync(CancellationToken cancellationToken) {
    await using var ctx = CreateDbContext();
    return (await _coordinator(ctx).GetTablesNeedingRewriteAsync(cancellationToken))
      .Where(c => c.TableName == PROBE).Cast<TableRewriteCandidate?>().SingleOrDefault();
  }

  /// <summary>VACUUM without ANALYZE, then checks the state under test: a row count and no column statistics.</summary>
  private async Task _vacuumWithoutAnalyzeAsync(CancellationToken cancellationToken) {
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync(cancellationToken);
      await TableBloat.WaitUntilTheDeletedRowsAreRemovableAsync(conn, cancellationToken);
    }
    await _executeAsync($"VACUUM {PROBE}", cancellationToken);
    await Assert.That((float)(await _valueAsync($"SELECT reltuples FROM pg_class WHERE oid = '{PROBE}'::regclass", cancellationToken))!)
      .IsGreaterThan(1000f).Because("VACUUM counted the rows, so the table reaches the rewrite scan");
    await Assert.That(await _valueAsync($"SELECT count(*) FROM pg_stats WHERE tablename = '{PROBE}'", cancellationToken)).IsEqualTo(0L)
      .Because("only ANALYZE writes column statistics, and nothing has run it");
  }

  /// <summary>10,000 rows of about 130 bytes, of which <paramref name="kept"/> in ten are kept, vacuumed and not analyzed.</summary>
  private async Task _createAsync(int kept, CancellationToken cancellationToken) {
    await _executeAsync($"""
      CREATE TABLE {PROBE} (id INT PRIMARY KEY, payload TEXT NOT NULL);
      ALTER TABLE {PROBE} SET (autovacuum_enabled = false);
      INSERT INTO {PROBE} SELECT g, repeat('p', 100) FROM generate_series(1, 20000) g;
      DELETE FROM {PROBE} WHERE id % 10 >= {kept};
      """, cancellationToken);
    await _vacuumWithoutAnalyzeAsync(cancellationToken);
  }

  /// <summary>2,000 rows whose out-of-line values were mostly replaced, so the TOAST relation is mostly dead; not analyzed.</summary>
  private async Task _createWithADeadToastAsync(CancellationToken cancellationToken) {
    await _executeAsync($"""
      CREATE TABLE {PROBE} (id INT PRIMARY KEY, body TEXT);
      ALTER TABLE {PROBE} ALTER COLUMN body SET STORAGE EXTERNAL;
      ALTER TABLE {PROBE} SET (autovacuum_enabled = false, toast.autovacuum_enabled = false);
      INSERT INTO {PROBE} SELECT g, repeat('x', 4000) FROM generate_series(1, 2000) g;
      UPDATE {PROBE} SET body = 'short' WHERE id % 10 <> 0;
      """, cancellationToken);
    await _vacuumWithoutAnalyzeAsync(cancellationToken);
  }

  [Test]
  [Timeout(120000)]
  public async Task AHealthyTable_WithARowCountAndNoColumnStatistics_IsNotOffered_AndIsMeasuredOnceAnalyzedAsync(CancellationToken cancellationToken) {
    await _createAsync(kept: 10, cancellationToken);

    await Assert.That(await _estimateAsync(cancellationToken)).IsNull()
      .Because("with no column widths there is no expected row size to compare the heap with");
    await Assert.That(await _offeredAsync(cancellationToken)).IsNull()
      .Because("the table holds no dead row, so a rewrite would return nothing");

    await _executeAsync($"ANALYZE {PROBE}", cancellationToken);

    await Assert.That((decimal)(await _estimateAsync(cancellationToken))!).IsBetween(0.5m, 1.5m)
      .Because("the statistics exist now, and the heap is about the size its rows need");
  }

  [Test]
  [Timeout(120000)]
  public async Task ARequestedTable_WhoseHeapIsUnmeasured_IsDeferred_AndOfferedOnceAnalyzedAsync(CancellationToken cancellationToken) {
    await _createAsync(kept: 1, cancellationToken);
    await using (var ctx = CreateDbContext()) {
      await _coordinator(ctx).RequestTableRewriteAsync(PROBE, cancellationToken);
    }
    var queued = await _valueAsync("SELECT requested FROM wh_table_rewrite_queue_status()", cancellationToken);

    await Assert.That(await _offeredAsync(cancellationToken)).IsNull().Because("nothing says yet how bloated it is");
    await Assert.That((string)(await _valueAsync("SELECT setting_value FROM wh_settings WHERE setting_key = 'pending_table_rewrites'", cancellationToken))!)
      .Contains(PROBE).Because("a table that cannot be measured keeps its request");

    await _executeAsync($"ANALYZE {PROBE}", cancellationToken);
    var offered = await _offeredAsync(cancellationToken);

    await Assert.That(offered.HasValue).IsTrue().Because("the request was deferred, not lost");
    await Assert.That(offered!.Value.Requested).IsTrue();
    await Assert.That(offered.Value.BloatRatio).IsGreaterThanOrEqualTo(THRESHOLD);
    await Assert.That(await _valueAsync("SELECT requested FROM wh_table_rewrite_queue_status()", cancellationToken)).IsEqualTo(queued)
      .Because("the queue is as long before the table is measured as after");
  }

  [Test]
  [Timeout(120000)]
  public async Task AMostlyDeadToast_StillOffersTheTable_WhenOnlyItsHeapIsUnmeasuredAsync(CancellationToken cancellationToken) {
    await _createWithADeadToastAsync(cancellationToken);
    var toast = await _valueAsync($"""
      SELECT round(wh_toast_bloat_ratio(pg_relation_size(t.oid)::NUMERIC, t.reltuples::NUMERIC), 2)
      FROM pg_class c JOIN pg_class t ON t.oid = c.reltoastrelid WHERE c.oid = '{PROBE}'::regclass
      """, cancellationToken);

    var offered = await _offeredAsync(cancellationToken);

    await Assert.That(await _estimateAsync(cancellationToken)).IsEqualTo(toast)
      .Because("the TOAST relation is measured from its own chunk count, which VACUUM took");
    await Assert.That(offered.HasValue).IsTrue();
    await Assert.That(offered!.Value.BloatRatio).IsGreaterThanOrEqualTo(THRESHOLD);
  }

  [Test]
  [Timeout(120000)]
  public async Task AnUnmeasuredTable_IsNotCountedAsHeldBackByItsFloorAsync(CancellationToken cancellationToken) {
    await _createAsync(kept: 1, cancellationToken);
    await _executeAsync($"""
      INSERT INTO wh_table_rewrite_history (table_name, strategy, reason, bloat_before, bloat_after)
      VALUES ('{PROBE}', 'PgSqueeze', 'Bloat', 999.99, 999.99)
      """, cancellationToken);

    await Assert.That(await _valueAsync("SELECT held_back FROM wh_table_rewrite_queue_status()", cancellationToken)).IsEqualTo(0)
      .Because("a table with no ratio is not at or above the line, so its floor is not what holds it back");

    await _executeAsync($"ANALYZE {PROBE}", cancellationToken);

    await Assert.That(await _valueAsync("SELECT held_back FROM wh_table_rewrite_queue_status()", cancellationToken)).IsEqualTo(1)
      .Because("measured, it is past the line and under its floor");
  }

  [Test]
  [Timeout(120000)]
  public async Task AFillFactorRewrite_IsStillOwed_ToAnUnmeasuredTable_OrderedLastAsync(CancellationToken cancellationToken) {
    await _createAsync(kept: 10, cancellationToken);
    await _executeAsync($"SELECT wh_request_fillfactor_rewrite('{PROBE}', 100, 90)", cancellationToken);

    var offered = await _offeredAsync(cancellationToken);

    await Assert.That(offered.HasValue).IsTrue().Because("a lowered fillfactor is owed one rewrite whatever the bloat");
    await Assert.That(offered!.Value.Reason).IsEqualTo(TableRewriteReason.FillFactorDecrease);
    await Assert.That(offered.Value.BloatRatio).IsEqualTo(0.0).Because("an unmeasured table has no bloat to be ordered by");
  }

  [Test]
  [Timeout(120000)]
  public async Task TheApproximateMeasurement_HasNoAnswerForAnUnmeasuredHeap_AndOneOnceAnalyzedAsync(CancellationToken cancellationToken) {
    await _executeAsync("CREATE EXTENSION IF NOT EXISTS pgstattuple", cancellationToken);
    await _createAsync(kept: 10, cancellationToken);
    await _executeAsync($"ALTER TABLE {PROBE} ALTER COLUMN payload SET STORAGE MAIN", cancellationToken);
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    var before = await coordinator.MeasureTableBloatAsync(PROBE, BloatMeasurementMethod.Approx, cancellationToken);
    await _executeAsync($"ANALYZE {PROBE}", cancellationToken);
    var after = await coordinator.MeasureTableBloatAsync(PROBE, BloatMeasurementMethod.Approx, cancellationToken);

    await Assert.That(before ?? 0.0).IsLessThan(0.5)
      .Because("pgstattuple counts the rows but not the width they should have, so only the empty TOAST relation is measured");
    await Assert.That(after!.Value).IsBetween(0.5, 1.5);
  }

  [Test]
  [Timeout(120000)]
  public async Task TheGauges_ReportNoHeapRatio_ForAnUnmeasuredHeap_AndStillReportItsToastAsync(CancellationToken cancellationToken) {
    await _createWithADeadToastAsync(cancellationToken);
    await _executeAsync("SELECT pg_stat_force_next_flush()", cancellationToken);
    await using var source = NpgsqlDataSource.Create(ConnectionString);
    var provider = new PostgresTableStatisticsProvider(source);

    var before = (await provider.GetTableStorageAsync(cancellationToken))[PROBE];
    var ratios = await provider.GetTableBloatRatiosAsync(cancellationToken);
    await _executeAsync($"ANALYZE {PROBE}", cancellationToken);
    var after = (await provider.GetTableStorageAsync(cancellationToken))[PROBE];

    await Assert.That(before.BloatRatio).IsNull().Because("the gauge and the rewrite scan read one rule");
    await Assert.That(before.ReclaimableHeapBytes).IsNull()
      .Because("what a rewrite would free is unknown too, and zero would say there is nothing");
    await Assert.That(ratios.ContainsKey(PROBE)).IsFalse();
    await Assert.That(before.ToastBloatRatio!.Value).IsGreaterThanOrEqualTo(THRESHOLD);
    await Assert.That(before.ReclaimableToastBytes!.Value).IsGreaterThan(0L);
    await Assert.That(after.BloatRatio.HasValue).IsTrue();
    await Assert.That(after.ReclaimableHeapBytes.HasValue).IsTrue();
  }

  /// <summary>
  /// <c>pg_stats</c> shows a role only the columns it may read, so a role without SELECT on a table has no statistics for
  /// it however often it is analyzed. The application role reads every framework table, so its own scan measures them.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ARoleThatMayReadTheTable_MeasuresIt_AndOneThatMayNot_DoesNotAsync(CancellationToken cancellationToken) {
    await _createAsync(kept: 10, cancellationToken);
    await _executeAsync($"ANALYZE {PROBE}", cancellationToken);
    var role = $"wh_probe_{Guid.NewGuid():N}"[..30];
    await _executeAsync($"CREATE ROLE {role}", cancellationToken);
    try {
      var hidden = await _valueAsync($"SET ROLE {role}; SELECT wh_expected_row_bytes('{PROBE}')", cancellationToken);
      await _executeAsync($"GRANT SELECT ON {PROBE} TO {role}", cancellationToken);
      var shown = await _valueAsync($"SET ROLE {role}; SELECT wh_expected_row_bytes('{PROBE}')", cancellationToken);

      await Assert.That(hidden).IsNull().Because("hidden statistics are no measure, where they used to read as a 28-byte row");
      await Assert.That((decimal)shown!).IsGreaterThan(100m).Because("SELECT on the table is all the measure needs");
    } finally {
      await _executeAsync($"DROP OWNED BY {role}; DROP ROLE {role}", CancellationToken.None);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task TheReverse_RestoresTheEarlierEstimateAsync(CancellationToken cancellationToken) {
    await _createAsync(kept: 10, cancellationToken);
    var down = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres.MigrationReversals.1820_AHeapWithoutColumnStatisticsIsNotMeasured.down.sql")
      ?? throw new InvalidOperationException("1820 ships its reverse");
    using var reader = new StreamReader(down);
    await _executeAsync(Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync(cancellationToken)).Replace("__SCHEMA__", "public", StringComparison.Ordinal)), cancellationToken);

    await Assert.That(await _valueAsync($"SELECT wh_expected_row_bytes('{PROBE}')", cancellationToken)).IsEqualTo(28m)
      .Because("430's definition counts the tuple overhead alone when no column has statistics");
    await Assert.That((decimal)(await _estimateAsync(cancellationToken))!).IsGreaterThanOrEqualTo((decimal)THRESHOLD);
  }
}
