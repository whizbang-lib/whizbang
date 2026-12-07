// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Data.Postgres;
using Whizbang.Testing;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2893: the position read-back across replicas reads, awaits and counts the objects a read finds (homed in a configured
/// location, or held in one as a copy), and it does so through the objects still to read, never through every object the
/// archive lists. A service catching up on a large backlog runs the walk every maintenance cycle and the probe on every
/// position answer, so what each costs must follow the backlog, not the archive.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
public partial class ObjectArchiveReplicaTests {
  private const string OLD_HOME = "old-home";
  private const string FOREIGN = "foreign";

  /// <summary>
  /// The walk in small batches over objects homed in the configured location, objects held there only as a copy, and
  /// objects of a location no longer configured that no configured location holds, interleaved in key order. Every object
  /// a read finds is read exactly once in the pass, whichever kind fills a batch, and the others are never requested.
  /// </summary>
  [Test]
  public async Task PositionReadBack_InSmallBatches_ReadsEveryHeldObjectOncePerPass_AndNeverOneNoConfiguredLocationHoldsAsync() {
    var primary = _store(PRIMARY);
    var foreign = _store(FOREIGN);
    var streams = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var homed = await _seedAsync(3);
      _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(homed));
      var copied = await _seedAsync(3);
      _ = await _coordinator(_store(OLD_HOME), [new(primary)]).WriteAsync(ArchiveBatch.WholeStream(copied));
      var unreachable = await _seedAsync(3);
      _ = await _coordinator(foreign, []).WriteAsync(ArchiveBatch.WholeStream(unreachable));
      streams.AddRange([homed, copied, unreachable]);
    }
    foreach (var stream in streams) {
      await _asIfArchivedBeforeTheIndexAsync(stream);
    }
    var coordinator = _coordinator(primary, []);

    var calls = 0;
    var indexed = 0;
    while (true) {
      calls++;
      var (count, passEnded) = await coordinator.IndexArchivedPositionsBatchAsync(maxObjects: 2, CancellationToken.None);
      indexed += count;
      if (passEnded) {
        break;
      }
    }

    await Assert.That(indexed).IsEqualTo(12)
      .Because("six streams of two objects each are held in the configured location, three homed there and three as copies");
    await Assert.That(calls).IsEqualTo(7).Because("six full batches of two, then one that finds the pass ended");
    await Assert.That(_objectRequests(foreign, "get")).IsEqualTo(0)
      .Because("an object no configured location holds is never listed, so never requested");
    await Assert.That(await coordinator.CountObjectsToIndexAsync(CancellationToken.None)).IsEqualTo(0L);
    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsFalse();
  }

  /// <summary>
  /// The walk's batch, the probe and the gauge over an archive whose objects are mostly read back already: twenty thousand
  /// caught up, five thousand that owe only their carried events, and a few dozen that owe their positions, homed in the
  /// configured location or held there as a copy, last in key order. None reads the manifest from end to end, and the
  /// walk's batch and the probe visit about as many pages as the objects they return, not as many as the archive lists.
  /// </summary>
  [Test]
  public async Task PositionReadBack_ItsWalkAndProbe_ReadTheObjectsStillToRead_NotTheWholeArchiveAsync() {
    var primary = _store(PRIMARY);
    _ = await _coordinator(_store(OLD_HOME), [new(primary)]).WriteAsync(ArchiveBatch.WholeStream(await _seedAsync(2)));
    var primaryId = await _locationIdAsync(PRIMARY);
    var oldHomeId = await _locationIdAsync(OLD_HOME);
    await using (var connection = await _openAsync()) {
      await connection.ExecuteAsync("""
        CREATE TEMP TABLE seeded AS
          SELECT (prefix || substr(md5(g::text), 2))::uuid AS stream_id, home, positions_indexed, carried_indexed
          FROM (
            SELECT g, '0' AS prefix, @primaryId AS home, true AS positions_indexed, true AS carried_indexed FROM generate_series(1, 20000) g
            UNION ALL SELECT g, '1', @primaryId, true, false FROM generate_series(1, 5000) g
            UNION ALL SELECT g, 'f', @primaryId, false, false FROM generate_series(1, 30) g
            UNION ALL SELECT g, 'e', @oldHomeId, false, false FROM generate_series(1, 10) g) s;
        INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
        SELECT stream_id, 'Seeded', NOW(), NOW(), 2, 'Archived' FROM seeded;
        INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256,
          origin_generation, location_id, relative_path, positions_indexed, carried_indexed)
        SELECT stream_id, 1, 2, 2, stream_id::text, 4096, md5(stream_id::text) || md5(stream_id::text), 0, home,
          stream_id::text || '/00000000000000000001.jsonl.br', positions_indexed, carried_indexed
        FROM seeded;
        INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256)
        SELECT stream_id, 1, @primaryId, stream_id::text || '/00000000000000000001.jsonl.br', md5(stream_id::text) || md5(stream_id::text)
        FROM seeded WHERE home = @oldHomeId;
        ANALYZE wh_stream_lifecycle; ANALYZE wh_archive_manifest; ANALYZE wh_archive_object_copies;
        """, new { primaryId, oldHomeId });
    }
    var coordinator = _coordinator(primary, []);
    long[] configured = [primaryId];

    var batch = await _explainAsync(coordinator.ReadBackBatchSql, configured, 20, Guid.Empty, long.MinValue);
    var lastBatch = await _explainAsync(coordinator.ReadBackBatchSql, configured, 20,
      Guid.Parse("e0000000-0000-0000-0000-000000000000"), 0L);
    var probe = await _explainAsync(coordinator.AwaitingPositionsSql, configured);
    var gauge = await _explainAsync(coordinator.ToReadBackSql, configured);

    await Assert.That(batch.ActualRows).IsGreaterThan(0).Because("precondition: the first batch reads objects owing their carried events");
    await Assert.That(lastBatch.ActualRows).IsGreaterThan(0).Because("precondition: the last batch reads the objects owing their positions");
    batch.MustNotSequentiallyScan("wh_archive_manifest").MustVisitAtMostSharedBuffers(250);
    lastBatch.MustNotSequentiallyScan("wh_archive_manifest").MustVisitAtMostSharedBuffers(250);
    probe.MustNotSequentiallyScan("wh_archive_manifest").MustVisitAtMostSharedBuffers(20);
    gauge.MustNotSequentiallyScan("wh_archive_manifest");
    await Assert.That(await coordinator.CountObjectsToIndexAsync(CancellationToken.None)).IsEqualTo(5040L)
      .Because("the objects owing either, homed in the configured location or held there as a copy");
  }

  // EXPLAIN (ANALYZE, BUFFERS) of a read-back statement, its parameters bound by position as the store binds them.
  private async Task<QueryPlan> _explainAsync(string sql, long[] configured, int? batchSize = null, Guid? after = null,
      long? afterVersion = null) {
    await using var connection = await _openAsync();
#pragma warning disable S2077 // EXPLAIN takes a statement: the text is the store's own read-back SQL, every value is bound.
    await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, connection);
#pragma warning restore S2077
    command.Parameters.AddWithValue(configured);
    if (batchSize is int size) {
      command.Parameters.AddWithValue(size);
      command.Parameters.AddWithValue(after!.Value);
      command.Parameters.AddWithValue(afterVersion!.Value);
    }
    return QueryPlan.Parse((string)(await command.ExecuteScalarAsync())!);
  }
}
