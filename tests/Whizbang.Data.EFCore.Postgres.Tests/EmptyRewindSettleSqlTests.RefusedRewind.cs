// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3478: a flagged rewind that was refused, because the history it needs is gone, is finished in one transaction as an
/// empty one is, but whatever else the stream holds: it did not read the stream, and no later rewind can. Nothing is
/// written when a writer asked for a rewind again meanwhile.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-refused-rewind</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/2000_ARefusedRewindIsSettledWithItsRows.sql</code-under-test>
public partial class EmptyRewindSettleSqlTests {
  [Test]
  public async Task SettleRefused_ARefusedRewind_ClearsTheFlag_CompletesItsRow_AndMovesNothingElse_WhateverElseTheStreamHoldsAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    // An empty rewind is not settled while the store holds an event the perspective reads after the trigger; a refused one is.
    _ = await _eventAsync(conn, stuck.Stream, 2, READ_TYPE);
    await _execAsync(conn, """
      INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_version)
      VALUES ($1, $2, $3, '{}'::jsonb, 1, 1)
      """, stuck.Stream, PERSPECTIVE, stuck.Trigger);
    var generation = await _generationAsync(conn, stuck.Stream);
    var other = await _stuckAsync(conn);

    var empty = await _settleAsync(conn, stuck, generation);
    var settled = await _settleRefusedAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work, other.Work], generation);

    await Assert.That((empty, settled)).IsEqualTo((false, true));
    await Assert.That(await _cursorAsync(conn, stuck.Stream)).IsEqualTo(new CursorRow(COMPLETED, null, stuck.Trigger, FlagTimes: false, generation))
      .Because("the flag, its trigger and its times are cleared, and the position is kept");
    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = $1", stuck.Stream)).IsEqualTo(1L);
    await Assert.That((await _cursorAsync(conn, other.Stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, other.Stream)).IsEqualTo(1L).Because("only the pair's own rows are taken");
  }

  [Test]
  public async Task SettleRefused_AfterANewerFlag_ChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var read = await _generationAsync(conn, stuck.Stream);
    // The same event again: its row is already queued, so only the generation tells the newer flag apart.
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET rewind_flagged_at = NOW() + INTERVAL '1 second' WHERE stream_id = $1", stuck.Stream);

    await Assert.That(await _settleRefusedAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work], read)).IsFalse();

    await _assertStillAskedForAsync(conn, stuck.Stream);
  }

  [Test]
  public async Task SettleRefused_WhileAWriterFlagsTheCursorAgain_WaitsForIt_AndChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var read = await _generationAsync(conn, stuck.Stream);
    await using var writer = await _openAsync();
    await using var flagging = await writer.BeginTransactionAsync();
    await _execAsync(writer, "UPDATE wh_perspective_cursors SET rewind_flagged_at = NOW() + INTERVAL '1 second' WHERE stream_id = $1", stuck.Stream);

    await using var settler = await _openAsync();
    var settle = _settleRefusedAsync(settler, stuck.Stream, stuck.Trigger, [stuck.Work], read);
    var waited = await _untilARowLockIsAwaitedAsync(settle);
    await flagging.CommitAsync();

    await Assert.That(await settle).IsFalse();
    await Assert.That(waited).IsTrue().Because("the settle reads the cursor the writer is changing, not the one before it");
    await _assertStillAskedForAsync(conn, stuck.Stream);
  }

  [Test]
  public async Task SettleRefused_WithNoGeneration_ACursorFlaggedFromAnotherEvent_IsLeftAsItIsAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var another = await _eventAsync(conn, stuck.Stream, 2, UNREAD_TYPE);

    await Assert.That(await _settleRefusedAsync(conn, stuck.Stream, another, [stuck.Work], generation: null)).IsFalse()
      .Because("the rewind the cursor asks for is not the one that was refused");
    await _assertStillAskedForAsync(conn, stuck.Stream);

    await Assert.That(await _settleRefusedAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work], generation: null)).IsTrue();
    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Status).IsEqualTo(COMPLETED);
  }

  [Test]
  public async Task SettleRefused_ACursorNoLongerFlagged_StillHasItsRowsCompletedAsync() {
    // Another path cleared the flag and left its old trigger behind; the rows are still nothing the perspective applies.
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var another = await _eventAsync(conn, stuck.Stream, 2, UNREAD_TYPE);
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET status = 2, rewind_trigger_event_id = $2 WHERE stream_id = $1", stuck.Stream, another);

    await Assert.That(await _settleRefusedAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work], await _generationAsync(conn, stuck.Stream))).IsTrue();

    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(0L);
  }

  [Test]
  public async Task SettleRefused_AQueuedRowANewerInstanceReads_StaysQueued_AndTheFlagStillGoesAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    // The dropped event is of a type the association rows name: it is retired all the same, as one the worker here reads is.
    var dropped = await _eventAsync(conn, stream, 1, READ_TYPE);
    var readByANewerInstance = await _eventAsync(conn, stream, 2, READ_TYPE);
    var reaped = await _eventAsync(conn, stream, 3, READ_TYPE);
    await _execAsync(conn, "DELETE FROM wh_event_body WHERE event_id = $1", reaped);
    await _flaggedCursorAsync(conn, stream, dropped);
    var rows = new[] { await _queueAsync(conn, stream, dropped), await _queueAsync(conn, stream, readByANewerInstance), await _queueAsync(conn, stream, reaped) };

    await Assert.That(await _settleRefusedAsync(conn, stream, dropped, rows, await _generationAsync(conn, stream))).IsTrue();

    await Assert.That((await _cursorAsync(conn, stream)).Status).IsEqualTo(COMPLETED);
    await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<Guid>(conn, "SELECT event_id FROM wh_perspective_events WHERE stream_id = $1", stream))
      .IsEqualTo(readByANewerInstance).Because("a queued event a newer instance reads is still its work; one with no body is no one's");
  }

  [Test]
  public async Task SettleRefused_APairWithNoCursor_ChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var trigger = await _eventAsync(conn, stream, 1, UNREAD_TYPE);
    var work = await _queueAsync(conn, stream, trigger);

    await Assert.That(await _settleRefusedAsync(conn, stream, trigger, [work], generation: 0)).IsFalse();
    await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task SettleRefused_InDebugMode_KeepsTheRowAsProcessedAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('debug_mode', 'true', 'boolean')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = 'true'
      """);
    var stuck = await _stuckAsync(conn);

    await Assert.That(await _settleRefusedAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work], await _generationAsync(conn, stuck.Stream))).IsTrue();

    await Assert.That(await _scalarAsync<bool>(conn, "SELECT processed_at IS NOT NULL FROM wh_perspective_events WHERE event_work_id = $1", stuck.Work))
      .IsTrue().Because("debug retention keeps completed rows");
  }

  /// <summary>
  /// A record that returned from an absence keeps its cursor flagged until its catch-up has run (#3028). Settling the rewind
  /// that would have run it ends that request too: left pending, the next ordinary completion flagged the cursor again with
  /// no trigger, a flag every rewind path passes over and a blocking startup waits on.
  /// </summary>
  [Test]
  [Arguments(false, false)]
  [Arguments(false, true)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  public async Task Settle_ACursorWithACatchUpPending_IsNotFlaggedAgainByTheNextCompletionAsync(bool refused, bool batchedCompletion) {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET catch_up_pending = TRUE WHERE stream_id = $1", stuck.Stream);
    var generation = await _generationAsync(conn, stuck.Stream);

    await Assert.That(refused
      ? await _settleRefusedAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work], generation)
      : await _settleAsync(conn, stuck, generation)).IsTrue();
    var next = await _eventAsync(conn, stuck.Stream, 2, READ_TYPE);
    // The cursor's completion reaches the batched path before its row's, in a flush of its own.
    await (batchedCompletion
      ? _execAsync(conn, """
        SELECT complete_perspective(
          jsonb_build_array(jsonb_build_object('StreamId', $1, 'PerspectiveName', $2, 'LastEventId', $3, 'Status', 2, 'ProcessedEventIds', jsonb_build_array($3))),
          ARRAY[]::UUID[], FALSE)
        """, stuck.Stream, PERSPECTIVE, next)
      : _execAsync(conn, "SELECT complete_perspective_cursor_work($1, $2, $3, jsonb_build_array($3), 2::smallint)", stuck.Stream, PERSPECTIVE, next));

    var cursor = await _cursorAsync(conn, stuck.Stream);
    await Assert.That((cursor.Status, cursor.Trigger, cursor.Position)).IsEqualTo((COMPLETED, (Guid?)null, next))
      .Because("the settled rewind is not asked for again, and least of all from no event");
  }

  private static async Task _assertStillAskedForAsync(NpgsqlConnection conn, Guid stream) {
    await Assert.That((await _cursorAsync(conn, stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(1L).Because("the row carries the rewind asked for since");
  }

  private static async Task<bool> _settleRefusedAsync(NpgsqlConnection conn, Guid stream, Guid dropped, Guid[] work, long? generation) {
    await using var command = new NpgsqlCommand("SELECT wh_settle_refused_rewind($1, $2, $3, $4, $5)", conn);
    command.Parameters.AddWithValue(stream);
    command.Parameters.AddWithValue(PERSPECTIVE);
    command.Parameters.AddWithValue(dropped);
    command.Parameters.AddWithValue(work);
    command.Parameters.Add(new NpgsqlParameter { Value = (object?)generation ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
    return (bool)(await command.ExecuteScalarAsync())!;
  }
}
