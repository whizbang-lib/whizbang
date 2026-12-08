// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2926 on the REAL shape a read of live rows found (eight rows, one shape), built row for row rather than through this
/// release's stamp: a per-stream ledger row of a five-event stream archived at the consumer, exactly as the stamp of an
/// earlier release (migration 979) left it, holding all FOUR overlapping windows [0, 500000), [16, 500016),
/// [500000, 1000000) and [500016, 1000016) with pairwise equal origin digests (A, A, B, B), local digests stated as 0, and a
/// deficit of 10 for five events. The consumer's lifecycle numbers the stream 1..10 (an audit event of its own beside each
/// received one), the stored bucket keeps the whole stream with carried_at set, and the seal is 16. The stored digest equals
/// A xor B, so the consumer holds exactly what the origin has.
/// </summary>
/// <remarks>
/// Four of the real rows are exhausted (8 attempts) and heal only through the given-up re-check; four are open (7 attempts)
/// and heal only when a redelivery is refused because the stream is archived here. Both paths are driven from the row as it
/// stands, with no new stamp. The controls stay open in every test: a row whose stored digest is not A xor B, and a row whose
/// overlapping windows carry DIFFERENT digests (the windows may share events, so their XOR proves nothing).
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1030_AnArchivedRowIsProvenByTheWindowsItJoins.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1034_OverlappingWindowsOfTheSameEventsProveARow.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class ArchivedMultiWindowLedgerRowRealShapeSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.PermissionGrantedEvent, Upstream.Contracts";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

  // The origin's digests of the two non-overlapping windows, as on the real rows (any values; the stored digest is A xor B).
  private const long A_LO = 0x1F2E3D4C;
  private const long A_HI = 0x5B6A7988;
  private const long B_LO = 0x00A1B2C3;
  private const long B_HI = 0x0D4E5F60;
  private const long C_LO = 0x7A7A7A7A;   // a third window digest, for the control whose overlapping windows differ
  private const long C_HI = 0x3C3C3C3C;

  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  /// <summary>The fixture's case 1, the four exhausted rows: no new stamp, the given-up re-check claims the row as stored.</summary>
  [Test]
  public async Task Recheck_AnExhaustedRowHoldingFourOverlappingWindows_IsHealedWithoutANewStampAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var proven = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: A_LO ^ B_LO);
    var notTheXor = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: (A_LO ^ B_LO) + 1);
    var differentDigests = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: A_LO ^ B_LO, secondLo: C_LO, secondHi: C_HI);

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([notTheXor, differentDigests])
      .Because($"stream {proven}: overlapping windows with identical digests hold the same events, so the row's distinct windows "
        + "are [0, 500000) and [500000, 1000000), whose XOR is the stored digest; the controls stay open");
  }

  /// <summary>The fixture's four open rows: no new stamp, a redelivery the receive refused because the stream is archived here.</summary>
  [Test]
  public async Task RecordBundleAnswer_AnOpenRowHoldingFourOverlappingWindows_IsHealedByTheArchivedRefusalAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var proven = await _censusRowAsync(conn, origin, type, exhausted: false, storedLo: A_LO ^ B_LO);
    var control = await _censusRowAsync(conn, origin, type, exhausted: false, storedLo: (A_LO ^ B_LO) + 1);
    var children = new List<Guid> { await _refusedAsArchivedAsync(conn, proven), await _refusedAsArchivedAsync(conn, control) };

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, children, [16L, 17L], new RedeliveryAnswerWindow(0, 1000016), _t0.AddMinutes(5));

    await Assert.That(answer).IsNotNull();
    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([control])
      .Because($"stream {proven} is held archived here and its stored digest proves it holds the origin's events; only the "
        + "control, whose digest differs, stays open");
  }

  /// <summary>The fixture's case 2: the next audit stamps both shifted windows, the deficit is counted once, and the row heals.</summary>
  [Test]
  public async Task Stamp_BothShiftedWindowsOverTheRealRow_CountTheDeficitOnce_AndTheRowHealsAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var proven = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: A_LO ^ B_LO);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, proven);
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, A_LO, A_HI, 3)], 16, 500016);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, B_LO, B_HI, 2)], 500016, 1000016);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT deficit_events FROM wh_integrity_ledger WHERE stream_id = $1", proven))
      .IsEqualTo(5L).Because("each of the five events is missing once");

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty().Because("the stored digest is the XOR of the two windows");
  }

  /// <summary>The fixture's case 3: an audit that drills into only one window leaves [16, 500016) beside the other pair.</summary>
  [Test]
  public async Task Recheck_TheRealRowAfterOnlyOneShiftedStamp_IsStillProvenAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var proven = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: A_LO ^ B_LO);
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(
      origin, [_observation(new IntegrityRepairLedger.DivergenceKey(origin, null, type, proven), A_LO, A_HI, 3)], 16, 500016);

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty()
      .Because("[16, 500016) and [500016, 1000016) are disjoint windows of the two distinct digests, so their XOR proves the row");
  }

  /// <summary>The fixture's case 4: the floor is 0 while the rows stand, and nothing pins the seal once they heal.</summary>
  [Test]
  public async Task Floor_TheRealRowsPinTheSealAtZero_UntilTheRecheckHealsThemAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    _ = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: A_LO ^ B_LO);
    _ = await _censusRowAsync(conn, origin, type, exhausted: true, storedLo: A_LO ^ B_LO);
    await Assert.That(await _floorAsync(conn, origin)).IsEqualTo(0L).Because("precondition: the real rows pin the seal at 0");

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty()
      .Because("the rows are healed, not merely re-armed: a re-armed row is given up on again after its attempts");
    await Assert.That(await _floorAsync(conn, origin)).IsNull().Because("no other given-up row is left for the origin");
  }

  // ===== the real shape =====

  /// <summary>
  /// One real row and its stream: the consumer's lifecycle (Archived, versions 1..10), the stored bucket (five events, the
  /// given digest, carried_at set, detail rolled off) and the ledger row exactly as 979's stamp left it. The second window
  /// pair carries B, or (<paramref name="secondLo"/>, <paramref name="secondHi"/>) on its shifted window for the control
  /// whose overlapping windows differ. Returns the stream.
  /// </summary>
  private static async Task<Guid> _censusRowAsync(NpgsqlConnection conn, Guid origin, string type, bool exhausted, long storedLo,
      long secondLo = A_LO, long secondHi = A_HI) {
    var stream = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, archive_locator)
      VALUES ($1, 'TestAggregate', $2, $2, 10, 'Archived', 'test://archive/2926')
      """, stream, _t0.AddDays(-173));
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count,
        carried_at, carried_lo, carried_hi, carried_count, carried_id_lo, carried_id_hi)
      VALUES ($1, '', $2, $3, $4, $5, 5, $6, NULL, NULL, NULL, NULL, NULL)
      """, origin, type, stream, storedLo, A_HI ^ B_HI, _t0.AddDays(-15));
    await _execAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, last_repair_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit,
        exhausted_at, deficit_events, given_up_rearms,
        window_parts_from, window_parts_until, window_parts_deficit, window_parts_origin_lo, window_parts_origin_hi,
        window_parts_local_lo, window_parts_local_hi, window_parts_unhealable_at)
      VALUES ($1, '', $2, $3, $4, $5, 0, 0, $6, $7, $8, $6, $9, 0, 1000016, true,
        $10, 10, 0,
        '{0,16,500000,500016}', '{500000,500016,1000000,1000016}', '{3,3,2,2}',
        ARRAY[$11, $12, $4, $4]::bigint[], ARRAY[$13, $14, $5, $5]::bigint[],
        '{0,0,0,0}', '{0,0,0,0}', '{NULL,NULL,NULL,NULL}')
      """, origin, type, stream, B_LO, B_HI, _t0.AddMinutes(-15), _t0.AddHours(-5), exhausted ? 8 : 7, _t0.AddDays(-15),
      exhausted ? _t0.AddHours(-5) : DBNull.Value, A_LO, secondLo, A_HI, secondHi);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES ($1, 16, $2)
      ON CONFLICT (origin_service_id) DO NOTHING
      """, origin, _t0.AddHours(-13));
    return stream;
  }

  private static IntegrityReportObservation _observation(IntegrityRepairLedger.DivergenceKey key, long lo, long hi, long deficit) =>
    new(key, lo, hi, 0, 0, IsDeficit: true, DeficitEvents: deficit);

  // A redelivered child the receive refused because the stream is archived here.
  private static async Task<Guid> _refusedAsArchivedAsync(NpgsqlConnection conn, Guid stream) {
    var id = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
      VALUES ($1, 'H', $2, '{"p": {}}', '{}', NOW(), $3, true, 0)
      """, id, MESSAGE_TYPE, stream);
    await _execAsync(conn, """
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, error, failure_reason)
      VALUES ($1, $2, NOW(), 0, true, 1, 0, 0, 'repair refused: stream archived', 99)
      """, id, stream);
    return id;
  }

  private static async Task<long?> _floorAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_integrity_lowest_unresolved_floor($1, $2)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = new StreamIntegrityOptions().MaxRepairAttemptsPerBucket });
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task<List<Guid>> _streamsLeftAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_integrity_ledger WHERE origin_service_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    var left = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      left.Add(reader.GetGuid(0));
    }
    return left;
  }

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, NpgsqlConnection Conn, Guid Origin,
      string Type)> _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    var type = await _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE);
    return (coordinator, conn, TrackedGuid.New().Value, type);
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

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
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
