// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3074, the epoch half of #3072: a restore before 1255 left each restored event counted as removed in the epoch its
/// removal sat in when its stream was cut: epoch -1 for an event cut without its origin's position, the epoch a placement
/// moved it to otherwise. The doubled-bucket repair takes the second count out of the bucket and records the events it
/// folded out; it never guesses their epoch from the position they hold now, which the fill may have given them after the
/// restore. A per-group give-back then decides, by digest, where each one's removal sits and verifies every epoch it
/// touches against what the store records there; a group it cannot decide is rebuilt from the archive.
/// </summary>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
public partial class CutsCarryTheirDigestSqlTests {
  private const int WIDTH = 10;

  [Test]
  public async Task ADoubledEventCutWithoutItsPosition_IsGivenBackFromTheOpenWindow_NotFromTheEpochItsPositionNowNamesAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var (restored, archived) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    var ghosts = await _receiveUnpositionedAsync(conn, origin, restored, 2);
    var placed = await _receiveUnpositionedAsync(conn, origin, archived, 2);
    await _archiveAsync(conn, restored, null);
    await _archiveAsync(conn, archived, null);
    await _placeAsync(conn, origin, placed, [3, 4]);
    var epochZero = await _removedRowAsync(conn, origin, 0);
    await _rollOffAsync(conn, restored, archived);
    await _restoreUnderTheLegacyUncarryAsync(conn, restored);
    await _positionAsync(conn, ghosts, [1, 2]);
    await Assert.That((await _removedRowAsync(conn, origin, -1)).Count).IsEqualTo(2L)
      .Because("precondition: the restored events' removal still sits at epoch -1, where their cut put it");

    await _upgradeAsync(conn);
    await Assert.That(await _repairAsync(conn, 100)).IsEquivalentTo([("repaired", restored)]);

    await Assert.That(await _removedRowAsync(conn, origin, 0)).IsEqualTo(epochZero)
      .Because("the bucket repair never takes an event out of the epoch its position names now: epoch 0 holds only the two placed events");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_unreturned_removed_events WHERE origin_service_id = @o", ("o", origin)))
      .IsEqualTo(2L).Because("it records the events it folded out, for the group's give-back");

