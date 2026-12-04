// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Dapper;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2727: received events a cut carried without their origin position, and that an archive put into an object store
/// before the cut recorded what it carries (801), sit in the open window only (epoch -1): every closed window they belong
/// to reads short by them for good. 801's backfill reads only the database archive, so these never reach
/// <c>wh_unplaced_carried_events</c>. The read-back of archived objects (800, #2708) now also records them, by 801's rule,
/// so the position fill asks their origin and places each into its window.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
public class ObjectArchivedCarriedEventsTests : PostgresTestBase {
  private const string TYPE = "Whizbang.Tests.CarriedObjectEvent, Whizbang.Tests";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _recheck = TimeSpan.FromDays(1);

  [Test]
  public async Task Index_AReceivedEventArchivedToAnObjectWithoutItsPosition_IsPlacedInItsClosedWindowOnceTheOriginAnswersAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null, null]);
    var other = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 4, 6, 7, 8, 9, 10]);
    await _sealAsync(conn, width: 2);
    var total = await _typeAnswerAsync(conn, origin);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream);
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(await _expectedAsync(conn, ids[0], other[0]))
      .Because("the precondition: the carried events count only in the open window, so [0, 4) reads short by ids[1]");

    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var ask = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0, CancellationToken.None);
    var answer = new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 3), new(ids[2], 5)] };
    var filled = await _store().FillAsync(answer, _t0, CancellationToken.None);

    await Assert.That(ask?.EventIds ?? []).IsEquivalentTo([ids[1], ids[2]])
      .Because("the read-back records the carried events the object holds, so the walk asks their origin for them");
    await Assert.That(filled.Filled).IsEqualTo(2);
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(await _expectedAsync(conn, ids[0], other[0], ids[1]))
      .Because("the event placed at 3 now counts in the closed window [2, 4), which answers in full");
    await Assert.That(await _windowAsync(conn, origin, 4, 6)).IsEqualTo(await _expectedAsync(conn, other[1], ids[2]));
    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total)
      .Because("placing moves the events from the open window into their epochs: the whole answer never changes");
  }

  // ===== helpers =====

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  private PostgresObjectArchiveStore _coordinator(InMemoryArchiveObjectStore objects) =>
    new(_database(), objects, logger: null, new FakeTimeProvider(), metrics: null);

  private static InMemoryArchiveObjectStore _objects() =>
    new(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
      new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 }, "archive");

  private OriginPositionStore _store() => new(_database());

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  // What a stream archived to an object store by a release before 800 and 801 looks like: its objects listed, nothing
  // recorded for the events its cut carried without a position, and no position kept for the objects (as 908 finds it).
  private static async Task _asIfArchivedBeforeTheRecordAsync(NpgsqlConnection conn, Guid stream, bool positionsKept = false) {
    await conn.ExecuteAsync("DELETE FROM wh_unplaced_carried_events WHERE stream_id = @stream", new { stream });
    await conn.ExecuteAsync("UPDATE wh_archive_manifest SET positions_indexed = @positionsKept, carried_indexed = false WHERE stream_id = @stream",
      new { stream, positionsKept });
  }

  /// <summary>Stores events received from an origin through the inbox, each at the given origin position (null: none).</summary>
  private static async Task<Guid[]> _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, long?[] sequences) {
    Guid[] ids = [.. Enumerable.Range(0, sequences.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var instance = (Guid)TrackedGuid.New();
    for (var i = 0; i < ids.Length; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        SELECT * FROM store_inbox_messages(
          jsonb_build_array(jsonb_build_object(
            'MessageId', @id::text, 'HandlerName', 'CarriedHandler', 'MessageType', @type::text,
            'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
            'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', 0,
            'Metadata', '{}'::jsonb, 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
          @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
        """;
      cmd.Parameters.AddWithValue("id", ids[i]);
      cmd.Parameters.AddWithValue("type", TYPE);
      cmd.Parameters.AddWithValue("sid", stream);
      cmd.Parameters.AddWithValue("o", origin);
      cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)sequences[i] ?? DBNull.Value });
      cmd.Parameters.AddWithValue("inst", (Guid)TrackedGuid.New());
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        // Drained.
      }
    }
    await conn.ExecuteAsync(
      "UPDATE wh_inbox_state SET instance_id = @instance, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      new { instance, ids });
    await conn.ExecuteAsync(
      "SELECT _emit_event_store_chain_for_inbox(@instance, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)", new { instance });
    await conn.ExecuteAsync("DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", new { ids });
    await conn.ExecuteAsync("DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", new { ids });
    await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    await conn.ExecuteAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY(@ids)", new { ids });
    var unpositioned = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_service_id = @origin AND origin_commit_sequence IS NULL",
      new { ids, origin });
    if (unpositioned != sequences.Count(s => s is null)) {
      throw new InvalidOperationException($"the setup stored {unpositioned} events with no origin position");
    }
    return ids;
  }

  private static async Task _sealAsync(NpgsqlConnection conn, int width) {
    await conn.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', @v, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, new { v = width.ToString(CultureInfo.InvariantCulture) });
    await conn.ExecuteAsync("UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await conn.ExecuteAsync("SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  /// <summary>The closed window [since, until) of the origin's lane, as a comparison reads it: count, then both lanes.</summary>
  private static async Task<string> _windowAsync(NpgsqlConnection conn, Guid origin, long since, long until) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COALESCE(string_agg(event_count || ':' || digest_lo || ':' || digest_hi, ','), '')
      FROM compute_type_digests_epoch_window(@origin, NULL, @since, @until, NOW(), 0)
      """, new { origin, since, until }) ?? "";

  /// <summary>The window answer a fold of exactly these events gives, in the form <see cref="_windowAsync"/> reads.</summary>
  private static async Task<string> _expectedAsync(NpgsqlConnection conn, params Guid[] ids) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COUNT(*) || ':' || bit_xor(_wh_digest_lane(x, 0)) || ':' || bit_xor(_wh_digest_lane(x, 1))
      FROM unnest(@ids) AS x
      """, new { ids }) ?? "";

  private static async Task<string> _typeAnswerAsync(NpgsqlConnection conn, Guid origin) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COALESCE(string_agg(event_type || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ','), '')
      FROM compute_type_digests_epoch(@origin, NULL, NOW(), 0)
      """, new { origin }) ?? "";
}
