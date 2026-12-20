// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3223: a type lane's row recorded as a deficit is decided again when a comparison of its own window finds the type no
/// longer short there. Before, only a comparison that found it short again rewrote the row, so a row recorded short before
/// the events arrived kept its deficit while repair re-asked for history the consumer held, gave up, and pinned the seal
/// as a deficit no repair could close.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1521_ATypeRowItsWindowNoLongerFindsShortIsDecidedAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityTypeLaneRedecideSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.TypeA";
  private const int MAX_ATTEMPTS = 8;
  private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task Redecide_AnExhaustedDeficitRowItsWindowNowFindsEvenOrOver_RecordsTheWindow_AndClearsItsLadderAsync() {
    var (coordinator, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var over = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, Guid.Empty);
    var even = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    foreach (var lane in new[] { over, even }) {
      await _reportAsync(coordinator, lane, deficit: 1_005);
    }
    await _execAsync(conn, """
      UPDATE wh_integrity_ledger SET window_from = 0, window_until = 500000, repair_attempts = $1, exhausted_at = $2,
        last_repair_at = $2, given_up_rearms = 5, answer_pending_until = $2 WHERE origin_service_id = $3
      """, MAX_ATTEMPTS, _t0, origin);

    var decided = await ((IWorkCoordinator)coordinator).IntegrityRedecideTypeLanesAsync(origin,
      [new IntegrityReportObservation(over, 31, 41, 51, 61, IsDeficit: false, DeficitEvents: -333),
       new IntegrityReportObservation(even, 32, 42, 52, 62, IsDeficit: false, DeficitEvents: 0)],
      null, 500_000, _t0.AddHours(1));

    await Assert.That(decided).IsEqualTo(2);
    await Assert.That(await _rowAsync(conn, origin, "tenant-a"))
      .IsEqualTo(new Row(false, -333, 31, 41, 51, 61, 0, null, null, null, 5));
    await Assert.That(await _rowAsync(conn, origin, ""))
      .IsEqualTo(new Row(false, 0, 32, 42, 52, 62, 0, null, null, null, 5))
      .Because("the row records what its window holds now; the ladder is cleared and the given-up re-arms are kept");
    await Assert.That(await _scalarAsync(conn,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND (exhausted_at IS NOT NULL OR repair_attempts >= $2)",
      origin, MAX_ATTEMPTS)).IsEqualTo(0L).Because("nothing it decided pins the seal as a deficit repair gave up on");
  }

  [Test]
  public async Task Redecide_LeavesARowOfAnotherWindow_AStreamRow_AndALaneStillShortAsync() {
    var (coordinator, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var elsewhere = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, Guid.Empty);
    var stream = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-b", TYPE, TrackedGuid.New().Value);
    var shortStill = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-c", TYPE, Guid.Empty);
    var surplusAlready = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-d", TYPE, Guid.Empty);
    foreach (var lane in new[] { elsewhere, stream, shortStill }) {
      await _reportAsync(coordinator, lane, deficit: 7);
    }
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(origin,
      [new IntegrityReportObservation(surplusAlready, 11, 21, 0, 0, IsDeficit: false, DeficitEvents: -2)], _t0, TimeSpan.FromMinutes(60));
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET window_from = 0, window_until = 1000, exhausted_at = $1 WHERE origin_service_id = $2",
      _t0, origin);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET window_until = 2000 WHERE origin_service_id = $1 AND tenant_scope = 'tenant-a'",
      origin);
    var before = await _describeAsync(conn, origin);

    var decided = await ((IWorkCoordinator)coordinator).IntegrityRedecideTypeLanesAsync(origin,
      [new IntegrityReportObservation(elsewhere, 1, 2, 3, 4, IsDeficit: false, DeficitEvents: -1),
       new IntegrityReportObservation(stream with { StreamId = Guid.Empty }, 1, 2, 3, 4, IsDeficit: false, DeficitEvents: -1),
       new IntegrityReportObservation(shortStill, 1, 2, 3, 4, IsDeficit: true, DeficitEvents: 3),
       new IntegrityReportObservation(surplusAlready, 1, 2, 3, 4, IsDeficit: false, DeficitEvents: -1),
       new IntegrityReportObservation(elsewhere with { TenantScope = "tenant-e" }, 1, 2, 3, 4, IsDeficit: false)],
      0, 1000, _t0.AddHours(1));

    await Assert.That(decided).IsEqualTo(0)
      .Because("a row over another window, a per-stream row, a lane the window still finds short, a row that is no deficit and an observation of unknown size are not decided again");
    await Assert.That(await _describeAsync(conn, origin)).IsEqualTo(before);
    await Assert.That(await ((IWorkCoordinator)coordinator).IntegrityRedecideTypeLanesAsync(origin, [], 0, 1000, _t0)).IsEqualTo(0)
      .Because("nothing named, nothing read");
  }

  [Test]
  public async Task Redecide_WhenTheStoreCannotRunIt_DecidesNothing_AndTheRowStaysAsRecordedAsync() {
    var (coordinator, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 4);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET window_from = 0, window_until = 10 WHERE origin_service_id = $1", origin);
    await _execAsync(conn, "SELECT drop_all_overloads('wh_integrity_redecide_type_lanes')");

    var decided = await ((IWorkCoordinator)coordinator).IntegrityRedecideTypeLanesAsync(origin,
      [new IntegrityReportObservation(lane, 1, 2, 3, 4, IsDeficit: false, DeficitEvents: -1)], 0, 10, _t0);

    await Assert.That(decided).IsEqualTo(0).Because("a failed call decides nothing; the next comparison decides the row again");
    await Assert.That((await _rowAsync(conn, origin, "")).IsDeficit).IsTrue();
  }

  [Test]
  public async Task Redecide_WhenCanceled_ThrowsAsync() {
    var (coordinator, _) = await _arrangeAsync();
    var lane = new IntegrityRepairLedger.DivergenceKey(TrackedGuid.New().Value, null, TYPE, Guid.Empty);

    await Assert.That(async () => await ((IWorkCoordinator)coordinator).IntegrityRedecideTypeLanesAsync(lane.OriginServiceId,
      [new IntegrityReportObservation(lane, 1, 2, 3, 4, IsDeficit: false, DeficitEvents: -1)], 0, 10, _t0, new CancellationToken(true)))
      .Throws<OperationCanceledException>().Because("a canceled comparison is not a failure to log: it stops");
  }

  // ===== helpers =====

  private sealed record Row(bool IsDeficit, long? Deficit, long OriginLo, long OriginHi, long LocalLo, long LocalHi, int Attempts,
    DateTimeOffset? LastRepair, DateTimeOffset? Exhausted, DateTimeOffset? AnswerPending, int Rearms);

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, NpgsqlConnection Conn)> _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, new StreamIntegrityMetrics(whizbangMetrics)));
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    return (coordinator, conn);
  }

  [After(Test)]
  public async Task DisposeAsync() {
    foreach (var conn in _connections) {
      await conn.DisposeAsync();
    }
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, long deficit) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: deficit)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  private static async Task<Row> _rowAsync(NpgsqlConnection conn, Guid origin, string tenant) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT is_deficit, deficit_events, origin_lo, origin_hi, local_lo, local_hi, repair_attempts, last_repair_at, exhausted_at,
             answer_pending_until, given_up_rearms
      FROM wh_integrity_ledger WHERE origin_service_id = $1 AND tenant_scope = $2
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = tenant });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    DateTimeOffset? at(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
    return new Row(reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
      reader.GetInt64(4), reader.GetInt64(5), reader.GetInt32(6), at(7), at(8), at(9), reader.GetInt32(10));
  }

  private static async Task<string> _describeAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(string_agg(l::text, ';' ORDER BY l.tenant_scope, l.stream_id), '') FROM wh_integrity_ledger l WHERE l.origin_service_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
