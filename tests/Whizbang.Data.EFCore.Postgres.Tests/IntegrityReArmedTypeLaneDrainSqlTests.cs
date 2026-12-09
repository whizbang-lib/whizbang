// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2966: the idle re-check re-arms a type lane (the ledger row per origin, tenant and type) that repair gave up on: a
/// fresh ladder, which also clears its last ask. The paced drain's type-lane branch only asks again for a lane the
/// comparison asked once (its last ask set), and the re-check takes only a lane that gave up or was answered, so nothing
/// asked a re-armed lane again. Only a new windowed comparison escalating the same tenant and type to a bulk backfill
/// over a window reaching it could; a lane above a seal held below it was never reached, and its gap stayed open. The
/// drain now also asks a re-armed lane (one re-arm or more, no ask since), on its first back-off step.
/// </summary>
/// <remarks>The lanes are shaped as the census found them: a deficit of 1,083 over [3,646,271, 4,146,271), re-armed once
/// and untouched since; and one of 3,438 over [3,562,500, 3,812,500), re-armed twice.</remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1171_AReArmedTypeLaneIsAskedAgainByTheDrain.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-re-armed-type-lane-is-asked-again-by-the-drain</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityReArmedTypeLaneDrainSqlTests : EFCoreTestBase {
  private const int MAX_ATTEMPTS = 8;
  private const string TYPE = "Contracts.ReArmedTypeLaneProbe";
  private const long WINDOW_FROM = 3_646_271;
  private const long WINDOW_UNTIL = 4_146_271;

  private static readonly DateTimeOffset _t0 = new(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _backoff = TimeSpan.FromSeconds(300);
  private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(60);
  private static readonly TimeSpan _answerTimeout = TimeSpan.FromMinutes(180);
  private static readonly IntegrityGivenUpRearm _rearm = new(MAX_ATTEMPTS, TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(1440));

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task ALaneThatGaveUp_ReArmedByTheRecheck_IsAskedAgainByTheDrain_WithNoNewAuditAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0, _window);
    await using var conn = await _openAsync();
    // The drain spent the budget on asks whose answers never came: the last claim marked it exhausted.
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET repair_attempts = $1, last_repair_at = $2, exhausted_at = $2, answer_pending_until = NULL WHERE origin_service_id = $3",
      MAX_ATTEMPTS, _t0.AddHours(4), origin);
    var rechecked = await coordinator.IntegrityClaimTypeLaneRecheckAsync([origin], _t0.AddHours(6), _rearm, _t0.AddHours(6), 10);
    await Assert.That(rechecked.Count).IsEqualTo(1).Because("precondition: the re-check claims the lane that gave up");
    await Assert.That(await _scalarAsync<int>(conn, "SELECT given_up_rearms FROM wh_integrity_ledger WHERE origin_service_id = $1", origin))
      .IsEqualTo(1).Because("precondition: its back-off passed, so the claim re-armed it");

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(6).AddMinutes(1));

    await Assert.That(claimed.Count).IsEqualTo(1)
      .Because("a re-armed lane is asked again by the drain: no audit window reaches a lane above the seal to ask it");
    await Assert.That(claimed[0].StreamId).IsEqualTo(Guid.Empty);
    await Assert.That((claimed[0].WindowFrom, claimed[0].WindowUntil)).IsEqualTo(((long?)WINDOW_FROM, (long?)WINDOW_UNTIL))
      .Because("it is asked for the window it holds, which the re-arm kept");
    await Assert.That(await _attemptsAsync(conn, origin)).IsEqualTo(1).Because("the ask spends the first attempt of its fresh ladder");
  }

  [Test]
  public async Task ALaneReArmedBeforeThisFix_AsTheCensusFoundIt_IsAskedByTheDrainAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0, window: (3_562_500, 3_812_500));
    await using var conn = await _openAsync();
    await _executeAsync(conn, """
      UPDATE wh_integrity_ledger
      SET repair_attempts = 0, last_repair_at = NULL, exhausted_at = NULL, unhealable_at = NULL, answered_at = NULL,
          answer_pending_until = NULL, given_up_rearms = 2, rechecked_at = $1
      WHERE origin_service_id = $2
      """, _t0.AddHours(1), origin);

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(37));

    await Assert.That(claimed.Select(c => (c.StreamId, c.WindowFrom, c.WindowUntil)))
      .IsEquivalentTo([(Guid.Empty, (long?)3_562_500, (long?)3_812_500)])
      .Because("untouched 36 hours since its re-arm, the lane is asked over its window by the next drain pass");
  }

  [Test]
  public async Task AReArmedLane_AskedByTheDrain_WaitsItsBackOffBeforeTheNextAskAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    await _reArmedLaneAsync(coordinator, origin, "tenant-a", _window);

    var first = await _claimAsync(coordinator, origin, _t0.AddHours(10));
    var tooSoon = await _claimAsync(coordinator, origin, _t0.AddHours(10).AddSeconds(10));

    await Assert.That(first.Count).IsEqualTo(1);
    await Assert.That(tooSoon.Count).IsEqualTo(0)
      .Because("once asked, the lane is on the drain's ordinary ladder: its answer is awaited, then its back-off runs");
  }

  [Test]
  public async Task ALaneTheComparisonNeverAsked_IsLeftToTheComparisonAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(origin, [_observation(lane)], _t0, _cooldown)
      ?? throw new InvalidOperationException("the report batch failed");

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(10));

    await Assert.That(claimed.Count).IsEqualTo(0)
      .Because("a lane neither asked nor re-armed is the comparison's to ask first: the drain only asks again");
  }

  [Test]
  public async Task AReArmedLaneFoundASurplus_IsNeverAskedAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    await _reArmedLaneAsync(coordinator, origin, "tenant-a", _window);
    await using var conn = await _openAsync();
    await _executeAsync(conn, "UPDATE wh_integrity_ledger SET is_deficit = false WHERE origin_service_id = $1", origin);

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(10));

    await Assert.That(claimed.Count).IsEqualTo(0).Because("a surplus is never asked for, re-armed or not");
  }

  [Test]
  public async Task ManyReArmedWholeHistoryLanes_AreStillAskedOnePerOriginAtATimeAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    await _reArmedLaneAsync(coordinator, origin, "tenant-a", null);
    await _reArmedLaneAsync(coordinator, origin, "tenant-b", null);

    var claimed = await _claimAsync(coordinator, origin, _t0.AddHours(10));

    await Assert.That(claimed.Count).IsEqualTo(1)
      .Because("a whole-history ask re-ships a whole type, so the hold of one per origin applies to re-armed lanes too");
  }

  // ── helpers ──────────────────────────────────────────────────────────────

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static readonly (long From, long Until) _window = (WINDOW_FROM, WINDOW_UNTIL);

  private static IntegrityRepairLedger.DivergenceKey _lane(Guid origin, string tenant = "tenant-a") =>
    new(origin, tenant, TYPE, Guid.Empty);

  private static IntegrityReportObservation _observation(IntegrityRepairLedger.DivergenceKey key) =>
    new(key, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: 1_083);

  // The comparison's whole-type ask, as the bulk escalation makes it: the report, the grant, and the record that its
  // answer is on the way over the requested window.
  private static async Task _askAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey lane, DateTimeOffset at,
      (long From, long Until)? window) {
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(lane.OriginServiceId, [_observation(lane)], at, _cooldown)
      ?? throw new InvalidOperationException("the report batch failed");
    var granted = await coordinator.IntegrityTryBeginRepairBatchAsync(lane.OriginServiceId, [lane], at, _backoff, MAX_ATTEMPTS, 1);
    if (granted is not [true]) {
      throw new InvalidOperationException("precondition: the comparison's ask is granted");
    }
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(lane.OriginServiceId, [lane], window?.From, window?.Until, at, _answerTimeout);
  }

  // A lane the comparison asked, that gave up and was re-armed by the re-check at t0 + 6h (its shape after the re-arm).
  private async Task _reArmedLaneAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin, string tenant, (long From, long Until)? window) {
    await _askAsync(coordinator, _lane(origin, tenant), _t0, window);
    await using var conn = await _openAsync();
    await _executeAsync(conn, """
      UPDATE wh_integrity_ledger
      SET repair_attempts = 0, last_repair_at = NULL, exhausted_at = NULL, answered_at = NULL, answer_pending_until = NULL,
          given_up_rearms = 1, rechecked_at = $1
      WHERE origin_service_id = $2 AND tenant_scope = $3
      """, _t0.AddHours(6), origin, tenant);
  }

  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin, DateTimeOffset at) =>
    coordinator.IntegrityClaimRepairDrainAsync([origin], at, _backoff, MAX_ATTEMPTS, limit: 10);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<int> _attemptsAsync(NpgsqlConnection conn, Guid origin) =>
    await _scalarAsync<int>(conn, "SELECT repair_attempts FROM wh_integrity_ledger WHERE origin_service_id = $1", origin);

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
