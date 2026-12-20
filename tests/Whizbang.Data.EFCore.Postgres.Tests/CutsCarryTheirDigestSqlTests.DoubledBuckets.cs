// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3072: before 1255, a restore of a stream whose carried detail had rolled off folded its events into the bucket a
/// second time (their hashes cancel, their count doubles), left them in their epochs' removed rows and refolded those
/// epochs, so each event counted twice in the bucket and in its sealed epoch. 1255 stops new damage; the upgrade marks
/// the damage an older release left (a rolled-off bucket on a wholly live stream whose stored digest is not its events'
/// fold), and a bounded background repair recomputes each marked bucket from the stream's events and records the events
/// it folds out; the group's give-back (#3074) then takes them out of the removed row their cut put them in and refolds
/// those epochs. It writes a bucket only when the difference is exactly the double fold of the stream's oldest events;
/// any other difference stays marked and is reported.
/// </summary>
/// <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
public partial class CutsCarryTheirDigestSqlTests {
  private const string UPGRADE = "1312_ABucketAnOlderRestoreCountedTwiceIsRepaired";
  private const string WALK = "1520_TheDoubledBucketWalkVisitsOnlyRolledOffBuckets";

  [Test]
  public async Task AWhollyLiveStream_WhoseRolledOffBucketCountsTwice_IsMarkedByTheUpgradeAsync() {
    await using var conn = await _openAsync();
    var doubled = (Guid)TrackedGuid.New();
    var healthy = (Guid)TrackedGuid.New();
    var resting = (Guid)TrackedGuid.New();
    await _emitAsync(conn, doubled, 2);
    await _emitAsync(conn, healthy, 3);
    await _emitAsync(conn, resting, 2);
    await _emitAsync(conn, (Guid)TrackedGuid.New(), 4);
    await _sealAsync(conn, width: 2);
    var before = await _bucketAsync(conn, doubled);
    await _archiveAndRollOffAsync(conn, doubled, healthy, resting);
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", healthy));
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    var damaged = await _bucketAsync(conn, doubled);
    await Assert.That(damaged.Count).IsEqualTo(2 * before.Count)
      .Because("precondition: the legacy restore folded the stream's events into its bucket a second time");

    await _upgradeAsync(conn);

    await Assert.That(await _marksAsync(conn)).IsEquivalentTo([doubled])
      .Because("only the wholly live stream whose rolled-off bucket is not its events' fold is marked: the stream a fixed "
        + "restore gave back is right, and a stream still archived is not wholly live");
    await Assert.That(await _bucketAsync(conn, doubled)).IsEqualTo(damaged)
      .Because("the upgrade only marks; the background repair writes");
    await Assert.That(await _textAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'doubled_digest_scan_version'"))
      .IsEqualTo("1").Because("a store this small is walked whole inside the upgrade");
  }

  [Test]
  public async Task AMarkedBucket_IsRecomputedFromTheStreamsEvents_AndVerifiedBeforeItIsWrittenAsync() {
    await using var conn = await _openAsync();
    var doubled = (Guid)TrackedGuid.New();
    var tampered = (Guid)TrackedGuid.New();
    await _emitAsync(conn, doubled, 2);
    await _emitAsync(conn, tampered, 3);
    await _emitAsync(conn, (Guid)TrackedGuid.New(), 4);
    await _sealAsync(conn, width: 2);
    var before = await _bucketAsync(conn, doubled);
    var epochs = await _epochsAsync(conn);
    var answer = await _typeAnswerAsync(conn);
    await _archiveAndRollOffAsync(conn, doubled, tampered);
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", tampered));
    await _restoreUnderTheLegacyUncarryAsync(conn, doubled);
    await Assert.That(await _epochsAsync(conn)).IsNotEqualTo(epochs)
      .Because("precondition: the legacy restore refolded the sealed epochs with the events counted twice");

    await _upgradeAsync(conn);
    var repaired = await _repairAsync(conn, 100);

    await Assert.That(repaired).IsEquivalentTo([("repaired", doubled)]);
    var bucket = await _bucketAsync(conn, doubled);
    await Assert.That((bucket.Lo, bucket.Hi, bucket.Count)).IsEqualTo((before.Lo, before.Hi, before.Count))
      .Because("the bucket is its events' fold again, as before the archive");
    await Assert.That((await _removedAsync(conn)).Count).IsEqualTo(2L)
      .Because("#3074: the bucket repair records the events it folds out and leaves their removal where their cut put it");
    await Assert.That(await _giveBackAsync(conn, 100)).IsEquivalentTo([("given-back", Guid.Empty, 2)]);
    await Assert.That(await _removedAsync(conn)).IsEqualTo((0L, 0L, 0L))
      .Because("the restored events are live, so once the group gives them back no epoch counts them as removed");
    await Assert.That(await _epochsAsync(conn)).IsEqualTo(epochs).Because("each sealed epoch counts each event once again");
    await Assert.That(await _typeAnswerAsync(conn)).IsEqualTo(answer);
    await Assert.That(await _marksAsync(conn)).IsEmpty();

    // A difference of any other shape is not the double fold: nothing proves what the bucket should be, so it is never
    // written; it stays marked, with the reason, and is not taken again.
    await _executeAsync(conn, "UPDATE wh_stream_digests SET digest_lo = digest_lo # 1 WHERE stream_id = @s", ("s", tampered));
    var drifted = await _bucketAsync(conn, tampered);
    await _upgradeAsync(conn);
    await Assert.That(await _repairAsync(conn, 100)).IsEquivalentTo([("unrecognized", tampered)]);
    await Assert.That(await _bucketAsync(conn, tampered)).IsEqualTo(drifted).Because("a result it cannot verify is never written");
    await Assert.That(await _textAsync(conn, "SELECT refused_reason FROM wh_doubled_digest_buckets WHERE stream_id = @s", ("s", tampered)))
      .IsEqualTo("unrecognized").Because("it stays marked, and the reason is kept for the report");
    await Assert.That(await _repairAsync(conn, 100)).IsEmpty().Because("a refused bucket is reported, not retried every cycle");
  }

  [Test]
  public async Task TheRepair_RewritesAtMostItsCapPerCycleAsync() {
    await using var conn = await _openAsync();
    Guid[] streams = [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()];
    foreach (var stream in streams) {
      await _emitAsync(conn, stream, 2);
    }
    await _sealAsync(conn, width: 2);
    await _archiveAndRollOffAsync(conn, streams);
    foreach (var stream in streams) {
      await _restoreUnderTheLegacyUncarryAsync(conn, stream);
    }
    await _upgradeAsync(conn);

    await Assert.That((await _repairAsync(conn, 2)).Count).IsEqualTo(2).Because("one cycle rewrites at most its cap");
    var waiting = await _marksAsync(conn);
    await Assert.That(waiting.Count).IsEqualTo(1).Because("the rest wait for the next cycle");
    await Assert.That(await _repairAsync(conn, 2)).IsEquivalentTo([("repaired", waiting[0])]);
    await Assert.That(await _marksAsync(conn)).IsEmpty();
  }

  [Test]
  public async Task TheDetection_WalksABoundedSliceOfStreamsPerCall_AndResumesFromItsCursorAsync() {
    await using var conn = await _openAsync();
    Guid[] streams = [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()];
    foreach (var stream in streams) {
      await _emitAsync(conn, stream, 2);
    }
    await _sealAsync(conn, width: 2);
    await _archiveAndRollOffAsync(conn, streams);
    foreach (var stream in streams) {
      await _restoreUnderTheLegacyUncarryAsync(conn, stream);
    }
    await _executeAsync(conn,
      "UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'doubled_digest_scan_version'");
    await _executeAsync(conn,
      "UPDATE wh_settings SET setting_value = '00000000-0000-0000-0000-000000000000' WHERE setting_key = 'doubled_digest_scan_cursor'");

    var walked = new List<long>();
    for (var call = 0; call < 10; call++) {
      var visited = await _scalarAsync(conn, "SELECT visited FROM wh_mark_doubled_digest_buckets(1)");
      walked.Add(visited);
      if (visited == 0) {
        break;
      }
    }

    await Assert.That(walked).IsEquivalentTo(new long[] { 1, 1, 0 })
      .Because("each call walks at most its slice of streams from the cursor, and the last finds nothing left");
    await Assert.That(await _marksAsync(conn)).IsEquivalentTo(streams);
    await Assert.That(await _textAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'doubled_digest_scan_version'"))
      .IsEqualTo("1");
    await _executeAsync(conn, "DELETE FROM wh_doubled_digest_buckets");
    await Assert.That(await _scalarAsync(conn, "SELECT visited FROM wh_mark_doubled_digest_buckets(1)")).IsEqualTo(0L);
    await Assert.That(await _marksAsync(conn)).IsEmpty().Because("once done, the walk reads nothing and marks nothing");
  }

  // ===== helpers =====

  /// <summary>Archives each stream whole, ages its carried part past the resting period and rolls the detail off.</summary>
  private static async Task _archiveAndRollOffAsync(NpgsqlConnection conn, params Guid[] streams) {
    foreach (var stream in streams) {
      await _archiveAsync(conn, stream, null);
    }
    await _executeAsync(conn, "UPDATE wh_stream_digests SET carried_at = NOW() - INTERVAL '15 days' WHERE stream_id = ANY(@s)", ("s", streams));
    if (await _scalarAsync(conn, "SELECT wh_roll_off_carried_detail(INTERVAL '14 days', 100)") != streams.Length) {
      throw new InvalidOperationException("the setup's roll-off did not clear every archived stream's carried detail");
    }
  }

  /// <summary>
  /// Restores a stream with the restore an older release ran: 1253's all-or-nothing restore and 989's
  /// <c>_wh_uncarry_restored</c>, which 1321's and 1255's reverse scripts bring back, then the current definitions again,
  /// as an upgrade leaves them.
  /// </summary>
  private static async Task _restoreUnderTheLegacyUncarryAsync(NpgsqlConnection conn, Guid stream) {
    await _applyAsync(conn, "MigrationReversals.1321_ARestoreGivesBackEveryBucketThatCarriedAndFoldsBackOnlyTheShortOne.down.sql");
    await _applyAsync(conn, "MigrationReversals.1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.down.sql");
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));
    await _applyAsync(conn, "Migrations.1255_ARestoreAfterTheCarriedDetailRolledOffGivesItsEventsBack.sql");
    await _applyAsync(conn, "Migrations.1321_ARestoreGivesBackEveryBucketThatCarriedAndFoldsBackOnlyTheShortOne.sql");
  }

