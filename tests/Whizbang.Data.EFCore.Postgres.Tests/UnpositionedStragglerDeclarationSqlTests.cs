// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2788: the receive chain declares a rewind for a late event exactly when the replay would fold it before an event of
/// its origin the cursor already applied, so the cursor's fold stays the replay's order. Between two events with origin
/// positions the positions decide. Where either has none the replay places the unpositioned event by its id among all of
/// its origin's events (#2379), so the comparison is with every event of the origin the cursor applied, never only with
/// the last one: an origin stores events of one millisecond with ids in no order relative to their positions.
/// </summary>
/// <remarks>
/// Every case drives the real chain (<c>store_inbox_messages</c>, then <c>_emit_event_store_chain_for_inbox</c>), one
/// event per claim, as separate deliveries arrive. The ids are version 7 ids of one millisecond, ordered by their last
/// digits.
/// </remarks>
/// <docs>fundamentals/perspectives/rewind#detection</docs>
[Category("Shard4")]
public class UnpositionedStragglerDeclarationSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.UnpositionedStragglerProbeEvent";
  private const string PERSPECTIVE = "unpositioned_straggler_probe";
  private const int REWIND_REQUIRED = 32;

  /// <summary>
  /// The issue's case: two events of the origin applied, the first with the higher id; the late event without a position
  /// has an id between theirs. The replay places it before the first applied event (the first positioned event whose id
  /// sorts after its own), so it is a straggler, whatever its id says against the cursor's last event.
  /// </summary>
  [Test]
  public async Task UnpositionedLateEvent_WhoseIdSortsBetweenTheAppliedEvents_DeclaresTheRewindAsync() {
    var (conn, stream, origin, id) = await _arrangeAsync();
    await _receiveAsync(conn, stream, id(3), origin, 5);
    await _receiveAsync(conn, stream, id(1), origin, 6);
    await _cursorOnAsync(conn, stream, id(1));

    await _receiveAsync(conn, stream, id(2), origin, 0);

    await Assert.That(await _flagAsync(conn, stream)).IsEqualTo((REWIND_REQUIRED, (Guid?)id(2)))
      .Because("the replay folds the late event before the applied event at position 5, whose id sorts after its own");
  }

  /// <summary>
  /// A positioned late event after an unpositioned cursor event: the cursor applied an event at position 9 and then one
  /// without a position. The late event at position 4 comes before position 9 in the replay, so it is a straggler, though
  /// its id sorts after the cursor's last event.
  /// </summary>
  [Test]
  public async Task PositionedLateEvent_BeforeAnAppliedPosition_WhileTheCursorsLastEventHasNone_DeclaresTheRewindAsync() {
    var (conn, stream, origin, id) = await _arrangeAsync();
    await _receiveAsync(conn, stream, id(1), origin, 9);
    await _receiveAsync(conn, stream, id(3), origin, 0);
    await _cursorOnAsync(conn, stream, id(3));

    await _receiveAsync(conn, stream, id(5), origin, 4);

    await Assert.That(await _flagAsync(conn, stream)).IsEqualTo((REWIND_REQUIRED, (Guid?)id(5)))
      .Because("position 4 comes before the applied position 9, in the replay as at the origin");
  }

  /// <summary>
  /// Lock-in (passes before #2788): an unpositioned late event whose id sorts above every applied event of its origin is
  /// placed last by the replay, as the cursor applies it, so nothing is declared. An event without a position that arrives
  /// in order costs no rewind.
  /// </summary>
  [Test]
  public async Task UnpositionedLateEvent_WhoseIdSortsAboveEveryAppliedEvent_DoesNotDeclareAsync() {
    var (conn, stream, origin, id) = await _arrangeAsync();
    await _receiveAsync(conn, stream, id(1), origin, 5);
    await _receiveAsync(conn, stream, id(2), origin, 0);
    await _cursorOnAsync(conn, stream, id(2));

    await _receiveAsync(conn, stream, id(3), origin, 0);

    await Assert.That(await _flagAsync(conn, stream)).IsEqualTo((0, (Guid?)null));
  }

  /// <summary>
  /// Lock-in (passes before #2788): another origin's applied event with a higher id is not compared. The replay keeps the
  /// arrival order between origins (#2257), so the late event stays after it.
  /// </summary>
  [Test]
  public async Task UnpositionedLateEvent_AnotherOriginsAppliedEventWithAHigherId_DoesNotDeclareAsync() {
    var (conn, stream, origin, id) = await _arrangeAsync();
    await _receiveAsync(conn, stream, id(3), (Guid)TrackedGuid.New(), 7);
    await _receiveAsync(conn, stream, id(1), origin, 5);
    await _cursorOnAsync(conn, stream, id(1));

    await _receiveAsync(conn, stream, id(2), origin, 0);

    await Assert.That(await _flagAsync(conn, stream)).IsEqualTo((0, (Guid?)null))
      .Because("only the late event's own origin's applied events can come after it in the replay");
  }

  /// <summary>
  /// Lock-in (passes before #2788): between positioned events the positions decide, even where an applied event of the
  /// origin without a position has a higher id: the late event at position 8 comes after the applied position 5, and the
  /// unpositioned applied event comes before position 5 in the replay (its id sorts below position 5's).
  /// </summary>
  [Test]
  public async Task PositionedLateEvent_AfterTheAppliedPositions_DoesNotDeclare_WhateverTheIdsAsync() {
    var (conn, stream, origin, id) = await _arrangeAsync();
    await _receiveAsync(conn, stream, id(2), origin, 0);
    await _receiveAsync(conn, stream, id(4), origin, 5);
    await _cursorOnAsync(conn, stream, id(4));

    await _receiveAsync(conn, stream, id(1), origin, 8);

    await Assert.That(await _flagAsync(conn, stream)).IsEqualTo((0, (Guid?)null))
      .Because("position 8 follows position 5, and the unpositioned applied event comes before position 5 in the replay");
  }

  // ===== Helpers =====

  private async Task<(NpgsqlConnection Conn, Guid Stream, Guid Origin, Func<int, Guid> Id)> _arrangeAsync() {
    var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = """
        INSERT INTO wh_message_associations
          (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
        VALUES (gen_random_uuid(), @messageType, 'perspective', @target, 'test-svc', @messageType, NOW(), NOW())
        ON CONFLICT DO NOTHING
        """;
      cmd.Parameters.AddWithValue("messageType", EVENT_TYPE);
      cmd.Parameters.AddWithValue("target", PERSPECTIVE);
      await cmd.ExecuteNonQueryAsync();
    }
    var prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    return (conn, (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), tail => Guid.Parse($"{prefix}8000-{tail:D12}"));
  }

  /// <summary>One delivery: the event stored in the inbox (a zero sequence is none) and copied by its own claim.</summary>
  private static async Task _receiveAsync(NpgsqlConnection conn, Guid streamId, Guid eventId, Guid origin, long originSequence) {
    var instanceId = (Guid)TrackedGuid.New();
    var inbox = $$"""
      [{
        "MessageId": "{{eventId}}",
        "HandlerName": "TestHandler",
        "MessageType": "{{EVENT_TYPE}}",
        "EnvelopeType": "MessageEnvelope",
        "Envelope": {"p": {"Probe": 1}, "h": []},
        "Metadata": {},
        "Scope": null,
        "StreamId": "{{streamId}}",
        "IsEvent": true,
        "Flags": 0,
        "SourceServiceId": "{{origin}}",
        "SourceCommitSequence": {{originSequence}}
      }]
      """;
    await using (var store = conn.CreateCommand()) {
      store.CommandText = "SELECT * FROM store_inbox_messages(@p::jsonb, @inst, NOW() + INTERVAL '5 minutes', NOW(), 4)";
      store.Parameters.AddWithValue("p", inbox);
      store.Parameters.AddWithValue("inst", instanceId);
      await using var r = await store.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }
    await using (var lease = conn.CreateCommand()) {
      lease.CommandText = "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @id";
      lease.Parameters.AddWithValue("inst", instanceId);
      lease.Parameters.AddWithValue("id", eventId);
      await lease.ExecuteNonQueryAsync();
    }
    await using (var emit = conn.CreateCommand()) {
      emit.CommandText = "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW(), 4)";
      emit.Parameters.AddWithValue("inst", instanceId);
      _ = await emit.ExecuteScalarAsync();
    }
    await using var check = conn.CreateCommand();
    check.CommandText = "SELECT COALESCE(origin_commit_sequence, 0) FROM wh_event_store WHERE event_id = @id";
    check.Parameters.AddWithValue("id", eventId);
    await Assert.That(await check.ExecuteScalarAsync()).IsEqualTo(originSequence)
      .Because("precondition: the event is stored, with its origin position or none");
  }

  /// <summary>The cursor on an applied event: every event of the stream at or below its version applied and done.</summary>
  private static async Task _cursorOnAsync(NpgsqlConnection conn, Guid streamId, Guid lastEventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      UPDATE wh_perspective_events SET processed_at = NOW()
      WHERE stream_id = @stream AND perspective_name = @name
        AND event_id IN (SELECT e.event_id FROM wh_event_store e WHERE e.stream_id = @stream
                           AND e.version <= (SELECT version FROM wh_event_store WHERE event_id = @last));
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@stream, @name, @last, 2, NOW())
      ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = @last, status = 2;
      """;
    cmd.Parameters.AddWithValue("stream", streamId);
    cmd.Parameters.AddWithValue("name", PERSPECTIVE);
    cmd.Parameters.AddWithValue("last", lastEventId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<(int Flag, Guid? Trigger)> _flagAsync(NpgsqlConnection conn, Guid streamId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT status & 32, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @n";
    cmd.Parameters.AddWithValue("s", streamId);
    cmd.Parameters.AddWithValue("n", PERSPECTIVE);
    await using var r = await cmd.ExecuteReaderAsync();
    await Assert.That(await r.ReadAsync()).IsTrue().Because("the cursor exists");
    return (r.GetInt32(0), await r.IsDBNullAsync(1) ? null : r.GetGuid(1));
  }
}
