// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865 (migration 990): a superseding key's place in a lane is checked against its origin. The origin answers where it
/// counts the key in its own lane; the asker asks for the copies it counts at an inherited place not yet confirmed, and
/// moves a copy counted elsewhere to the origin's place, refolding the sealed epochs of both.
/// </summary>
/// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/990_AKeysPlaceIsTakenFromItsOrigin.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class OriginPlaceCheckSqlTests : EFCoreTestBase {
  private const string TYPE = "Probe.Contracts.KeySlotUpdated, Probe.Contracts";
  private const int SUPERSEDING = 128;
  private static readonly DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
  private static readonly long[] _answered = [1L, 4L, 9L];
  private static readonly long[] _otherOriginsAnswer = [2L];

  [Test]
  public async Task TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var copy1 = await _emitAsync(conn, stream, "k-1");
    var copy2 = await _emitAsync(conn, stream, "k-1");
    var plain = await _emitAsync(conn, stream, null);
    var place = await _scalarAsync(conn, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", copy1));

    await Assert.That(await _placeOfAsync(conn, copy1)).IsEqualTo((long?)place);
    await Assert.That(await _placeOfAsync(conn, copy2)).IsEqualTo((long?)place).Because("every copy answers the key's place");
    await Assert.That(await _placeOfAsync(conn, plain)).IsNull().Because("an event that supersedes nothing has no key place");

    await _executeAsync(conn, "SELECT * FROM wh_reap_superseded_events(5000)");
    await Assert.That(await _placeOfAsync(conn, copy2)).IsEqualTo((long?)place).Because("after a reap, the inherited place");

    // A cut takes the lane's last copy and carries the key; a newer copy answers the carried place.
    await _executeAsync(conn, "SELECT truncate_status FROM wh_truncate_stream_prefix(@s, @v)",
      ("s", stream), ("v", await _scalarAsync(conn, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", plain))));
    var copy3 = await _emitAsync(conn, stream, "k-1");
    await Assert.That(await _placeOfAsync(conn, copy3)).IsEqualTo((long?)place).Because("the place the cut carried the key at");
  }

  [Test]
  public async Task TheAsk_TakesUnconfirmedInheritedPlaces_OncePerInterval_OneOriginABatchAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var inherited = await _receiveAsync(conn, origin, stream, "k-1", 1);
    _ = await _receiveAsync(conn, origin, stream, "k-2", 2);
    var gone = await _receiveAsync(conn, origin, stream, "k-3", 3);
    await _executeAsync(conn, "UPDATE wh_event_store SET supersede_slot_at = 40 WHERE event_id = ANY(@ids)", ("ids", new[] { inherited, gone }));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', 'origin.requests', @at)
      """, ("o", origin), ("at", _now));
    _ = await _askAsync(conn, _now);   // marks both asked
    await _executeAsync(conn, "DELETE FROM wh_event_store WHERE event_id = @id", ("id", gone));

    var again = await _askAsync(conn, _now.AddMinutes(1));
    var later = await _askAsync(conn, _now.AddDays(2));

    await Assert.That(again).IsNull().Because("a copy asked within the interval is not asked again");
    await Assert.That(later).IsEqualTo($"{origin}:{inherited}")
      .Because("an unanswered check is asked again after the interval; a copy that is gone is forgotten; one at its own place is never asked");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_place_checks WHERE event_id = @id", ("id", gone))).IsEqualTo(0L);
  }

  [Test]
  public async Task AnAnsweredPlace_MovesTheCopyThere_RefoldsBothEpochs_AndIsConfirmedAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var moved = await _receiveAsync(conn, origin, stream, "k-1", 1);
    var kept = await _receiveAsync(conn, origin, stream, "k-2", 2);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), null, 3);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), null, 4);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), null, 5);
    await _executeAsync(conn, "UPDATE wh_event_store SET supersede_slot_at = 4 WHERE event_id = ANY(@ids)", ("ids", new[] { moved, kept }));
    await _sealAsync(conn);
    var other = (Guid)TrackedGuid.New();

    var count = await _scalarAsync(conn, "SELECT wh_apply_origin_places(@o, @ids, @places, @now)",
      ("o", origin), ("ids", new[] { moved, kept, (Guid)TrackedGuid.New() }), ("places", _answered), ("now", _now));
    var otherOrigin = await _scalarAsync(conn, "SELECT wh_apply_origin_places(@o, @ids, @places, @now)",
      ("o", other), ("ids", new[] { kept }), ("places", _otherOriginsAnswer), ("now", _now));

    await Assert.That(count).IsEqualTo(1L).Because("only the copy counted elsewhere moves");
    await Assert.That(otherOrigin).IsEqualTo(0L).Because("an answer moves only copies of the answering origin's lane");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_event_store WHERE event_id = @id AND supersede_slot_at IS NULL", ("id", moved)))
      .IsEqualTo(1L).Because("the origin counts it at its own position, so it inherits no place");
    await Assert.That(await _scalarAsync(conn, "SELECT supersede_slot_at FROM wh_event_store WHERE event_id = @id", ("id", kept))).IsEqualTo(4L);
    await Assert.That(await _verifyEpochsDriftAsync(conn)).IsEqualTo(0L)
      .Because("the sealed epochs of the old and the new place were refolded, so they agree with a recompute");
    await Assert.That(await _askAsync(conn, _now.AddDays(5))).IsNull()
      .Because("a confirmed place is not asked again");
  }

  // ===== helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<long?> _placeOfAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT slot_place FROM wh_origin_positions_of(@ids)";
    cmd.Parameters.AddWithValue("ids", new[] { id });
    var value = await cmd.ExecuteScalarAsync();
    return value is long place ? place : null;
  }

  private static async Task<string?> _askAsync(NpgsqlConnection conn, DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id, event_ids FROM wh_place_check_ask(100, INTERVAL '1 day', @now)";
    cmd.Parameters.AddWithValue(nameof(now), now);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return null;
    }
    return $"{reader.GetGuid(0)}:{string.Join(',', reader.GetFieldValue<Guid[]>(1))}";
  }

  private static async Task _sealAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '2', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    await _executeAsync(conn, "UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await _executeAsync(conn, "SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  private static async Task<long> _verifyEpochsDriftAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, "UPDATE wh_digest_epoch_seals SET rechecked_at = NULL");
    return await _scalarAsync(conn, "SELECT epochs_drifted FROM verify_digest_epochs(NOW(), 0, 1000)");
  }

  private static async Task<Guid> _emitAsync(NpgsqlConnection conn, Guid stream, string? key) {
    var id = (Guid)TrackedGuid.New();
    var instance = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
         status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
      VALUES (@id, 'slot-topic', @type, 'env', '{"p":{}}'::jsonb,
              CASE WHEN @key::text IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('sk', @key::text) END,
              NULL, 1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @sid, true, @flags, NOW() - INTERVAL '1 hour')
      """, ("id", id), ("type", TYPE), ("key", (object?)key ?? DBNull.Value), ("inst", instance), ("sid", stream),
      ("flags", key is null ? 0 : SUPERSEDING));
    await _executeAsync(conn, "SELECT _emit_event_store_chain(@ids, @inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10000)",
      ("ids", new[] { id }), ("inst", instance));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = @id", ("id", id));
    return id;
  }

  private static async Task<Guid> _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, string? key, long sequence) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      SELECT * FROM store_inbox_messages(
        jsonb_build_array(jsonb_build_object(
          'MessageId', @id::text, 'HandlerName', 'SlotHandler', 'MessageType', @type::text,
          'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
          'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', @flags,
          'Metadata', CASE WHEN @key::text IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('sk', @key::text) END,
          'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
        @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
      """, ("id", id), ("type", TYPE), ("sid", stream), ("flags", key is null ? 0 : SUPERSEDING), ("key", (object?)key ?? DBNull.Value),
      ("o", origin), ("seq", sequence), ("inst", (Guid)TrackedGuid.New()));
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
}
