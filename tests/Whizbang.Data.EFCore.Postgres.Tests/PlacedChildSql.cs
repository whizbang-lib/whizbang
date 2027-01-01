// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2991 (b): what the placed-child tests share: received events stored through the real inbox drain, the receiver's
/// origin-position store, and statements run on a connection.
/// </summary>
internal static class PlacedChildSql {
  public const string TYPE = "Whizbang.Tests.PlacedChildEvent, Whizbang.Tests";

  /// <summary>The receiver's origin-position store over the test's database.</summary>
  public static OriginPositionStore Store(string connectionString) => new(new PostgresArchiveConnection(async ct => {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, "public"));

  public static async Task<NpgsqlConnection> OpenAsync(string connectionString) {
    var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>Sets the integrity epoch width.</summary>
  public static Task EpochWidthAsync(NpgsqlConnection conn, long width) => ExecAsync(conn, $"""
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '{width}', 'integer', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
    """);

  /// <summary>Seals each lane's epochs below the one holding its settled head.</summary>
  public static async Task SealAsync(NpgsqlConnection conn) {
    await ExecAsync(conn, "UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await ExecAsync(conn, "SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  /// <summary>Stores events into the inbox as received from an origin, each at the given origin position (null: none).</summary>
  public static async Task StoreInInboxAsync(NpgsqlConnection conn, Guid origin, Guid stream, (Guid Id, long? Sequence)[] events,
      Guid instance) {
    foreach (var (id, sequence) in events) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        SELECT * FROM store_inbox_messages(
          jsonb_build_array(jsonb_build_object(
            'MessageId', @id::text, 'HandlerName', 'PlacedChildHandler', 'MessageType', @type::text,
            'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
            'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', 0,
            'Metadata', '{}'::jsonb, 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
          @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
        """;
      cmd.Parameters.AddWithValue("id", id);
      cmd.Parameters.AddWithValue("type", TYPE);
      cmd.Parameters.AddWithValue("sid", stream);
      cmd.Parameters.AddWithValue("o", origin);
      cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)sequence ?? DBNull.Value });
      cmd.Parameters.AddWithValue("inst", TrackedGuid.New().Value);
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        // Drained.
      }
    }
    await ExecAsync(conn,
      $"UPDATE wh_inbox_state SET instance_id = '{instance}', lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY('{{{_ids(events)}}}'::uuid[])");
  }

  /// <summary>The inbox drain: the claimed rows' events stored by the emit chain.</summary>
  public static Task DrainAsync(NpgsqlConnection conn, Guid instance) =>
    ExecAsync(conn, $"SELECT _emit_event_store_chain_for_inbox('{instance}', NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)");

  /// <summary>Stores events received from an origin through the inbox drain, each at the given origin position (null: none).</summary>
  public static async Task ReceiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, (Guid Id, long? Sequence)[] events) {
    var instance = TrackedGuid.New().Value;
    await StoreInInboxAsync(conn, origin, stream, events, instance);
    await DrainAsync(conn, instance);
    await SettleAsync(conn, events);
  }

  /// <summary>The drained rows leave the inbox, and their events are dated an hour back, so every fold has settled them.</summary>
  public static async Task SettleAsync(NpgsqlConnection conn, (Guid Id, long? Sequence)[] events) {
    var ids = _ids(events);
    await ExecAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await ExecAsync(conn, $"DELETE FROM wh_inbox_state WHERE message_id = ANY('{{{ids}}}'::uuid[])");
    await ExecAsync(conn, $"DELETE FROM wh_inbox WHERE message_id = ANY('{{{ids}}}'::uuid[])");
    await ExecAsync(conn, $"UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY('{{{ids}}}'::uuid[])");
    await Assert.That(await CountAsync(conn, "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@ids)",
      ("ids", events.Select(e => e.Id).ToArray()))).IsEqualTo((long)events.Length).Because("precondition: every event was stored");
  }

  private static string _ids((Guid Id, long? Sequence)[] events) => string.Join(',', events.Select(e => e.Id));

  public static async Task<long> CountAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    var value0 = await cmd.ExecuteScalarAsync();
    return value0 is null or DBNull ? 0 : Convert.ToInt64(value0, CultureInfo.InvariantCulture);
  }

  /// <summary>Runs SQL for its effect, every row read so a failure surfaces.</summary>
  public static async Task ExecAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await using var reader = await cmd.ExecuteReaderAsync();
    do {
      while (await reader.ReadAsync()) {
        // Drained.
      }
    } while (await reader.NextResultAsync());
  }
}
