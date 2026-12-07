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
using Whizbang.Core.Archival;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A seal, a consumer's reported seal and a lane's sealed frontier are positions in a lane: the place a row is counted at
/// in the digest windows. That place is the row's stored sequence (its commit sequence, or for a received row its
/// origin's commit sequence), except for a superseding row that inherited its key's place from a deleted copy
/// (<c>supersede_slot_at</c>, migration 461): it is counted there instead. The cut gate (<c>_wh_cut_awaits_seal</c>)
/// compared only the stored sequence, so a row counted at a place above the seal, but stored below it, was cut while
/// the window it is counted in was unproven. The gate now waits while either place is unproven.
/// </summary>
/// <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/981_ACutWaitsAtTheRowsLanePosition.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class CutAtTheLanePositionSqlTests : EFCoreTestBase {
  private const string TYPE = "Whizbang.Tests.LanePositionCutEvent, Whizbang.Tests";

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Archive_OfAReceivedRowCountedAboveTheSeal_WaitsForTheSeal_ThoughItIsStoredBelowItAsync(bool inheritedAbove) {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, 2]);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [3, 4, 5, 6, 7, 8]);
    await _sealAsync(conn, width: 2);
    if (inheritedAbove) {
      // The row stored at the origin's position 2 is counted at position 6, the place its key's deleted copy held.
      await _executeAsync(conn, "UPDATE wh_event_store SET supersede_slot_at = 6 WHERE event_id = @id", ("id", ids[1]));
    }
    await _executeAsync(conn,
      "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, 4, NOW())", ("o", origin));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', 'origin.requests', NOW())
      """, ("o", origin));
    await _setAsync(conn, "integrity_cut_waits_for_seal", "true", "boolean");

    var status = await _archiveAsync(conn, stream);

    await Assert.That(status).IsEqualTo(inheritedAbove ? ArchiveStatus.AWAITING_SEAL : "archived")
      .Because(inheritedAbove
        ? "the row is counted at position 6, above the seal at 4: the window that holds it is not proven"
        : "positive control: counted at its own position 2, below the seal, the row is proven and the cut proceeds");
    if (inheritedAbove) {
      // The record of the held cut names the origin and the place its seal must pass, so a seal advance past 6 retries it.
      var holder = await _scalarAsync(conn, "SELECT COUNT(*) FROM _wh_cut_seal_holder(@s, NULL) WHERE holder_origin_service_id = @o AND holder_through = 6",
        ("s", stream), ("o", origin));
      await Assert.That(holder).IsEqualTo(1L).Because("the cut is held by the origin's seal, at the row's place 6");
    }
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Truncate_OfALocalRowCountedAboveAConsumersSeal_WaitsForIt_ThoughItIsStoredBelowItAsync(bool inheritedAbove) {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _emitAsync(conn, stream, 5);
    await _sealAsync(conn, width: 2);
    var first = await _scalarAsync(conn, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", ids[0]));
    var last = await _scalarAsync(conn, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", ids[4]));
    if (inheritedAbove) {
      await _executeAsync(conn, "UPDATE wh_event_store SET supersede_slot_at = @at WHERE event_id = @id", ("at", last), ("id", ids[0]));
    }
    await _setAsync(conn, "integrity_cut_waits_for_seal", "true", "boolean");
    await _setAsync(conn, "integrity_cut_waits_for_consumers", "true", "boolean");
    // #2816: a consumer reported it has verified this service's lane through the position after the first row.
    await _executeAsync(conn, "SELECT wh_record_consumer_seal('consumer-a', @s, NOW())", ("s", first + 1));

    var status = await _truncateAsync(conn, stream, await _versionOfAsync(conn, ids[0]));

    await Assert.That(status).IsEqualTo(inheritedAbove ? ArchiveStatus.AWAITING_SEAL : "truncated")
      .Because(inheritedAbove
        ? "the row is counted at the lane's last position, which no consumer has verified"
        : "positive control: counted at its own position, below every consumer's seal, the row is proven");
  }

  // ===== helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<Guid[]> _emitAsync(NpgsqlConnection conn, Guid stream, int n) {
    Guid[] ids = [.. Enumerable.Range(0, n).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var instance = (Guid)TrackedGuid.New();
    foreach (var id in ids) {
      await _executeAsync(conn, """
        INSERT INTO wh_outbox
          (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
           status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
        VALUES (@id, 'cut-topic', @type, 'env', '{"p":{}}'::jsonb, '{}'::jsonb, NULL,
                1, 0, @inst, NOW() + INTERVAL '5 minutes', 0, @sid, true, 0, NOW() - INTERVAL '1 hour')
        """, ("id", id), ("type", TYPE), ("inst", instance), ("sid", stream));
    }
    await _executeAsync(conn, "SELECT _emit_event_store_chain(@ids, @inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10000)",
      ("ids", ids), ("inst", instance));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY(@ids)", ("ids", ids));
    return ids;
  }

  private static async Task<Guid[]> _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, long[] sequences) {
    Guid[] ids = [.. Enumerable.Range(0, sequences.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    for (var i = 0; i < ids.Length; i++) {
      await _executeAsync(conn, """
        SELECT * FROM store_inbox_messages(
          jsonb_build_array(jsonb_build_object(
            'MessageId', @id::text, 'HandlerName', 'CutHandler', 'MessageType', @type::text,
            'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
            'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', 0,
            'Metadata', '{}'::jsonb, 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
          @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
        """, ("id", ids[i]), ("type", TYPE), ("sid", stream), ("o", origin), ("seq", sequences[i]), ("inst", (Guid)TrackedGuid.New()));
    }
    var instance = (Guid)TrackedGuid.New();
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instance), ("ids", ids));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)",
      ("inst", instance));
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY(@ids)", ("ids", ids));
    var stored = await _scalarAsync(conn,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_commit_sequence IS NOT NULL", ("ids", ids));
    if (stored != ids.Length) {
      throw new InvalidOperationException($"the setup stored {stored} of {ids.Length} positioned received events");
    }
    return ids;
  }

  private static async Task _sealAsync(NpgsqlConnection conn, int width) {
    await _setAsync(conn, "integrity_epoch_width", width.ToString(CultureInfo.InvariantCulture), "integer");
    await _executeAsync(conn, "UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await _executeAsync(conn, "SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  private static Task _setAsync(NpgsqlConnection conn, string key, string value, string type) =>
    _executeAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES (@k, @v, @t, 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("k", key), ("v", value), ("t", type));

  private static async Task<string> _truncateAsync(NpgsqlConnection conn, Guid stream, long through) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT truncate_status FROM wh_truncate_stream_prefix(@s, @v)";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("v", through);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _archiveAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT archive_status FROM wh_archive_stream(@s, NULL, 'test://archive')";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static Task<long> _versionOfAsync(NpgsqlConnection conn, Guid id) =>
    _scalarAsync(conn, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", id));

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
