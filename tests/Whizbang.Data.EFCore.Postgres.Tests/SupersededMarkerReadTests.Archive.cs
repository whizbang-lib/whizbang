// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2435: a stream that holds a copy which gave up its body is archived and restored like any other. The archive carries
/// the copy's locator, its flag and its key, and a restore brings it back as it left: still without a body, still read as
/// the newest whole copy of its key, every digest as it was before the archive.
/// </summary>
public partial class SupersededMarkerReadTests {
  private const string POINTER_ROWS = """
    SELECT concat_ws('|', es.event_id, es.version, es.flags, es.commit_sequence, COALESCE(es.supersede_key, '<none>'),
                     COALESCE(es.supersede_group, '<none>'), COALESCE(es.supersede_slot_type, '<none>'),
                     COALESCE(es.supersede_slot_at::text, '<none>'), COALESCE(eb.locator_kind::text, '<inline>'),
                     COALESCE(eb.locator_target::text, '<none>'), COALESCE(eb.event_data::text, '<no content>'),
                     (eb.metadata IS NOT NULL)::text)
    FROM wh_event_store es LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = @s ORDER BY es.version
    """;

  private const string DIGEST_ROWS = """
    SELECT concat_ws('|', origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
    FROM wh_stream_digests WHERE stream_id = @s ORDER BY 1
    """;

  /// <summary>The whole stream archived to the table store and restored: the marker returns as a marker.</summary>
  /// <docs>fundamentals/events/body-locator#archive-and-restore</docs>
  [Test]
  public async Task ArchiveThenRestore_OfAStreamWithAMarker_BringsItBackAsAMarker_ReadAsTheNewestWholeCopy_WithEveryDigestAsBeforeAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    var conn = await _openAsync(context);
    var rows = await _linesAsync(conn, POINTER_ROWS, stream);
    var digests = await _linesAsync(conn, DIGEST_ROWS, stream);
    await Assert.That(digests).IsNotEmpty().Because("precondition: the stream has folded digests, or their return proves nothing");
    await Assert.That(rows[0]).Contains("|3|").And.Contains("<no content>").Because("precondition: the older copy is a marker");
    var archive = _archive();

    var archived = await archive.WriteAsync(ArchiveBatch.WholeStream(stream));
    var carried = await _linesAsync(conn, """
      SELECT concat_ws('|', a.event_id, a.flags & 1024, COALESCE(a.locator_kind::text, '<inline>'), COALESCE(a.locator_target::text, '<none>'),
                       COALESCE(a.supersede_key, '<none>'), (a.event_data IS NULL)::text)
      FROM wh_event_archive a WHERE a.stream_id = @s ORDER BY a.version
      """, stream);
    var restored = await archive.RestoreAsync(stream);

