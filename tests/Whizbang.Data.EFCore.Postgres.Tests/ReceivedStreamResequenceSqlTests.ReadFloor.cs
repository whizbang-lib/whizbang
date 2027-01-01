// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3464: a re-sequence rewinds a perspective only from an event it reads, at or after the first event it moved, and leaves
/// a perspective that reads none of them as it is. It used to flag every cursor of the stream from the first moved event,
/// whatever its type, so a perspective that no longer read anything there was flagged for a replay with nothing to replay.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#what-a-re-sequence-changes</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1880_AResequenceRewindsOnlyWhatReadsAMovedEvent.sql</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  private const string READS_NOTHING = "Test.ResequencedPerspectiveThatReadsNothingHere";
  private const string OTHER_TYPE = "Test.OtherEvent, Test";
  private const string TYPE_NOT_STORED = "Test.NotStoredHere, Test";

  [Test]
  public async Task Resequence_APerspectiveThatReadsNothingFromTheFirstMovedEvent_IsLeftAsItIs_WithItsSnapshotsAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var ids = _ids(4);
    var (a, b, c, d) = (ids[0], ids[1], ids[2], ids[3]);
    await _seedAsync(conn, stream,
      new Seed(a, 1, _originA, 10), new Seed(b, 2, _originA, 20), new Seed(d, 3, _originA, 40), new Seed(c, 4, _originA, 30));
    // The perspective reads the stream's first event only, below the first moved one; the other reads them all.
    await _typeAsync(conn, a, OTHER_TYPE);
    await _readsAsync(conn, READS_NOTHING, OTHER_TYPE);
    await _unreadingCursorAsync(conn, stream, READS_NOTHING, d);
    await _snapshotAsync(conn, stream, READS_NOTHING, a, 1);
    await _snapshotAsync(conn, stream, READS_NOTHING, d, 3);
    await _cursorAsync(conn, stream, P1, d);
    await _snapshotAsync(conn, stream, P1, d, 3);

    var dry = (await _resequencer().ResequenceAsync(_request() with { DryRun = true })).Resequenced.Single();
    var run = (await _resequencer().ResequenceAsync(_request())).Resequenced.Single();

    await Assert.That(await _cursorStatusAsync(conn, stream, READS_NOTHING) & REWIND_REQUIRED).IsEqualTo(0)
      .Because("a replay from the first moved event would find nothing it reads");
    await Assert.That(await _queuedForAsync(conn, stream, READS_NOTHING)).IsEmpty();
    await Assert.That(await _snapshotCountAsync(conn, stream, READS_NOTHING)).IsEqualTo(2L)
      .Because("no event it reads moved, so its snapshots fold what they folded");
    await Assert.That(await _cursorStatusAsync(conn, stream, P1) & REWIND_REQUIRED).IsEqualTo(REWIND_REQUIRED);
    await Assert.That(await _snapshotCountAsync(conn, stream, P1)).IsEqualTo(0L);
    foreach (var report in new[] { dry, run }) {
      await Assert.That(report.RewoundPerspectives).IsEquivalentTo([P1]);
      await Assert.That(report.PerspectivesRewound).IsEqualTo(1);
      await Assert.That(report.SnapshotsRemoved).IsEqualTo(1);
    }
  }

  [Test]
  public async Task Resequence_APerspectiveThatReadsOnlyALaterEvent_RewindsFromItAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, c) = _threeIds();
    // Versions 1 and 2 change places; version 3 stays, and is the first event the perspective reads.
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 20), new Seed(a, 2, _originA, 10), new Seed(c, 3, _originA, 30));
    await _typeAsync(conn, a, OTHER_TYPE);
    await _typeAsync(conn, b, OTHER_TYPE);
    await _cursorAsync(conn, stream, P1, c);

    _ = await _resequencer().ResequenceAsync(_request());

    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([a, b, c], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(await _triggerAsync(conn, stream, P1)).IsEqualTo(c)
      .Because("the first event at or after the first moved one that the perspective reads");
    await Assert.That(await _queuedForAsync(conn, stream, P1)).IsEquivalentTo([(c, 3L)])
      .Because("the trigger is queued at its own version, so a drain pair forms for it");
  }

  [Test]
  public async Task Resequence_AStreamNoPerspectiveReadsAnyMore_IsReordered_AndRewindsNothingAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, _) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 20), new Seed(a, 2, _originA, 10));
    // The perspective once read these types and reads another now: its cursor remains.
    await _readsAsync(conn, READS_NOTHING, TYPE_NOT_STORED);
    await _unreadingCursorAsync(conn, stream, READS_NOTHING, a);

    var run = (await _resequencer().ResequenceAsync(_request())).Resequenced.Single();

    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([a, b], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That((run.PerspectivesRewound, run.SnapshotsRemoved)).IsEqualTo((0, 0));
    await Assert.That(await _cursorStatusAsync(conn, stream, READS_NOTHING) & REWIND_REQUIRED).IsEqualTo(0);
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT history_changed_at IS NULL FROM wh_perspective_cursors WHERE stream_id = $1 AND perspective_name = $2", stream, READS_NOTHING))
      .IsTrue();
  }

  private static Task _typeAsync(NpgsqlConnection conn, Guid eventId, string type) =>
    _executeAsync(conn, "UPDATE wh_event_store SET event_type = $2 WHERE event_id = $1", eventId, type);

  private static Task<long> _snapshotCountAsync(NpgsqlConnection conn, Guid stream, string perspective) =>
    _scalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = $1 AND perspective_name = $2", stream, perspective);

  private static async Task<List<(Guid EventId, long Version)>> _queuedForAsync(NpgsqlConnection conn, Guid stream, string perspective) {
    await using var command = new NpgsqlCommand(
      "SELECT event_id, stream_version FROM wh_perspective_events WHERE stream_id = $1 AND perspective_name = $2 AND processed_at IS NULL", conn);
    command.Parameters.AddWithValue(stream);
    command.Parameters.AddWithValue(perspective);
    var queued = new List<(Guid, long)>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      queued.Add((reader.GetGuid(0), reader.GetInt64(1)));
    }
    return queued;
  }
}
