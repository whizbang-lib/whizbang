// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3134: a re-sequence rewinds from the earliest event it moved and invalidates only the snapshots at or above that
/// position, as a fill does (<see cref="ReceivedStreamOrder.FirstSlotTheFillChanges"/>). Every slot below the first moved
/// one holds the event it held, so a fold below it is still the replay's fold. Before, every snapshot of the stream was
/// removed and every perspective replayed it from its first event, even when only the tail moved.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#what-a-re-sequence-changes</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1392_AResequenceRewindsFromTheFirstEventItMoved.sql</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  [Test]
  public async Task Resequence_ATailOnlyMove_KeepsTheSnapshotsBelowTheFirstMovedEvent_AndRewindsFromItAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var ids = _ids(4);
    var (a, b, c, d) = (ids[0], ids[1], ids[2], ids[3]);
    // The last two are stored against their origin's commit order: c belongs at version 3.
    await _seedAsync(conn, stream,
      new Seed(a, 1, _originA, 10), new Seed(b, 2, _originA, 20), new Seed(d, 3, _originA, 40), new Seed(c, 4, _originA, 30));
    await _cursorAsync(conn, stream, P1, c);
    await _snapshotAsync(conn, stream, P1, a, 1);
    await _snapshotAsync(conn, stream, P1, b, 2);
    await _readsAsync(conn, P2, SEEDED_TYPE);
    await _snapshotAsync(conn, stream, P2, d, 3);
    await _executeAsync(conn,
      "INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number) "
      + "VALUES ($1, $2, $3, '{}'::jsonb, 9)", stream, P2, a);

    var dry = await _resequencer().ResequenceAsync(_request() with { DryRun = true });
    var report = await _resequencer().ResequenceAsync(_request());

    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([a, b, c, d], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(await _snapshotVersionsAsync(conn, stream)).IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the snapshots below version 3 fold what the replay still folds; the one at 3 and the one with no version go");
    await Assert.That(report.Resequenced[0].SnapshotsRemoved).IsEqualTo(2);
    await Assert.That(dry.Resequenced[0].SnapshotsRemoved).IsEqualTo(2).Because("a dry run counts what the run removes");
    await Assert.That(await _triggerAsync(conn, stream, P1)).IsEqualTo(c)
      .Because("the rewind starts at the first moved slot, version 3, which c now holds");
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT stream_version FROM wh_perspective_events WHERE stream_id = $1 AND perspective_name = $2 AND event_id = $3 AND processed_at IS NULL",
      stream, P1, c)).IsEqualTo(3L).Because("the trigger is queued at its version");
  }

  [Test]
  public async Task Resequence_AMoveAtTheStreamsStart_StillRewindsFromTheStartAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, c) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 20), new Seed(a, 2, _originA, 10), new Seed(c, 3, _originA, 30));
    await _cursorAsync(conn, stream, P1, c);
    await _snapshotAsync(conn, stream, P1, b, 1);
    await _snapshotAsync(conn, stream, P1, c, 3);

    var report = await _resequencer().ResequenceAsync(_request());

    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([a, b, c], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(report.Resequenced[0].SnapshotsRemoved).IsEqualTo(2);
    await Assert.That(await _snapshotVersionsAsync(conn, stream)).IsEmpty();
    await Assert.That(await _triggerAsync(conn, stream, P1)).IsEqualTo(a).Because("the first slot moved: a full replay");
  }

  [Test]
  public async Task Resequence_ACursorFlaggedBelowTheFirstMovedEvent_KeepsItsTrigger_AndOneFlaggedAboveItTakesTheNewOneAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var ids = _ids(4);
    var (a, b, c, d) = (ids[0], ids[1], ids[2], ids[3]);
    await _seedAsync(conn, stream,
      new Seed(a, 1, _originA, 10), new Seed(b, 2, _originA, 20), new Seed(d, 3, _originA, 40), new Seed(c, 4, _originA, 30));
    await _cursorAsync(conn, stream, P1, c);
    await _cursorAsync(conn, stream, P2, c);
    // P1 already replays from version 2, below the first moved slot; P2's flag names d, which the re-sequence moves to 4.
    await _executeAsync(conn,
      "UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = $3 WHERE stream_id = $1 AND perspective_name = $2",
      stream, P1, b);
    await _executeAsync(conn,
      "UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = $3 WHERE stream_id = $1 AND perspective_name = $2",
      stream, P2, d);

    _ = await _resequencer().ResequenceAsync(_request());

    await Assert.That(await _triggerAsync(conn, stream, P1)).IsEqualTo(b).Because("a rewind from version 2 replays version 3 too");
    await Assert.That(await _triggerAsync(conn, stream, P2)).IsEqualTo(c)
      .Because("d moved above the first moved slot; the rewind must start at that slot");
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT count(*) FROM wh_perspective_events WHERE stream_id = $1 AND perspective_name = $2 AND event_id = $3 AND stream_version = 2",
      stream, P1, b)).IsEqualTo(1L).Because("the kept trigger is queued at its own version");
  }

  [Test]
  public async Task Apply_APlanThatMovesNoEvent_RemovesNoSnapshot_AndRewindsNothingAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, _) = _threeIds();
    await _seedAsync(conn, stream, new Seed(a, 1, _originA, 10), new Seed(b, 2, _originA, 20));
    await _cursorAsync(conn, stream, P1, b);
    await _snapshotAsync(conn, stream, P1, a, 1);

    var outcome = await _applyByRuleAsync(conn, stream, [a, b], [1, 2], [1, 2], 1);

    await Assert.That(outcome).IsEqualTo("resequenced");
    await Assert.That(await _snapshotVersionsAsync(conn, stream)).IsEquivalentTo([1]);
    await Assert.That(await _cursorStatusAsync(conn, stream, P1) & REWIND_REQUIRED).IsEqualTo(0)
      .Because("every slot holds the event it held, so no fold changed");
  }

  /// <summary>
  /// A capped run whose every candidate is being written takes no stream's lock, so it has no plan to count rewinds for:
  /// it reports each stream busy, declares nothing, and does not stop at its cap.
  /// </summary>
  [Test]
  public async Task Resequence_ACappedRunWhoseCandidatesAreAllBusy_CountsNothing_AndReportsThemBusyAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, _) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 20), new Seed(a, 2, _originA, 10));

    ReceivedStreamResequenceReport report;
    await using (var writer = await _holdStreamLockAsync(stream)) {
      report = await _resequencer().ResequenceAsync(_request() with { MaxRewinds = 5 });
      await writer.Transaction.RollbackAsync();
    }

    await Assert.That(report.Skipped).IsEquivalentTo([new StreamLeftAlone(stream, ResequenceSkipReason.Busy)]);
    await Assert.That(report.Resequenced).IsEmpty();
    await Assert.That(report.RewindCapReached).IsFalse();
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo([b, a], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  private static Task<Guid> _triggerAsync(Npgsql.NpgsqlConnection conn, Guid stream, string perspective) =>
    _scalarAsync<Guid>(conn,
      "SELECT rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = $1 AND perspective_name = $2", stream, perspective);

  private static async Task<int[]> _snapshotVersionsAsync(Npgsql.NpgsqlConnection conn, Guid stream) {
    await using var command = new Npgsql.NpgsqlCommand(
      "SELECT snapshot_version FROM wh_perspective_snapshots WHERE stream_id = $1 ORDER BY snapshot_version", conn);
    command.Parameters.AddWithValue(stream);
    var versions = new List<int>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      versions.Add(reader.IsDBNull(0) ? -1 : reader.GetInt32(0));
    }
    return [.. versions];
  }
}