    await Assert.That(await _giveBackAsync(conn, 100)).IsEquivalentTo([("given-back", origin, 2)]);
    await Assert.That((await _removedRowAsync(conn, origin, -1)).Count).IsEqualTo(0L)
      .Because("epoch -1 gives back exactly the two events its cut put there");
    await Assert.That(await _removedRowAsync(conn, origin, 0)).IsEqualTo(epochZero)
      .Because("epoch 0 still holds exactly the fold of the two placed events");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_unreturned_removed_events")).IsEqualTo(0L);
  }

  [Test]
  public async Task AGroupWhoseEpochsDecideByDigest_GivesEachEventBackWhereItsRemovalSits_AndVerifiesTheTotalAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var (cutUnplaced, cutThenPlaced, archived) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    var unplaced = await _receiveUnpositionedAsync(conn, origin, cutUnplaced, 1);
    var placedThenRestored = await _receiveUnpositionedAsync(conn, origin, cutThenPlaced, 1);
    var stays = await _receiveUnpositionedAsync(conn, origin, archived, 2);
    await _archiveAsync(conn, cutUnplaced, null);
    await _archiveAsync(conn, cutThenPlaced, null);
    await _archiveAsync(conn, archived, null);
    await _placeAsync(conn, origin, stays, [3, 4]);
    await _placeAsync(conn, origin, placedThenRestored, [12]);
    var epochZero = await _removedRowAsync(conn, origin, 0);
    await _rollOffAsync(conn, cutUnplaced, cutThenPlaced, archived);
    await _restoreUnderTheLegacyUncarryAsync(conn, cutUnplaced);
    await _restoreUnderTheLegacyUncarryAsync(conn, cutThenPlaced);
    await _positionAsync(conn, unplaced, [5]);
    await _positionAsync(conn, placedThenRestored, [12]);
    await _upgradeAsync(conn);
    _ = await _repairAsync(conn, 100);

    // A removed row that no longer sums with the carried parts: nothing is decided from it.
    await _executeAsync(conn, "UPDATE wh_digest_epoch_removed SET removed_lo = removed_lo # 1 WHERE origin_service_id = @o AND epoch_id = 0",
      ("o", origin));
    await Assert.That(await _giveBackAsync(conn, 100)).IsEquivalentTo([("unbalanced", origin, 2)])
      .Because("the group's removed rows must sum to its carried parts and the recorded events before any is given back");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_unreturned_removed_events")).IsEqualTo(2L)
      .Because("an unbalanced group keeps its records, and nothing is written");
    await _executeAsync(conn, "UPDATE wh_digest_epoch_removed SET removed_lo = removed_lo # 1 WHERE origin_service_id = @o AND epoch_id = 0",
      ("o", origin));

    await Assert.That(await _giveBackAsync(conn, 100)).IsEquivalentTo([("given-back", origin, 2)]);
    await Assert.That((await _removedRowAsync(conn, origin, -1)).Count).IsEqualTo(0L)
      .Because("the event cut without a position and never placed is given back from epoch -1");
    await Assert.That((await _removedRowAsync(conn, origin, 1)).Count).IsEqualTo(0L)
      .Because("the event placed into epoch 1 before the restore is given back from epoch 1, decided by its digest");
    await Assert.That(await _removedRowAsync(conn, origin, 0)).IsEqualTo(epochZero)
      .Because("epoch 0 holds only the placed events still archived");
  }

  [Test]
  public async Task AGroupItCannotDecide_IsRebuiltFromTheArchive_AndVerifiedBeforeItIsWrittenAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var (restored, positioned) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    var ghost = await _receiveUnpositionedAsync(conn, origin, restored, 1);
    _ = await _receiveAsync(conn, origin, positioned, 1);
    await _archiveAsync(conn, restored, null);
    await _archiveAsync(conn, positioned, null);
    var epochZero = await _removedRowAsync(conn, origin, 0);
    await _rollOffAsync(conn, restored, positioned);
    await _restoreUnderTheLegacyUncarryAsync(conn, restored);
    await _positionAsync(conn, ghost, [5]);
    await _upgradeAsync(conn);
    _ = await _repairAsync(conn, 100);

    // Epoch 0 holds an event cut with its position, which no record names: whether the restored event's removal sits
    // there too cannot be told from the database.
    await Assert.That(await _giveBackAsync(conn, 100)).IsEquivalentTo([("undecided", origin, 1)]);
    await Assert.That(await _rebuildAsync(conn, 100)).IsEquivalentTo([("rebuilt", origin, 1)])
      .Because("the archive still holds every event removed and where it sat: the removed rows are rebuilt from it");
    await Assert.That((await _removedRowAsync(conn, origin, -1)).Count).IsEqualTo(0L);
    await Assert.That(await _removedRowAsync(conn, origin, 0)).IsEqualTo(epochZero)
      .Because("epoch 0 counts the archived event, and only it");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_unreturned_removed_events")).IsEqualTo(0L);

    // A rebuild whose result does not sum to the carried parts is never written: a truncated prefix, which no archive
    // holds, for one.
    var truncated = (Guid)TrackedGuid.New();
    _ = await _receiveAtAsync(conn, origin, truncated, 2, from: 21);
    await _sealAsync(conn, width: WIDTH);
    if (await _truncateAsync(conn, truncated, 1) != "truncated") {
      throw new InvalidOperationException("the setup's truncation did not run");
    }
    await _executeAsync(conn, "INSERT INTO wh_removed_rebuilds (origin_service_id, scope_tenant, event_type, queued_at) VALUES (@o, '', @t, NOW())",
      ("o", origin), ("t", TYPE));
    var rows = await _removedRowsAsync(conn, origin);
    await Assert.That(await _rebuildAsync(conn, 100)).IsEquivalentTo([("refused", origin, 0)]);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo(rows).Because("a rebuild it cannot verify is never written");
  }

  [Test]
  public async Task ARemovedCountForEventsHeldLive_IsReported_WithItsCandidateEpochsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    var ghosts = await _receiveUnpositionedAsync(conn, origin, stream, 2);
    await _archiveAsync(conn, stream, null);
    await _rollOffAsync(conn, stream);
    await _restoreUnderTheLegacyUncarryAsync(conn, stream);
    await _positionAsync(conn, ghosts, [3, 14]);

    var finding = await _checkAsync(conn, origin);

    await Assert.That(finding).IsEqualTo(("held-live", 2, 1, "{-1,0,1}", "{2,0,0}"))
      .Because("two events counted as removed are held live in one stream; their removal sits at -1 or at their positions' epochs");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_removed_row_findings WHERE origin_service_id = @o AND shape = 'held-live'",
      ("o", origin))).IsEqualTo(1L);
  }

  [Test]
  public async Task ARemovedRowNoBucketCarried_IsReportedAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), 2);
    await _executeAsync(conn, """
      INSERT INTO wh_digest_epoch_removed (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
      VALUES (@o, '', @t, 0, 11, 13, 3, NOW())
      """, ("o", origin), ("t", TYPE));

    await Assert.That((await _checkAsync(conn, origin)).Shape).IsEqualTo("unbalanced")
      .Because("a removed count no carried part stands behind is named, not sealed over in silence");
  }

  [Test]
  public async Task LegitimateRemovals_RaiseNoFindingAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture), "integer");
    var (unplaced, placed, truncated, purged, restored) =
      ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    _ = await _receiveUnpositionedAsync(conn, origin, unplaced, 2);
    var toPlace = await _receiveUnpositionedAsync(conn, origin, placed, 1);
    _ = await _receiveAtAsync(conn, origin, truncated, 3, from: 21);
    _ = await _receiveAtAsync(conn, origin, purged, 2, from: 31);
    _ = await _receiveUnpositionedAsync(conn, origin, restored, 2);
    await _archiveAsync(conn, unplaced, null);
    await _archiveAsync(conn, placed, null);
    await _placeAsync(conn, origin, toPlace, [7]);
    await _sealAsync(conn, width: WIDTH);
    if (await _truncateAsync(conn, truncated, 2) != "truncated") {
      throw new InvalidOperationException("the setup's truncation did not run");
    }
    await _executeAsync(conn, "SELECT * FROM wh_purge_streams(@s, false, @p, 0, 'test', 'test')",
      ("s", new[] { purged }), ("p", (Guid)TrackedGuid.New()));
    await _archiveAsync(conn, restored, null);
    await _rollOffAsync(conn, restored);
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", restored));

    await Assert.That(await _checkAsync(conn, origin)).IsEqualTo(("none", 0, 0, "{}", "{}"))
      .Because("an archive at -1, a placed event, a truncation, a purge and a fixed restore each leave a removed count with its event behind it");
  }

  [Test]
  public async Task Restore_OfAStreamArchivedAcrossTheCarryBoundary_GivesBackTheBucketsThatCarried_AndFoldsBackOnlyTheShortOneAsync() {
    await using var conn = await _openAsync();
    var (carriedOrigin, legacyOrigin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var stream = (Guid)TrackedGuid.New();
    var carried = await _receiveUnpositionedAsync(conn, carriedOrigin, stream, 2);
    _ = await _receiveAsync(conn, legacyOrigin, stream, 1);
    var before = await _bucketAsync(conn, stream, carriedOrigin.ToString());
    var legacyBefore = await _bucketAsync(conn, stream, legacyOrigin.ToString());
    await _archiveAsync(conn, stream, null);
    // The legacy origin's part as a cut before 460 left it: no bucket, nothing carried, no removed row.
    await _executeAsync(conn, """
      UPDATE wh_digest_epoch_removed r SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n
      FROM (SELECT bit_xor(_wh_digest_lane(a.event_id, 0)) AS lo, bit_xor(_wh_digest_lane(a.event_id, 1)) AS hi, count(*)::int AS n
            FROM wh_event_archive a WHERE a.stream_id = @s AND a.origin_service_id = @l) x
      WHERE r.origin_service_id = @l;
      DELETE FROM wh_digest_epoch_removed WHERE removed_count <= 0 AND removed_lo = 0 AND removed_hi = 0;
      DELETE FROM wh_stream_digests WHERE stream_id = @s AND origin_service_id = @l;
      """, ("s", stream), ("l", legacyOrigin));
    var generation = await _generationAsync(conn);

    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));

    var after = await _bucketAsync(conn, stream, carriedOrigin.ToString());
    await Assert.That((after.Lo, after.Hi, after.Count, after.CarriedCount)).IsEqualTo((before.Lo, before.Hi, before.Count, 0))
      .Because("the bucket that carried its events gives them back and is not folded a second time");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_digest_epoch_removed WHERE origin_service_id = @o", ("o", carriedOrigin)))
      .IsEqualTo(0L).Because("its events' removal is given back with them");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_unplaced_carried_events WHERE event_id = ANY(@e)", ("e", carried)))
      .IsEqualTo(0L).Because("a record goes with the event it was given back for");
    var folded = await _bucketAsync(conn, stream, legacyOrigin.ToString());
    await Assert.That((folded.Lo, folded.Hi, folded.Count)).IsEqualTo((legacyBefore.Lo, legacyBefore.Hi, legacyBefore.Count))
      .Because("only the bucket that carried nothing folds its events back in");
    await Assert.That(await _generationAsync(conn)).IsGreaterThan(generation)
      .Because("a fold-back changes what the origin's history folds to, as the legacy path always did");
  }

  // ===== helpers =====

  /// <summary>Stores <paramref name="n"/> events received from an origin with no origin position, through the inbox.</summary>
  private static async Task<Guid[]> _receiveUnpositionedAsync(NpgsqlConnection conn, Guid origin, Guid stream, int n) {
    var ids = await _receiveAsync(conn, origin, stream, n);
    await _executeAsync(conn, "UPDATE wh_event_store SET origin_commit_sequence = NULL WHERE event_id = ANY(@ids)", ("ids", ids));
    return ids;
  }

  /// <summary>Stores <paramref name="n"/> events received from an origin at its positions from <paramref name="from"/>.</summary>
  private static async Task<Guid[]> _receiveAtAsync(NpgsqlConnection conn, Guid origin, Guid stream, int n, long from) {
    var ids = await _receiveAsync(conn, origin, stream, n);
    await _executeAsync(conn, "UPDATE wh_event_store SET origin_commit_sequence = origin_commit_sequence + @d WHERE event_id = ANY(@ids)",
      ("d", from - 1), ("ids", ids));
    return ids;
  }

  /// <summary>The position fill's answer for archived events a cut carried without their position (801).</summary>
  private static Task _placeAsync(NpgsqlConnection conn, Guid origin, Guid[] ids, long[] positions) =>
    _executeAsync(conn, "SELECT _wh_place_carried_events(@o, @ids, @pos, NOW())", ("o", origin), ("ids", ids), ("pos", positions));

  /// <summary>The position fill's answer for held events: their origin's positions written.</summary>
  private static async Task _positionAsync(NpgsqlConnection conn, Guid[] ids, long[] positions) {
    for (var i = 0; i < ids.Length; i++) {
      await _executeAsync(conn, "UPDATE wh_event_store SET origin_commit_sequence = @p WHERE event_id = @e", ("p", positions[i]), ("e", ids[i]));
    }
  }

  /// <summary>Ages the streams' carried part past the resting period and rolls the detail off.</summary>
  private static async Task _rollOffAsync(NpgsqlConnection conn, params Guid[] streams) {
    await _executeAsync(conn, "UPDATE wh_stream_digests SET carried_at = NOW() - INTERVAL '15 days' WHERE stream_id = ANY(@s)", ("s", streams));
    _ = await _scalarAsync(conn, "SELECT wh_roll_off_carried_detail(INTERVAL '14 days', 100)");
  }

  private static async Task<(long Lo, long Hi, long Count)> _removedRowAsync(NpgsqlConnection conn, Guid origin, long epoch) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(bit_xor(removed_lo), 0), COALESCE(bit_xor(removed_hi), 0), COALESCE(SUM(removed_count), 0)::bigint
      FROM wh_digest_epoch_removed WHERE origin_service_id = @o AND epoch_id = @e
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("e", epoch);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
  }

  private static Task<string> _removedRowsAsync(NpgsqlConnection conn, Guid origin) =>
    _textAsync(conn, """
      SELECT COALESCE(string_agg(epoch_id || ':' || removed_lo || ':' || removed_hi || ':' || removed_count, ',' ORDER BY epoch_id), '')
      FROM wh_digest_epoch_removed WHERE origin_service_id = @o
      """, ("o", origin));

  private static async Task<List<(string Outcome, Guid Origin, int Events)>> _giveBackAsync(NpgsqlConnection conn, int limit) =>
    await _groupOutcomesAsync(conn, "SELECT outcome, origin_service_id, events FROM wh_give_back_unreturned_removed(@n, NOW())", limit);

  private static async Task<List<(string Outcome, Guid Origin, int Events)>> _rebuildAsync(NpgsqlConnection conn, int limit) =>
    await _groupOutcomesAsync(conn, "SELECT outcome, origin_service_id, events FROM wh_rebuild_removed_rows(@n, NOW())", limit);

  private static async Task<List<(string Outcome, Guid Origin, int Events)>> _groupOutcomesAsync(NpgsqlConnection conn, string sql, int limit) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("n", limit);
    var outcomes = new List<(string, Guid, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      outcomes.Add((reader.GetString(0), reader.GetGuid(1), reader.GetInt32(2)));
    }
    return outcomes;
  }

  private static async Task<(string Shape, int Events, int Streams, string CandidateEpochs, string Unrecorded)> _checkAsync(
      NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT shape, events, streams, candidate_epochs::text, unrecorded::text
      FROM wh_check_removed_row_group(@o, '', @t, NOW())
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", TYPE);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4));
  }
}
