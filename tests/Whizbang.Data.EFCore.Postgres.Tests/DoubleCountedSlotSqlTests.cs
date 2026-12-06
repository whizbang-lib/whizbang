// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865 (migration 963): a key a lane counts twice, its carried copy and a newer copy stored before 961 recorded carried
/// keys, is recognized from the origin's difference: exactly that slot's lanes, one event more. It is recorded carried
/// and counted once; a difference of any other shape touches nothing.
/// </summary>
/// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/963_AKeyCountedTwiceIsRecognized.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DoubleCountedSlotSqlTests : EFCoreTestBase {
  private const string TYPE = "Probe.Contracts.KeySlotUpdated, Probe.Contracts";
  private const int SUPERSEDING = 128;
  private static readonly DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task AKeyCountedTwice_IsRecognizedByTheOriginsDifference_AndCountedOnceAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = await _countedTwiceAsync(conn);
    var (lo, hi) = await _slotLanesAsync(conn, stream);
    var type = await _textAsync(conn, "SELECT event_type FROM wh_event_store WHERE stream_id = @s LIMIT 1", ("s", stream));

    var resolved = await _resolveAsync(conn, origin, type, stream, lo, hi);

    await Assert.That(resolved).IsTrue();
    await Assert.That(await _scalarAsync(conn, "SELECT event_count FROM wh_stream_digests WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(2L).Because("k-1 is counted once, by its carried copy, beside k-2");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_carried_slots WHERE stream_id = @s", ("s", stream))).IsEqualTo(1L);
    await Assert.That(await _scalarAsync(conn,
      "SELECT COUNT(*) FROM _wh_heal_stream_digests(NULL, INTERVAL '0 seconds', false) WHERE kind <> 'filled'")).IsEqualTo(0L);
  }

  [Test]
  public async Task ADifferenceOfAnyOtherShape_TouchesNothingAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = await _countedTwiceAsync(conn);
    var type = await _textAsync(conn, "SELECT event_type FROM wh_event_store WHERE stream_id = @s LIMIT 1", ("s", stream));
    var (lo, hi) = await _slotLanesAsync(conn, stream);
    var plainOrigin = (Guid)TrackedGuid.New();
    var plainStream = (Guid)TrackedGuid.New();
    _ = await _receiveAsync(conn, plainOrigin, plainStream, "k-9", 1);

    await Assert.That(await _resolveAsync(conn, origin, type, stream, lo ^ 1, hi)).IsFalse().Because("no copy is that slot");
    await Assert.That(await _resolveAsync(conn, plainOrigin, type, plainStream, lo, hi)).IsFalse().Because("the bucket carries nothing");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_carried_slots")).IsEqualTo(0L);
    await Assert.That(await _scalarAsync(conn, "SELECT event_count FROM wh_stream_digests WHERE stream_id = @s", ("s", stream))).IsEqualTo(3L);
  }

  [Test]
  public async Task TheCoordinator_AsksTheStore_AndSaysWhetherItRecognizedTheKeyAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = await _countedTwiceAsync(conn);
    var type = await _textAsync(conn, "SELECT event_type FROM wh_event_store WHERE stream_id = @s LIMIT 1", ("s", stream));
    var (lo, hi) = await _slotLanesAsync(conn, stream);
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var otherTenant = await coordinator.IntegrityResolveDoubleCountedSlotAsync(origin, "tenant-b", type, stream, lo, hi, _now);
    var recognized = await coordinator.IntegrityResolveDoubleCountedSlotAsync(origin, null, type, stream, lo, hi, _now);

    await Assert.That(otherTenant).IsFalse().Because("another tenant's bucket holds no such copy");
    await Assert.That(recognized).IsTrue();
  }

  // ===== helpers =====

  /// <summary>As before 961: a cut carried the lane's only copy, its record is gone, and a newer copy was counted too.</summary>
  private static async Task<(Guid Origin, Guid Stream)> _countedTwiceAsync(NpgsqlConnection conn) {
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var older = await _receiveAsync(conn, origin, stream, "k-1", 1);
    _ = await _receiveAsync(conn, origin, stream, "k-2", 2);
    var version = await _scalarAsync(conn, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", older));
    if (await _textAsync(conn, "SELECT archive_status FROM wh_archive_stream(@s, @v, 'test://archive')", ("s", stream), ("v", version)) != "archived") {
      throw new InvalidOperationException("the setup's archive did not run");
    }
    await _executeAsync(conn, "DELETE FROM wh_carried_slots");
    _ = await _receiveAsync(conn, origin, stream, "k-1", 3);
    return (origin, stream);
  }

  private static async Task<(long Lo, long Hi)> _slotLanesAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT _wh_digest_lane(_wh_slot_id(@s, @t, 'k-1'), 0), _wh_digest_lane(_wh_slot_id(@s, @t, 'k-1'), 1)";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("t", await _textAsync(conn, "SELECT event_type FROM wh_event_store WHERE stream_id = @s LIMIT 1", ("s", stream)));
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<bool> _resolveAsync(NpgsqlConnection conn, Guid origin, string type, Guid stream, long lo, long hi) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_resolve_double_counted_slot(@o, NULL, @t, @s, @lo, @hi, @now)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue(nameof(lo), lo);
    cmd.Parameters.AddWithValue(nameof(hi), hi);
    cmd.Parameters.AddWithValue("now", _now);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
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
