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
/// #2969, the sibling of #2926: a consumer archived a stream and keeps its events only as carried events, each placed at
/// its origin's position (<c>wh_unplaced_carried_events.placed_position</c>). A windowed audit over a window that holds
/// only some of the stream's events records a deficit (the consumer's fold of the window counts none of the carried
/// events), every redelivery is refused because the stream is archived here, and the stored-digest proof compared this
/// service's digest of the WHOLE stream with the origin's digest of the WINDOW: equal only when the window happens to hold
/// the whole stream. The row exhausted with its window starting at 0 and pinned the seal there. The proof now also holds
/// when, for every window of the row, the events this service holds inside it (stored, or carried and placed there) fold to
/// the origin's digest of that window.
/// </summary>
/// <remarks>The stream is shaped as the census found it: five carried events placed at the origin's commit sequences
/// 71,110, 71,178, 429,109, 609,740 and 627,131, a row over [0, 500000) holding three of them, deficit 3.</remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1173_AnArchivedRowIsProvenByTheEventsPlacedInItsWindows.sql</code-under-test>
/// <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
[Category("Integration")]
[Category("Shard5")]
public class ArchivedPartialWindowLedgerRowSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.CustomFieldPermissionGranted, Upstream.Contracts";
  private static readonly long[] _placed = [71_110, 71_178, 429_109, 609_740, 627_131];
  private static readonly DateTimeOffset _t0 = new(2026, 12, 8, 23, 0, 0, TimeSpan.Zero);

  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task Recheck_AGivenUpRowOverAWindowHoldingPartOfAnArchivedStream_IsProvenByTheEventsPlacedInItAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    await _rowAsync(conn, origin, type, stream, events[..3], exhausted: true);

    await _claimAsync(coordinator, origin);

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty()
      .Because("the three events placed in [0, 500000) fold to the origin's digest of the window: nothing in it is missing");
  }

  [Test]
  public async Task RecordBundleAnswer_AnOpenRowOverPartOfAnArchivedStream_IsHealedByTheArchivedRefusalAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    await _rowAsync(conn, origin, type, stream, events[..3], exhausted: false);
    var child = await _refusedAsArchivedAsync(conn, stream);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [child], [_placed[0]], new RedeliveryAnswerWindow(0, 500_000), _t0.AddMinutes(5));

    await Assert.That(answer).IsNotNull();
    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty()
      .Because("the refused redelivery of a stream archived here reaches the same proof, so the open row is healed too");
  }

  [Test]
  public async Task Recheck_ARowWhoseWindowHoldsAnEventThisServiceNeverPlacedThere_StaysAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    // The origin counts a fourth event in the window that this service does not hold: a genuine gap.
    var missing = TrackedGuid.New().Value;
    await _rowAsync(conn, origin, type, stream, [.. events[..3], missing], exhausted: true);

    await _claimAsync(coordinator, origin);

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([stream])
      .Because("the window's held events fold to three of the origin's four: an event is really missing, so nothing is proven");
  }

  [Test]
  public async Task Recheck_ARowOverTwoWindowsHoldingPartOfTheStream_IsProvenWhenEachWindowsPlacedEventsFoldToItsDigestAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    await _rowAsync(conn, origin, type, stream, events[..2], exhausted: true);
    // The row's two windows, [0, 100000) with the events at 71,110 and 71,178 and [400000, 500000) with the one at 429,109:
    // together three of the stream's five, so the stored digest of the whole stream is neither of them nor their XOR.
    var (aLo, aHi) = await _digestAsync(conn, events[..2]);
    var (bLo, bHi) = await _digestAsync(conn, events[2..3]);
    await _execAsync(conn, """
      UPDATE wh_integrity_ledger
      SET window_from = 0, window_until = 500000, window_lo = NULL, window_hi = NULL, deficit_events = 3,
          window_parts_from = '{0,400000}', window_parts_until = '{100000,500000}', window_parts_deficit = '{2,1}',
          window_parts_origin_lo = ARRAY[$2, $4]::bigint[], window_parts_origin_hi = ARRAY[$3, $5]::bigint[],
          window_parts_local_lo = '{0,0}', window_parts_local_hi = '{0,0}', window_parts_unhealable_at = '{NULL,NULL}'
      WHERE stream_id = $1
      """, stream, aLo, aHi, bLo, bHi);

    await _claimAsync(coordinator, origin);

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty()
      .Because("each window's placed events fold to that window's origin digest, though the windows hold part of the stream");
  }

  [Test]
  public async Task Recheck_AWindowWhoseOriginDigestIsZero_ProvesNothing_EvenWhereThisServiceHoldsNothingEitherAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    await _rowAsync(conn, origin, type, stream, events[..3], exhausted: true);
    // A window recorded with an origin digest of zero: the origin counted nothing there, and nor does this service.
    await _execAsync(conn, """
      UPDATE wh_integrity_ledger
      SET window_from = 700000, window_until = 800000, window_lo = 0, window_hi = 0,
          window_parts_from = '{700000}', window_parts_until = '{800000}', window_parts_origin_lo = '{0}', window_parts_origin_hi = '{0}'
      WHERE stream_id = $1
      """, stream);

    await _claimAsync(coordinator, origin);

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([stream])
      .Because("a zero digest records no event: an empty fold equal to it says nothing about what the row reported (974's rule)");
  }

  [Test]
  public async Task Floor_TheRowPinsTheSealAtZero_UntilTheRecheckProvesItAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    await _rowAsync(conn, origin, type, stream, events[..3], exhausted: true);
    await Assert.That(await _floorAsync(conn, origin)).IsEqualTo(0L).Because("precondition: the row pins the seal at 0");

    await _claimAsync(coordinator, origin);

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEmpty()
      .Because("the row is healed, not merely re-armed: a re-armed row is given up on again after its attempts");
    await Assert.That(await _floorAsync(conn, origin)).IsNull();
  }

  // ===== the real shape =====

  /// <summary>
  /// A stream archived here whose five received events are carried, each placed at the origin's position, and whose stored
  /// bucket keeps the whole stream's digest. Returns the stream and its events in position order.
  /// </summary>
  private static async Task<(Guid Stream, Guid[] Events)> _archivedStreamAsync(NpgsqlConnection conn, Guid origin, string type) {
    var stream = TrackedGuid.New().Value;
    var events = _placed.Select(_ => TrackedGuid.New().Value).ToArray();
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, archive_locator)
      VALUES ($1, 'EventAudited', $2, $2, 10, 'Archived', 'test://archive/2969')
      """, stream, _t0.AddDays(-60));
    for (var i = 0; i < events.Length; i++) {
      await _execAsync(conn, """
        INSERT INTO wh_unplaced_carried_events
          (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at, placed_position, placed_at)
        VALUES ($1, $1, $2, '', $3, $4, $5, $6, $7, $8)
        """, events[i], origin, type, stream, _t0.AddDays(-60), _t0.AddDays(-3), _placed[i], _t0.AddDays(-2));
    }
    var (lo, hi) = await _digestAsync(conn, events);
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count,
        carried_at, carried_lo, carried_hi, carried_count)
      VALUES ($1, '', $2, $3, $4, $5, 5, $6, $4, $5, 5)
      """, origin, type, stream, lo, hi, _t0.AddDays(-3));
    return (stream, events);
  }

  /// <summary>A row a single windowed comparison over [0, 500000) recorded: the origin's digest of the window is that of
  /// <paramref name="originEvents"/>, this service's fold of it is empty, four attempts spent (or exhausted).</summary>
  private static async Task _rowAsync(NpgsqlConnection conn, Guid origin, string type, Guid stream, Guid[] originEvents, bool exhausted) {
    var (lo, hi) = await _digestAsync(conn, originEvents);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, last_repair_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, window_lo, window_hi,
        is_deficit, exhausted_at, deficit_events, given_up_rearms,
        window_parts_from, window_parts_until, window_parts_deficit, window_parts_origin_lo, window_parts_origin_hi,
        window_parts_local_lo, window_parts_local_hi, window_parts_unhealable_at)
      VALUES ($1, '', $2, $3, $4, $5, 0, 0, $6, $7, $8, $6, $6, 0, 500000, $4, $5,
        true, $9, $10, 0,
        '{0}', '{500000}', ARRAY[$10]::bigint[], ARRAY[$4]::bigint[], ARRAY[$5]::bigint[], '{0}', '{0}', '{NULL}')
      """, origin, type, stream, lo, hi, _t0.AddHours(-3), _t0.AddHours(-2), exhausted ? 8 : 4,
      exhausted ? _t0.AddHours(-2) : DBNull.Value, (long)originEvents.Length);
  }

  private static async Task<(long Lo, long Hi)> _digestAsync(NpgsqlConnection conn, Guid[] events) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT bit_xor(_wh_digest_lane(e, 0)), bit_xor(_wh_digest_lane(e, 1)) FROM unnest($1::uuid[]) AS e";
    cmd.Parameters.Add(new NpgsqlParameter { Value = events });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin) =>
    coordinator.IntegrityClaimLedgerRecheckAsync([origin], _t0, _t0, 50, IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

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
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT normalize_event_type($1)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = MESSAGE_TYPE });
    var type = (string)(await cmd.ExecuteScalarAsync())!;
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
}
