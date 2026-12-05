// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Configuration;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2811: a cursor flagged RewindRequired is rewound whether or not work is queued for its stream; the flag is the
/// request. A rewind runs from a drain pair, and a pair forms only from a queued row, so a flag on a settled stream (an
/// operator's or a maintenance declaration) was never acted on. <c>wh_carry_flagged_rewinds</c> queues the work that
/// carries such a flag: for each flagged cursor with no pending row, it declares the rewind again from its own trigger
/// through the one declaration every other writer uses (<c>_wh_rewind_perspectives_from</c>: the trigger floored to an
/// event that can be replayed, the snapshots from the trigger dropped, the replay frontier cleared and the trigger queued).
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/916_AFlaggedRewindIsCarriedWithoutQueuedWork.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class FlaggedRewindCarrySqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Probe.Orders+Projection";
  private const string OTHER_PERSPECTIVE = "Probe.Invoices+Projection";
  private const string COLLECTIVE = "__collective__";
  private const string EVENT_TYPE = "Probe.Contracts.OrderPlaced, Probe.Contracts";
  private const int COMPLETED = 2;
  private const int REWIND_REQUIRED = 32;
  private const int BACKGROUND_PRIORITY = 250;
  private static readonly DateTimeOffset _t0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _anHour = TimeSpan.FromHours(1);

  [Test]
  public async Task Carry_AFlaggedCursorWithNoQueuedWork_QueuesItsTrigger_ClearsItsFrontier_AndDropsTheSnapshotsFromTheTriggerAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var events = await _seedStreamAsync(conn, stream, 3);
    await _seedCursorAsync(conn, stream, PERSPECTIVE, last: events[2], trigger: events[1], replayedThrough: 1_000_000);
    await _seedSnapshotAsync(conn, stream, PERSPECTIVE, events[0], version: 1);
    await _seedSnapshotAsync(conn, stream, PERSPECTIVE, events[1], version: 2);

    var (carried, cleared) = await _carryAsync(conn, 10, _anHour, _t0);

    await Assert.That((carried, cleared)).IsEqualTo((1, 0));
    var pending = await _pendingAsync(conn, stream);
    await Assert.That(pending).IsEquivalentTo([(events[1], BACKGROUND_PRIORITY)])
      .Because("the trigger is queued for the perspective, at background priority, as every declared rewind queues it");
    var cursor = await _cursorAsync(conn, stream, PERSPECTIVE);
    await Assert.That(cursor.Status).IsEqualTo(COMPLETED | REWIND_REQUIRED).Because("still flagged: the queued row carries it");
    await Assert.That(cursor.Trigger).IsEqualTo(events[1]).Because("the cursor's own trigger, never another");
    await Assert.That(cursor.ReplayedThrough).IsNull()
      .Because("a frontier at or above the trigger would mark the queued trigger covered, and the drain would not rewind");
    await Assert.That(cursor.CarriedAt).IsEqualTo(_t0);
    await Assert.That(await _snapshotVersionsAsync(conn, stream, PERSPECTIVE)).IsEquivalentTo([1L])
      .Because("a snapshot at the trigger's version or above holds the fold the rewind replaces; one below it is kept");
  }

  [Test]
  public async Task Carry_LeavesACursorWithQueuedWork_AnUnflaggedOne_TheCollectiveSinks_AndOneWhoseTriggerTheStoreDoesNotHoldAsync() {
    await using var conn = await _openAsync();
    var queued = (Guid)TrackedGuid.New();
    var queuedEvents = await _seedStreamAsync(conn, queued, 2);
    await _seedCursorAsync(conn, queued, PERSPECTIVE, last: queuedEvents[1], trigger: queuedEvents[0]);
    await _queueAsync(conn, queued, PERSPECTIVE, queuedEvents[1]);
    var unflagged = (Guid)TrackedGuid.New();
    var unflaggedEvents = await _seedStreamAsync(conn, unflagged, 1);
    await _seedCursorAsync(conn, unflagged, PERSPECTIVE, last: unflaggedEvents[0], trigger: null);
    var collective = (Guid)TrackedGuid.New();
    var collectiveEvents = await _seedStreamAsync(conn, collective, 1);
    await _seedCursorAsync(conn, collective, COLLECTIVE, last: collectiveEvents[0], trigger: collectiveEvents[0]);
    var unknown = (Guid)TrackedGuid.New();
    var unknownEvents = await _seedStreamAsync(conn, unknown, 1);
    await _seedCursorAsync(conn, unknown, PERSPECTIVE, last: unknownEvents[0], trigger: (Guid)TrackedGuid.New());

    var (carried, cleared) = await _carryAsync(conn, 10, _anHour, _t0);

    await Assert.That((carried, cleared)).IsEqualTo((0, 0));
    await Assert.That((await _pendingAsync(conn, queued)).Select(p => p.EventId)).IsEquivalentTo([queuedEvents[1]])
      .Because("a flag with queued work is the drain pair's to resolve: nothing more is queued");
    await Assert.That(await _pendingAsync(conn, unflagged)).IsEmpty();
    await Assert.That(await _pendingAsync(conn, collective)).IsEmpty().Because("the collective sink rewinds by its own path");
    await Assert.That(await _pendingAsync(conn, unknown)).IsEmpty()
      .Because("a trigger the store does not hold has no row a drain could read; the flag is left as it is");
    await Assert.That((await _cursorAsync(conn, unknown, PERSPECTIVE)).Status).IsEqualTo(COMPLETED | REWIND_REQUIRED);
  }

  [Test]
  public async Task Carry_AFlagWithNothingReplayable_IsCleared_AndATriggerWithoutABody_IsMovedToItsFloorAsync() {
    await using var conn = await _openAsync();
    var reaped = (Guid)TrackedGuid.New();
    var reapedEvents = await _seedStreamAsync(conn, reaped, 2, withBodies: false);
    await _seedCursorAsync(conn, reaped, PERSPECTIVE, last: reapedEvents[1], trigger: reapedEvents[0]);
    var partly = (Guid)TrackedGuid.New();
    var partlyEvents = await _seedStreamAsync(conn, partly, 3, bodilessThrough: 1);
    await _seedCursorAsync(conn, partly, PERSPECTIVE, last: partlyEvents[2], trigger: partlyEvents[0]);

    var (carried, cleared) = await _carryAsync(conn, 10, _anHour, _t0);

    await Assert.That((carried, cleared)).IsEqualTo((1, 1));
    var reapedCursor = await _cursorAsync(conn, reaped, PERSPECTIVE);
    await Assert.That((reapedCursor.Status, reapedCursor.Trigger)).IsEqualTo((COMPLETED, (Guid?)null))
      .Because("no event at or after the trigger has a body, so the rewind can never replay anything: the flag is cleared");
    await Assert.That(await _pendingAsync(conn, reaped)).IsEmpty();
    var partlyCursor = await _cursorAsync(conn, partly, PERSPECTIVE);
    await Assert.That(partlyCursor.Trigger).IsEqualTo(partlyEvents[1])
      .Because("the trigger is moved to the first event after it that still has a body, its floor");
    await Assert.That((await _pendingAsync(conn, partly)).Select(p => p.EventId)).IsEquivalentTo([partlyEvents[1]])
      .Because("the floor is queued, never an event whose body is gone");
  }

  [Test]
  public async Task Carry_TakesAtMostItsBound_TheNextPassTakesTheRest_AndACarriedFlagWaitsForItsRetryAsync() {
    await using var conn = await _openAsync();
    var streams = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var stream = (Guid)TrackedGuid.New();
      streams.Add(stream);
      var events = await _seedStreamAsync(conn, stream, 1);
      await _seedCursorAsync(conn, stream, PERSPECTIVE, last: events[0], trigger: events[0]);
    }

    var (firstCarried, _) = await _carryAsync(conn, 2, _anHour, _t0);
    var (secondCarried, _) = await _carryAsync(conn, 2, _anHour, _t0);

    await Assert.That((firstCarried, secondCarried)).IsEqualTo((2, 1))
      .Because("two in the first pass, and the third in the next: a carried cursor has its row and is not taken again");

    // Every carried row went without a rewind (dead-lettered, say): the flags are still set and nothing is queued.
    await _execAsync(conn, "DELETE FROM wh_perspective_events");
    var (tooSoon, _) = await _carryAsync(conn, 10, _anHour, _t0 + TimeSpan.FromMinutes(59));
    var (due, _) = await _carryAsync(conn, 10, _anHour, _t0 + _anHour);

    await Assert.That(tooSoon).IsEqualTo(0).Because("a flag carried within the retry interval waits");
    await Assert.That(due).IsEqualTo(3).Because("once the interval has passed the flag is carried again");
  }

  [Test]
  public async Task Carry_SkipsACursorAnotherTransactionHolds_AndABoundOfZeroCarriesNothingAsync() {
    await using var conn = await _openAsync();
    var held = (Guid)TrackedGuid.New();
    var heldEvents = await _seedStreamAsync(conn, held, 1);
    await _seedCursorAsync(conn, held, PERSPECTIVE, last: heldEvents[0], trigger: heldEvents[0]);
    var free = (Guid)TrackedGuid.New();
    var freeEvents = await _seedStreamAsync(conn, free, 1);
    await _seedCursorAsync(conn, free, OTHER_PERSPECTIVE, last: freeEvents[0], trigger: freeEvents[0]);

    await Assert.That(await _carryAsync(conn, 0, _anHour, _t0)).IsEqualTo((0, 0));

    // Another instance's pass (or a completion writing the cursor) holds one row: this pass skips it rather than wait,
    // so two instances never carry the same cursor and neither blocks the other.
    await using var other = await _openAsync();
    await using var tx = await other.BeginTransactionAsync();
    await using (var lockRow = new NpgsqlCommand(
      "SELECT 1 FROM wh_perspective_cursors WHERE stream_id = @s FOR UPDATE", other, tx)) {
      lockRow.Parameters.AddWithValue("s", held);
      await lockRow.ExecuteScalarAsync();
    }
    var (carried, _) = await _carryAsync(conn, 10, _anHour, _t0);
    await tx.RollbackAsync();

    await Assert.That(carried).IsEqualTo(1);
    await Assert.That(await _pendingAsync(conn, held)).IsEmpty();
    await Assert.That((await _pendingAsync(conn, free)).Count).IsEqualTo(1);
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheCarryStepAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var steps = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<FlaggedRewindCarryStep>().ToList();

    await Assert.That(steps.Count).IsEqualTo(1).Because("a flag no queued work carries is carried in every Postgres host's maintenance cycle");
  }

  // ===== Helpers =====

  /// <summary>Opens a connection, with both perspectives reading the event type (a perspective reads only the types its
  /// association rows name, and a rewind starts only from an event its perspective reads).</summary>
  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _execAsync(conn, $$"""
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      SELECT gen_random_uuid(), '{{EVENT_TYPE}}', 'perspective', p, 'probe-service', '{{EVENT_TYPE}}', NOW(), NOW()
      FROM unnest(ARRAY['{{PERSPECTIVE}}', '{{OTHER_PERSPECTIVE}}']) p
      ON CONFLICT DO NOTHING
      """);
    return conn;
  }

  private static async Task<(int Carried, int Cleared)> _carryAsync(NpgsqlConnection conn, int max, TimeSpan retryAfter, DateTimeOffset now) {
    await using var cmd = new NpgsqlCommand("SELECT carried, cleared FROM wh_carry_flagged_rewinds(@max, @retry, @now)", conn);
    cmd.Parameters.AddWithValue(nameof(max), max);
    cmd.Parameters.AddWithValue("retry", retryAfter);
    cmd.Parameters.AddWithValue(nameof(now), now);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.GetInt32(1));
  }

  /// <summary>Events at versions 1..count of the perspective's type, stamped, with bodies unless told otherwise.</summary>
  private static async Task<List<Guid>> _seedStreamAsync(
      NpgsqlConnection conn, Guid streamId, int count, bool withBodies = true, int bodilessThrough = 0) {
    var ids = new List<Guid>();
    for (var v = 1; v <= count; v++) {
      var id = (Guid)TrackedGuid.New();
      ids.Add(id);
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at,
                                    commit_sequence, flags)
        VALUES (@id, @sid, @sid, 'Order', @v, @type, NULL, NOW(), nextval('wh_commit_seq'), 0);
        """;
      cmd.Parameters.AddWithValue("id", id);
      cmd.Parameters.AddWithValue("sid", streamId);
      cmd.Parameters.AddWithValue("v", v);
      cmd.Parameters.AddWithValue("type", EVENT_TYPE);
      await cmd.ExecuteNonQueryAsync();
      if (withBodies && v > bodilessThrough) {
        await using var body = conn.CreateCommand();
        body.CommandText = "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@id, '{}'::jsonb, '{}'::jsonb)";
        body.Parameters.AddWithValue("id", id);
        await body.ExecuteNonQueryAsync();
      }
    }
    return ids;
  }

  private static async Task _seedCursorAsync(
      NpgsqlConnection conn, Guid streamId, string perspective, Guid last, Guid? trigger, long? replayedThrough = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, rewind_trigger_event_id,
                                          rewind_flagged_at, rewind_first_flagged_at, replayed_through_commit_sequence)
      VALUES (@sid, @p, @last, @status, @trigger, CASE WHEN @flagged THEN @flaggedAt END, CASE WHEN @flagged THEN @flaggedAt END,
              @replayed)
      """;
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    cmd.Parameters.AddWithValue(nameof(last), last);
    cmd.Parameters.AddWithValue("status", trigger is null ? COMPLETED : COMPLETED | REWIND_REQUIRED);
    cmd.Parameters.AddWithValue(nameof(trigger), (object?)trigger ?? DBNull.Value);
    cmd.Parameters.AddWithValue("flagged", trigger is not null);
    cmd.Parameters.AddWithValue("flaggedAt", _t0 - TimeSpan.FromDays(30));
    cmd.Parameters.AddWithValue("replayed", (object?)replayedThrough ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _seedSnapshotAsync(NpgsqlConnection conn, Guid streamId, string perspective, Guid eventId, long version) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_snapshots (stream_id, perspective_name, snapshot_event_id, snapshot_data, sequence_number, snapshot_version)
      VALUES (@sid, @p, @e, jsonb_build_object(), @v, @v)
      """;
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    cmd.Parameters.AddWithValue("e", eventId);
    cmd.Parameters.AddWithValue("v", version);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _queueAsync(NpgsqlConnection conn, Guid streamId, string perspective, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES (gen_random_uuid(), @sid, @p, @e, compute_partition(@sid, 10000), 1, 0, NOW())
      """;
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    cmd.Parameters.AddWithValue("e", eventId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<List<(Guid EventId, int Priority)>> _pendingAsync(NpgsqlConnection conn, Guid streamId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id, priority FROM wh_perspective_events WHERE stream_id = @sid AND processed_at IS NULL";
    cmd.Parameters.AddWithValue("sid", streamId);
    var rows = new List<(Guid, int)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetInt32(1)));
    }
    return rows;
  }

  private sealed record CursorRow(int Status, Guid? Trigger, long? ReplayedThrough, DateTimeOffset? CarriedAt);

  private static async Task<CursorRow> _cursorAsync(NpgsqlConnection conn, Guid streamId, string perspective) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT status, rewind_trigger_event_id, replayed_through_commit_sequence, flag_carried_at
      FROM wh_perspective_cursors WHERE stream_id = @sid AND perspective_name = @p
      """;
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return new CursorRow(
      reader.GetInt32(0),
      reader.IsDBNull(1) ? null : reader.GetGuid(1),
      reader.IsDBNull(2) ? null : reader.GetInt64(2),
      reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
  }

  private static async Task<List<long>> _snapshotVersionsAsync(NpgsqlConnection conn, Guid streamId, string perspective) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT snapshot_version FROM wh_perspective_snapshots WHERE stream_id = @sid AND perspective_name = @p";
    cmd.Parameters.AddWithValue("sid", streamId);
    cmd.Parameters.AddWithValue("p", perspective);
    var versions = new List<long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      versions.Add(reader.GetInt64(0));
    }
    return versions;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