    await Assert.That(archived.Archived).IsTrue();
    string[] expected = [
      $"{older.MessageId.Value}|1024|3|{newer.MessageId.Value}|a|true",
      $"{other.MessageId.Value}|0|<inline>|<none>|b|false",
      $"{newer.MessageId.Value}|0|<inline>|<none>|a|false",
    ];
    await Assert.That(carried).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("the archive carries each copy's locator, flag and key");
    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    await Assert.That(await _linesAsync(conn, POINTER_ROWS, stream)).IsEquivalentTo(rows, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every copy returns as it left: the marker with its locator and no content, each copy with its key");
    await Assert.That(await _linesAsync(conn, DIGEST_ROWS, stream)).IsEquivalentTo(digests, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the digests are what they were before the archive");
    await StoredDigestInvariant.AssertAgreeAsync(conn, stream);
    var read = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));
    await Assert.That(read.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [older.MessageId.Value, other.MessageId.Value, newer.MessageId.Value], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(read[0].Payload.Revision).IsEqualTo(2).Because("the restored marker reads as the newest whole copy of its key");
    await Assert.That(read[0].BodyMarker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer.MessageId.Value, _valueType));
    await Assert.That(read[2].BodyMarker).IsNull();
  }

  /// <summary>
  /// A prefix that ends at the marker is archived while the copy that superseded it stays hot, then restored: the marker
  /// returns beside the copy it is read as.
  /// </summary>
  /// <docs>fundamentals/events/body-locator#archive-and-restore</docs>
  [Test]
  public async Task APrefixArchive_ThatTakesOnlyTheMarker_ThenARestore_BringsItBackBesideTheCopyItReadsAsAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    var conn = await _openAsync(context);
    var rows = await _linesAsync(conn, POINTER_ROWS, stream);
    var digests = await _linesAsync(conn, DIGEST_ROWS, stream);
    var archive = _archive();

    var archived = await archive.WriteAsync(ArchiveBatch.Prefix(stream, 1));
    var locatorCarried = await _scalarAsync(conn,
      "SELECT count(*) FROM wh_event_archive WHERE event_id = @e AND locator_kind = 3 AND locator_target = @t AND flags & 1024 <> 0",
      ("e", older.MessageId.Value), ("t", newer.MessageId.Value));
    var restored = await archive.RestoreAsync(stream);

    await Assert.That(archived.Archived).IsTrue().Because("precondition: the prefix was cut");
    await Assert.That(locatorCarried).IsEqualTo(1L).Because("a prefix cut carries the locator too");
    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    var after = await _linesAsync(conn, POINTER_ROWS, stream);
    await Assert.That(after.Take(2)).IsEquivalentTo(rows.Take(2), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the marker returns as it left, with its locator and its key, beside the copy that stayed");
    await Assert.That(after[2]).IsEqualTo(rows[2].Replace("|a|<none>|<none>|<none>|", $"|a|<none>|{_valueType}|1|", StringComparison.Ordinal))
      .Because("the copy that stayed hot took its key's place when the cut removed the marker (461), and keeps it: the "
        + "place is the marker's own, so the key is counted where it always was");
    await Assert.That(await _linesAsync(conn, DIGEST_ROWS, stream)).IsEquivalentTo(digests, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await StoredDigestInvariant.AssertAgreeAsync(conn, stream);
    var read = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));
    await Assert.That(read[0].MessageId.Value).IsEqualTo(older.MessageId.Value);
    await Assert.That(read[0].Payload.Revision).IsEqualTo(2);
    await Assert.That(read[0].BodyMarker?.SourceEventId).IsEqualTo(newer.MessageId.Value);
    await Assert.That(read[1].MessageId.Value).IsEqualTo(other.MessageId.Value);
  }

  /// <summary>
  /// An archive written before locators were carried holds neither a locator nor a key: an event archived whole restores
  /// whole, and one archived after its body was removed restores without a body row, both as before.
  /// </summary>
  /// <docs>fundamentals/events/body-locator#archive-and-restore</docs>
  [Test]
  public async Task ARestore_OfAnArchiveWrittenBeforeLocatorsWereCarried_ReadsAsBeforeAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    var conn = await _openAsync(context);
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    var archive = _archive();
    _ = await archive.WriteAsync(ArchiveBatch.WholeStream(stream));
    // As a release before this one left the archive: no locator, no key, and one event whose body was already removed.
    await _executeAsync(conn, """
      UPDATE wh_event_archive SET locator_kind = NULL, locator_target = NULL, supersede_key = NULL, supersede_group = NULL,
             supersede_slot_at = NULL, supersede_slot_type = NULL,
             event_data = CASE WHEN event_id = @gone THEN NULL ELSE event_data END,
             metadata = CASE WHEN event_id = @gone THEN NULL ELSE metadata END
      WHERE stream_id = @s
      """, ("s", stream), ("gone", other.MessageId.Value));

    var restored = await archive.RestoreAsync(stream);

    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", stream))).IsEqualTo(3L);
    await Assert.That(await _scalarAsync(conn,
      "SELECT count(*) FROM wh_event_body WHERE event_id = ANY(@ids) AND event_data IS NOT NULL AND locator_kind IS NULL",
      ("ids", new[] { older.MessageId.Value, newer.MessageId.Value }))).IsEqualTo(2L).Because("an event archived whole restores whole");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_event_body WHERE event_id = @e", ("e", other.MessageId.Value)))
      .IsEqualTo(0L).Because("an event archived without a body and without a locator restores without a body row, as before");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s AND flags & 1024 <> 0", ("s", stream)))
      .IsEqualTo(0L).Because("nothing is made a marker by a restore");
  }

  private PostgresTableArchiveStore _archive() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

  private static async Task<List<string>> _linesAsync(NpgsqlConnection conn, string sql, Guid stream) {
    await using var command = new NpgsqlCommand(sql, conn);
    command.Parameters.AddWithValue("s", stream);
    var lines = new List<string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lines.Add(reader.GetString(0));
    }
    return lines;
  }
}
