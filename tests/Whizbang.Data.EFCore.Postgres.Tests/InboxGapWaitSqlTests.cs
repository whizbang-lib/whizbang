// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The receiver's bounded gap-wait (#1627). An order-critical event names its stream's previous published event at the
/// producer; when this service consumes that event's type, the inbox row records the predecessor and how long the event
/// may wait for it. The step that copies received events into the event store holds the row, unstored and undispatched,
/// while no event of its origin at that position is stored, until the wait runs out: then it is stored, and the normal
/// rewind path corrects the read model when the predecessor arrives later. A row that records no predecessor (the normal
/// flow, an older producer, an unconsumed predecessor type) never waits.
/// </summary>
/// <remarks>Every instant is a parameter (the store's and the claim's <c>p_now</c>), so nothing races the clock.</remarks>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
[Category("Shard4")]
public class InboxGapWaitSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.GapWaitProbeEvent";
  private const string PERSPECTIVE = "gap_wait_probe";
  private const int WAIT_MS = 30_000;
  private static readonly DateTimeOffset _t0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

  private readonly record struct Received(Guid Id, long Sequence, long? Predecessor = null, int? WaitMilliseconds = null);

  [Test]
  public async Task Store_RecordsThePredecessorAndTheWait_AndNothingForTheNormalFlowAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var ordered = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);
    var normal = new Received((Guid)TrackedGuid.New(), 12);

    await _storeAsync(conn, stream, origin, _t0, ordered, normal);

    await Assert.That(await _recordedAsync(conn, ordered.Id)).IsEqualTo("10/30000");
    await Assert.That(await _recordedAsync(conn, normal.Id)).IsEqualTo("/");
  }

  [Test]
  public async Task InOrder_ThePredecessorStoredFirst_TheEventIsStoredAtOnceAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var created = new Received((Guid)TrackedGuid.New(), 10);
    var shipped = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);

    await _receiveAsync(conn, stream, origin, _t0, created);
    await _receiveAsync(conn, stream, origin, _t0.AddSeconds(1), shipped);

    await Assert.That(await _versionAsync(conn, created.Id)).IsEqualTo(1L);
    await Assert.That(await _versionAsync(conn, shipped.Id)).IsEqualTo(2L)
      .Because("the predecessor is already stored, so nothing is waited for");
  }

  [Test]
  public async Task Reordered_TheEventWaits_UntilItsPredecessorArrives_ThenBothAreStoredInTheOriginsOrderAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var created = new Received((Guid)TrackedGuid.New(), 10);
    var shipped = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);

    var instance = await _receiveAsync(conn, stream, origin, _t0, shipped);

    await Assert.That(await _versionAsync(conn, shipped.Id)).IsNull()
      .Because("its predecessor, of a type this service consumes, has not arrived, and the wait has not run out");
    var (reason, error) = await _stateAsync(conn, shipped.Id);
    await Assert.That(reason).IsEqualTo((int)MessageFailureReason.AwaitingPredecessor);
    await Assert.That(error).Contains("position 10");

    await _receiveAsync(conn, stream, origin, _t0.AddSeconds(5), created, instance);

    await Assert.That(await _versionAsync(conn, created.Id)).IsEqualTo(1L);
    await Assert.That(await _versionAsync(conn, shipped.Id)).IsEqualTo(2L)
      .Because("once the predecessor arrives, the stream is stored in its origin's order");
    await Assert.That(await _stateAsync(conn, shipped.Id)).IsEqualTo(((int)MessageFailureReason.Unknown, (string?)null))
      .Because("a stored row no longer waits");
  }

  [Test]
  public async Task BothInOneClaim_ThePredecessorIsStoredFirst_AndNothingWaitsAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var created = new Received((Guid)TrackedGuid.New(), 10);
    var shipped = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);

    _ = await _receiveAsync(conn, stream, origin, _t0, shipped, created);

    await Assert.That(await _versionAsync(conn, created.Id)).IsEqualTo(1L);
    await Assert.That(await _versionAsync(conn, shipped.Id)).IsEqualTo(2L);
  }

  [Test]
  public async Task ALaterEventOfTheStream_WaitsBehindTheWaitingOne_WhateverItsOwnFlowAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var created = new Received((Guid)TrackedGuid.New(), 10);
    var shipped = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);
    var noted = new Received((Guid)TrackedGuid.New(), 12);

    var instance = await _receiveAsync(conn, stream, origin, _t0, shipped, noted);

    await Assert.That(await _versionAsync(conn, noted.Id)).IsNull()
      .Because("a stream is stored in order, so an event of the normal flow behind a waiting one waits with it");

    _ = await _receiveAsync(conn, stream, origin, _t0.AddSeconds(2), created, instance);

    await Assert.That(await _versionAsync(conn, created.Id)).IsEqualTo(1L);
    await Assert.That(await _versionAsync(conn, shipped.Id)).IsEqualTo(2L);
    await Assert.That(await _versionAsync(conn, noted.Id)).IsEqualTo(3L);
  }

  [Test]
  public async Task ThePredecessorNeverArrives_TheEventProceedsAtTheBound_AndTheLateOneDeclaresTheRewindAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    await _registerAssociationAsync(conn);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var created = new Received((Guid)TrackedGuid.New(), 10);
    var shipped = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);

    var instance = await _receiveAsync(conn, stream, origin, _t0, shipped);
    await _emitAsync(conn, instance, _t0.AddMilliseconds(WAIT_MS - 1), [shipped.Id]);
    await Assert.That(await _versionAsync(conn, shipped.Id)).IsNull().Because("the wait has not run out");

    await _emitAsync(conn, instance, _t0.AddMilliseconds(WAIT_MS), [shipped.Id]);
    await Assert.That(await _versionAsync(conn, shipped.Id)).IsEqualTo(1L)
      .Because("at the bound the event proceeds, so a lost or filtered predecessor never stalls the stream");

    await _seedCursorAsync(conn, stream, shipped.Id);
    _ = await _receiveAsync(conn, stream, origin, _t0.AddMinutes(5), created);

    await Assert.That(await _versionAsync(conn, created.Id)).IsEqualTo(2L);
    var (status, trigger) = await _cursorAsync(conn, stream);
    await Assert.That(status & 32).IsEqualTo(32)
      .Because("the late predecessor comes first in its origin's order, so the normal rewind path corrects the read model");
    await Assert.That(trigger).IsEqualTo(created.Id);
  }

  [Test]
  public async Task AnotherOriginsEventAtThatPosition_DoesNotEndTheWaitAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin, other) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var others = new Received((Guid)TrackedGuid.New(), 10);
    var shipped = new Received((Guid)TrackedGuid.New(), 11, Predecessor: 10, WaitMilliseconds: WAIT_MS);

    _ = await _receiveAsync(conn, stream, other, _t0, others);
    _ = await _receiveAsync(conn, stream, origin, _t0.AddSeconds(1), shipped);

    await Assert.That(await _versionAsync(conn, shipped.Id)).IsNull()
      .Because("positions number one origin's commits; another origin's event at the same number is not the predecessor");
  }

  [Test]
  public async Task NoPredecessorRecorded_IsTheNormalFlow_EvenWithAGapAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var (stream, origin) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var older = new Received((Guid)TrackedGuid.New(), 11);

    _ = await _receiveAsync(conn, stream, origin, _t0, older);

    await Assert.That(await _versionAsync(conn, older.Id)).IsEqualTo(1L)
      .Because("an older producer sends no predecessor, and a row without one is stored as it always was");
  }

  // ============================================================================
  // helpers
  // ============================================================================

  private static async Task _storeAsync(NpgsqlConnection conn, Guid stream, Guid origin, DateTimeOffset now, params Received[] rows) {
    var json = "[" + string.Join(",", rows.Select(r => $$"""
      {
        "MessageId": "{{r.Id}}",
        "HandlerName": "TestHandler",
        "MessageType": "{{EVENT_TYPE}}",
        "EnvelopeType": "MessageEnvelope",
        "Envelope": {"p": {"Probe": 1}, "h": []},
        "Metadata": {},
        "Scope": null,
        "StreamId": "{{stream}}",
        "IsEvent": true,
        "Flags": 0,
        "SourceServiceId": "{{origin}}",
        "SourceCommitSequence": {{r.Sequence}},
        "PredecessorCommitSequence": {{(r.Predecessor is { } p ? p.ToString(CultureInfo.InvariantCulture) : "null")}},
        "PredecessorWaitMilliseconds": {{(r.WaitMilliseconds is { } w ? w.ToString(CultureInfo.InvariantCulture) : "null")}}
      }
      """)) + "]";
    await using var store = conn.CreateCommand();
    store.CommandText = "SELECT * FROM store_inbox_messages(@p::jsonb, NULL::uuid, NULL::timestamptz, @now, 4)";
    store.Parameters.AddWithValue("p", json);
    store.Parameters.AddWithValue(nameof(now), now);
    await using var reader = await store.ExecuteReaderAsync();
    while (await reader.ReadAsync()) { /* drain */ }
  }

  /// <summary>Stores the rows (a delivery), leases them with any rows already waiting to the instance, and runs the
  /// claim's copy into the event store at <paramref name="now"/>.</summary>
  private static async Task<Guid> _receiveAsync(
      NpgsqlConnection conn, Guid stream, Guid origin, DateTimeOffset now, Received row, Guid? instance = null) =>
    await _receiveAsync(conn, stream, origin, now, [row], instance);

  private static async Task<Guid> _receiveAsync(
      NpgsqlConnection conn, Guid stream, Guid origin, DateTimeOffset now, Received first, Received second) =>
    await _receiveAsync(conn, stream, origin, now, [first, second], null);

  private static async Task<Guid> _receiveAsync(
      NpgsqlConnection conn, Guid stream, Guid origin, DateTimeOffset now, Received[] rows, Guid? instance) {
    var owner = instance ?? (Guid)TrackedGuid.New();
    await _storeAsync(conn, stream, origin, now, rows);
    await _emitAsync(conn, owner, now, [.. rows.Select(r => r.Id)]);
    return owner;
  }

  private static async Task _emitAsync(NpgsqlConnection conn, Guid instance, DateTimeOffset now, Guid[] ids) {
    await using (var lease = conn.CreateCommand()) {
      lease.CommandText = """
        UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = @now + INTERVAL '1 hour'
        WHERE message_id = ANY(@ids) OR (instance_id = @inst AND processed_at IS NULL)
        """;
      lease.Parameters.AddWithValue("inst", instance);
      lease.Parameters.AddWithValue(nameof(now), now);
      lease.Parameters.AddWithValue(nameof(ids), ids);
      await lease.ExecuteNonQueryAsync();
    }
    await using var emit = conn.CreateCommand();
    emit.CommandText = "SELECT _emit_event_store_chain_for_inbox(@inst, @now + INTERVAL '1 hour', @now, 4)";
    emit.Parameters.AddWithValue("inst", instance);
    emit.Parameters.AddWithValue(nameof(now), now);
    _ = await emit.ExecuteScalarAsync();
  }

  private static async Task<long?> _versionAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT version FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    return await cmd.ExecuteScalarAsync() is { } version and not DBNull ? Convert.ToInt64(version, CultureInfo.InvariantCulture) : null;
  }

  private static async Task<string> _recordedAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(source_predecessor_sequence::text, '') || '/' || COALESCE(predecessor_wait_ms::text, '')
      FROM wh_inbox WHERE message_id = @id
      """;
    cmd.Parameters.AddWithValue("id", messageId);
    return (string?)await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException("the row was not stored; the probe proves nothing");
  }

  private static async Task<(int Reason, string? Error)> _stateAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT failure_reason, error FROM wh_inbox_state WHERE message_id = @id";
    cmd.Parameters.AddWithValue("id", messageId);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("the row has no state; the probe proves nothing");
    }
    return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
  }

  private static async Task _registerAssociationAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @type, 'perspective', @target, 'test-svc', @type, NOW(), NOW())
      ON CONFLICT DO NOTHING
      """;
    cmd.Parameters.AddWithValue("type", EVENT_TYPE);
    cmd.Parameters.AddWithValue("target", PERSPECTIVE);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _seedCursorAsync(NpgsqlConnection conn, Guid stream, Guid lastEventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@stream, @name, @last, 2, NOW())
      ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = @last, status = 2
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("name", PERSPECTIVE);
    cmd.Parameters.AddWithValue("last", lastEventId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<(int Status, Guid? Trigger)> _cursorAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT status, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @n";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("n", PERSPECTIVE);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return (0, null);
    }
    return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }
}
