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
/// #2978: a consumer archived a stream and keeps its received events only as carried events, each placed at its origin's
/// position (<c>wh_unplaced_carried_events.placed_position</c>). The consumer's windowed stream-level fold read the event
/// store (and, on the echo, its archive table by origin position) only, so it counted none of them: a windowed audit over a
/// window holding some of them recorded a deficit equal to the origin's count, with the local digest 0 / 0, though this
/// service holds every one of them at exactly the origin's position. The #2969 proof healed the row, and the next audit
/// recorded it again. The windowed fold now counts the carried events placed inside the window, by the id their digest
/// counts, so the window compares equal and no row is recorded.
/// </summary>
/// <remarks>The stream is shaped as the census found it: five received events carried by the cut, each placed at the
/// origin's position, two inside the window [10, 20) and three inside [20, 30); the store holds none of them.</remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-window-counts-the-carried-events-placed-in-it</docs>
[Category("Integration")]
[Category("Shard5")]
public class ArchivedCarriedWindowFoldSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.CarriedProbe, Upstream.Contracts";
  private static readonly long[] _placed = [11, 12, 25, 26, 27];
  private static readonly DateTimeOffset _t0 = new(2026, 12, 8, 23, 0, 0, TimeSpan.Zero);

  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task Consumer_TheWindowedChunkFold_CountsTheCarriedEventsPlacedInsideTheWindow_ByTheirPlacedPositionsAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);

    var first = await coordinator.ComputeStreamDigestsForChunkAsync(origin, [stream], 10, 20, TimeSpan.Zero);
    var second = await coordinator.ComputeStreamDigestsForChunkAsync(origin, [stream], 20, 30, TimeSpan.Zero);

    await Assert.That(first).IsNotNull();
    await Assert.That(first!.Select(_shape)).IsEquivalentTo([await _expectedAsync(conn, stream, type, events[..2])])
      .Because("the two carried events placed at 11 and 12 are held here at the origin's positions inside [10, 20)");
    await Assert.That(second!.Select(_shape)).IsEquivalentTo([await _expectedAsync(conn, stream, type, events[2..])])
      .Because("the three placed at 25, 26 and 27 are held inside [20, 30)");
  }

  [Test]
  public async Task Consumer_TheChunkFoldCountingArchivedHistory_CountsTheCarriedEventsPlacedInsideTheWindowAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);

    var fold = await coordinator.ComputeStreamDigestsForChunkCountingArchivedAsync(origin, [stream], 20, 30, TimeSpan.Zero);

    await Assert.That(fold).IsNotNull();
    await Assert.That(fold!.Unfoldable).IsEmpty().Because("a stream archived to the table with its carried events placed folds by window");
    await Assert.That(fold.Digests.Select(_shape)).IsEquivalentTo([await _expectedAsync(conn, stream, type, events[2..])])
      .Because("the echo's fold counts the carried events placed inside the window as the plain windowed fold does");
  }

  [Test]
  public async Task Consumer_TheWindowedFold_LeavesOutCarriedEventsNotPlaced_PlacedOutsideTheWindow_OrOfAnotherOriginOrStreamAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    // Not placed yet, of another origin, and of a stream the chunk does not name: none of them is this window's.
    await _carryAsync(conn, TrackedGuid.New().Value, origin, type, stream, placedPosition: null);
    await _carryAsync(conn, TrackedGuid.New().Value, TrackedGuid.New().Value, type, stream, placedPosition: 13);
    await _carryAsync(conn, TrackedGuid.New().Value, origin, type, TrackedGuid.New().Value, placedPosition: 14);

    var fold = await coordinator.ComputeStreamDigestsForChunkAsync(origin, [stream], 10, 20, TimeSpan.Zero);
    var counting = await coordinator.ComputeStreamDigestsForChunkCountingArchivedAsync(origin, [stream], 10, 20, TimeSpan.Zero);

    var expected = await _expectedAsync(conn, stream, type, events[..2]);
    await Assert.That(fold!.Select(_shape)).IsEquivalentTo([expected])
      .Because("only this origin's carried events of the named stream placed inside the window count");
    await Assert.That(counting!.Digests.Select(_shape)).IsEquivalentTo([expected]);
  }

  [Test]
  public async Task Consumer_TheWindowedFold_LeavesOutACarriedEventReceivedInsideTheSettleWindowAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);
    // Received a minute ago and placed at 13: the origin's settled fold cannot count it yet either.
    await _carryAsync(conn, TrackedGuid.New().Value, origin, type, stream, placedPosition: 13, receivedAt: (await DatabaseClock.NowAsync(conn)).AddMinutes(-1));

    var fold = await coordinator.ComputeStreamDigestsForChunkAsync(origin, [stream], 10, 20, TimeSpan.FromMinutes(10));
    var counting = await coordinator.ComputeStreamDigestsForChunkCountingArchivedAsync(origin, [stream], 10, 20, TimeSpan.FromMinutes(10));

    var expected = await _expectedAsync(conn, stream, type, events[..2]);
    await Assert.That(fold!.Select(_shape)).IsEquivalentTo([expected])
      .Because("a carried event is settled by when it was received, as the stored event it was");
    await Assert.That(counting!.Digests.Select(_shape)).IsEquivalentTo([expected]);
  }

  [Test]
  public async Task Consumer_TheWholeHistoryFold_CountsTheCarriedEventsOnce_ByTheCutsCarriedDigest_NotAgainByTheirPlacesAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (stream, events) = await _archivedStreamAsync(conn, origin, type);

    var fold = await coordinator.ComputeStreamDigestsForChunkAsync(origin, [stream], null, null, TimeSpan.Zero);

    await Assert.That(fold!.Select(d => (d.StreamId, d.DigestLo, d.DigestHi, d.EventCount)))
      .IsEquivalentTo([(stream, (await _digestAsync(conn, events)).Lo, (await _digestAsync(conn, events)).Hi, 5)])
      .Because("a fold of the whole history counts what the cut carried from the bucket, so the placed events are not added twice");
  }

  // ===== the shape =====

  private static (Guid Stream, string Type, long Lo, long Hi, int Count, long? IdLo, long? IdHi) _shape(StreamDigest d) =>
    (d.StreamId, d.EventType, d.DigestLo, d.DigestHi, d.EventCount, d.IdLo, d.IdHi);

  private static async Task<(Guid, string, long, long, int, long?, long?)> _expectedAsync(
      NpgsqlConnection conn, Guid stream, string type, Guid[] events) {
    var (lo, hi) = await _digestAsync(conn, events);
    var (idLo, idHi) = await _digestAsync(conn, events, lane: 2);
    return (stream, type, lo, hi, events.Length, idLo, idHi);
  }

  /// <summary>
  /// A stream archived here whose five received events are carried, each placed at the origin's position, and whose stored
  /// bucket keeps the whole stream's digest as the cut carried it. Returns the stream and its events in position order.
  /// </summary>
  private static async Task<(Guid Stream, Guid[] Events)> _archivedStreamAsync(NpgsqlConnection conn, Guid origin, string type) {
    var stream = TrackedGuid.New().Value;
    var events = _placed.Select(_ => TrackedGuid.New().Value).ToArray();
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, archive_locator)
      VALUES ($1, 'CarriedProbe', $2, $2, 5, 'Archived', 'test://archive/2978')
      """, stream, _t0.AddDays(-60));
    for (var i = 0; i < events.Length; i++) {
      await _carryAsync(conn, events[i], origin, type, stream, _placed[i]);
    }
    var (lo, hi) = await _digestAsync(conn, events);
    var (idLo, idHi) = await _digestAsync(conn, events, lane: 2);
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count,
        id_lo, id_hi, carried_at, carried_lo, carried_hi, carried_count, carried_id_lo, carried_id_hi)
      VALUES ($1, '', $2, $3, $4, $5, 5, $6, $7, $8, $4, $5, 5, $6, $7)
      """, origin, type, stream, lo, hi, idLo, idHi, _t0.AddDays(-3));
    return (stream, events);
  }

  private static Task _carryAsync(NpgsqlConnection conn, Guid eventId, Guid origin, string type, Guid stream, long? placedPosition,
      DateTimeOffset? receivedAt = null) =>
    _execAsync(conn, """
      INSERT INTO wh_unplaced_carried_events
        (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at, placed_position, placed_at)
      VALUES ($1, $1, $2, '', $3, $4, $5, $6, $7, $8)
      """, eventId, origin, type, stream, receivedAt ?? _t0.AddDays(-60), _t0.AddDays(-3),
      (object?)placedPosition ?? DBNull.Value, placedPosition is null ? DBNull.Value : _t0.AddDays(-2));

  private static async Task<(long Lo, long Hi)> _digestAsync(NpgsqlConnection conn, Guid[] events, int lane = 0) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT bit_xor(_wh_digest_lane(e, $2)), bit_xor(_wh_digest_lane(e, $2 + 1)) FROM unnest($1::uuid[]) AS e";
    cmd.Parameters.Add(new NpgsqlParameter { Value = events });
    cmd.Parameters.Add(new NpgsqlParameter { Value = lane });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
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
