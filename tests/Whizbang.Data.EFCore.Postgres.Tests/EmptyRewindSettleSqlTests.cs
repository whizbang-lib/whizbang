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
/// #3464: a flagged rewind whose replay found nothing to apply is finished in one transaction: the flag is cleared and the
/// rows it ran for are completed, the cursor's position and its snapshots left as they are. Nothing is written when the
/// store holds something for the perspective after all: a newer flag, or an event of a type its association rows name.
/// The upgrade settles the cursors an earlier build left in that state, by the same function.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1881_AnEmptyRewindIsSettledWithItsRows.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1882_RewindsWithNothingToReplayAreSettled.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class EmptyRewindSettleSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Probe.Orders+Projection";
  private const string OTHER_PERSPECTIVE = "Probe.Invoices+Projection";
  private const string READ_TYPE = "Probe.Contracts.OrderPlaced, Probe.Contracts";
  private const string UNREAD_TYPE = "Probe.Contracts.StepApproved, Probe.Contracts";
  private const string REPAIRED = "empty_rewinds_settled";
  private const int COMPLETED = 2;
  private const int REWIND_REQUIRED = 32;

  /// <summary>A stream whose cursor is flagged from an event the perspective does not read, with that event queued.</summary>
  private sealed record Stuck(Guid Stream, Guid Trigger, Guid Work);

  [Test]
  public async Task Settle_ARewindWithNothingToApply_ClearsTheFlag_CompletesItsRow_AndMovesNothingElseAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    await _execAsync(conn, """
      INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_version)
      VALUES ($1, $2, $3, '{}'::jsonb, 1, 1)
      """, stuck.Stream, PERSPECTIVE, stuck.Trigger);
    var generation = await _generationAsync(conn, stuck.Stream);
    var other = await _stuckAsync(conn);

    var settled = await _settleAsync(conn, stuck, generation);

    await Assert.That(settled).IsTrue();
    var cursor = await _cursorAsync(conn, stuck.Stream);
    await Assert.That(cursor).IsEqualTo(new CursorRow(COMPLETED, null, stuck.Trigger, FlagTimes: false, generation))
      .Because("the flag, its trigger and its times are cleared, and the position is kept");
    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_snapshots WHERE stream_id = $1", stuck.Stream)).IsEqualTo(1L);
    await Assert.That((await _cursorAsync(conn, other.Stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, other.Stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task Settle_WithNoGeneration_IsNotFencedAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);

    await Assert.That(await _settleAsync(conn, stuck, generation: null)).IsTrue();
    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Status).IsEqualTo(COMPLETED);
  }

  [Test]
  public async Task Settle_AfterANewerFlag_ChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var read = await _generationAsync(conn, stuck.Stream);
    // The same trigger again: its row is already queued, so the newer flag adds none, and only the generation tells it apart.
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET rewind_flagged_at = NOW() + INTERVAL '1 second' WHERE stream_id = $1", stuck.Stream);
    await Assert.That(await _generationAsync(conn, stuck.Stream)).IsNotEqualTo(read);

    await Assert.That(await _settleAsync(conn, stuck, read)).IsFalse();

    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(1L).Because("the row carries the newer rewind");
  }

  [Test]
  public async Task Settle_WhileAWriterFlagsTheCursorAgain_WaitsForIt_AndChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var read = await _generationAsync(conn, stuck.Stream);
    await using var writer = await _openAsync();
    await using var flagging = await writer.BeginTransactionAsync();
    await _execAsync(writer, "UPDATE wh_perspective_cursors SET rewind_flagged_at = NOW() + INTERVAL '1 second' WHERE stream_id = $1", stuck.Stream);

    await using var settler = await _openAsync();
    var settle = _settleAsync(settler, stuck, read);
    var waited = await _untilARowLockIsAwaitedAsync(settle);
    await flagging.CommitAsync();

    await Assert.That(await settle).IsFalse();
    await Assert.That(waited).IsTrue().Because("the settle reads the cursor the writer is changing, not the one before it");
    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task Settle_WhenTheStoreHoldsAnEventThePerspectiveReadsAfterTheTrigger_ChangesNothingAsync() {
    // An event stored while the replay ran, or one of a type only a newer instance of the service registers.
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    _ = await _eventAsync(conn, stuck.Stream, 2, READ_TYPE);

    await Assert.That(await _settleAsync(conn, stuck, await _generationAsync(conn, stuck.Stream))).IsFalse();

    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(1L);
  }

  /// <summary>
  /// #2837: a converter's input is associated with the perspective that applies its output, and the converter can decline
  /// every event there is. The replay judged them; held open for them, the rows were leased again without end. What the
  /// replay did not see, or this instance does not read, still holds the rewind open.
  /// </summary>
  [Test]
  [Arguments(true, 2L, true)]
  [Arguments(true, 1L, false)]
  [Arguments(true, null, false)]
  [Arguments(false, 2L, false)]
  public async Task Settle_WhenTheReplayJudgedTheEventsItReadsAsAnother_IsDone_UnlessThereIsMoreAsync(bool isReadHere, long? readThrough, bool settles) {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    _ = await _eventAsync(conn, stuck.Stream, 2, READ_TYPE);
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var settled = await coordinator.SettleEmptyRewindAsync(
      new(stuck.Stream, PERSPECTIVE, stuck.Trigger, [stuck.Work], await _generationAsync(conn, stuck.Stream)) {
        ReadAsAnother = ["Probe.Contracts.Another, Probe.Contracts", isReadHere ? READ_TYPE : UNREAD_TYPE],
        ReadThroughVersion = readThrough,
      });

    await Assert.That(settled).IsEqualTo(settles);
    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Status).IsEqualTo(settles ? COMPLETED : COMPLETED | REWIND_REQUIRED);
    await Assert.That(await _rowsAsync(conn, stuck.Stream)).IsEqualTo(settles ? 0L : 1L);
  }

  [Test]
  public async Task Settle_WhenAQueuedRowBelowTheTriggerIsOneThePerspectiveReads_ChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var below = await _eventAsync(conn, stream, 1, READ_TYPE);
    var trigger = await _eventAsync(conn, stream, 2, UNREAD_TYPE);
    await _flaggedCursorAsync(conn, stream, trigger);
    var belowWork = await _queueAsync(conn, stream, below);
    var triggerWork = await _queueAsync(conn, stream, trigger);

    var settled = await _settleAsync(conn, stream, trigger, [belowWork, triggerWork], await _generationAsync(conn, stream));

    await Assert.That(settled).IsFalse().Because("a queued event a newer instance reads is still its work");
    await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(2L);
  }

  [Test]
  public async Task Settle_APairWithNoCursor_ChangesNothingAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var trigger = await _eventAsync(conn, stream, 1, UNREAD_TYPE);
    var work = await _queueAsync(conn, stream, trigger);

    await Assert.That(await _settleAsync(conn, stream, trigger, [work], generation: 0)).IsFalse();
    await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task Settle_TakesOnlyThePairsOwnRowsAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    var other = await _stuckAsync(conn);

    var settled = await _settleAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work, other.Work], await _generationAsync(conn, stuck.Stream));

    await Assert.That(settled).IsTrue();
    await Assert.That(await _rowsAsync(conn, other.Stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task Settle_InDebugMode_KeepsTheRowAsProcessedAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('debug_mode', 'true', 'boolean')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = 'true'
      """);
    var stuck = await _stuckAsync(conn);

    await Assert.That(await _settleAsync(conn, stuck, await _generationAsync(conn, stuck.Stream))).IsTrue();

    await Assert.That(await _scalarAsync<bool>(conn, "SELECT processed_at IS NOT NULL FROM wh_perspective_events WHERE event_work_id = $1", stuck.Work))
      .IsTrue().Because("debug retention keeps completed rows");
  }

  [Test]
  public async Task Repair_ClearsTheCursorsWithNothingToReplay_LeavesTheRest_AndRunsOnceAsync() {
    await using var conn = await _openAsync();
    var stuck = await _stuckAsync(conn);
    // Flagged with nothing queued: the carry clears it in time; the upgrade clears it now.
    var unqueued = await _stuckAsync(conn);
    await _execAsync(conn, "DELETE FROM wh_perspective_events WHERE stream_id = $1", unqueued.Stream);
    var replayable = await _stuckAsync(conn);
    _ = await _eventAsync(conn, replayable.Stream, 2, READ_TYPE);
    await _execAsync(conn, "DELETE FROM wh_settings WHERE setting_key = $1", REPAIRED);

    var first = await _scalarAsync<int>(conn, "SELECT _wh_settle_rewinds_with_nothing_to_replay()");
    var late = await _stuckAsync(conn);
    var second = await _scalarAsync<int>(conn, "SELECT _wh_settle_rewinds_with_nothing_to_replay()");

    await Assert.That(first).IsEqualTo(2);
    await Assert.That(second).IsEqualTo(0).Because("the repair runs once per database");
    foreach (var stream in new[] { stuck.Stream, unqueued.Stream }) {
      var cursor = await _cursorAsync(conn, stream);
      await Assert.That((cursor.Status, cursor.Trigger, cursor.FlagTimes)).IsEqualTo((COMPLETED, (Guid?)null, false));
      await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(0L);
    }
    await Assert.That((await _cursorAsync(conn, stuck.Stream)).Position).IsEqualTo(stuck.Trigger).Because("the position is kept");
    foreach (var stream in new[] { replayable.Stream, late.Stream }) {
      await Assert.That((await _cursorAsync(conn, stream)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
      await Assert.That(await _rowsAsync(conn, stream)).IsEqualTo(1L);
    }
  }

  [Test]
  public async Task Repair_RanWithTheMigrations_AndLeftItsRecordAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _scalarAsync<string>(conn, "SELECT description FROM wh_settings WHERE setting_key = $1", REPAIRED))
      .Contains("0 cursor(s)", StringComparison.Ordinal).Because("a new database holds none, and the marker says what was done");
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _execAsync(conn, """
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), $1, 'perspective', $2, 'probe-service', $1, NOW(), NOW()),
             (gen_random_uuid(), $3, 'perspective', $4, 'probe-service', $3, NOW(), NOW())
      ON CONFLICT DO NOTHING
      """, READ_TYPE, PERSPECTIVE, UNREAD_TYPE, OTHER_PERSPECTIVE);
    return conn;
  }

  private static async Task<Stuck> _stuckAsync(NpgsqlConnection conn) {
    var stream = (Guid)TrackedGuid.New();
    var trigger = await _eventAsync(conn, stream, 1, UNREAD_TYPE);
    await _flaggedCursorAsync(conn, stream, trigger);
    return new Stuck(stream, trigger, await _queueAsync(conn, stream, trigger));
  }

  private static async Task<Guid> _eventAsync(NpgsqlConnection conn, Guid stream, int version, string type) {
    var id = (Guid)TrackedGuid.New();
    await _execAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, commit_sequence, flags)
      VALUES ($1, $2, $2, 'Order', $3, $4, NULL, NOW(), nextval('wh_commit_seq'), 0)
      """, id, stream, version, type);
    await _execAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, '{}'::jsonb, '{}'::jsonb)", id);
    return id;
  }

  private static Task _flaggedCursorAsync(NpgsqlConnection conn, Guid stream, Guid trigger) => _execAsync(conn, """
    INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id, rewind_flagged_at, rewind_first_flagged_at)
    VALUES ($1, $2, $3, 2 | 32, $3, NOW(), NOW())
    """, stream, PERSPECTIVE, trigger);

  private static async Task<Guid> _queueAsync(NpgsqlConnection conn, Guid stream, Guid eventId) {
    var work = (Guid)TrackedGuid.New();
    await _execAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES ($1, $2, $3, $4, compute_partition($2, 10000), 1, 5600, NOW())
      """, work, stream, PERSPECTIVE, eventId);
    return work;
  }

  private static Task<bool> _settleAsync(NpgsqlConnection conn, Stuck stuck, long? generation) =>
    _settleAsync(conn, stuck.Stream, stuck.Trigger, [stuck.Work], generation);

  private static async Task<bool> _settleAsync(NpgsqlConnection conn, Guid stream, Guid trigger, Guid[] work, long? generation) {
    await using var command = new NpgsqlCommand("SELECT wh_settle_empty_rewind($1, $2, $3, $4, $5)", conn);
    command.Parameters.AddWithValue(stream);
    command.Parameters.AddWithValue(PERSPECTIVE);
    command.Parameters.AddWithValue(trigger);
    command.Parameters.AddWithValue(work);
    command.Parameters.Add(new NpgsqlParameter { Value = (object?)generation ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
    return (bool)(await command.ExecuteScalarAsync())!;
  }

  private sealed record CursorRow(int Status, Guid? Trigger, Guid? Position, bool FlagTimes, long Generation);

  private static async Task<CursorRow> _cursorAsync(NpgsqlConnection conn, Guid stream) {
    await using var command = new NpgsqlCommand("""
      SELECT status::int, rewind_trigger_event_id, last_event_id, rewind_flagged_at IS NOT NULL OR rewind_first_flagged_at IS NOT NULL,
             COALESCE(generation, 0)
      FROM wh_perspective_cursors WHERE stream_id = $1 AND perspective_name = $2
      """, conn);
    command.Parameters.AddWithValue(stream);
    command.Parameters.AddWithValue(PERSPECTIVE);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return new CursorRow(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
      reader.GetBoolean(3), reader.GetInt64(4));
  }

  private static async Task<long> _generationAsync(NpgsqlConnection conn, Guid stream) => (await _cursorAsync(conn, stream)).Generation;

  private static Task<long> _rowsAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<long>(conn, "SELECT count(*) FROM wh_perspective_events WHERE stream_id = $1", stream);

  /// <summary>Waits until a session of this database waits on another's transaction, or the call ends first.</summary>
  private async Task<bool> _untilARowLockIsAwaitedAsync(Task call) {
    await using var observer = await _openAsync();
    while (!call.IsCompleted) {
      if (await _scalarAsync<long>(observer, """
        SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
        WHERE l.locktype = 'transactionid' AND NOT l.granted AND a.datname = current_database()
        """) > 0) {
        return true;
      }
      await Task.Yield();
    }
    return false;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.AddWithValue(arg);
    }
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.AddWithValue(arg);
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
