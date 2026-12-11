// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3054: a prefix truncate with archive (<c>wh_truncate_stream_prefix(..., true)</c>) archives each event with the
/// origin, origin position and flags the whole-stream archive (<c>wh_archive_stream</c>) records, so everything that reads
/// the archive by origin or position (the windows that count archived history, repair read-through, a restore) places
/// its rows. Before migration 1277 it copied only the event's identity, body and version, and a received event's archive
/// row read as one this service wrote, with no position on any lane.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1277_APrefixTruncateArchivesEachEventsPlace.sql</code-under-test>
/// <docs>fundamentals/events/event-streams#a-truncates-archive-keeps-each-events-place</docs>
[Category("Integration")]
[Category("Shard2")]
public class PrefixTruncateArchiveSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.TruncateProbe, Contracts";
  private const int FLAG_NO_REBROADCAST = 4;

  /// <summary>The columns of an event's place an archive copies from the store, as text, in a fixed order.</summary>
  private const string PLACE = """
    concat_ws('|', COALESCE(flags::text, '-'), COALESCE(commit_sequence::text, '-'), COALESCE(origin_service_id::text, '-'),
              COALESCE(origin_commit_sequence::text, '-'), COALESCE(insert_order::text, '-'),
              COALESCE(origin_stream_version::text, '-'), COALESCE(derivation_fingerprint::text, '-'))
    """;

  [Test]
  public async Task ATruncateWithArchive_KeepsEachEventsOriginPositionAndFlags_AsAWholeStreamArchiveDoesAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var ownTruncated = TrackedGuid.New().Value;
    var receivedTruncated = TrackedGuid.New().Value;
    var ownArchived = TrackedGuid.New().Value;
    var receivedArchived = TrackedGuid.New().Value;
    foreach (var stream in new[] { ownTruncated, ownArchived }) {
      for (var n = 1; n <= 3; n++) {
        await _appendAsync(conn, stream, origin: null, originPosition: null, flags: FLAG_NO_REBROADCAST);
      }
    }
    foreach (var stream in new[] { receivedTruncated, receivedArchived }) {
      for (var n = 1; n <= 3; n++) {
        await _appendAsync(conn, stream, origin, originPosition: 100 + n, flags: FLAG_NO_REBROADCAST);
      }
    }
    var held = await _placesAsync(conn, "wh_event_store", ownTruncated, receivedTruncated, ownArchived, receivedArchived);

    await Assert.That(await _truncateAsync(conn, ownTruncated, 2)).IsEqualTo("truncated");
    await Assert.That(await _truncateAsync(conn, receivedTruncated, 2)).IsEqualTo("truncated");
    await _executeAsync(conn, "SELECT archive_status FROM wh_archive_stream(@s, NULL, 'test://archive')", ("s", ownArchived));
    await _executeAsync(conn, "SELECT archive_status FROM wh_archive_stream(@s, NULL, 'test://archive')", ("s", receivedArchived));

    var archived = await _placesAsync(conn, "wh_event_archive", ownTruncated, receivedTruncated, ownArchived, receivedArchived);
    await Assert.That(archived.Where(p => p.Key.Stream == ownArchived || p.Key.Stream == receivedArchived))
      .IsEquivalentTo(held.Where(p => p.Key.Stream == ownArchived || p.Key.Stream == receivedArchived))
      .Because("precondition: the whole-stream archive keeps each event's flags, positions, origin and insert order");
    await Assert.That(archived.Where(p => p.Key.Stream == ownTruncated || p.Key.Stream == receivedTruncated))
      .IsEquivalentTo(held.Where(p => (p.Key.Stream == ownTruncated || p.Key.Stream == receivedTruncated) && p.Key.Version <= 2))
      .Because("a prefix truncate with archive keeps exactly what the whole-stream archive keeps of each event it archives");
  }

  [Test]
  public async Task TheBackfill_FillsAnArchivedEventsOriginAndPlace_FromTheRecordItsCutKept_AndLeavesTheRestAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var own = TrackedGuid.New().Value;
    var received = TrackedGuid.New().Value;
    for (var n = 1; n <= 4; n++) {
      await _appendAsync(conn, own, origin: null, originPosition: null, flags: 0);
      await _appendAsync(conn, received, origin, originPosition: 200 + n, flags: 0);
    }
    await Assert.That(await _truncateAsync(conn, own, 3)).IsEqualTo("truncated");
    await Assert.That(await _truncateAsync(conn, received, 3)).IsEqualTo("truncated");
    // The rows as a truncate before 1277 wrote them: identity, body and version, nothing of their place.
    await _executeAsync(conn, """
      UPDATE wh_event_archive SET flags = NULL, commit_sequence = NULL, origin_service_id = NULL, origin_commit_sequence = NULL,
        insert_order = NULL, origin_stream_version = NULL, derivation_fingerprint = NULL
      WHERE stream_id = ANY(@s)
      """, ("s", new[] { own, received }));
    var ids = await _archivedIdsAsync(conn, received);
    // The received stream's first two events were cut without their origin position, and its cut recorded them; the fill
    // has since placed the first.
    await _executeAsync(conn, """
      INSERT INTO wh_unplaced_carried_events
        (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at, placed_position, placed_at)
      VALUES (@a, @a, @o, 'tenant-a', @t, @s, NOW(), NOW(), 201, NOW()),
             (@b, @b, @o, 'tenant-a', @t, @s, NOW(), NOW(), NULL, NULL)
      """, ("a", ids[0]), ("b", ids[1]), ("o", origin), ("t", TYPE), ("s", received));

    var first = await _backfillAsync(conn);
    var places = await _placesAsync(conn, "wh_event_archive", own, received);
    var second = await _backfillAsync(conn);

    await Assert.That(first).IsEqualTo((2L, 4L))
      .Because("the two recorded events are filled; the other received one and the three own ones hold no record of their place");
    await Assert.That(places[(received, 1)]).IsEqualTo($"-|-|{origin}|201|-|-|-")
      .Because("a placed event takes its origin and the position the fill placed it at");
    await Assert.That(places[(received, 2)]).IsEqualTo($"-|-|{origin}|-|-|-|-")
      .Because("an event not placed yet takes its origin, and stays without a position, as its cut left it");
    await Assert.That(places[(received, 3)]).IsEqualTo("-|-|-|-|-|-|-")
      .Because("an event cut with its position kept it only on the store row the cut removed");
    await Assert.That(places.Where(p => p.Key.Stream == own).Select(p => p.Value)).IsEquivalentTo(["-|-|-|-|-|-|-", "-|-|-|-|-|-|-", "-|-|-|-|-|-|-"])
      .Because("an event this service wrote kept its commit sequence only on the store row the cut removed");
    await Assert.That(second).IsEqualTo((0L, 4L)).Because("the backfill is idempotent");
  }

  // ===== helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>Appends an event at the stream's next version, two hours old, with every column of its place set.</summary>
  private static async Task _appendAsync(NpgsqlConnection conn, Guid stream, Guid? origin, long? originPosition, int flags) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint)
      SELECT @id, @stream, @stream, 'Probe', @type, jsonb_build_object('t', 'tenant-a'), v.next,
             nextval('wh_commit_seq'), @flags, NOW() - INTERVAL '2 hours', @origin, @oseq,
             nextval('wh_event_insert_order_seq'), CASE WHEN @origin IS NULL THEN NULL ELSE v.next + 40 END, 7000 + v.next
      FROM (SELECT COALESCE(MAX(version), 0) + 1 AS next FROM wh_event_store WHERE stream_id = @stream) v
      """;
    cmd.Parameters.AddWithValue("id", TrackedGuid.New().Value);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("type", TYPE);
    cmd.Parameters.AddWithValue(nameof(flags), flags);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(origin), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("oseq", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)originPosition ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>Each event's place as <paramref name="table"/> holds it, by stream and version.</summary>
  private static async Task<Dictionary<(Guid Stream, long Version), string>> _placesAsync(
      NpgsqlConnection conn, string table, params Guid[] streams) {
    await using var cmd = conn.CreateCommand();
#pragma warning disable S2077 // the table name is one of two constants; nothing in the statement comes from input
    cmd.CommandText = $"SELECT stream_id, version, {PLACE} FROM {table} WHERE stream_id = ANY(@s)";
#pragma warning restore S2077
    cmd.Parameters.AddWithValue("s", streams);
    var places = new Dictionary<(Guid, long), string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      places[(reader.GetGuid(0), reader.GetInt64(1))] = reader.GetString(2);
    }
    return places;
  }

  /// <summary>The ids a stream holds in its archive, in version order.</summary>
  private static async Task<Guid[]> _archivedIdsAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_archive WHERE stream_id = @s ORDER BY version";
    cmd.Parameters.AddWithValue("s", stream);
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return [.. ids];
  }

  private static async Task<(long Filled, long Unplaceable)> _backfillAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT filled, unplaceable FROM _wh_backfill_prefix_archive_places()";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<string> _truncateAsync(NpgsqlConnection conn, Guid stream, long through) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT truncate_status FROM wh_truncate_stream_prefix(@s, @v, true)";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("v", through);
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      // Drained: run for its effect, every row read so a failure surfaces.
    }
  }
}
