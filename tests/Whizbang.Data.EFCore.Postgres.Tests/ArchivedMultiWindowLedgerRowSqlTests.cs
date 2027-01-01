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
/// Census finding LG1, against the real ledger functions: a per-stream ledger row of a five-event stream that is archived
/// at the CONSUMER, stamped by four windowed comparisons whose windows overlap the way the census found them:
/// [0, 500000), [16, 500016), [500000, 1000000) and [500016, 1000016). Three of the stream's events sit in the first pair of
/// windows and two in the second, so each event is in two windows. The consumer's stored whole-stream digest equals the
/// XOR of the origin's two non-overlapping window digests: the consumer holds exactly what the origin has. On the census
/// such a row could never heal, double counted its deficit (10 for a 5-event stream), was refused on every redelivery
/// because the stream is archived here, and, once exhausted with a window starting at 0, pinned the seal at 0.
/// </summary>
/// <remarks>
/// Each test passes only when the ledger draws the conclusion the stored data supports. The positive control (a row whose
/// stored digest does NOT equal the combined origin digest) stays open in every test, so a fix that heals everything
/// fails.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/978_EveryRowDecisionCoversItsWholeWindow.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/979_EachWindowOfARowKeepsItsOwnState.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/797_ASealAdvancesBelowAGapRepairGaveUpOn.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class ArchivedMultiWindowLedgerRowSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.PermissionGrantedEvent, Upstream.Contracts";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

  // The origin's digests of the two non-overlapping windows; the consumer's stored whole-stream digest is their XOR.
  private const long FIRST_LO = 0x1F2E3D4C;
  private const long FIRST_HI = 0x5B6A7988;
  private const long SECOND_LO = 0x00A1B2C3;
  private const long SECOND_HI = 0x0D4E5F60;
  private const long WHOLE_LO = FIRST_LO ^ SECOND_LO;
  private const long WHOLE_HI = FIRST_HI ^ SECOND_HI;

  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task Stamp_OverlappingWindowsOfAFiveEventStream_CountTheDeficitOnceAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, key, WHOLE_LO, WHOLE_HI);

    await _stampTheCensusWindowsAsync(coordinator, origin, key);

    await Assert.That(await _scalarAsync<long>(conn, "SELECT deficit_events FROM wh_integrity_ledger WHERE stream_id = $1", key.StreamId))
      .IsEqualTo(5L)
      .Because("the stream has five events and each is missing once; two windows holding the same three events are one deficit of three");
  }

  [Test]
  public async Task Recheck_AGivenUpArchivedRowWhoseStoredDigestIsTheXorOfItsWindows_IsHealedAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (proven, control) = (new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value),
      new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value));
    await _givenUpArchivedRowsAsync(coordinator, conn, origin, proven, control);

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([control.StreamId])
      .Because("the stored whole-stream digest equals the XOR of the origin's non-overlapping window digests, so the consumer "
        + "holds what the origin has; the control's stored digest differs and stays open");
  }

  [Test]
  public async Task RecordBundleAnswer_ARefusalBecauseTheStreamIsArchivedHere_ResolvesTheRowItsStoredDigestProvesAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (proven, control) = (new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value),
      new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value));
    var children = new List<Guid>();
    foreach (var key in new[] { proven, control }) {
      await _reportAsync(coordinator, key, WHOLE_LO, WHOLE_HI);
      await _archivedWithStoredDigestAsync(conn, key, key == proven ? WHOLE_LO : WHOLE_LO + 1, WHOLE_HI);
      await _stampTheCensusWindowsAsync(coordinator, origin, key);
      children.Add(await _refusedAsArchivedAsync(conn, key.StreamId));
    }

    // The origin redelivers the stream's five events (it can); the consumer refuses every one: archived here.
    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, children, [16L, 17L], new RedeliveryAnswerWindow(0, 1000016), _t0.AddMinutes(5));

    await Assert.That(answer).IsNotNull();
    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([control.StreamId])
      .Because("the redelivery was refused because the consumer already holds the stream archived, and its stored digest "
        + "proves it holds the origin's events; only the control, whose digest differs, stays open");
  }

  [Test]
  public async Task Floor_AnExhaustedArchivedRowStartingAtZero_ThatItsStoredDigestProves_DoesNotPinTheSealAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var proven = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAsync(coordinator, proven, WHOLE_LO, WHOLE_HI);
    await _archivedWithStoredDigestAsync(conn, proven, WHOLE_LO, WHOLE_HI);
    await _stampTheCensusWindowsAsync(coordinator, origin, proven);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET exhausted_at = $1, repair_attempts = 10 WHERE origin_service_id = $2",
      _t0, origin);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES ($1, 16, $2)
      ON CONFLICT (origin_service_id) DO UPDATE SET sealed_through = 16
      """, origin, _t0);
    var pinnedAt = await _floorAsync(conn, origin);
    await Assert.That(pinnedAt).IsEqualTo(0L).Because("precondition: the census shape, an exhausted row with window_from 0, pins at 0");

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _floorAsync(conn, origin)).IsNull()
      .Because("a given-up row whose own stored data proves it is not a gap; after the re-check nothing pins the seal");
  }

  // ===== the census shape =====

  /// <summary>Four windowed comparisons, as on the census: two overlapping windows over the stream's first three events,
  /// two over its last two.</summary>
  private static async Task _stampTheCensusWindowsAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin, IntegrityRepairLedger.DivergenceKey key) {
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, FIRST_LO, FIRST_HI, 3)], 0, 500000);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, FIRST_LO, FIRST_HI, 3)], 16, 500016);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, SECOND_LO, SECOND_HI, 2)], 500000, 1000000);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, SECOND_LO, SECOND_HI, 2)], 500016, 1000016);
  }

  private static async Task _givenUpArchivedRowsAsync(EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, NpgsqlConnection conn,
      Guid origin, IntegrityRepairLedger.DivergenceKey proven, IntegrityRepairLedger.DivergenceKey control) {
    foreach (var key in new[] { proven, control }) {
      await _reportAsync(coordinator, key, WHOLE_LO, WHOLE_HI);
      await _archivedWithStoredDigestAsync(conn, key, key == proven ? WHOLE_LO : WHOLE_LO + 1, WHOLE_HI);
      await _stampTheCensusWindowsAsync(coordinator, origin, key);
    }
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET exhausted_at = $1, repair_attempts = 10 WHERE origin_service_id = $2",
      _t0, origin);
  }

  private static IntegrityReportObservation _observation(IntegrityRepairLedger.DivergenceKey key, long lo, long hi, long deficit) =>
    new(key, lo, hi, 0, 0, IsDeficit: true, DeficitEvents: deficit);

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, long originLo, long originHi) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, originLo, originHi, 0, 0, IsDeficit: true, DeficitEvents: 5)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  // The stream is archived here, and this service's stored digest of the whole stream is (lo, hi) over its five events.
  private static async Task _archivedWithStoredDigestAsync(NpgsqlConnection conn, IntegrityRepairLedger.DivergenceKey key, long lo, long hi) {
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'TestAggregate', $2, $2, 5, 'Archived')
      """, key.StreamId, _t0);
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES ($1, '', $2, $3, $4, $5, 5)
      """, key.OriginServiceId, key.EventType, key.StreamId, lo, hi);
  }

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