  /// <summary>
  /// The upgrade to the release that repairs: its migration applied to a store that never ran it, then the walk of this
  /// release over it (1520, #3223), as the store's later migrations leave it.
  /// </summary>
  private static async Task _upgradeAsync(NpgsqlConnection conn) {
    await _executeAsync(conn,
      "DELETE FROM wh_settings WHERE setting_key IN ('doubled_digest_scan_version', 'doubled_digest_scan_cursor')");
    await _applyAsync(conn, $"Migrations.{UPGRADE}.sql");
    await _applyAsync(conn, $"Migrations.{WALK}.sql");
  }

  private static async Task _applyAsync(NpgsqlConnection conn, string resource) {
    var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      $"Whizbang.Data.Postgres.{resource}") ?? throw new InvalidOperationException($"{resource} is not embedded");
    using var reader = new StreamReader(stream);
    await _executeAsync(conn, Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
  }

  private static async Task<List<Guid>> _marksAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_doubled_digest_buckets WHERE refused_reason IS NULL ORDER BY stream_id";
    var marks = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      marks.Add(reader.GetGuid(0));
    }
    return marks;
  }

  private static async Task<List<(string Outcome, Guid Stream)>> _repairAsync(NpgsqlConnection conn, int limit) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT outcome, stream_id FROM wh_repair_doubled_digest_buckets(@n, NOW())";
    cmd.Parameters.AddWithValue("n", limit);
    var outcomes = new List<(string, Guid)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      outcomes.Add((reader.GetString(0), reader.GetGuid(1)));
    }
    return outcomes;
  }
}
