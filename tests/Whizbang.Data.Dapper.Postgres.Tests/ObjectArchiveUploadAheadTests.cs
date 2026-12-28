// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Dapper;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Data.Postgres;
using Fault = Whizbang.Data.Dapper.Postgres.Tests.InMemoryArchiveObjectStore.Fault;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3379: the archive coordinator sends a whole stream's objects to storage before the transaction that moves the stream,
/// so uploads can overlap and none of them holds a connection. The write that follows is the ordinary one with every guard;
/// it leaves out only the upload of an object it can show this process created for exactly the rows it moves.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresObjectArchiveStore.UploadAhead.cs</code-under-test>
public class ObjectArchiveUploadAheadTests : PostgresTestBase {
  private static readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private readonly List<NpgsqlConnection> _opened = [];

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    _opened.Add(connection);
    return connection;
  }, Schema: null);

  private static InMemoryArchiveObjectStore _objects(string container = "archive", int maxEventsPerChunk = 2) =>
    new(new FakeTimeProvider(_start), new ArchiveObjectStoreSettings { MaxEventsPerChunk = maxEventsPerChunk }, container);

  // A coordinator that has written once, so its locations are prepared and claimed.
  private async Task<PostgresObjectArchiveStore> _readyAsync(InMemoryArchiveObjectStore objects, int maxEvents = 1000, long maxBytes = long.MaxValue,
      params ArchiveReplica[] replicas) {
    var store = new PostgresObjectArchiveStore(_database(), objects, replicas) { UploadAheadMaxEvents = maxEvents, UploadAheadMaxBytes = maxBytes };
    _ = await store.WriteAsync(ArchiveBatch.WholeStream(await _seedAsync(1)));
    return store;
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private async Task<Guid> _seedAsync(int count, Guid? existing = null) {
    await using var connection = await _openAsync();
    var stream = existing ?? Guid.CreateVersion7();
    foreach (var id in Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order().ToArray()) {
      var request = $$"""
        {
          "instance_id": "{{Guid.CreateVersion7()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "Whizbang.Tests.LedgerEntry", "EnvelopeType": null,
            "Envelope": {"Payload": {"OrderId": 42, "Note": "zßé \"q\" a\nb"}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": {"z": 1, "a": "two"}, "Scope": {"t": "tenant-1"}, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """;
      await connection.ExecuteAsync("SELECT commit_handler_result(@Req::jsonb)", new { Req = request });
    }
    await connection.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    return stream;
  }

  private async Task<List<string>> _hotAsync(Guid stream) {
    await using var connection = await _openAsync();
    return [.. await connection.QueryAsync<string>(
      "SELECT concat_ws('|', es.event_id, es.version, es.event_type, eb.event_data::text, eb.metadata::text, es.scope::text) " +
      "FROM wh_event_store es JOIN wh_event_body eb ON eb.event_id = es.event_id WHERE es.stream_id = @stream ORDER BY es.version",
      new { stream })];
  }

  private static async Task<List<string>> _readAsync(PostgresObjectArchiveStore store, Guid stream) {
    var read = new List<string>();
    await foreach (var e in store.ReadAsync(stream)) {
      read.Add(string.Join('|', e.EventId, e.Version, e.EventType, e.EventDataJson, e.MetadataJson, e.ScopeJson));
    }
    return read;
  }

  private async Task _executeAsync(string sql, object? arguments = null) {
    await using var connection = await _openAsync();
    _ = await connection.ExecuteAsync(sql, arguments);
  }

  private static List<string> _requestsOf(InMemoryArchiveObjectStore objects, Guid stream) =>
    [.. objects.Requests.Where(r => r.Contains(stream.ToString("D"), StringComparison.Ordinal)).Select(r => r.Split(' ')[0])];

  private static async Task<ArchiveUpload> _sentAsync(PostgresObjectArchiveStore store, Guid stream) {
    var upload = await store.ReadForUploadAsync(stream);
    await Assert.That(upload).IsNotNull();
    await upload!.SendAsync(CancellationToken.None);
    return upload;
  }

  [Test]
  public async Task SentAhead_TheWriteMovesTheStream_AndSendsNothingAgain_AndNoConnectionIsOpenMeanwhileAsync() {
    var objects = _objects();
    var store = await _readyAsync(objects);
    var stream = await _seedAsync(5);
    var hot = await _hotAsync(stream);

    var upload = await store.ReadForUploadAsync(stream);
    await Assert.That(upload).IsNotNull();
    await Assert.That(upload!.StreamId).IsEqualTo(stream);
    await Assert.That(_requestsOf(objects, stream)).IsEmpty().Because("reading sends nothing");
    var openWhileSending = new List<int>();
    objects.Faults = (operation, _) => {
      if (operation == "put") {
        openWhileSending.Add(_opened.Count(c => c.State != ConnectionState.Closed));
      }
      return Fault.None;
    };
    await upload.SendAsync(CancellationToken.None);
    await Assert.That(await _hotAsync(stream)).IsEquivalentTo(hot, CollectionOrdering.Matching).Because("nothing moved yet");
    await Assert.That(openWhileSending).IsEquivalentTo([0, 0, 0]).Because("an upload in flight holds no connection");

    var written = await store.WriteAsync(upload);

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(written.EventsArchived).IsEqualTo(5L);
    await Assert.That(_requestsOf(objects, stream)).IsEquivalentTo(["put", "put", "put"]).Because("the write sends no object again and reads none back");
    await Assert.That(await _readAsync(store, stream)).IsEquivalentTo(hot, CollectionOrdering.Matching);
    await Assert.That(await _hotAsync(stream)).IsEmpty();
  }

  [Test]
  public async Task AStreamAppendedToSinceItWasRead_IsArchivedWhole_WithItsNewEventAsync() {
    var objects = _objects(maxEventsPerChunk: 10);
    var store = await _readyAsync(objects);
    var stream = await _seedAsync(2);
    var upload = await _sentAsync(store, stream);
    _ = await _seedAsync(1, stream);
    var hot = await _hotAsync(stream);

    var written = await store.WriteAsync(upload);

    await Assert.That(written.EventsArchived).IsEqualTo(3L);
    await Assert.That(await _readAsync(store, stream)).IsEquivalentTo(hot, CollectionOrdering.Matching)
      .Because("what was sent before is not what the stream holds now, so the write sends its own");
  }

  [Test]
  public async Task AStreamArchivedAndRestoredMeanwhile_IsNotTakenAsSent_SoItsObjectIsThereAsync() {
    var objects = _objects(maxEventsPerChunk: 10);
    var store = await _readyAsync(objects);
    var other = await _readyAsync(objects);
    var stream = await _seedAsync(2);
    var hot = await _hotAsync(stream);
    var upload = await _sentAsync(store, stream);
    var sent = objects.Paths.Single(p => p.StartsWith(stream.ToString("D"), StringComparison.Ordinal));

    // Another instance archives the same events under the same name, and a restore deletes the object.
    _ = await other.WriteAsync(ArchiveBatch.WholeStream(stream));
    _ = await other.RestoreAsync(stream);
    await Assert.That(objects.Paths).DoesNotContain(sent).Because("precondition: the object sent ahead is gone");

    var written = await store.WriteAsync(upload);

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(objects.Paths).Contains(sent).Because("a manifest row that names an object nobody holds is a lost stream");
    await Assert.That(await _readAsync(store, stream)).IsEquivalentTo(hot, CollectionOrdering.Matching);
  }

  [Test]
  public async Task AnObjectAlreadyInStorage_IsCheckedByTheWrite_NotTakenAsSentAsync() {
    var objects = _objects(maxEventsPerChunk: 10);
    var store = await _readyAsync(objects);
    var stream = await _seedAsync(2);
    _ = await _sentAsync(store, stream);

    // A second try finds the first one's object, which it did not create.
    var again = await _sentAsync(store, stream);
    var written = await store.WriteAsync(again);

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(_requestsOf(objects, stream)).IsEquivalentTo(["put", "put", "put", "get"], CollectionOrdering.Matching)
      .Because("only an object this upload created is known to hold these bytes and to be newer than any deletion");
  }

  [Test]
  public async Task AnUploadThatFails_Throws_AndTheStreamStaysHotAsync() {
    var objects = _objects();
    var store = await _readyAsync(objects);
    var stream = await _seedAsync(3);
    var hot = await _hotAsync(stream);
    var upload = await store.ReadForUploadAsync(stream);
    objects.Faults = static (operation, _) => operation == "put" ? Fault.Before : Fault.None;

    await Assert.That(() => upload!.SendAsync(CancellationToken.None)).Throws<ArchiveObjectStoreException>();

    await Assert.That(await _hotAsync(stream)).IsEquivalentTo(hot, CollectionOrdering.Matching);
  }

  [Test]
  public async Task TheFirstWriteOfAProcess_AndAnUploadOfAnotherStore_GoTheOrdinaryWayAsync() {
    var objects = _objects();
    var store = new PostgresObjectArchiveStore(_database(), objects);
    var stream = await _seedAsync(1);

    await Assert.That(await store.ReadForUploadAsync(stream)).IsNull()
      .Because("the first write prepares the location and claims it for this database, before anything is sent there");
    var written = await store.WriteAsync(new ForeignUpload(stream));

    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(await store.ReadForUploadAsync(await _seedAsync(1))).IsNotNull();
    await Assert.That(() => (Task)store.WriteAsync((ArchiveUpload)null!)).Throws<ArgumentNullException>();
  }

  private sealed class ForeignUpload(Guid stream) : ArchiveUpload(stream) {
    public override Task SendAsync(CancellationToken cancellationToken) => Task.CompletedTask;
  }

  [Test]
  public async Task AStreamTheArchiveWouldRefuse_OrPartlyArchived_OrTooLarge_SendsNothingAheadAsync() {
    var objects = _objects(maxEventsPerChunk: 10);
    var store = await _readyAsync(objects, maxEvents: 3);
    var small = await _readyAsync(objects, maxBytes: 1);
    var fits = await _seedAsync(3);
    var tooLong = await _seedAsync(4);
    var cutBefore = await _seedAsync(3);
    _ = await store.WriteAsync(ArchiveBatch.Prefix(cutBefore, 1));
    var inTheTable = await _seedAsync(3);
    _ = await new PostgresTableArchiveStore(_database().Open).WriteAsync(ArchiveBatch.Prefix(inTheTable, 1));
    var awaitingReplay = await _seedAsync(1);
    await _executeAsync("INSERT INTO wh_archive_restore_requests (stream_id, state, requested_at, updated_at) VALUES (@awaitingReplay, 'Pending', NOW(), NOW())", new { awaitingReplay });

    await Assert.That(await store.ReadForUploadAsync(fits)).IsNotNull().Because("precondition: a stream at the limit is sent ahead");
    await Assert.That(await store.ReadForUploadAsync(tooLong)).IsNull();
    await Assert.That(await small.ReadForUploadAsync(fits)).IsNull().Because("its bodies are larger than the limit");
    await Assert.That(await store.ReadForUploadAsync(cutBefore)).IsNull().Because("its objects may be in another location, which the write checks");
    await Assert.That(await store.ReadForUploadAsync(inTheTable)).IsNull().Because("the write puts the table's rows into the same objects");
    await Assert.That(await store.ReadForUploadAsync(awaitingReplay)).IsNull();
    await Assert.That(await store.ReadForUploadAsync(Guid.CreateVersion7())).IsNull().Because("nothing of it is hot");

    await _executeAsync("UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'debug_mode'");
    await Assert.That(await store.ReadForUploadAsync(fits)).IsNull().Because("debug mode archives nothing");
    await _executeAsync("UPDATE wh_settings SET setting_value = 'false' WHERE setting_key = 'debug_mode'");
    await _executeAsync(
      "INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('integrity_cut_waits_for_seal', 'true', 'boolean') " +
      "ON CONFLICT (setting_key) DO UPDATE SET setting_value = 'true'");
    await Assert.That(await store.ReadForUploadAsync(fits)).IsNull().Because("the seal gate holds it, and it may be asked for many times");
  }

  [Test]
  public async Task AnObjectNameQueuedForDeletion_SendsNothingAheadAsync() {
    var objects = _objects(maxEventsPerChunk: 10);
    var store = await _readyAsync(objects);
    var stream = await _seedAsync(2);
    _ = await store.WriteAsync(ArchiveBatch.WholeStream(stream));
    objects.Faults = static (operation, _) => operation == "delete" ? Fault.Before : Fault.None;
    _ = await store.RestoreAsync(stream);

    await Assert.That(await store.ReadForUploadAsync(stream)).IsNull()
      .Because("the queue would delete the object between its upload and the write that takes its name out of the queue");
  }

  [Test]
  public async Task WithReplicas_EveryRequiredLocationThatIsReadyIsSentAhead_AndOneThatIsDownIsLeftToTheWriteAsync() {
    var primary = _objects("primary", maxEventsPerChunk: 10);
    var required = _objects("required", maxEventsPerChunk: 10);
    var optional = _objects("optional", maxEventsPerChunk: 10);
    var store = await _readyAsync(primary, 1000, long.MaxValue, new ArchiveReplica(required, Required: true), new ArchiveReplica(optional, Required: false));
    var stream = await _seedAsync(2);
    var failing = await _seedAsync(2);

    var upload = await _sentAsync(store, stream);
    _ = await store.WriteAsync(upload);
    required.Faults = static (operation, _) => operation == "put" ? Fault.Before : Fault.None;
    var second = await _sentAsync(store, failing);
    required.Faults = static (_, _) => Fault.None;
    var written = await store.WriteAsync(second);

    await Assert.That(_requestsOf(primary, stream)).IsEquivalentTo(["put"]);
    await Assert.That(_requestsOf(required, stream)).IsEquivalentTo(["put"]);
    await Assert.That(_requestsOf(optional, stream)).IsEmpty().Because("an optional replica is the repair step's");
    await Assert.That(written.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(_requestsOf(required, failing)).IsEquivalentTo(["put", "put"]).Because("whether a replica may miss an object is decided by the write");
  }

  [Test]
  public async Task WithAReplicaNotReadyYet_OnlyThePrimaryIsSentAheadAsync() {
    var primary = _objects("primary", maxEventsPerChunk: 10);
    var required = _objects("required", maxEventsPerChunk: 10);
    required.Faults = static (operation, _) => operation == "prepare" ? Fault.Before : Fault.None;
    // A new location with nothing recorded elsewhere has no backlog, so the first write must not depend on it.
    var stream = await _seedAsync(2);
    var seed = await _seedAsync(1);
    _ = await new PostgresObjectArchiveStore(_database(), primary).WriteAsync(ArchiveBatch.WholeStream(seed));
    var store = new PostgresObjectArchiveStore(_database(), primary, [new ArchiveReplica(required, Required: true)]);
    _ = await store.WriteAsync(ArchiveBatch.WholeStream(await _seedAsync(1)));

    _ = await _sentAsync(store, stream);

    await Assert.That(_requestsOf(primary, stream)).IsEquivalentTo(["put"]);
    await Assert.That(_requestsOf(required, stream)).IsEmpty();
  }
}
