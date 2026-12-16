// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2788, strict order under a rebuild: a rebuild in place of a strict perspective holds each stream it rewrites. Taking
/// the hold raises the cursor's generation; while it is live a worker's write is refused at any generation, and the
/// rebuild's own writes land only under its live hold. The rebuild's cursors are written only while the hold is its own,
/// and that write releases it. A worker reading the cursor is told it is held.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
[Category("Shard5")]
public class StrictOrderRebuildHoldSqlTests : EFCoreTestBase {
  private const string ACTION_TABLE = "wh_per_action_test";
  private const string PERSPECTIVE = "strict_rebuild_probe";
  private static readonly TimeSpan _holdFor = TimeSpan.FromMinutes(5);
  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task TakingAHold_RaisesTheGeneration_AndGivesAStreamWithNoCursorOneAtGenerationOneAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (cursored, fresh, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(conn, cursored, generation: 2);

    var held = await new EFCorePerspectiveRebuildHolds(context).TakeAsync(PERSPECTIVE, [cursored, fresh], holder, _holdFor);

    await Assert.That(held[cursored]).IsEqualTo(3L);
    await Assert.That(held[fresh]).IsEqualTo(1L);
    await Assert.That(await _generationAsync(conn, fresh)).IsEqualTo(1L).Because("the hold made the stream a cursor");
    await Assert.That(await _holderAsync(conn, cursored)).IsEqualTo(holder);
  }

  [Test]
  public async Task WhileHeld_AWorkersWriteIsRefusedAtAnyGeneration_TheRebuildsIsWrittenAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stream, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(conn, stream, generation: 2);
    var generation = (await new EFCorePerspectiveRebuildHolds(context).TakeAsync(PERSPECTIVE, [stream], holder, _holdFor))[stream];
    var sink = new EFCorePostgresPerspectiveWriteSink(context);

    var older = await sink.WriteAsync([_fenced(context, stream, new(stream, PERSPECTIVE, 2), "worker, older")]);
    var current = await sink.WriteAsync([_fenced(context, stream, new(stream, PERSPECTIVE, generation), "worker, current")]);
    var rebuild = await sink.WriteAsync([_fenced(context, stream, new(stream, PERSPECTIVE, generation, holder), "rebuild")]);

