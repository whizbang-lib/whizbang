// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3034: a stream-level window counts the history each side holds only in its archive. An origin archives a whole stream
/// without waiting for its consumers by default; a consumer missing an event of it mismatched the window at type level,
/// where sealed epochs keep what a cut removed, while the stream-level drill-down left archived history out, found no
/// stream to repair, and the consumer's seal stayed below the epoch for good. The origin's fold now counts its archived
/// events by position (the archive table, and an object store's indexed positions where the index accounts for every
/// event the cut carried), and the consumer's fold counts what it holds archived from the origin the same way.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1221_AStreamLevelWindowCountsArchivedHistory.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
[Category("Integration")]
[Category("Shard2")]
public class ArchivedHistoryStreamWindowSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.ArchivedProbe, Contracts";
  private const int FLAG_AT_MOST_ONCE = 32;
  private const int FLAG_SUPERSEDING = 128;

  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>Appends an event to a stream at the next position, as the given lane holds it, two hours old.</summary>
  private static async Task<(Guid Id, long Position)> _appendAsync(NpgsqlConnection conn, Guid stream, Guid? origin = null,
      long? originPosition = null, int flags = 0) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES (@id, @stream, @stream, 'Probe', @type, jsonb_build_object('t', 'tenant-a'),
              (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = @stream),
              nextval('wh_commit_seq'), @flags, NOW() - INTERVAL '2 hours', @origin, @oseq)
      RETURNING commit_sequence
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("type", TYPE);
    cmd.Parameters.AddWithValue(nameof(flags), flags);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(origin), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("oseq", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)originPosition ?? DBNull.Value });
    var position = (long)(await cmd.ExecuteScalarAsync())!;
    return (id, position);
  }

  private async Task _archiveAsync(Guid stream) {
    var result = await new PostgresTableArchiveStore(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }).WriteAsync(ArchiveBatch.WholeStream(stream));
    if (result.Status != ArchiveStatus.ARCHIVED) {
      throw new InvalidOperationException($"precondition: the stream was not archived: {result.Status}");
    }
  }

  /// <summary>Moves a stream's table archive to an "object store", as an offload leaves it: a manifest row, the events'
  /// indexed positions, and no table rows.</summary>
  private static async Task _offloadAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation, positions_indexed)
      SELECT stream_id, MIN(version), MAX(version), COUNT(*), 'memory://' || stream_id, 1, 'x', 0, true FROM wh_event_archive WHERE stream_id = @s GROUP BY stream_id;
      INSERT INTO wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
      SELECT a.event_id, a.stream_id, (SELECT MIN(version) FROM wh_event_archive WHERE stream_id = @s), a.commit_sequence, a.scope ->> 't', a.event_type
      FROM wh_event_archive a WHERE a.stream_id = @s;
      DELETE FROM wh_event_archive WHERE stream_id = @s;
      """;
    cmd.Parameters.AddWithValue("s", stream);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteScalarAsync();
  }

  private static async Task<long> _laneAsync(NpgsqlConnection conn, params Guid[] events) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(bit_xor(_wh_digest_lane(e, 0)), 0) FROM unnest(@ids) AS e";
    cmd.Parameters.AddWithValue("ids", events);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<List<(Guid Stream, long Lo, int Count)>> _originWindowAsync(
      NpgsqlConnection conn, string function, long since, long until) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT stream_id, digest_lo, event_count FROM {function}(NULL, ARRAY[@t], @since, @until, NULL, 100, NOW(), 0)";
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue(nameof(since), since);
    cmd.Parameters.AddWithValue(nameof(until), until);
    var rows = new List<(Guid, long, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetInt64(1), reader.GetInt32(2)));
    }
    return rows;
  }

  [Test]
  public async Task Origin_AStreamArchivedToTheTable_IsCountedInTheWindow_WhereTheLiveFoldLeavesItOutAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (firstId, firstPosition) = await _appendAsync(conn, stream);
    var (secondId, secondPosition) = await _appendAsync(conn, stream);
    await _archiveAsync(stream);
    var since = firstPosition;
    var until = secondPosition + 1;

    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window", since, until)).IsEmpty()
      .Because("precondition: the live fold leaves archived history out");
    var counted = await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", since, until);

    await Assert.That(counted).IsEquivalentTo([(stream, await _laneAsync(conn, firstId, secondId), 2)])
      .Because("the stream's archived events are counted at their positions, folded as every digest fold folds them");
  }

  [Test]
  public async Task Origin_ArchivedEventsTheDigestsLeaveOut_AreNotCountedAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (countedId, countedPosition) = await _appendAsync(conn, stream);
    var (_, atMostOncePosition) = await _appendAsync(conn, stream, flags: FLAG_AT_MOST_ONCE);
    await _archiveAsync(stream);

    var window = await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", countedPosition, atMostOncePosition + 1);

    await Assert.That(window).IsEquivalentTo([(stream, await _laneAsync(conn, countedId), 1)]);
  }

  [Test]
  public async Task Origin_AStreamWithASupersedingEventInItsArchive_IsCountedLiveOnly_AsBeforeAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (_, firstPosition) = await _appendAsync(conn, stream);
    var (_, supersedingPosition) = await _appendAsync(conn, stream, flags: FLAG_SUPERSEDING);
    await _archiveAsync(stream);

    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", firstPosition, supersedingPosition + 1))
      .IsEmpty().Because("a superseding event counts as its key's slot, which its archive row cannot say");
  }

  [Test]
  public async Task Origin_AStreamArchivedToAnObjectStore_IsCountedByItsIndexedPositions_WhenTheyAccountForWhatTheCutCarriedAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (firstId, firstPosition) = await _appendAsync(conn, stream);
    var (secondId, secondPosition) = await _appendAsync(conn, stream);
    await _archiveAsync(stream);
    await _offloadAsync(conn, stream);

    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", firstPosition, secondPosition + 1))
      .IsEquivalentTo([(stream, await _laneAsync(conn, firstId, secondId), 2)]);
  }

  /// <summary>
  /// #3037: a roll-off clears the carried count, not what the cut carried. The bucket's stored digest without its live
  /// events is what the cut removed (#2927), so an object archive whose index accounts for that is still counted.
  /// </summary>
  [Test]
  public async Task Origin_AnObjectArchiveWhoseCarriedDetailRolledOff_IsStillCountedByItsIndexedPositionsAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (firstId, firstPosition) = await _appendAsync(conn, stream);
    var (secondId, secondPosition) = await _appendAsync(conn, stream);
    await _archiveAsync(stream);
    await _offloadAsync(conn, stream);
    await _executeAsync(conn, "UPDATE wh_stream_digests SET carried_at = NOW() - INTERVAL '15 days' WHERE stream_id = @s", ("s", stream));
    await _executeAsync(conn, "SELECT wh_roll_off_carried_detail(INTERVAL '14 days', 100)");

    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", firstPosition, secondPosition + 1))
      .IsEquivalentTo([(stream, await _laneAsync(conn, firstId, secondId), 2)])
      .Because("the rolled-off bucket still carries both events, and the index holds exactly those");
  }

  /// <summary>
  /// #3052: a purge keeps the position of each event this service wrote that it removes (1175), and the stream's bucket
  /// carries them. The window counts them there, so a consumer missing one is named a deficit, not left out.
  /// </summary>
  [Test]
  public async Task Origin_AStreamPurgedWithItsPositionsKept_IsCountedInTheWindowAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (firstId, firstPosition) = await _appendAsync(conn, stream);
    var (secondId, secondPosition) = await _appendAsync(conn, stream);
    await _executeAsync(conn, "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'test', 'test')",
      ("s", new[] { stream }), ("p", TrackedGuid.New().Value));

    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window", firstPosition, secondPosition + 1))
      .IsEmpty().Because("precondition: the live fold no longer holds the purged stream");
    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", firstPosition, secondPosition + 1))
      .IsEquivalentTo([(stream, await _laneAsync(conn, firstId, secondId), 2)]);
  }

  /// <summary>
  /// #3052: a named ask (a ledger re-check) that counts archived history is answered for its streams alone, each counted as
  /// a drill-down page counts it: a purged stream at its kept positions, an archived one from its archive, a live one live.
  /// </summary>
  [Test]
  public async Task Origin_ANamedAskCountingArchivedHistory_CountsTheNamedStreamsAloneAsync() {
    await using var conn = await _openAsync();
    var (purged, archived, live, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (p1Id, p1Position) = await _appendAsync(conn, purged);
    var (a1Id, _) = await _appendAsync(conn, archived);
    var (l1Id, _) = await _appendAsync(conn, live);
    var (_, o1Position) = await _appendAsync(conn, other);
    await _executeAsync(conn, "SELECT count(*) FROM wh_purge_streams(@s, false, @p, 0, 'test', 'test')",
      ("s", new[] { purged }), ("p", TrackedGuid.New().Value));
    await _archiveAsync(archived);
    await using var ctx = CreateDbContext();

    var answer = await _coordinator(ctx).ComputeStreamDigestsWindowedForStreamsCountingArchivedAsync(
      [TYPE], p1Position, o1Position + 1, [purged, archived, live], TimeSpan.Zero);

    await Assert.That(answer!.Digests.Select(d => (d.StreamId, d.DigestLo, d.EventCount)))
      .IsEquivalentTo([(purged, await _laneAsync(conn, p1Id), 1), (archived, await _laneAsync(conn, a1Id), 1),
        (live, await _laneAsync(conn, l1Id), 1)])
      .Because("each named stream is counted, the one not named is not");
    await Assert.That(answer.ComputedThrough).IsEqualTo(o1Position + 1);
  }

  [Test]
  public async Task Origin_AnObjectArchiveWhoseIndexHoldsAnEventTheCutDidNotCarry_IsNotCountedAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var (_, firstPosition) = await _appendAsync(conn, stream);
    var (_, atMostOncePosition) = await _appendAsync(conn, stream, flags: FLAG_AT_MOST_ONCE);
    await _archiveAsync(stream);
    await _offloadAsync(conn, stream);

    await Assert.That(await _originWindowAsync(conn, "wh_compute_stream_digests_window_archived", firstPosition, atMostOncePosition + 1))
      .IsEmpty().Because("the index keeps no flags, so a stream it holds an uncounted event of cannot be folded by window");
  }

  [Test]
  public async Task Consumer_TheChunkFold_CountsReceivedHistoryHeldInTheArchiveTable_AndNamesStreamsItCannotFoldAsync() {
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var origin = TrackedGuid.New().Value;
    var archived = TrackedGuid.New().Value;
    var objectArchived = TrackedGuid.New().Value;
    var live = TrackedGuid.New().Value;
    var (a1Id, _) = await _appendAsync(conn, archived, origin, originPosition: 11);
    var (a2Id, _) = await _appendAsync(conn, archived, origin, originPosition: 12);
    _ = await _appendAsync(conn, archived, origin, originPosition: 31);   // outside the window
    await _archiveAsync(archived);
    _ = await _appendAsync(conn, objectArchived, origin, originPosition: 13);
    await _archiveAsync(objectArchived);
    await _offloadAsync(conn, objectArchived);
    var (l1Id, _) = await _appendAsync(conn, live, origin, originPosition: 14);

    var fold = await _coordinator(ctx).ComputeStreamDigestsForChunkCountingArchivedAsync(
      origin, [archived, objectArchived, live], 10, 20, TimeSpan.Zero);

    await Assert.That(fold).IsNotNull();
    await Assert.That(fold!.Digests.Select(d => (d.StreamId, d.DigestLo, d.EventCount))).IsEquivalentTo([
      (archived, await _laneAsync(conn, a1Id, a2Id), 2), (live, await _laneAsync(conn, l1Id), 1)]);
    await Assert.That(fold.Unfoldable).IsEquivalentTo([objectArchived])
      .Because("a received event archived to an object store keeps no position index, so neither side compares its stream");
  }

  [Test]
  public async Task Consumer_AStreamWhoseArchiveHoldsAnEventWithNeitherOriginNorPosition_IsNamedUnfoldableAsync() {
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var origin = TrackedGuid.New().Value;
    var placeless = TrackedGuid.New().Value;
    var archived = TrackedGuid.New().Value;
    var (p1Id, _) = await _appendAsync(conn, placeless, origin, originPosition: 11);
    _ = await _appendAsync(conn, placeless, origin, originPosition: 12);
    await _archiveAsync(placeless);
    // #3054: the first event as a prefix truncate's archive left it before migration 1277: nothing of its place.
    await _executeAsync(conn, """
      UPDATE wh_event_archive SET origin_service_id = NULL, origin_commit_sequence = NULL, commit_sequence = NULL, flags = NULL
      WHERE event_id = @e
      """, ("e", p1Id));
    var (a1Id, _) = await _appendAsync(conn, archived, origin, originPosition: 13);
    await _archiveAsync(archived);

    var fold = await _coordinator(ctx).ComputeStreamDigestsForChunkCountingArchivedAsync(
      origin, [placeless, archived], 10, 20, TimeSpan.Zero);

    await Assert.That(fold).IsNotNull();
    await Assert.That(fold!.Digests.Select(d => (d.StreamId, d.DigestLo, d.EventCount))).IsEquivalentTo([
      (archived, await _laneAsync(conn, a1Id), 1)]);
    await Assert.That(fold.Unfoldable).IsEquivalentTo([placeless])
      .Because("an archived event with neither an origin nor a position cannot be placed in a window, and it is held here, "
        + "so counting the stream would read a deficit no repair can fill");
  }

  [Test]
  public async Task Origin_TheCoordinator_FoldsThroughTheArchivedWindow_AndSaysItCountsArchivedHistoryAsync() {
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var stream = TrackedGuid.New().Value;
    var (_, firstPosition) = await _appendAsync(conn, stream);
    await _archiveAsync(stream);
    var coordinator = _coordinator(ctx);

    var page = await coordinator.ComputeStreamDigestsWindowedCountingArchivedAsync(
      [TYPE], firstPosition, firstPosition + 1, null, 100, TimeSpan.Zero);

    await Assert.That(coordinator.CountsArchivedHistoryInWindows).IsTrue();
    await Assert.That(page!.Digests.Select(d => d.StreamId)).IsEquivalentTo([stream]);
    await Assert.That(page.ComputedThrough).IsEqualTo(firstPosition + 1);
  }
}
