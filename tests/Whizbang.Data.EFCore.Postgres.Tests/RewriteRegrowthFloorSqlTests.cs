// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Capabilities;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2319, against real Postgres: the post-rewrite floor. The estimate cannot see page headers, alignment or the
/// fillfactor reserve, so a freshly rewritten table can read 1.5x to 2x and stay there; with a threshold below that it
/// was offered again every cycle for nothing. A table whose latest rewrite left it at <c>bloat_after</c> F is offered
/// only once its estimate reaches F times <c>table_rewrite_regrowth_factor</c> (default 1.5), or the threshold if that
/// is higher. The ratios are set relative to the table's own estimate, so the test does not depend on how a page packs.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/430_BloatIsMeasuredWithItsToast.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OnlineTableRewriteStep.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#post-rewrite-floor</docs>
[Category("Shard5")]
public class RewriteRegrowthFloorSqlTests : EFCoreTestBase {
  /// <summary>Waits for deleted rows to become removable, so it needs a cleanup horizon no other test holds (#3257).</summary>
  protected internal override bool UsesTheCleanupHorizonServer => true;

  private const string SETTINGS = "wh_settings";

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) =>
    new(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task _executeAsync(string sql, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private async Task<T> _scalarAsync<T>(string sql, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (T)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  private static string _sql(decimal value) => value.ToString(CultureInfo.InvariantCulture);

  /// <summary>Bloats <c>wh_settings</c>, puts the threshold just under its estimate, and returns the estimate.</summary>
  private async Task<decimal> _bloatedUnderALowThresholdAsync(CancellationToken cancellationToken) {
    await TableBloat.ManufactureAsync(ConnectionString, cancellationToken);
    var estimate = await _scalarAsync<decimal>($"SELECT wh_estimate_table_bloat('{SETTINGS}')", cancellationToken);
    await _executeAsync(
      $"UPDATE wh_settings SET setting_value = '{_sql(estimate - 0.1m)}' WHERE setting_key = 'table_rewrite_bloat_threshold'",
      cancellationToken);
    return estimate;
  }

  /// <summary>Records a completed rewrite of <c>wh_settings</c> that left it at <paramref name="bloatAfter"/>.</summary>
  private Task _rewrittenToAsync(decimal bloatAfter, CancellationToken cancellationToken) =>
    _executeAsync($"""
      INSERT INTO wh_table_rewrite_history (table_name, strategy, reason, bloat_before, bloat_after)
      VALUES ('{SETTINGS}', 'PgSqueeze', 'Bloat', 9.99, {_sql(Math.Round(bloatAfter, 2))})
      """, cancellationToken);

  private async Task<bool> _offeredAsync(CancellationToken cancellationToken) {
    await using var ctx = CreateDbContext();
    return (await _coordinator(ctx).GetTablesNeedingRewriteAsync(cancellationToken)).Any(c => c.TableName == SETTINGS);
  }

  [Test]
  [Timeout(120000)]
  public async Task ARewrittenTable_BelowItsRegrowthFloor_IsHeldBackAsync(CancellationToken cancellationToken) {
    // The spec's case scaled to the table: rewritten to 1.8 and now at 2.1, which is under 1.8 * 1.5 = 2.7.
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.1m, cancellationToken);

    await Assert.That(await _offeredAsync(cancellationToken)).IsFalse()
      .Because("its last rewrite left it near where it reads now, so another rewrite would return nothing");
  }

  [Test]
  [Timeout(120000)]
  public async Task ARewrittenTable_ThatRegrewPastItsFloor_IsOfferedAsync(CancellationToken cancellationToken) {
    // Rewritten to 1.8 and now at 2.8, past 1.8 * 1.5 = 2.7: real regrowth is still caught.
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.8m, cancellationToken);

    await Assert.That(await _offeredAsync(cancellationToken)).IsTrue();
  }

  /// <summary>
  /// #3368: a table whose file cannot shrink (a small table's new file is extended in blocks of pages) measures the same
  /// after every rewrite. It is rewritten once: the ratio that rewrite reached is its floor, so detection does not queue
  /// it on the next cycle, and once it has really regrown it is queued and rewritten again.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ARewriteWithoutGain_RunsOnce_AndAgainOnlyOnceTheTableRegrowsAsync(CancellationToken cancellationToken) {
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    var rewriter = new NoGainRewriter((double)estimate);

    await _maintenanceCycleAsync(rewriter, cancellationToken);
    await _maintenanceCycleAsync(rewriter, cancellationToken);

    await Assert.That(rewriter.Rewritten).IsEquivalentTo([SETTINGS])
      .Because("the first cycle's rewrite brought no gain, so the second would copy the table for nothing");
    await Assert.That(await _offeredAsync(cancellationToken)).IsFalse();

    // Real regrowth: rows added and deleted again, which leave their pages behind under the same live rows.
    await _executeAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type)
      SELECT 'regrown_' || g, repeat('x', 200), 'string' FROM generate_series(1, 40000) g;
      DELETE FROM wh_settings WHERE setting_key LIKE 'regrown\_%';
      ANALYZE wh_settings;
      """, cancellationToken);
    await _maintenanceCycleAsync(rewriter, cancellationToken);

    await Assert.That(rewriter.Rewritten).IsEquivalentTo([SETTINGS, SETTINGS])
      .Because("the table grew past the floor its last rewrite set, so it is owed a rewrite again");
  }

  /// <summary>#3368's other half: a rewrite that did not run keeps its request, so every cycle retries it.</summary>
  [Test]
  [Timeout(120000)]
  public async Task ARewriteThatDidNotRun_IsRetriedOnTheNextCycleAsync(CancellationToken cancellationToken) {
    await _bloatedUnderALowThresholdAsync(cancellationToken);
    var rewriter = new NoGainRewriter(null);

    await _maintenanceCycleAsync(rewriter, cancellationToken);
    await _maintenanceCycleAsync(rewriter, cancellationToken);

    await Assert.That(rewriter.Rewritten).IsEquivalentTo([SETTINGS, SETTINGS]);
  }

  /// <summary>
  /// #3368, the boot-time <c>VACUUM FULL</c>: it copies every dead row a transaction still open might see, so a truly
  /// bloated table comes out as large as it went in. That rewrite keeps the request and sets no floor, and the next boot,
  /// once the older transaction ended, reclaims the space.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ABlockingRewrite_HeldByAnOlderTransaction_KeepsItsRequest_AndTheNextBootFinishesItAsync(CancellationToken cancellationToken) {
    await using var older = await _olderTransactionAsync(cancellationToken);
    await TableBloat.ManufactureAsync(ConnectionString, cancellationToken);
    await _executeAsync("SELECT wh_request_table_rewrite('wh_settings')", cancellationToken);

    var held = await _bootAsync(3.0, cancellationToken);

    await Assert.That(held).IsEqualTo("rewrote 0 table(s); 1 left queued for the next boot");
    await Assert.That(await _historyAsync(SETTINGS, cancellationToken)).IsEqualTo(0L)
      .Because("a recorded ratio would be a floor, and hold back a table whose space was never reclaimed");
    await Assert.That(await _offeredAsync(cancellationToken)).IsTrue();

    // The older transaction's end is the signal: once the server confirms the rollback, its snapshot is gone.
    await using (var rollback = new NpgsqlCommand("ROLLBACK", older)) {
      await rollback.ExecuteNonQueryAsync(cancellationToken);
    }
    var finished = await _bootAsync(3.0, cancellationToken);

    await Assert.That(finished).IsEqualTo("rewrote 1 table(s)");
    await Assert.That(await _historyAsync(SETTINGS, cancellationToken)).IsEqualTo(1L);
    await Assert.That(await _offeredAsync(cancellationToken)).IsFalse();
  }

  /// <summary>
  /// #3368: an open transaction alone does not keep a request. A table with no dead rows that measures over the line (its
  /// fillfactor leaves half of each page free) is rewritten once, brings no gain, and is not rewritten by the next boot.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ABlockingRewrite_WithNoDeadRowsToKeep_EndsItsRequest_ThoughAnOlderTransactionIsOpenAsync(CancellationToken cancellationToken) {
    const string table = "wh_half_full_pages";
    await _executeAsync($"""
      CREATE TABLE {table} (id int PRIMARY KEY, pad text NOT NULL) WITH (fillfactor = 50, autovacuum_enabled = false);
      INSERT INTO {table} SELECT g, repeat('x', 100) FROM generate_series(1, 3000) g;
      ANALYZE {table};
      SELECT wh_request_table_rewrite('{table}');
      """, cancellationToken);
    await using var older = await _olderTransactionAsync(cancellationToken);

    var first = await _bootAsync(1.5, cancellationToken);
    var second = await _bootAsync(1.5, cancellationToken);

    await Assert.That(first).IsEqualTo("rewrote 0 table(s); 1 brought no gain, not rewritten again until regrown");
    await Assert.That(second).IsEqualTo("no rewrites owed");
    await Assert.That(await _historyAsync(table, cancellationToken)).IsEqualTo(1L);
  }

  /// <summary>A connection holding a transaction whose snapshot is older than everything done after this returns.</summary>
  private async Task<NpgsqlConnection> _olderTransactionAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var begin = new NpgsqlCommand("BEGIN ISOLATION LEVEL REPEATABLE READ; SELECT 1", connection);
    await begin.ExecuteNonQueryAsync(cancellationToken);
    return connection;
  }

  /// <summary>One boot's <c>Rewrite</c> step with the real <c>VACUUM FULL</c>, over the real coordinator; returns its report.</summary>
  private async Task<string?> _bootAsync(double threshold, CancellationToken cancellationToken) {
    await using var ctx = CreateDbContext();
    await using var services = new ServiceCollection().AddSingleton<IWorkCoordinator>(_coordinator(ctx)).BuildServiceProvider();
    var options = Options.Create(new MaintenanceWorkerOptions {
      TableRewriteStrategy = TableRewriteStrategy.VacuumFull,
      AllowTableRewrite = true,
      TableRewriteBloatThreshold = threshold,
    });
    var step = new TableRewriteStartupStep(services.GetRequiredService<IServiceScopeFactory>(),
      [new VacuumFullTableRewriter(options)], options, null, NullLogger<TableRewriteStartupStep>.Instance);
    return (await step.ExecuteAsync(cancellationToken)).Reason;
  }

  private Task<long> _historyAsync(string table, CancellationToken cancellationToken) =>
    _scalarAsync<long>($"SELECT count(*) FROM wh_table_rewrite_history WHERE table_name = '{table}'", cancellationToken);

  /// <summary>
  /// One maintenance cycle over the real queue: detection records each offered table that is not queued yet, as
  /// <c>table_rewrite_detection</c> does, then the online step rewrites the queue through <paramref name="rewriter"/>.
  /// </summary>
  private async Task _maintenanceCycleAsync(NoGainRewriter rewriter, CancellationToken cancellationToken) {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    foreach (var candidate in await coordinator.GetTablesNeedingRewriteAsync(cancellationToken)) {
      if (!candidate.Requested) {
        await coordinator.RequestTableRewriteAsync(candidate.TableName, cancellationToken);
      }
    }
    var capabilities = new CapabilityRegistry([new ReadySqueeze()], NullLogger<CapabilityRegistry>.Instance);
    await capabilities.RefreshAsync(cancellationToken);
    var step = new OnlineTableRewriteStep([rewriter],
      Options.Create(new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.PgSqueeze }),
      capabilities, NullLogger<OnlineTableRewriteStep>.Instance);
    await using var services = new ServiceCollection().AddSingleton<IWorkCoordinator>(coordinator).BuildServiceProvider();
    await step.RunAsync(services, cancellationToken);
  }

  /// <summary>Stands in for pg_squeeze, which the test image lacks: leaves <c>wh_settings</c> as it was and answers one ratio, or none.</summary>
  private sealed class NoGainRewriter(double? ratio) : ITableRewriter {
    public List<string> Rewritten { get; } = [];
    public string Strategy => TableRewriteStrategies.PG_SQUEEZE;
    public bool CanRun => true;
    public string CannotRunReason => string.Empty;

    public Task<double?> RewriteAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken) {
      if (tableName == SETTINGS) {
        Rewritten.Add(tableName);
      }
      return Task.FromResult(ratio);
    }
  }

  /// <summary>pg_squeeze, probed Ready.</summary>
  private sealed class ReadySqueeze : ICapabilityProvider {
    public string Name => RequiresPostgresExtensionAttribute.PROVIDER;
    public IReadOnlyList<CapabilityDescriptor> Descriptors { get; } = [
      new(new CapabilityId(RequiresPostgresExtensionAttribute.PROVIDER, "pg_squeeze"), "online rewrite", ["Online table rewrite"], true, [],
        new Dictionary<CapabilityState, string>()),
    ];
    public IReadOnlyList<string> Scopes { get; } = ["db"];

    public Task<IReadOnlyList<CapabilityStatus>> ProbeAsync(string scope, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<CapabilityStatus>>([.. Descriptors.Select(d => new CapabilityStatus(d, scope, CapabilityState.Ready, "1.0", null, null))]);
  }

  [Test]
  [Timeout(120000)]
  public async Task OnlyTheLatestRewrite_SetsTheFloorAsync(CancellationToken cancellationToken) {
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.1m, cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.8m, cancellationToken);

    await Assert.That(await _offeredAsync(cancellationToken)).IsTrue()
      .Because("the newest history row is where the table was left last");
  }

  [Test]
  [Timeout(120000)]
  public async Task TheFactor_IsReadFromItsSettingAsync(CancellationToken cancellationToken) {
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.1m, cancellationToken);
    await _executeAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('table_rewrite_regrowth_factor', '1.1', 'string')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, cancellationToken);

    await Assert.That(await _offeredAsync(cancellationToken)).IsTrue()
      .Because("at a factor of 1.1 the floor is 1.98 on the spec's scale, and the table reads 2.1");
  }

  [Test]
  [Timeout(120000)]
  public async Task ATableWithoutHistory_IsOfferedAtTheThresholdAsync(CancellationToken cancellationToken) {
    await _bloatedUnderALowThresholdAsync(cancellationToken);

    await Assert.That(await _offeredAsync(cancellationToken)).IsTrue()
      .Because("no rewrite has set a floor, so the threshold alone decides, as before");
  }

  [Test]
  [Timeout(120000)]
  public async Task AFillFactorDecrease_IsNotHeldBackByTheFloorAsync(CancellationToken cancellationToken) {
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 10m, cancellationToken);
    await _executeAsync($"SELECT wh_request_fillfactor_rewrite('{SETTINGS}', 100, 90)", cancellationToken);
    await using var ctx = CreateDbContext();

    var candidate = (await _coordinator(ctx).GetTablesNeedingRewriteAsync(cancellationToken)).Where(c => c.TableName == SETTINGS).Cast<Whizbang.Core.Messaging.TableRewriteCandidate?>().SingleOrDefault();

    await Assert.That(candidate.HasValue).IsTrue()
      .Because("a lowered fillfactor is owed one rewrite whatever the table's bloat");
    await Assert.That(candidate!.Value.Reason).IsEqualTo(TableRewriteReason.FillFactorDecrease);
  }

  [Test]
  [Timeout(120000)]
  public async Task TheQueueStatus_CountsTheQueue_AndTheTablesTheFloorHeldBackAsync(CancellationToken cancellationToken) {
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.1m, cancellationToken);
    await _executeAsync("SELECT wh_request_table_rewrite('wh_settings'), wh_request_table_rewrite('wh_outbox')", cancellationToken);

    var status = await _scalarAsync<string>(
      "SELECT requested || '/' || threshold || '/' || held_back FROM wh_table_rewrite_queue_status()", cancellationToken);

    await Assert.That(status).IsEqualTo($"{2 + await _alreadyQueuedAsync(cancellationToken)}/{_sql(estimate - 0.1m)}/1")
      .Because("the queue's length, the line, and the one table at or above it that its floor held back");
  }

  [Test]
  [Timeout(120000)]
  public async Task TheCoordinator_ReadsTheQueueStatusAsync(CancellationToken cancellationToken) {
    var estimate = await _bloatedUnderALowThresholdAsync(cancellationToken);
    await _rewrittenToAsync(estimate * 1.8m / 2.1m, cancellationToken);
    await _executeAsync("SELECT wh_request_table_rewrite('wh_settings')", cancellationToken);
    await using var ctx = CreateDbContext();

    var status = await _coordinator(ctx).GetTableRewriteQueueStatusAsync(cancellationToken);

    await Assert.That(status).IsEqualTo(new TableRewriteQueueStatus(
      1 + await _alreadyQueuedAsync(cancellationToken), (double)(estimate - 0.1m), 1));
  }

  [Test]
  [Timeout(120000)]
  public async Task TheCoordinator_ReadsATablesTotalBytesAsync(CancellationToken cancellationToken) {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    var total = await coordinator.GetTableTotalBytesAsync(SETTINGS, cancellationToken);
    var missing = await coordinator.GetTableTotalBytesAsync("wh_no_such_table", cancellationToken);

    await Assert.That(total).IsEqualTo(await _scalarAsync<long>($"SELECT pg_total_relation_size('{SETTINGS}')", cancellationToken))
      .Because("the reclaimed-bytes meter counts the heap, the TOAST relation and the indexes");
    await Assert.That(missing).IsNull();
  }

  /// <summary>
  /// The settings' source of truth is configuration: the boot step writes the effective value of each on every start,
  /// so a value edited by hand in <c>wh_settings</c> is put back, and the online default (2.0) reaches a database whose
  /// row migration 089 seeded at 3.0.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task EveryStart_PutsBackAHandEditedSetting_WithTheEffectiveValueAsync(CancellationToken cancellationToken) {
    await _executeAsync("""
      UPDATE wh_settings SET setting_value = '9.9' WHERE setting_key = 'table_rewrite_bloat_threshold';
      UPDATE wh_settings SET setting_value = '5' WHERE setting_key = 'table_rewrite_min_rows';
      """, cancellationToken);
    await using var ctx = CreateDbContext();
    var services = new ServiceCollection().AddSingleton<IWorkCoordinator>(_coordinator(ctx)).BuildServiceProvider();
    var step = new TableRewriteStartupStep(services.GetRequiredService<IServiceScopeFactory>(), [],
      Options.Create(new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.PgSqueeze, TableRewriteMinRows = 2000 }),
      null, NullLogger<TableRewriteStartupStep>.Instance);

    await step.ExecuteAsync(cancellationToken);

    var stored = await _scalarAsync<string>("""
      SELECT string_agg(setting_key || '=' || setting_value, ',' ORDER BY setting_key) FROM wh_settings
      WHERE setting_key IN ('table_rewrite_bloat_threshold', 'table_rewrite_min_rows', 'table_rewrite_regrowth_factor')
      """, cancellationToken);
    await Assert.That(stored).IsEqualTo("table_rewrite_bloat_threshold=2,table_rewrite_min_rows=2000,table_rewrite_regrowth_factor=1.5")
      .Because("the hand edits are overwritten by the configured row floor and by the defaults for an online tool");
  }

  /// <summary>Requests a fresh database already carries (migrations queue some), apart from the two the test adds.</summary>
  private async Task<int> _alreadyQueuedAsync(CancellationToken cancellationToken) {
    var pending = await _scalarAsync<string>(
      "SELECT COALESCE(setting_value, '') FROM wh_settings WHERE setting_key = 'pending_table_rewrites'", cancellationToken);
    return pending.Split(',', StringSplitOptions.RemoveEmptyEntries).Count(t => t is not ("wh_settings" or "wh_outbox"));
  }
}