    await Assert.That(older.Single().Status).IsEqualTo(PerspectiveWriteStatus.CursorMoved);
    await Assert.That(current.Single().Status).IsEqualTo(PerspectiveWriteStatus.CursorMoved)
      .Because("a worker that read the cursor while it is held must not write over the rebuild");
    await Assert.That(rebuild.Single().Status).IsEqualTo(PerspectiveWriteStatus.Written);
    await Assert.That(await _nameAsync(conn, stream)).IsEqualTo("rebuild");
  }

  [Test]
  public async Task ALapsedHold_OrAnotherRebuildsHold_RefusesTheRebuildsWrite_AndALapsedOneLetsTheWorkerWriteAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (lapsed, taken, holder, other) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var holds = new EFCorePerspectiveRebuildHolds(context);
    var lapsedAt = (await holds.TakeAsync(PERSPECTIVE, [lapsed], holder, _holdFor))[lapsed];
    var takenAt = (await holds.TakeAsync(PERSPECTIVE, [taken], holder, _holdFor))[taken];
    var takenOverAt = (await holds.TakeAsync(PERSPECTIVE, [taken], other, _holdFor))[taken];
    await _lapseAsync(conn, lapsed);
    var sink = new EFCorePostgresPerspectiveWriteSink(context);

    var stalled = await sink.WriteAsync([_fenced(context, lapsed, new(lapsed, PERSPECTIVE, lapsedAt, holder), "stalled rebuild")]);
    var overtaken = await sink.WriteAsync([_fenced(context, taken, new(taken, PERSPECTIVE, takenOverAt, holder), "overtaken rebuild")]);
    var resumed = await sink.WriteAsync([_fenced(context, lapsed, new(lapsed, PERSPECTIVE, lapsedAt), "worker")]);

    await Assert.That(takenOverAt).IsEqualTo(takenAt + 1).Because("a second hold raises the generation again");
    await Assert.That(stalled.Single().Status).IsEqualTo(PerspectiveWriteStatus.CursorMoved);
    await Assert.That(overtaken.Single().Status).IsEqualTo(PerspectiveWriteStatus.CursorMoved);
    await Assert.That(resumed.Single().Status).IsEqualTo(PerspectiveWriteStatus.Written).Because("a lapsed hold holds nothing");
  }

  [Test]
  public async Task Completing_WritesEachCursorStillHeld_AndReleasesIt_ALapsedOneIsNotWrittenAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (kept, lapsed, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var holds = new EFCorePerspectiveRebuildHolds(context);
    var taken = await holds.TakeAsync(PERSPECTIVE, [kept, lapsed], holder, _holdFor);
    await _lapseAsync(conn, lapsed);
    var (keptEvent, lapsedEvent) = (await _eventAsync(conn, kept), await _eventAsync(conn, lapsed));

    var lost = await holds.CompleteAsync(
      [_completion(kept, keptEvent, taken[kept]), _completion(lapsed, lapsedEvent, taken[lapsed])], holder);

    await Assert.That(lost).IsEquivalentTo([lapsed]);
    await Assert.That(await _lastEventAsync(conn, kept)).IsEqualTo(keptEvent);
    await Assert.That(await _holderAsync(conn, kept)).IsNull().Because("the cursor's write releases its hold");
    await Assert.That(await _lastEventAsync(conn, lapsed)).IsNull().Because("a hold that lapsed writes no cursor");
  }

  // #3028 I3: a strict rebuild's cursor write keeps a rewind flag that says where the history changed, so the rewind still
  // decides after it, and clears one that does not. Flagged before the rebuild took its holds: one flagged while a hold is
  // live already refuses the rebuild's write of that cursor.
  [Test]
  public async Task Completing_KeepsARewindFlagThatSaysWhereTheHistoryChanged_AndClearsAnyOtherAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (changed, plain, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var holds = new EFCorePerspectiveRebuildHolds(context);
    await _cursorAsync(conn, changed, 1);
    await _cursorAsync(conn, plain, 1);
    var (changedEvent, plainEvent) = (await _eventAsync(conn, changed), await _eventAsync(conn, plain));
    foreach (var (stream, trigger, changePoint) in new[] { (changed, changedEvent, (Guid?)changedEvent), (plain, plainEvent, null) }) {
      await using var flag = new NpgsqlCommand(
        "UPDATE wh_perspective_cursors SET status = status | 32, rewind_trigger_event_id = @t, history_changed_at = @c "
        + "WHERE stream_id = @s AND perspective_name = @p", conn);
      flag.Parameters.AddWithValue("t", trigger);
      flag.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)changePoint ?? DBNull.Value });
      flag.Parameters.AddWithValue("s", stream);
      flag.Parameters.AddWithValue("p", PERSPECTIVE);
      await flag.ExecuteNonQueryAsync();
    }
    var taken = await holds.TakeAsync(PERSPECTIVE, [changed, plain], holder, _holdFor);

    var lost = await holds.CompleteAsync(
      [_completion(changed, changedEvent, taken[changed]), _completion(plain, plainEvent, taken[plain])], holder);

    await Assert.That(lost).IsEmpty();
    await Assert.That(await _flagAsync(conn, changed)).IsEqualTo((32, (Guid?)changedEvent));
    await Assert.That(await _flagAsync(conn, plain)).IsEqualTo((0, (Guid?)null));
  }

  private static async Task<(int Flag, Guid? Trigger)> _flagAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = new NpgsqlCommand(
      "SELECT status & 32, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p", conn);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("p", PERSPECTIVE);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), await reader.IsDBNullAsync(1) ? null : reader.GetGuid(1));
  }

  [Test]
  public async Task Releasing_ClearsOnlyItsOwnHold_AndLeavesTheGenerationAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stream, holder, other) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var holds = new EFCorePerspectiveRebuildHolds(context);
    var generation = (await holds.TakeAsync(PERSPECTIVE, [stream], holder, _holdFor))[stream];

    await holds.ReleaseAsync(PERSPECTIVE, [stream], other);
    var afterOther = await _holderAsync(conn, stream);
    await holds.ReleaseAsync(PERSPECTIVE, [stream], holder);
    var worker = await new EFCorePostgresPerspectiveWriteSink(context)
      .WriteAsync([_fenced(context, stream, new(stream, PERSPECTIVE, generation), "worker")]);

    await Assert.That(afterOther).IsEqualTo(holder);
    await Assert.That(await _holderAsync(conn, stream)).IsNull();
    await Assert.That(await _generationAsync(conn, stream)).IsEqualTo(generation);
    await Assert.That(worker.Single().Status).IsEqualTo(PerspectiveWriteStatus.Written);
  }

  [Test]
  public async Task TheCursorReads_SayAStreamIsHeld_UntilItsHoldIsReleasedOrLapsesAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (released, lapsed, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var holds = new EFCorePerspectiveRebuildHolds(context);
    await holds.TakeAsync(PERSPECTIVE, [released, lapsed], holder, _holdFor);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, _json);

    var heldOne = (await coordinator.GetPerspectiveCursorAsync(released, PERSPECTIVE))!.HeldByRebuild;
    var heldBatch = (await coordinator.GetPerspectiveCursorsBatchAsync([released])).Single().HeldByRebuild;
    await holds.ReleaseAsync(PERSPECTIVE, [released], holder);
    await _lapseAsync(conn, lapsed);

    await Assert.That(heldOne).IsTrue();
    await Assert.That(heldBatch).IsTrue();
    await Assert.That((await coordinator.GetPerspectiveCursorAsync(released, PERSPECTIVE))!.HeldByRebuild).IsFalse();
    await Assert.That((await coordinator.GetPerspectiveCursorsBatchAsync([lapsed])).Single().HeldByRebuild).IsFalse();
  }

  [Test]
  public async Task TheHolds_RequireAContext_AndTakeTheirHoldsInTheCallersTransactionAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var stream = Guid.CreateVersion7();

    await using (var transaction = await context.Database.BeginTransactionAsync()) {
      await new EFCorePerspectiveRebuildHolds(context).TakeAsync(PERSPECTIVE, [stream], Guid.CreateVersion7(), _holdFor);
      await transaction.RollbackAsync();
    }

    await Assert.That(() => new EFCorePerspectiveRebuildHolds(null!)).Throws<ArgumentNullException>();
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_perspective_cursors WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("the hold was taken in the caller's transaction, which rolled back");
  }

  [Test]
  public async Task Completing_OnlyStreamsThatReplayedNothing_WritesNothing_AndLeavesTheirHoldsForTheReleaseAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stream, holder) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var holds = new EFCorePerspectiveRebuildHolds(context);
    var taken = await holds.TakeAsync(PERSPECTIVE, [stream], holder, _holdFor);

    var lost = await holds.CompleteAsync([_completion(stream, Guid.Empty, taken[stream])], holder);

    await Assert.That(lost).IsEmpty();
    await Assert.That(await _holderAsync(conn, stream)).IsEqualTo(holder).Because("no cursor was written, so the hold stays");
  }

  // ===== Helpers =====

  private static PendingPerspectiveWrite _fenced(DbContext context, Guid id, PerspectiveCursorFence fence, string name) {
    using (PerspectiveCursorFences.Enter(fence)) {
      return new PostgresUpsertStrategy().PreparePendingWrite(context, new BaseUpsertStrategy.UpsertRowArgs<ActionTestModel>(ACTION_TABLE, id,
        new ActionTestModel { Id = id, Name = name, Value = 1 }, _meta(), new PerspectiveScope(), null, false, PerspectiveRowVersion.Unchecked))!;
    }
  }

  private static PerspectiveMetadata _meta() => new() {
    EventType = "StrictRebuildTestEvent",
    EventId = Guid.CreateVersion7().ToString("D"),
    Timestamp = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc),
  };

  private static PerspectiveCursorCompletion _completion(Guid stream, Guid last, long generation) => new() {
    StreamId = stream,
    PerspectiveName = PERSPECTIVE,
    LastEventId = last,
    Status = PerspectiveProcessingStatus.Completed,
    Generation = generation,
  };

  private static async Task _cursorAsync(NpgsqlConnection conn, Guid stream, long generation) {
    await _execAsync(conn, "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES (@s, @p, 2)",
      ("s", stream), ("p", PERSPECTIVE));
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET generation = @g WHERE stream_id = @s AND perspective_name = @p",
      ("g", generation), ("s", stream), ("p", PERSPECTIVE));
  }

  // A stored event of the stream, which a cursor's last event must be.
  private static async Task<Guid> _eventAsync(NpgsqlConnection conn, Guid stream) {
    var eventId = Guid.CreateVersion7();
    await _execAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
      VALUES (@e, @s, @s, 'StrictRebuildAgg', 1, 'Test.StrictRebuildEvent, Test', '{}'::jsonb, now());
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@e, '{}'::jsonb, '{"Hops": []}'::jsonb)
      """, ("e", eventId), ("s", stream));
    return eventId;
  }

  // The hold's deadline moved into the past on the database clock, as a rebuild that stalled leaves it.
  private static Task _lapseAsync(NpgsqlConnection conn, Guid stream) => _execAsync(conn,
    "UPDATE wh_perspective_cursors SET stream_lock_expiry = now() - interval '1 second' WHERE stream_id = @s AND perspective_name = @p",
    ("s", stream), ("p", PERSPECTIVE));

  private static async Task<long> _generationAsync(NpgsqlConnection conn, Guid stream) =>
    (long)(await _scalarAsync(conn, "SELECT generation FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
      ("s", stream), ("p", PERSPECTIVE)))!;

  private static async Task<Guid?> _holderAsync(NpgsqlConnection conn, Guid stream) =>
    await _scalarAsync(conn, "SELECT stream_lock_instance_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
      ("s", stream), ("p", PERSPECTIVE)) as Guid?;

  private static async Task<Guid?> _lastEventAsync(NpgsqlConnection conn, Guid stream) =>
    await _scalarAsync(conn, "SELECT last_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p",
      ("s", stream), ("p", PERSPECTIVE)) as Guid?;

  private static async Task<string?> _nameAsync(NpgsqlConnection conn, Guid id) =>
    await _scalarAsync(conn, $"SELECT data->>'Name' FROM {ACTION_TABLE} WHERE id = @id", ("id", id)) as string;

  private static async Task<object?> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    var scalar = await cmd.ExecuteScalarAsync();
    return scalar is DBNull ? null : scalar;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }
}
