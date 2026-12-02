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
/// #2723: a type-lane ledger row (one per origin, tenant and type) holds one window. A row repair gave up on for one
/// window is re-armed for another window a comparison now reports its type short in, so a real gap elsewhere in the type's
/// history is asked for though it is smaller than the deficit the row recorded. And a row repair gave up on is re-checked
/// over the type's whole history, once per interval, so a gap that has since closed heals and stops pinning the seal.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/856_ATypeLaneIsAskedForTheWindowItIsShortIn.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityTypeLaneRearmSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.TypeA";
  private const string OPENED = "whizbang.stream_integrity.ledger_buckets_opened";
  private const int MAX_ATTEMPTS = 8;
  private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
  // #2742: a back-off no claim here reaches, so the claim's re-check is seen alone.
  private static readonly IntegrityGivenUpRearm _neverRearm = new(MAX_ATTEMPTS, TimeSpan.FromDays(3650), TimeSpan.FromDays(3650));
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  // ===== re-armed for another window =====

  [Test]
  public async Task Rearm_AnExhaustedTypeLaneShortInAnotherWindow_TakesThatWindow_AndIsGrantedAgainAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 21_000);
    await _windowAsync(conn, origin, 1_000, 2_000);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = $1, exhausted_at = $2, last_repair_at = $2 WHERE origin_service_id = $3",
      MAX_ATTEMPTS, _t0, origin);
    // Today: nothing asks. The budget is spent, and the smaller deficit in another window does not grow the recorded one.
    await Assert.That((await _grantAsync(coordinator, lane))[0]).IsFalse().Because("precondition: the row is exhausted");

    var rearmed = await ((IWorkCoordinator)coordinator).IntegrityRearmTypeLanesForWindowAsync(
      origin, [lane], 3_000, 4_000, MAX_ATTEMPTS, _t0.AddHours(1));

    await Assert.That(rearmed).IsEqualTo(1);
    await Assert.That(await _windowOfAsync(conn, origin)).IsEqualTo(((long?)3_000, (long?)4_000))
      .Because("the row asks for the window the comparison now finds short");
    await Assert.That((await _grantAsync(coordinator, lane, _t0.AddHours(1)))[0]).IsTrue()
      .Because("with a fresh budget, the gap in the other window is asked for");
  }

  [Test]
  public async Task Rearm_AnUnhealableTypeLaneShortInAnotherWindow_IsReopenedAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 5_000);
    await _windowAsync(conn, origin, 1_000, 2_000);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE origin_service_id = $2", _t0, origin);
    var reopenedBefore = _how(metrics, OPENED, StreamIntegrityMetrics.OPENED_REOPENED);

    var rearmed = await ((IWorkCoordinator)coordinator).IntegrityRearmTypeLanesForWindowAsync(
      origin, [lane], null, 4_000, MAX_ATTEMPTS, _t0.AddHours(1));

    await Assert.That(rearmed).IsEqualTo(1);
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND unhealable_at IS NULL AND window_from = 0 AND window_until = 4000",
        origin)).IsEqualTo(1L).Because("a window from the start is recorded from 0, as the bulk ask records it");
    await Assert.That(_how(metrics, OPENED, StreamIntegrityMetrics.OPENED_REOPENED) - reopenedBefore).IsEqualTo(1L)
      .Because("the mark had closed the bucket; lifting it opens it again, so opened and closed stay exact");
  }

  [Test]
  public async Task Rearm_InTheWindowTheRowAlreadyHolds_LeavesItAsItIsAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 5_000);
    await _windowAsync(conn, origin, 1_000, 2_000);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE origin_service_id = $2", _t0, origin);

    var rearmed = await ((IWorkCoordinator)coordinator).IntegrityRearmTypeLanesForWindowAsync(
      origin, [lane], 1_000, 2_000, MAX_ATTEMPTS, _t0.AddHours(1));

    await Assert.That(rearmed).IsEqualTo(0).Because("repair already gave up on exactly this window");
    await Assert.That(await _countAsync(conn,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND unhealable_at IS NOT NULL", origin)).IsEqualTo(1L);
  }

  [Test]
  public async Task Rearm_LeavesARowStillBeingRepaired_APerStreamRow_AndAnotherTypeAloneAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var open = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    var stream = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, TrackedGuid.New().Value);
    var other = new IntegrityRepairLedger.DivergenceKey(origin, null, "Contracts.TypeB", Guid.Empty);
    foreach (var key in new[] { open, stream, other }) {
      await _reportAsync(coordinator, key, deficit: 5_000);
    }
    await _windowAsync(conn, origin, 1_000, 2_000);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET exhausted_at = $1 WHERE origin_service_id = $2 AND (stream_id <> $3 OR event_type = 'Contracts.TypeB')",
      _t0, origin, Guid.Empty);

    var rearmed = await ((IWorkCoordinator)coordinator).IntegrityRearmTypeLanesForWindowAsync(
      origin, [open, stream], 3_000, 4_000, MAX_ATTEMPTS, _t0.AddHours(1));

    await Assert.That(rearmed).IsEqualTo(0)
      .Because("the type lane is still being repaired, the per-stream row is no type lane, and the other type was not reported");
    await Assert.That(await _countAsync(conn,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND window_from = 1000", origin)).IsEqualTo(3L);
  }

  [Test]
  public async Task Rearm_WithNoKeys_ReArmsNothingAsync() {
    var (coordinator, _, _) = await _arrangeAsync();

    var rearmed = await ((IWorkCoordinator)coordinator).IntegrityRearmTypeLanesForWindowAsync(
      TrackedGuid.New().Value, [], 3_000, 4_000, MAX_ATTEMPTS, _t0);

    await Assert.That(rearmed).IsEqualTo(0);
  }

  // ===== re-checked over the whole history =====

  [Test]
  public async Task ClaimTypeLaneRecheck_ClaimsTheTypeLanesRepairGaveUpOn_OncePerIntervalAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var elsewhere = TrackedGuid.New().Value;
    var unhealable = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, Guid.Empty);
    var exhausted = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-b", TYPE, Guid.Empty);
    var spent = new IntegrityRepairLedger.DivergenceKey(origin, null, "Contracts.TypeB", Guid.Empty);
    var open = new IntegrityRepairLedger.DivergenceKey(origin, null, "Contracts.TypeC", Guid.Empty);
    var stream = new IntegrityRepairLedger.DivergenceKey(origin, null, TYPE, TrackedGuid.New().Value);
    var otherOrigin = new IntegrityRepairLedger.DivergenceKey(elsewhere, null, TYPE, Guid.Empty);
    foreach (var key in new[] { unhealable, exhausted, spent, open, stream, otherOrigin }) {
      await _reportAsync(coordinator, key, deficit: 5);
    }
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE event_type = $2 AND tenant_scope = '' AND origin_service_id IN ($3, $4)",
      _t0, TYPE, origin, elsewhere);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET exhausted_at = $1 WHERE tenant_scope = 'tenant-b'", _t0);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET repair_attempts = $1 WHERE event_type = 'Contracts.TypeB'", MAX_ATTEMPTS);

    var first = await ((IWorkCoordinator)coordinator).IntegrityClaimTypeLaneRecheckAsync(
      [origin], _t0.AddHours(1), _neverRearm, _t0.AddHours(2), 10);
    var again = await ((IWorkCoordinator)coordinator).IntegrityClaimTypeLaneRecheckAsync(
      [origin], _t0.AddHours(1), _neverRearm, _t0.AddHours(3), 10);
    var later = await ((IWorkCoordinator)coordinator).IntegrityClaimTypeLaneRecheckAsync(
      [origin], _t0.AddHours(4), _neverRearm, _t0.AddHours(5), 1);

    await Assert.That(first).IsEquivalentTo([unhealable, exhausted, spent])
      .Because("only this origin's type lanes repair gave up on: not one still being repaired, nor a per-stream row");
    await Assert.That(again).IsEmpty().Because("each is re-checked once per interval");
    await Assert.That(later).Count().IsEqualTo(1).Because("past the interval they are claimed again, within the limit");
  }

  // ===== helpers =====

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, StreamIntegrityMetrics Metrics, NpgsqlConnection Conn)>
      _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    var metrics = new StreamIntegrityMetrics(whizbangMetrics);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, metrics));
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    return (coordinator, metrics, conn);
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

  private static Task _windowAsync(NpgsqlConnection conn, Guid origin, long from, long until) =>
    _execAsync(conn, "UPDATE wh_integrity_ledger SET window_from = $1, window_until = $2 WHERE origin_service_id = $3", from, until, origin);

  private static async Task<IReadOnlyList<bool>> _grantAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset? now = null) =>
    await coordinator.IntegrityTryBeginRepairBatchAsync(
      key.OriginServiceId, [key], now ?? _t0.AddMinutes(30), TimeSpan.FromSeconds(60), MAX_ATTEMPTS, 1)
      ?? throw new InvalidOperationException("the repair batch failed");

  private static async Task<(long? From, long? Until)> _windowOfAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT window_from, window_until FROM wh_integrity_ledger WHERE origin_service_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
  }

  private static long _how(StreamIntegrityMetrics metrics, string instrument, string how) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (i, l) => {
        if (i.Meter == metrics.LedgerBucketsOpened.Meter && i.Name == instrument) {
          l.EnableMeasurementEvents(i);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "how" && Equals(tag.Value, how)) {
          total += value;
        }
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params object[] args) {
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
    await cmd.ExecuteNonQueryAsync();
  }
}
