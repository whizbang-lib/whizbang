// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2701: an origin answers a receiver's position request for events it archived through the archive manifest (the
/// object store), not only for those its archive table holds. The archive keeps each archived event's position
/// (<c>wh_archived_event_positions</c>, migration 800) in the transaction that moves it into an object, a restore or a
/// delete forgets it with the manifest row, and objects archived before the index existed are indexed from the objects
/// themselves by the maintenance step.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
public class ArchivedEventPositionsTests : PostgresTestBase {
  private const string TYPE = "Whizbang.Tests.LedgerEntry";
  private static readonly KeyValuePair<string, string>[] _noEntries = [];

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  private PostgresObjectArchiveStore _coordinator(InMemoryArchiveObjectStore objects) => new(_database(), objects, logger: null);

  private static InMemoryArchiveObjectStore _objects(string container = "archive") =>
    new(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
      new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 }, container);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  // Events written here through the emit chain (versions 1, 2, 3...), their commit positions stamped.
  private async Task<(Guid Stream, Guid[] Ids)> _seedAsync(int count) {
    await using var connection = await _openAsync();
    var stream = Guid.CreateVersion7();
    var ids = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order().ToArray();
    foreach (var id in ids) {
      var request = $$"""
        {
          "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "{{TYPE}}", "EnvelopeType": null,
            "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": {"z": 1}, "Scope": {"t": "tenant-1"}, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """;
      await connection.ExecuteAsync("SELECT commit_handler_result(@Req::jsonb)", new { Req = request });
    }
    await connection.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    return (stream, ids);
  }

  private async Task<Dictionary<Guid, long>> _sequencesAsync(Guid stream) {
    await using var connection = await _openAsync();
    return (await connection.QueryAsync<(Guid Id, long Seq)>(
      "SELECT event_id, commit_sequence FROM wh_event_store WHERE stream_id = @stream", new { stream }))
      .ToDictionary(r => r.Id, r => r.Seq);
  }

  private Task<IReadOnlyList<OriginPositionLookup>> _askAsync(IReadOnlyList<Guid> ids) =>
    new OriginPositionStore(_database()).PositionsOfAsync(ids, CancellationToken.None);

  private async Task<long> _indexedAsync(Guid stream) {
    await using var connection = await _openAsync();
    return await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archived_event_positions WHERE stream_id = @stream", new { stream });
  }

  // What a stream archived by a release before 800 looks like: its objects listed, no position kept for them.
  private async Task _asIfArchivedBeforeTheIndexAsync(Guid stream) {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync("DELETE FROM wh_archived_event_positions WHERE stream_id = @stream", new { stream });
    await connection.ExecuteAsync("UPDATE wh_archive_manifest SET positions_indexed = false WHERE stream_id = @stream", new { stream });
  }

  [Test]
  public async Task PositionsOf_AnEventArchivedThroughTheManifest_AnswersItsPositionAndBucketAsync() {
    var (stream, ids) = await _seedAsync(3);
    var sequences = await _sequencesAsync(stream);

    _ = await _coordinator(_objects()).WriteAsync(ArchiveBatch.WholeStream(stream));
    var answer = await _askAsync(ids);

    await Assert.That(answer.Select(l => l.State)).IsEquivalentTo(["archived", "archived", "archived"])
      .Because("the events left the database for an object, and the origin still knows where it wrote them (#2701)");
    foreach (var lookup in answer) {
      await Assert.That(lookup.CommitSequence).IsEqualTo(sequences[lookup.EventId]);
      await Assert.That(lookup.TenantScope).IsEqualTo("tenant-1");
      await Assert.That(lookup.EventType).IsEqualTo(TYPE);
      await Assert.That(lookup.StreamId).IsEqualTo(stream);
    }
    await using var connection = await _openAsync();
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_archive WHERE stream_id = @stream", new { stream }))
      .IsEqualTo(0L).Because("the archive table holds nothing for the stream: the answer comes from the index");
    await Assert.That(await connection.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_archive_manifest WHERE stream_id = @stream AND NOT positions_indexed", new { stream }))
      .IsEqualTo(0L).Because("an object the write indexed is never read again by the backfill");
  }

  [Test]
  public async Task PositionsOf_APrefixArchivedThroughTheManifest_AnswersTheArchivedAndTheHotEventsAsync() {
    var (stream, ids) = await _seedAsync(3);
    var sequences = await _sequencesAsync(stream);

    _ = await _coordinator(_objects()).WriteAsync(ArchiveBatch.Prefix(stream, 2));
    var answer = (await _askAsync(ids)).ToDictionary(l => l.EventId);

    await Assert.That(answer[ids[0]].State).IsEqualTo("archived");
    await Assert.That(answer[ids[1]].State).IsEqualTo("archived");
    await Assert.That(answer[ids[2]].State).IsEqualTo("positioned").Because("the event past the prefix is still hot");
    await Assert.That(answer[ids[1]].CommitSequence).IsEqualTo(sequences[ids[1]]);
  }

  [Test]
  public async Task Restore_AndDelete_ForgetTheArchivedPositions_WithTheirManifestRowsAsync() {
    var (stream, ids) = await _seedAsync(3);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));

    _ = await coordinator.RestoreAsync(stream);

    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L).Because("a restored event is answered from the store again");
    await Assert.That((await _askAsync(ids)).Select(l => l.State)).IsEquivalentTo(["positioned", "positioned", "positioned"]);

    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    _ = await coordinator.DeleteAsync(stream);

    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L).Because("a deleted archive keeps no position for its events");
    await Assert.That((await _askAsync(ids)).Select(l => l.State)).IsEquivalentTo(["unknown", "unknown", "unknown"]);
  }

  [Test]
  public async Task Index_ObjectsArchivedBeforeTheIndex_AreIndexedFromTheObjects_OnceAsync() {
    var (stream, ids) = await _seedAsync(3);
    var sequences = await _sequencesAsync(stream);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    await Assert.That((await _askAsync(ids)).Select(l => l.State)).IsEquivalentTo(["unknown", "unknown", "unknown"])
      .Because("the precondition: an object archived before the index answers unknown, which is the defect (#2701)");

    var first = await coordinator.IndexArchivedPositionsAsync(maxObjects: 1);
    var rest = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var again = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(first).IsEqualTo(1).Because("each call reads at most its bound of objects");
    await Assert.That(rest).IsEqualTo(1).Because("three events at two per object are two objects");
    await Assert.That(again).IsEqualTo(0).Because("an indexed object is never read again");
    var answer = await _askAsync(ids);
    await Assert.That(answer.Select(l => l.State)).IsEquivalentTo(["archived", "archived", "archived"]);
    foreach (var lookup in answer) {
      await Assert.That(lookup.CommitSequence).IsEqualTo(sequences[lookup.EventId]);
      await Assert.That(lookup.TenantScope).IsEqualTo("tenant-1");
      await Assert.That(lookup.StreamId).IsEqualTo(stream);
    }
  }

  [Test]
  public async Task Index_KeepsOnlyEventsWrittenHereWithAPosition_AndMarksTheObjectIndexedAnywayAsync() {
    var (stream, ids) = await _seedAsync(2);
    await using (var connection = await _openAsync()) {
      // One event received from another service, one written here and never stamped.
      await connection.ExecuteAsync(
        "UPDATE wh_event_store SET origin_service_id = @origin, origin_commit_sequence = 5 WHERE event_id = @id",
        new { origin = Guid.CreateVersion7(), id = ids[0] });
      await connection.ExecuteAsync("UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = @id", new { id = ids[1] });
    }
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L)
      .Because("the write keeps a position only for an event written here that has one");
    await _asIfArchivedBeforeTheIndexAsync(stream);

    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(indexed).IsEqualTo(1);
    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L)
      .Because("the backfill applies the same rule as the write");
    await Assert.That((await _askAsync(ids)).Select(l => l.State)).IsEquivalentTo(["unknown", "unknown"]);
    await Assert.That(await coordinator.IndexArchivedPositionsAsync(maxObjects: 10)).IsEqualTo(0)
      .Because("an object with nothing to keep is still marked indexed, so it is read once");
  }

  [Test]
  public async Task Index_ReadsOnlyObjectsOfTheConfiguredLocation_AndNothingWhereThisDatabaseNeverWroteAsync() {
    var (stream, _) = await _seedAsync(2);
    _ = await _coordinator(_objects("archive")).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var elsewhere = _objects("elsewhere");

    var indexed = await _coordinator(elsewhere).IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(indexed).IsEqualTo(0).Because("a location this database never wrote names no object to read");
    await Assert.That(elsewhere.Requests.Where(r => r.StartsWith("get", StringComparison.Ordinal))).IsEmpty();
    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L);
  }

  [Test]
  public async Task Index_AnObjectRemovedBeforeItIsRecorded_RecordsNothingAsync() {
    var (stream, ids) = await _seedAsync(1);
    var objects = _objects();
    var coordinator = _coordinator(objects);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    // A delete of the stream's archive lands while the step reads the object.
    objects.Faults = (operation, _) => {
      if (operation == "get") {
        using var connection = new NpgsqlConnection(ConnectionString);
        connection.Open();
        connection.Execute("DELETE FROM wh_archive_manifest WHERE stream_id = @stream", new { stream });
      }
      return InMemoryArchiveObjectStore.Fault.None;
    };

    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(indexed).IsEqualTo(0).Because("an object no longer listed has no position to keep");
    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L);
    await Assert.That((await _askAsync(ids)).Single().State).IsEqualTo("unknown");
  }

  [Test]
  public async Task Index_RefusesABoundBelowOneAsync() {
    var coordinator = _coordinator(_objects());

    await Assert.That(() => coordinator.IndexArchivedPositionsAsync(maxObjects: 0)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Step_IndexesThroughTheRegisteredCoordinator_AndDoesNothingWithTheTableStoreAsync() {
    var (stream, ids) = await _seedAsync(2);
    var objects = _objects();
    _ = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var selected = new ServiceCollection().AddLogging();
    selected.AddWhizbangArchiveObjectStore(_ => new ArchiveObjectStoreSelection(objects, "code"));
    selected.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, _noEntries, configureOptions: null);
    selected.AddWhizbangWorkers();
    var none = new ServiceCollection().AddLogging();
    none.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, _noEntries, configureOptions: null);
    none.AddWhizbangWorkers();
    await using var withObjects = selected.BuildServiceProvider();
    await using var withoutObjects = none.BuildServiceProvider();

    var step = withObjects.CreateScope().ServiceProvider.GetServices<IMaintenanceStep>().OfType<ArchivedPositionIndexStep>().Single();
    var tableStep = withoutObjects.CreateScope().ServiceProvider.GetServices<IMaintenanceStep>().OfType<ArchivedPositionIndexStep>().Single();
    await tableStep.RunAsync(withoutObjects, CancellationToken.None);
    await Assert.That(await _indexedAsync(stream)).IsEqualTo(0L).Because("the table store keeps its archive in the database already");
    await step.RunAsync(withObjects, CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("archived-position-index");
    await Assert.That((await _askAsync(ids)).Select(l => l.State)).IsEquivalentTo(["archived", "archived"]);
    await Assert.That(() => step.RunAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Step_FromServices_UsesTheRegisteredLoggerOrNoneAsync() {
    await using var bare = new ServiceCollection().BuildServiceProvider();

    var step = ArchivedPositionIndexStep.FromServices(bare);

    await Assert.That(step).IsNotNull();
    await Assert.That(() => ArchivedPositionIndexStep.FromServices(null!)).Throws<ArgumentNullException>();
  }
}
