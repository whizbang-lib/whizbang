// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865 (rule semantics 4, owner decision 2026-12-06): a superseding key whose copies come from more than one lane is
/// counted in each lane, once, by that lane's oldest copy at its position. Each origin answers the key once in its own
/// lane whatever else it holds, so a lane that counted the key only when its copy was the oldest across every lane read
/// one slot short of its origin's answer, for good. An inherited place passes only within a lane; the reaper removes a
/// copy only when a newer copy of the same lane stays; and a cut that removes a lane's last copy carries the lane's count.
/// </summary>
/// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/959_ASupersedingKeyIsCountedInEachLane.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/960_MixedLaneKeysAreRecountedOnce.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class MixedOriginSlotSqlTests : EFCoreTestBase {
  private const string TYPE = "Probe.Contracts.KeySlotUpdated, Probe.Contracts";
  private const int SUPERSEDING = 128;

  [Test]
  public async Task AKeyReceivedFromTwoOrigins_IsCountedInEachOriginsLaneAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, first, stream, "k-1", 1);
    await _receiveAsync(conn, second, stream, "k-1", 1);

    await Assert.That((await _laneCountAsync(conn, first), await _laneCountAsync(conn, second))).IsEqualTo((1L, 1L))
      .Because("each origin answers the key once in its own lane, so each lane here must count it once");
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L).Because("the stored digests count what a recompute counts");
  }

  [Test]
  public async Task AKeyThisServiceWrites_AfterReceivingItFromAnOrigin_IsCountedInItsOwnLane_AsItsOwnAnswerAsync() {
    // This service is an origin too: it answers its own lane, and holding another origin's older copy of the key must not
    // take the key out of that answer, or every consumer of it reads one slot more than this service answers.
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, other, stream, "k-1", 1);
    await _emitAsync(conn, stream, "k-1");

    await Assert.That((await _laneCountAsync(conn, null), await _laneCountAsync(conn, other))).IsEqualTo((1L, 1L));
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L);
  }

  [Test]
  public async Task TheReaper_RemovesACopyOnlyForANewerOneOfItsOwnLane_AndNeitherLanesCountMovesAsync() {
    // Arrival order: the first origin's copy 1, the second origin's copy, the first origin's copy 2. Copy 1 is superseded
    // in its own lane and goes; the second origin's copy is its lane's only one and stays, though copy 2 is newer.
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    var copy1 = await _receiveAsync(conn, first, stream, "k-1", 1);
    var secondCopy = await _receiveAsync(conn, second, stream, "k-1", 1);
    var copy2 = await _receiveAsync(conn, first, stream, "k-1", 2);
    var before = (await _laneCountAsync(conn, first), await _laneCountAsync(conn, second));

    await _executeAsync(conn, "SELECT * FROM wh_reap_superseded_events(5000)");

    await Assert.That(await _storedAsync(conn, copy1, secondCopy, copy2)).IsEqualTo("0,1,1")
      .Because("only a copy a newer copy of its own lane supersedes is removed");
    await Assert.That((await _laneCountAsync(conn, first), await _laneCountAsync(conn, second))).IsEqualTo(before)
      .Because("reaping is timing, local to this service: it never moves what either lane counts");
    await Assert.That(before).IsEqualTo((1L, 1L));
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_superseded_events WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("a copy kept for its lane is not left queued, holding the queue's head");
  }

  [Test]
  public async Task ACutThatRemovesALanesLastCopy_CarriesThatLanesCount_WhileTheOtherLanesNewerCopyStaysAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    var older = await _receiveAsync(conn, first, stream, "k-1", 1);
    _ = await _receiveAsync(conn, second, stream, "k-1", 1);

    var status = await _textAsync(conn, "SELECT archive_status FROM wh_archive_stream(@s, @v, 'test://archive')",
      ("s", stream), ("v", await _scalarAsync(conn, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", older))));

    await Assert.That(status).IsEqualTo("archived");
    await Assert.That((await _laneCountAsync(conn, first), await _laneCountAsync(conn, second))).IsEqualTo((1L, 1L))
      .Because("the first origin's lane lost its only copy to the cut, which carries its count; it never moves to another lane");
  }

  [Test]
  public async Task ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync() {
    // The cut removes the lane's only copy and carries the key's count at its place. A newer copy of the same lane then
    // arrives: the origin counts the key once (its oldest copy's place), so this lane must too, not once for the carried
    // copy and once for the new one.
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var origin = (Guid)TrackedGuid.New();
    var older = await _receiveAsync(conn, origin, stream, "k-1", 1);
    _ = await _receiveAsync(conn, origin, stream, "k-2", 2);
    await _archiveThroughAsync(conn, stream, older);
    await Assert.That(await _laneCountAsync(conn, origin)).IsEqualTo(2L).Because("precondition: the carried key and k-2");

    _ = await _receiveAsync(conn, origin, stream, "k-1", 3);

    await Assert.That(await _laneCountAsync(conn, origin)).IsEqualTo(2L)
      .Because("the key the cut carried is counted once, at its first copy's place; the new copy adds nothing");
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L).Because("a recompute counts it the same way");

    await _archiveWholeAsync(conn, stream);
    await Assert.That(await _laneCountAsync(conn, origin)).IsEqualTo(2L)
      .Because("a cut of the new copy carries nothing more for the key: it was carried already; k-2 is carried with it");
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L);
  }

  [Test]
  public async Task TheUpgrade_RecountsTheStreamsOfMixedLaneKeys_AndBumpsTheGenerationOnce_WhenThisServicesLaneIsAmongThemAsync() {
    await using var conn = await _openAsync();
    var mixed = (Guid)TrackedGuid.New();
    var plain = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, other, mixed, "k-1", 1);
    await _emitAsync(conn, mixed, "k-1");
    await _emitAsync(conn, plain, "k-2");
    // The stored digests as a release before rule semantics 4 counted them: the key only in the oldest copy's lane.
    await _executeAsync(conn, "DELETE FROM wh_stream_digests WHERE stream_id = @s AND origin_service_id = @z",
      ("s", mixed), ("z", Guid.Empty));
    var generation = await _generationAsync(conn);

    var recounted = await _scalarAsync(conn, "SELECT wh_recount_mixed_lane_keys()");

    await Assert.That(recounted).IsEqualTo(1L).Because("only the stream whose key has copies in two lanes is recounted");
    await Assert.That(await _healAsync(conn)).IsEqualTo(0L).Because("its stored digests count the key in each lane again");
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generation + 1)
      .Because("this service's own lane now counts a key it did not, so its consumers re-verify, once");
    await Assert.That(await _scalarAsync(conn, "SELECT wh_recount_mixed_lane_keys()")).IsEqualTo(1L);
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generation + 2)
      .Because("a direct call recounts again; the migration runs it once, gated by its setting");
  }

  [Test]
  public async Task TheUpgrade_OfReceivedLanesOnly_LeavesTheGenerationAloneAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, (Guid)TrackedGuid.New(), stream, "k-1", 1);
    await _receiveAsync(conn, (Guid)TrackedGuid.New(), stream, "k-1", 1);
    var generation = await _generationAsync(conn);

    await Assert.That(await _scalarAsync(conn, "SELECT wh_recount_mixed_lane_keys()")).IsEqualTo(1L);
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generation)
      .Because("nothing a consumer verified of this service's own lane moved");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_settings WHERE setting_key = 'mixed_lane_keys_recounted'"))
      .IsEqualTo(1L).Because("the migration ran the recount once and recorded it");
  }

  [Test]
  public async Task TheUpgrade_WithNoMixedLaneKey_RecountsNothingAsync() {
    await using var conn = await _openAsync();
    await _emitAsync(conn, (Guid)TrackedGuid.New(), "k-1");
    var generation = await _generationAsync(conn);

    await Assert.That(await _scalarAsync(conn, "SELECT wh_recount_mixed_lane_keys()")).IsEqualTo(0L);
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generation);
  }

  // ===== helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<long> _laneCountAsync(NpgsqlConnection conn, Guid? lane) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(SUM(event_count), 0) FROM compute_type_digests_epoch(@o, NULL, NOW(), 0)";
    cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)lane ?? DBNull.Value });
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task _archiveThroughAsync(NpgsqlConnection conn, Guid stream, Guid through) {
    var status = await _textAsync(conn, "SELECT archive_status FROM wh_archive_stream(@s, @v, 'test://archive')",
      ("s", stream), ("v", await _scalarAsync(conn, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", through))));
    if (status != "archived") {
      throw new InvalidOperationException($"the setup's archive did not run: {status}");
    }
  }

  private static async Task _archiveWholeAsync(NpgsqlConnection conn, Guid stream) {
    var status = await _textAsync(conn, "SELECT archive_status FROM wh_archive_stream(@s, NULL, 'test://archive')", ("s", stream));
    if (status != "archived") {
      throw new InvalidOperationException($"the setup's archive did not run: {status}");
    }
  }

  private static Task<long> _healAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT COUNT(*) FROM _wh_heal_stream_digests(NULL, INTERVAL '0 seconds', false) WHERE kind <> 'filled'");

  private static Task<long> _generationAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT COALESCE((SELECT setting_value::bigint FROM wh_settings WHERE setting_key = 'integrity_origin_generation'), 0)");

  private static async Task<string> _storedAsync(NpgsqlConnection conn, params Guid[] ids) {
    var held = new string[ids.Length];
    for (var i = 0; i < ids.Length; i++) {
      held[i] = (await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = @id", ("id", ids[i])))
        .ToString(CultureInfo.InvariantCulture);
    }
    return string.Join(',', held);
  }

  private static async Task _emitAsync(NpgsqlConnection conn, Guid stream, string key) {
    var id = (Guid)TrackedGuid.New();
    var instance = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
         status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
      VALUES (@id, 'slot-topic', @type, 'env', '{"p":{}}'::jsonb, jsonb_build_object('sk', @key::text),
              NULL, 1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @sid, true, @flags, NOW() - INTERVAL '1 hour')
      """, ("id", id), ("type", TYPE), ("key", key), ("inst", instance), ("sid", stream), ("flags", SUPERSEDING));
    await _executeAsync(conn, "SELECT _emit_event_store_chain(@ids, @inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10000)",
      ("ids", new[] { id }), ("inst", instance));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = @id", ("id", id));
  }

  private static async Task<Guid> _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, string key, long sequence) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      SELECT * FROM store_inbox_messages(
        jsonb_build_array(jsonb_build_object(
          'MessageId', @id::text, 'HandlerName', 'SlotHandler', 'MessageType', @type::text,
          'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
          'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', @flags,
          'Metadata', jsonb_build_object('sk', @key::text), 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
        @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
      """, ("id", id), ("type", TYPE), ("sid", stream), ("flags", SUPERSEDING), ("key", key), ("o", origin), ("seq", sequence),
      ("inst", (Guid)TrackedGuid.New()));
    var instance = (Guid)TrackedGuid.New();
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = @id",
      ("inst", instance), ("id", id));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)",
      ("inst", instance));
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = @id", ("id", id));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = @id", ("id", id));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = @id", ("id", id));
    if (await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = @id AND supersede_key = @key", ("id", id), ("key", key)) != 1) {
      throw new InvalidOperationException("the setup did not store the superseding copy");
    }
    return id;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      // Drained: run for its effect.
    }
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }
}
