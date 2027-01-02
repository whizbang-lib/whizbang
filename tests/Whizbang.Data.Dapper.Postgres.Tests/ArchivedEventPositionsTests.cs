// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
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

  private PostgresObjectArchiveStore _coordinator(
      InMemoryArchiveObjectStore objects, ArchiveSweepMetrics? metrics = null, TimeProvider? clock = null) =>
    new(_database(), objects, logger: null, clock ?? new FakeTimeProvider(), metrics);

  // The coordinator's metrics, and what the unreadable-object counter has counted, read through a listener.
  private sealed class UnreadableCount {
    public ArchiveSweepMetrics Metrics { get; } = new(new WhizbangMetrics(
      new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

    public long Read() {
      long count = -1;
      using var listener = new MeterListener {
        InstrumentPublished = (instrument, l) => {
          if (instrument == Metrics.PositionIndexObjectsUnreadable.Instrument) {
            l.EnableMeasurementEvents(instrument);
          }
        },
      };
      listener.SetMeasurementEventCallback<long>((_, value, _, _) => count = value);
      listener.Start();
      listener.RecordObservableInstruments();
      return count;
    }
  }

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

  // #2708: the object holding a stream's first versions, as the coordinator named it.
  private static string _firstObject(InMemoryArchiveObjectStore objects, Guid stream) =>
    objects.Paths.First(p => p.StartsWith($"{stream:D}/", StringComparison.Ordinal));

  private async Task<long> _unindexedAsync(Guid stream) {
    await using var connection = await _openAsync();
    return await connection.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_archive_manifest WHERE stream_id = @stream AND NOT positions_indexed", new { stream });
  }

  [Test]
  public async Task Index_AnUnreadableObject_IsCounted_NotMarkedIndexed_DoesNotHoldBackTheRest_AndIsReadAgainNextLapAsync() {
    var (stream, ids) = await _seedAsync(3);
    var objects = _objects();
    var unreadable = new UnreadableCount();
    var coordinator = _coordinator(objects, unreadable.Metrics);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var first = _firstObject(objects, stream);
    var original = await objects.GetAsync(first);
    objects.Corrupt(first, [1, 2, 3]);
    await Assert.That(unreadable.Read()).IsEqualTo(0L).Because("the counter exists at zero before anything failed");

    var cycle1 = await coordinator.IndexArchivedPositionsAsync(maxObjects: 1);
    var cycle2 = await coordinator.IndexArchivedPositionsAsync(maxObjects: 1);

    await Assert.That(cycle1).IsEqualTo(0).Because("an object that cannot be read records nothing");
    await Assert.That(unreadable.Read()).IsEqualTo(1L).Because("an object that cannot be read is counted");
    await Assert.That(cycle2).IsEqualTo(1)
      .Because("the next cycle reads past the unreadable object, so one bad object never holds back the rest (#2708)");
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(1L).Because("the unreadable object is never marked indexed");

    var lapEnd = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var retried = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(lapEnd).IsEqualTo(0).Because("nothing is left after the cursor, so the lap ends");
    await Assert.That(retried).IsEqualTo(0);
    await Assert.That(unreadable.Read()).IsEqualTo(2L).Because("the next lap reads the unreadable object again");

    objects.Corrupt(first, original);
    var healed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(healed).IsEqualTo(1).Because("an object readable again is indexed on a later lap");
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(0L);
    await Assert.That((await _askAsync(ids)).Select(l => l.State)).IsEquivalentTo(["archived", "archived", "archived"]);
    await Assert.That(unreadable.Read()).IsEqualTo(2L);
  }

  [Test]
  public async Task Index_AnUnreadableObject_OnAHostWithoutMetrics_IsStillPassedAsync() {
    var (stream, _) = await _seedAsync(1);
    var objects = _objects();
    var coordinator = _coordinator(objects);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    objects.Corrupt(_firstObject(objects, stream), [1, 2, 3]);

    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(indexed).IsEqualTo(0).Because("a host that registers no metrics still logs the object and moves on");
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task Index_AFailedReadUnderShutdown_IsNotCounted_AndStopsTheCycleAsync() {
    var (stream, _) = await _seedAsync(1);
    var objects = _objects();
    var unreadable = new UnreadableCount();
    var coordinator = _coordinator(objects, unreadable.Metrics);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    using var shutdown = new CancellationTokenSource();
    objects.Faults = (operation, _) => {
      if (operation != "get") {
        return InMemoryArchiveObjectStore.Fault.None;
      }
      shutdown.Cancel();
      return InMemoryArchiveObjectStore.Fault.Before;
    };

    await Assert.That(() => coordinator.IndexArchivedPositionsAsync(maxObjects: 10, shutdown.Token)).Throws<ArchiveObjectStoreException>()
      .Because("a read that failed because the host is stopping is not an unreadable object");
    await Assert.That(unreadable.Read()).IsEqualTo(0L);
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(1L);
  }

  // #2708: a host on the driver's turnkey registration, its archive in this object store, reading on this clock.
  private ServiceProvider _host(InMemoryArchiveObjectStore objects, FakeTimeProvider clock, int batchSize) {
    var services = new ServiceCollection().AddLogging();
    services.AddSingleton<TimeProvider>(clock);
    services.AddWhizbangArchiveObjectStore(_ => new ArchiveObjectStoreSelection(objects, "code"));
    services.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, _noEntries, configureOptions: null);
    services.AddWhizbangWorkers();
    services.Configure<StreamIntegrityOptions>(o => o.ArchivedPositionIndex.BatchSize = batchSize);
    return services.BuildServiceProvider();
  }

  private static async Task _runCycleAsync(IServiceProvider host, CancellationToken cancellationToken = default) {
    await using var scope = host.CreateAsyncScope();
    var step = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<ArchivedPositionIndexStep>().Single();
    await step.RunAsync(scope.ServiceProvider, cancellationToken);
  }

  private static int _gets(InMemoryArchiveObjectStore objects) => objects.Requests.Count(r => r.StartsWith("get", StringComparison.Ordinal));

  [Test]
  public async Task Step_OneCycle_ReadsBatchAfterBatchUntilCaughtUp_AndTheOriginPlacesEveryEventAsync() {
    var (stream, ids) = await _seedAsync(5);
    var objects = _objects();
    _ = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    await using var host = _host(objects, new FakeTimeProvider(), batchSize: 1);
    await Assert.That((await _askAsync(ids)).Select(l => l.State).Distinct()).IsEquivalentTo(["unknown"])
      .Because("the precondition: five events in three objects archived before the index, none placed");

    var before = _gets(objects);
    await _runCycleAsync(host);

    await Assert.That(_gets(objects) - before).IsEqualTo(3)
      .Because("each read is bounded by the batch, and the cycle keeps reading until nothing is left (#2708)");
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(0L).Because("one cycle caught up");
    await Assert.That((await _askAsync(ids)).Select(l => l.State).Distinct()).IsEquivalentTo(["archived"])
      .Because("after the step caught up, the origin answers a position request for every event it archived");
  }

  [Test]
  public async Task Step_ACycleThatSpentItsBudget_Stops_AndTheNextCycleContinuesFromTheCursorAsync() {
    var (stream, _) = await _seedAsync(5);
    var objects = _objects();
    _ = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var first = _firstObject(objects, stream);
    objects.Corrupt(first, [1, 2, 3]);
    var clock = new FakeTimeProvider();
    // Every storage read takes longer than the whole budget.
    objects.Faults = (operation, _) => {
      if (operation == "get") {
        clock.Advance(TimeSpan.FromSeconds(11));
      }
      return InMemoryArchiveObjectStore.Fault.None;
    };
    await using var host = _host(objects, clock, batchSize: 1);

    var before = objects.Requests.Count;
    await _runCycleAsync(host);
    var cycle1 = objects.Requests.Skip(before).Where(r => r.StartsWith("get", StringComparison.Ordinal)).ToList();
    before = objects.Requests.Count;
    await _runCycleAsync(host);
    var cycle2 = objects.Requests.Skip(before).Where(r => r.StartsWith("get", StringComparison.Ordinal)).ToList();

    await Assert.That(cycle1).IsEquivalentTo([$"get {first}"]).Because("the budget was spent after the first batch, so the cycle stopped");
    await Assert.That(cycle2).Count().IsEqualTo(1);
    await Assert.That(cycle2[0]).IsNotEqualTo($"get {first}")
      .Because("the next cycle continues past the object the previous one read, not from the start");
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(2L).Because("the unreadable first object and the third remain");
  }

  [Test]
  public async Task Step_AllUnreadable_EndsTheCycleAfterOnePass_CountingEachOnceAsync() {
    var (stream, _) = await _seedAsync(5);
    var objects = _objects();
    _ = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    foreach (var path in objects.Paths.Where(p => p.StartsWith($"{stream:D}/", StringComparison.Ordinal)).ToList()) {
      objects.Corrupt(path, [1, 2, 3]);
    }
    var unreadable = new UnreadableCount();
    var clock = new FakeTimeProvider();
    var coordinator = _coordinator(objects, unreadable.Metrics, clock);
    await using var host = new ServiceCollection()
      .AddSingleton<IArchiveStore>(coordinator)
      .Configure<StreamIntegrityOptions>(o => o.ArchivedPositionIndex.BatchSize = 1)
      .BuildServiceProvider();

    var before = _gets(objects);
    await ArchivedPositionIndexStep.FromServices(host).RunAsync(host, CancellationToken.None);

    await Assert.That(_gets(objects) - before).IsEqualTo(3).Because("one pass reads each object once, then the cycle ends");
    await Assert.That(unreadable.Read()).IsEqualTo(3L);
    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(3L);
  }

  [Test]
  public async Task Step_CanceledBetweenBatches_StopsTheCycleAsync() {
    var (stream, _) = await _seedAsync(5);
    var objects = _objects();
    _ = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    using var shutdown = new CancellationTokenSource();
    var gets = 0;
    objects.Faults = (operation, _) => {
      if (operation == "get" && ++gets == 1) {
        shutdown.Cancel();
      }
      return InMemoryArchiveObjectStore.Fault.None;
    };
    await using var host = _host(objects, new FakeTimeProvider(), batchSize: 1);

    await Assert.That(() => _runCycleAsync(host, shutdown.Token)).Throws<OperationCanceledException>();
    await Assert.That(gets).IsEqualTo(1).Because("a canceled cycle reads no further batch");
  }

  [Test]
  public async Task Step_WithoutOptionsRegistered_ReadsTheDefaultBatchAsync() {
    var (stream, _) = await _seedAsync(2);
    var objects = _objects();
    var coordinator = _coordinator(objects, clock: new FakeTimeProvider());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    await using var services = new ServiceCollection().AddSingleton<IArchiveStore>(coordinator).BuildServiceProvider();

    await ArchivedPositionIndexStep.FromServices(services).RunAsync(services, CancellationToken.None);

    await Assert.That(await _unindexedAsync(stream)).IsEqualTo(0L);
    await Assert.That(new StreamIntegrityOptions().ArchivedPositionIndex.BatchSize).IsEqualTo(ArchivedPositionIndexStep.BATCH_SIZE)
      .Because("the step's documented default and the option's default are one number");
  }

  /// <summary>
  /// #2863: an origin whose maintenance step is still reading back objects archived before the archive kept positions
  /// cannot yet tell an event it archived from one it never wrote. Answering unknown then makes the asker record the event
  /// as one the origin cannot place, count it toward its resolution and ask it only once a day; answering "not placed
  /// yet" makes it ask again on its next lap, once the read-back has reached the object. Once every object of its
  /// location is read back, an event it holds nowhere is unknown again.
  /// </summary>
  [Test]
  public async Task PositionsOf_WhileObjectsAwaitTheirPositions_AnEventNotFoundIsNotPlacedYet_NotUnknownAsync() {
    var (stream, ids) = await _seedAsync(3);
    var never = Guid.CreateVersion7();
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var store = new OriginPositionStore(_database());
    IReadOnlyList<Guid> asked = [.. ids, never];

    var whileReading = await store.PositionsOfAsync(asked, coordinator, CancellationToken.None);
    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsTrue();
    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var afterReading = (await store.PositionsOfAsync(asked, coordinator, CancellationToken.None)).ToDictionary(l => l.EventId);

    await Assert.That(whileReading.Select(l => l.State).Distinct()).IsEquivalentTo(["unstamped"])
      .Because("until the read-back has reached every object, an event found nowhere may still be in one of them");
    await Assert.That((await _askAsync([never])).Single().State).IsEqualTo("unknown")
      .Because("without the archive store the lookup cannot know, and answers as before");
    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsFalse();
    await Assert.That(ids.Select(id => afterReading[id].State).Distinct()).IsEquivalentTo(["archived"]);
    await Assert.That(afterReading[never].State).IsEqualTo("unknown")
      .Because("once every object is read back, an event held nowhere is one this origin never wrote");
  }

  [Test]
  public async Task HasObjectsAwaitingPositions_IsFalse_ForADatabaseThatNeverWroteToTheLocationAsync() {
    var coordinator = _coordinator(_objects("never-written"));

    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsFalse()
      .Because("the read-back reads only the configured location, so nothing there can be awaited");
    await Assert.That(async () => await new OriginPositionStore(_database()).PositionsOfAsync(null!, coordinator, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #2863 with #2868: an origin still reading back old objects answers an event it finds nowhere not placed yet, but an
  /// asked id that is a composite child's pre-#2266 id is found: the origin recomputes it from its own copy of the child
  /// first, and only what is still unplaced after that is answered not placed yet. Applied the other way round, the child
  /// would be answered not placed yet on every lap until the read-back finished, though the origin holds its position.
  /// </summary>
  [Test]
  public async Task PositionsOf_WhileObjectsAwaitTheirPositions_ALegacyChildIdIsStillPlaced_AndOnlyAnEventFoundNowhereWaitsAsync() {
    var (stream, _) = await _seedAsync(2);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    const string stored = "System.String, System.Private.CoreLib";
#pragma warning disable RS0030 // the versioned name is exactly what the pre-#2266 receiver hashed
    var versioned = typeof(string).AssemblyQualifiedName!;
#pragma warning restore RS0030
    // The composite was expanded at a fixed time long past: a legacy child id is one whose time is before the boundary,
    // which is set on the database's clock a moment from now. An id minted now on this machine's clock is not reliably
    // before it: the two clocks differ by a millisecond or two, and the comparison is in milliseconds.
    var composite = Guid.CreateVersion7(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var copy = CompositeChildIdentity.ForChild(composite, 0, stored);
    var childStream = Guid.CreateVersion7();
    await using (var connection = await _openAsync()) {
      await connection.ExecuteAsync("""
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, created_at)
        VALUES (@copy, @childStream, @childStream, 'Thing', @stored, jsonb_build_object('t', 'tenant-a'), 1,
          nextval('wh_commit_seq'), NOW() - INTERVAL '1 hour');
        INSERT INTO wh_event_body (event_id, event_data, metadata)
        VALUES (@copy, '{}'::jsonb, jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('ca', @composite::text))));
        UPDATE wh_legacy_child_id_boundary SET written_before = NOW();
        """, new { copy, childStream, stored, composite });
    }
    var asked = CompositeChildIdentity.LegacyForChild(composite, 0, versioned);
    var never = Guid.CreateVersion7();

    var answer = (await new OriginPositionStore(_database())
      .PositionsOfAsync([asked, never], catalog: null, askerRenderings: [versioned], archive: coordinator, CancellationToken.None))
      .ToDictionary(l => l.EventId);

    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsTrue()
      .Because("precondition: the read-back has not reached every object");
    await Assert.That(answer[asked].State).IsEqualTo("positioned")
      .Because("the origin holds the child under its own id, so the legacy id is placed, read-back or not");
    await Assert.That(answer[asked].CommitSequence).IsEqualTo((await _sequencesAsync(childStream))[copy]);
    await Assert.That(answer[never].State).IsEqualTo("unstamped")
      .Because("an event found nowhere, by either id, may still be in an object not read back yet");
  }
}
