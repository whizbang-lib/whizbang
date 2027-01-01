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
/// #2927, against the real store: an origin records each stream cut that carried no digest (made before cuts carried
/// theirs, 460) with the version it reached, announces those floors while the cut stands, and a consumer folds its own
/// events of such a stream at or below the floor exactly as its comparison folds count them, so it can leave them out.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1033_AnOriginAnnouncesTheCutsItCouldNotCarry.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("UncarriedCuts")]   // the record reads every lifecycle row of the shared schema
public class IntegrityUncarriedCutSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.PermissionGrantedEvent, Upstream.Contracts";
  private readonly List<WorkCoordinationDbContext> _contexts = [];
  private readonly List<NpgsqlConnection> _connections = [];

  [Test]
  public async Task Record_ACutThatCarriedNothing_IsRecordedWithItsFloor_AndACarriedOneIsNotAsync() {
    var (_, conn) = await _arrangeAsync();
    var truncated = await _lifecycleAsync(conn, truncatedThrough: 50);
    var carried = await _lifecycleAsync(conn, truncatedThrough: 30);
    var archivedWhole = await _lifecycleAsync(conn, state: "Archived", lastVersion: 12);
    var archivedPrefix = await _lifecycleAsync(conn, lastVersion: 40);
    await _execAsync(conn, """
      INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation)
      VALUES ($1, 1, 20, 20, 'test://a', 1, 'x', 0)
      """, archivedPrefix);
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, carried_at)
      VALUES ($1, '', 'T', $2, 1, 1, 1, NOW())
      """, Guid.Empty, carried);

    var (recorded, _) = await _recordAsync(conn);
    await _execAsync(conn, "UPDATE wh_stream_lifecycle SET truncated_through_version = 55 WHERE stream_id = $1", truncated);
    _ = await _recordAsync(conn);

    await Assert.That(recorded).IsGreaterThanOrEqualTo(3);
    await Assert.That(await _floorAsync(conn, truncated)).IsEqualTo(55L).Because("a floor only rises, and the record runs again idempotently");
    await Assert.That(await _floorAsync(conn, archivedWhole)).IsEqualTo(12L).Because("a stream archived whole is cut through its last version");
    await Assert.That(await _floorAsync(conn, archivedPrefix)).IsEqualTo(20L).Because("the manifest says how far the archive reached");
    await Assert.That(await _floorAsync(conn, carried)).IsNull()
      .Because("a cut since 460 carried its digest (carried_at stays when the detail rolls off): both sides still compare equal");
  }

  [Test]
  public async Task Record_ACutWhoseFloorNoRecordHolds_IsCountedNotRecordedAsync() {
    var (_, conn) = await _arrangeAsync();
    var noFloor = await _lifecycleAsync(conn, truncatedThrough: 0);

    var (_, unknown) = await _recordAsync(conn);

    await Assert.That(unknown).IsGreaterThanOrEqualTo(1).Because("a cut with no recorded reach cannot be announced, and is counted");
    await Assert.That(await _floorAsync(conn, noFloor)).IsNull();
  }

  [Test]
  public async Task Floors_AreAnnouncedOnlyWhileTheCutStands_ForTheStreamsAskedAsync() {
    var (coordinator, conn) = await _arrangeAsync();
    var standing = await _lifecycleAsync(conn, truncatedThrough: 50);
    var restored = await _lifecycleAsync(conn, truncatedThrough: 40);
    var archived = await _lifecycleAsync(conn, state: "Archived", lastVersion: 9);
    _ = await _recordAsync(conn);
    // The stream is restored: its lifecycle no longer records the cut, so it holds its history again.
    await _execAsync(conn, "UPDATE wh_stream_lifecycle SET truncated_through_version = NULL WHERE stream_id = $1", restored);
    IWorkCoordinator work = coordinator;

    var named = await work.IntegrityUncarriedCutFloorsAsync([standing, restored, archived], 10);
    var one = await work.IntegrityUncarriedCutFloorsAsync([standing, archived], 1);
    var every = await work.IntegrityUncarriedCutFloorsAsync(null, 10_000);

    await Assert.That(named).IsEquivalentTo([new StreamCutFloor(standing, 50), new StreamCutFloor(archived, 9)]);
    await Assert.That(one).Count().IsEqualTo(1).Because("an answer announces at most its bound");
    await Assert.That(every).Contains(new StreamCutFloor(standing, 50));
    await Assert.That(every.Any(f => f.StreamId == restored)).IsFalse();
  }

  /// <summary>
  /// #2927 (1035): each floor also names the lowest position this service still holds of the stream, so a consumer that
  /// numbers the stream its own way leaves out exactly what the cut removed; a stream cut whole holds none (null).
  /// </summary>
  [Test]
  public async Task Floors_NameTheLowestPositionTheOriginStillHolds_AndNoneForAStreamCutWholeAsync() {
    var (coordinator, conn) = await _arrangeAsync();
    var truncated = await _lifecycleAsync(conn, truncatedThrough: 50);
    var archived = await _lifecycleAsync(conn, state: "Archived", lastVersion: 9);
    _ = await _recordAsync(conn);
    // The survivors of the truncated stream, written here (no origin), and one event received from another service.
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $3, $3, 'Upstream', normalize_event_type($4), 51, 7001, 0, NOW(), NULL, NULL),
             ($2, $3, $3, 'Upstream', normalize_event_type($4), 52, 7002, 0, NOW(), NULL, NULL),
             ($5, $3, $3, 'Upstream', normalize_event_type($4), 53, 6000, 0, NOW(), $6, 5)
      """, TrackedGuid.New().Value, TrackedGuid.New().Value, truncated, MESSAGE_TYPE, TrackedGuid.New().Value, TrackedGuid.New().Value);
    IWorkCoordinator work = coordinator;

    var floors = await work.IntegrityUncarriedCutFloorsAsync([truncated, archived], 10);

    await Assert.That(floors).IsEquivalentTo([new StreamCutFloor(truncated, 50, 7001), new StreamCutFloor(archived, 9, null)])
      .Because("the lowest of this service's own events still held; an event received from another service is not this lane's");
  }

  [Test]
  public async Task CutPrefix_FoldsOnlyThisServicesEventsAtOrBelowTheFloor_SplitAsTheComparisonCountsThemAsync() {
    var (coordinator, conn) = await _arrangeAsync();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    // Versions 1..5 from the origin; version 3 is held without the origin's sequence, version 5 only by its local version.
    for (var v = 1; v <= 5; v++) {
      await _storeAsync(conn, stream, origin, version: v, originVersion: v == 5 ? null : v, originSequence: v == 3 ? null : 100 + v);
    }
    await _storeAsync(conn, stream, TrackedGuid.New().Value, version: 6, originVersion: 1, originSequence: 1);   // another origin's
    IWorkCoordinator work = coordinator;

    var windowed = await work.ComputeCutPrefixDigestsAsync(origin, [new StreamCutFloor(stream, 4)], 100, 104, TimeSpan.Zero);
    var whole = await work.ComputeCutPrefixDigestsAsync(origin, [new StreamCutFloor(stream, 5)], null, null, TimeSpan.Zero);
    var fold = await work.ComputeStreamDigestsForChunkAsync(origin, [stream], null, null, TimeSpan.Zero);

    await Assert.That(windowed!.Placed.Single().EventCount).IsEqualTo(2)
      .Because("versions 1 and 2 sit at 101 and 102 inside [100, 104); version 4 sits at 104, outside the window");
    await Assert.That(windowed.Unplaced.Single().EventCount).IsEqualTo(1).Because("version 3 is held without the origin's sequence");
    await Assert.That(whole!.Unplaced).IsEmpty().Because("a fold of the whole history places every event");
    var all = whole.Placed.Single();
    var full = fold!.Single();
    await Assert.That((all.DigestLo, all.DigestHi, all.EventCount, all.IdLo, all.IdHi))
      .IsEqualTo((full.DigestLo, full.DigestHi, full.EventCount, full.IdLo, full.IdHi))
      .Because("every one of the origin's events is at or below the floor, so the prefix is the comparison's own fold of them");
  }

  // ===== helpers =====

  private static async Task<Guid> _lifecycleAsync(
      NpgsqlConnection conn, long? truncatedThrough = null, string state = "Active", long lastVersion = 60) {
    var stream = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, truncated_through_version)
      VALUES ($1, 'TestAggregate', NOW(), NOW(), $2, $3, $4)
      """, stream, lastVersion, state, (object?)truncatedThrough ?? DBNull.Value);
    return stream;
  }

  private static async Task _storeAsync(NpgsqlConnection conn, Guid stream, Guid origin, int version, long? originVersion, long? originSequence) =>
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence, origin_stream_version)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), $4, nextval('wh_commit_seq'), 0, NOW() - INTERVAL '1 minute', $5, $6, $7)
      """, TrackedGuid.New().Value, stream, MESSAGE_TYPE, version, origin, (object?)originSequence ?? DBNull.Value,
      (object?)originVersion ?? DBNull.Value);

  private static async Task<(int Recorded, int Unknown)> _recordAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT recorded, floor_unknown FROM wh_integrity_record_uncarried_cuts()";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.GetInt32(1));
  }

  private static async Task<long?> _floorAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT through_version FROM wh_integrity_uncarried_cuts WHERE stream_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? null : (long)value;
  }

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, NpgsqlConnection Conn)> _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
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

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
