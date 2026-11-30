// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2668: the seal advances up to, never past, the lowest discrepancy repair gave up on. The store names where that
/// discrepancy begins (<c>wh_integrity_lowest_unresolved_floor</c>): among an origin's repair-ledger rows that are
/// unhealable, exhausted or at the repair budget, and that reach the seal, the lowest window floor, a row compared over
/// the whole history counting as 0. A row repair is still working on, a row the seal already passed, a healed row (the
/// ledger forgets it), a re-armed row and a row whose stored events an operator excluded never pin it.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-below-a-gap</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/797_ASealAdvancesBelowAGapRepairGaveUpOn.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class SealAdvancesBelowGapSqlTests : EFCoreTestBase {
  private const string TYPE = "Shop.Orders.OrderPlaced";
  private const string TENANT = "tenant-a";
  private const int BUDGET = 6;

  [Test]
  public async Task Floor_IsTheLowestWindowRepairGaveUpOn_ThatReachesTheSeal_OfThatOriginOnlyAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    await _sealAsync(conn, origin, 100);
    await _sealAsync(conn, other, 0);
    await _ledgerAsync(conn, origin, TYPE, from: 900, until: 1_000, unhealable: true);
    await _ledgerAsync(conn, origin, TYPE, from: 500, until: 600, exhausted: true);
    await _ledgerAsync(conn, origin, TYPE, from: 700, until: 800, attempts: BUDGET);
    await _ledgerAsync(conn, origin, TYPE, from: 150, until: 400, attempts: BUDGET - 1);   // repair still trying
    await _ledgerAsync(conn, origin, TYPE, from: 10, until: 90, exhausted: true);          // below the seal
    await _ledgerAsync(conn, other, TYPE, from: 120, until: 130, exhausted: true);

    await Assert.That(await _floorAsync(origin)).IsEqualTo(500L)
      .Because("the lowest given-up discrepancy at or above the seal is the first the seal may not pass");
    await Assert.That(await _floorAsync(other)).IsEqualTo(120L);
    await Assert.That(await _floorAsync((Guid)TrackedGuid.New())).IsNull().Because("an origin with no given-up row pins nothing");
  }

  [Test]
  public async Task Floor_CountsUnhealableExhaustedAndTheBudget_EachOnItsOwnAsync() {
    await using var conn = await _openAsync();
    var unhealable = (Guid)TrackedGuid.New();
    var exhausted = (Guid)TrackedGuid.New();
    var budget = (Guid)TrackedGuid.New();
    var trying = (Guid)TrackedGuid.New();
    foreach (var origin in new[] { unhealable, exhausted, budget, trying }) {
      await _sealAsync(conn, origin, 0);
    }
    await _ledgerAsync(conn, unhealable, TYPE, from: 40, until: 50, unhealable: true);
    await _ledgerAsync(conn, exhausted, TYPE, from: 41, until: 50, exhausted: true);
    await _ledgerAsync(conn, budget, TYPE, from: 42, until: 50, attempts: BUDGET + 1);
    await _ledgerAsync(conn, trying, TYPE, from: 43, until: 50, attempts: BUDGET - 1);

    await Assert.That(await _floorAsync(unhealable)).IsEqualTo(40L);
    await Assert.That(await _floorAsync(exhausted)).IsEqualTo(41L);
    await Assert.That(await _floorAsync(budget)).IsEqualTo(42L);
    await Assert.That(await _floorAsync(trying)).IsNull().Because("a discrepancy repair is still working on heals on its own");
  }

  [Test]
  public async Task Floor_OfARowComparedOverTheWholeHistory_IsTheStart_AndAnOriginWithNoSealIsReadFromZeroAsync() {
    await using var conn = await _openAsync();
    var windowless = (Guid)TrackedGuid.New();
    var unsealed = (Guid)TrackedGuid.New();
    await _sealAsync(conn, windowless, 400);
    await _ledgerAsync(conn, windowless, TYPE, from: null, until: null, unhealable: true);
    await _ledgerAsync(conn, windowless, TYPE, from: 600, until: 700, exhausted: true);
    await _ledgerAsync(conn, unsealed, TYPE, from: 30, until: 40, exhausted: true);

    await Assert.That(await _floorAsync(windowless)).IsEqualTo(0L)
      .Because("where a discrepancy compared over the whole history lies is unknown, so nothing above the seal is sealed past it");
    await Assert.That(await _floorAsync(unsealed)).IsEqualTo(30L).Because("an origin with no seal row is sealed through 0");
  }

  [Test]
  public async Task Floor_MovesUp_WhenTheLowestGapIsHealedOrReArmed_AndTheSealAdvancesToItAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _sealAsync(conn, origin, 0);
    var low = await _ledgerAsync(conn, origin, TYPE, from: 300, until: 400, exhausted: true);
    var middle = await _ledgerAsync(conn, origin, "Shop.Orders.OrderShipped", from: 500, until: 600, attempts: BUDGET);
    _ = await _ledgerAsync(conn, origin, "Shop.Orders.OrderPaid", from: 800, until: 900, unhealable: true);
    var coordinator = _coordinator();

    await Assert.That(await _floorAsync(origin)).IsEqualTo(300L);
    await coordinator.AdvanceIntegritySealAsync(origin, 300);
    await Assert.That(await _floorAsync(origin)).IsEqualTo(300L).Because("the seal reached the gap and stops there");

    // The gap at 300 is repaired: the ledger forgets a healed bucket.
    await _executeAsync(conn, "DELETE FROM wh_integrity_ledger WHERE origin_service_id = $1 AND stream_id = $2", origin, low);
    await Assert.That(await _floorAsync(origin)).IsEqualTo(500L).Because("the seal may now advance up to the next gap");
    await coordinator.AdvanceIntegritySealAsync(origin, 500);
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(500L);

    // The gap at 500 is re-armed (its repair ladder reset): repair is working on it again, so it pins nothing.
    await _executeAsync(conn, """
      UPDATE wh_integrity_ledger SET repair_attempts = 0, exhausted_at = NULL WHERE origin_service_id = $1 AND stream_id = $2
      """, origin, middle);
    await Assert.That(await _floorAsync(origin)).IsEqualTo(800L);
  }

  [Test]
  public async Task Floor_LeavesOutAGapWhoseStoredEventsAnOperatorExcludedAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    await _sealAsync(conn, origin, 0);
    var stored = await _storeAsync(conn, origin, stream, seq: 350);
    await _ledgerAsync(conn, origin, TYPE, from: 300, until: 400, exhausted: true, stream: stream);
    await _ledgerAsync(conn, origin, "Shop.Orders.OrderPaid", from: 800, until: 900, unhealable: true);
    await Assert.That(await _floorAsync(origin)).IsEqualTo(300L).Because("precondition: the gap at 300 pins the seal");

    await _executeAsync(conn, "SELECT * FROM wh_integrity_exclude($1, 'unresolvable', 'operator', NULL, 'this-svc', NOW())",
      new[] { stored });

    await Assert.That(await _floorAsync(origin)).IsEqualTo(800L)
      .Because("an excluded event is resolved by decision, so its bucket no longer pins the seal");
  }

  // ===== helpers =====

  private IWorkCoordinator _coordinator() =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(new WorkCoordinationDbContext(DbContextOptions),
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private Task<long?> _floorAsync(Guid origin) => _coordinator().IntegrityLowestUnresolvedDiscrepancyAsync(origin, BUDGET);

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static Task _sealAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) =>
    _executeAsync(conn, "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES ($1, $2, NOW())",
      origin, sealedThrough);

  private static async Task<Guid> _ledgerAsync(NpgsqlConnection conn, Guid origin, string type, long? from, long? until,
      bool exhausted = false, bool unhealable = false, int attempts = 0, Guid? stream = null) {
    var streamId = stream ?? (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo,
                                       local_hi, repair_attempts, window_from, window_until, exhausted_at, unhealable_at)
      VALUES ($1, $2, $3, $4, 1, 1, 0, 0, $5, $6, $7, CASE WHEN $8 THEN NOW() END, CASE WHEN $9 THEN NOW() END)
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = TENANT });
    cmd.Parameters.Add(new NpgsqlParameter { Value = type });
    cmd.Parameters.Add(new NpgsqlParameter { Value = streamId });
    cmd.Parameters.Add(new NpgsqlParameter { Value = attempts });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)from ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)until ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter { Value = exhausted });
    cmd.Parameters.Add(new NpgsqlParameter { Value = unhealable });
    _ = await cmd.ExecuteNonQueryAsync();
    return streamId;
  }

  // A received event, stored at its origin's position and folded into its stream's digest, as the inbox stores one.
  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, Guid origin, Guid stream, long seq) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'TestAggregate', $3, jsonb_build_object('t', $4::text), 1,
              nextval('wh_commit_seq'), 0, NOW(), $5, $6)
      """, id, stream, TYPE, TENANT, origin, seq);
    await _executeAsync(conn, """
      SELECT _wh_fold_stream_digests(ARRAY[$1::uuid], ARRAY[$2::text], ARRAY[$3::text], ARRAY[$4::uuid], ARRAY[$5::uuid], 'fold', NOW())
      """, origin, TENANT, TYPE, stream, id);
    return id;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
