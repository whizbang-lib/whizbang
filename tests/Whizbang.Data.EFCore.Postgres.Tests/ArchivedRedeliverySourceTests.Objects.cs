// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Data.Dapper.Postgres.Tests;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2970: the archive's objects. Five events of one stream archived two to an object (versions 1-2, 3-4 and 5): the
/// selection finds them through the positions the archive keeps (#2701), and a read fetches only the objects that hold the
/// positions it is given, each once, within its budget, and reports any it could not read.
/// </summary>
public partial class ArchivedRedeliverySourceTests {
  [Test]
  public async Task Select_EventsArchivedIntoObjects_AreFoundThroughThePositionIndex_WithTheObjectHoldingEachAsync() {
    var (stream, ids, _, _) = await _archivedToObjectsAsync(5);

    var selection = await _source().SelectAsync(_selection(types: [TYPE]));
    var throughTheCoordinator = await _source(_coordinator(_objects())).SelectAsync(_selection(types: [TYPE]));

    await Assert.That(selection.Positions.Select(p => p.EventId)).IsEquivalentTo(ids);
    await Assert.That(selection.Positions.Select(p => p.ObjectFirstVersion)).IsEquivalentTo([(long?)1, 1, 3, 3, 5])
      .Because("each position names the object that holds the event, so a read fetches only those objects");
    await Assert.That(selection.Positions.All(p => p.StreamId == stream && p.Version is null)).IsTrue();
    await Assert.That(throughTheCoordinator.Positions).Count().IsEqualTo(5);
    await Assert.That(throughTheCoordinator.StreamsAwaitingPositions).IsEmpty()
      .Because("a request that names no stream asks about no stream's read-back");
  }

  [Test]
  public async Task Read_ObjectLines_FollowTheLiveSelectionsRules_AndAreNotReportedForThemAsync() {
    var (stream, ids) = await _seedAsync(6);
    await _executeAsync($"UPDATE wh_event_store SET flags = {(int)EventFlags.AtMostOnce} WHERE event_id = @id", ("id", ids[0]));
    await _executeAsync("DELETE FROM wh_event_body WHERE event_id = @id", ("id", ids[1]));
    await _executeAsync("UPDATE wh_event_store SET origin_service_id = @o, origin_commit_sequence = 7 WHERE event_id = @id",
      ("o", Guid.CreateVersion7()), ("id", ids[2]));
    await _executeAsync("""
      UPDATE wh_event_body SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', 'other-svc'))))
      WHERE event_id = @id
      """, ("id", ids[3]));
    var objects = _objects();
    var coordinator = _coordinator(objects);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    // The received event is never indexed (#2701 keeps only events written here); a stray entry stands in for an index
    // that names it all the same.
    await _executeAsync("""
      INSERT INTO wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
      VALUES (@id, @s, 3, 999998, 'tenant-1', @t) ON CONFLICT (event_id) DO NOTHING
      """, ("id", ids[2]), ("s", stream), ("t", TYPE));
    var source = _source(coordinator);
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;

    var read = await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(read.Events.Select(e => e.EventId)).IsEquivalentTo([ids[4], ids[5]])
      .Because("no at-most-once event, none without a body, none received, none another service's first hop names");
    await Assert.That(read.Unreadable).IsEmpty().Because("each was read; it is the selection's rules that leave it out");
  }

  [Test]
  public async Task Read_AnObjectRestoredBetweenItsSizeAndItsRead_IsNeitherReadNorReportedAsync() {
    var (stream, _) = await _seedAsync(2);
    var objects = _objects();
    _ = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    var opens = 0;
    // The coordinator's second connection of the read is the object's own lookup: the stream's archive is gone by then.
    var racing = new PostgresObjectArchiveStore(new Whizbang.Data.Postgres.PostgresArchiveConnection(async ct => {
      var connection = new Npgsql.NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      if (Interlocked.Increment(ref opens) == 2) {
        await using var delete = new Npgsql.NpgsqlCommand("DELETE FROM wh_archive_manifest WHERE stream_id = @s", connection);
        delete.Parameters.AddWithValue("s", stream);
        await delete.ExecuteNonQueryAsync(ct);
      }
      return connection;
    }, Schema: null), objects, logger: null, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), metrics: null);
    var all = (await _source().SelectAsync(_selection(streams: [stream]))).Positions;

    var read = await _source(racing).ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(opens).IsEqualTo(2).Because("precondition: the object was sized, then looked up again to be read");
    await Assert.That(read.Events).IsEmpty();
    await Assert.That(read.Unreadable).IsEmpty().Because("an object no manifest row names was restored or deleted, not lost");
  }

  [Test]
  public async Task Read_FetchesOnlyTheObjectsHoldingThePositionsGiven_EachOnce_AndShipsTheEventsAsTheyWereStoredAsync() {
    var (stream, ids, objects, seq) = await _archivedToObjectsAsync(5);
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;
    var before = _gets(objects);

    var read = await source.ReadAsync([all[0], all[1], all[4]], _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, 1_000_000));

    await Assert.That(_gets(objects) - before).IsEqualTo(2)
      .Because("the positions sit in the first and the last object; the middle one is never fetched, and none twice");
    await Assert.That(read.Events.Select(e => e.EventId)).IsEquivalentTo([ids[0], ids[1], ids[4]]);
    await Assert.That(read.Events.Select(e => e.Version)).IsEquivalentTo([1L, 2, 5]);
    await Assert.That(read.Events.Select(e => e.CommitSequence)).IsEquivalentTo([(long?)seq[ids[0]], seq[ids[1]], seq[ids[4]]])
      .Because("the commit sequence the archive kept for each event rides the answer, as a live redelivery's does");
    await Assert.That(read.Events[0].EventData).Contains("\"OrderId\": 42");
    await Assert.That(read.Events[0].Scope).Contains("tenant-1");
    await Assert.That(read.Unreadable).IsEmpty();
  }

  [Test]
  public async Task Read_TheBudget_LeavesTheObjectsPastIt_ForTheNextAnswerAsync() {
    var (stream, ids, objects, _) = await _archivedToObjectsAsync(5);
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;
    var budget = new ArchivedRedeliveryBudget(2, long.MaxValue);

    var read = await source.ReadAsync(all, _selection(streams: [stream]), budget);

    await Assert.That(read.Events.Select(e => e.EventId)).IsEquivalentTo([ids[0], ids[1], ids[2], ids[3]]);
    await Assert.That(read.Deferred.Select(p => p.EventId)).IsEquivalentTo([ids[4]]);
    await Assert.That(budget.ObjectsRead).IsEqualTo(2);
    await Assert.That(budget.Exhausted).IsTrue();
  }

  [Test]
  public async Task Read_AMissingObject_IsReportedUnreadable_AndTheRestIsReadAsync() {
    var (stream, ids, objects, _) = await _archivedToObjectsAsync(5);
    await objects.DeleteAsync(_pathOf(objects, stream, 3));
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;

    var read = await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(read.Events.Select(e => e.EventId)).IsEquivalentTo([ids[0], ids[1], ids[4]]);
    await Assert.That(read.Unreadable.Select(p => p.EventId)).IsEquivalentTo([ids[2], ids[3]])
      .Because("an object storage lost is never sealed over: its events are left out and reported");
    await Assert.That(read.FailedObjects.Single().FirstVersion).IsEqualTo(3L);
    await Assert.That(read.FailedObjects.Single().Reason).IsNotEmpty();
  }

  [Test]
  public async Task Read_AnObjectThatFailsItsCheck_IsReportedUnreadableAsync() {
    var (stream, _, objects, _) = await _archivedToObjectsAsync(2);
    objects.Corrupt(_pathOf(objects, stream, 1), [1, 2, 3]);
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;

    var read = await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(read.Events).IsEmpty();
    await Assert.That(read.Unreadable).Count().IsEqualTo(2);
    await Assert.That(read.FailedObjects.Single().FirstVersion).IsEqualTo(1L);
  }

  [Test]
  public async Task Read_AnObjectThatDoesNotHoldAnEventItsIndexPlacesThere_ReportsThatEventAsync() {
    var (stream, ids, objects, _) = await _archivedToObjectsAsync(2);
    var stray = Guid.CreateVersion7();
    await _executeAsync("""
      INSERT INTO wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
      VALUES (@id, @s, 1, 999999, 'tenant-1', @t)
      """, ("id", stray), ("s", stream), ("t", TYPE));
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;

    var read = await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(read.Events.Select(e => e.EventId)).IsEquivalentTo(ids);
    await Assert.That(read.Unreadable.Select(p => p.EventId)).IsEquivalentTo([stray]);
    await Assert.That(read.FailedObjects.Single().Reason).Contains("does not hold 1 event");
  }

  [Test]
  public async Task Read_AnObjectRestoredSinceItWasSelected_IsNeitherFetchedNorReportedAsync() {
    var (stream, _, objects, _) = await _archivedToObjectsAsync(2);
    var coordinator = _coordinator(objects);
    var source = _source(coordinator);
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;
    _ = await coordinator.RestoreAsync(stream);
    var before = _gets(objects);

    var read = await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(read.Events).IsEmpty().Because("the events are live again: the live selection ships them");
    await Assert.That(read.Unreadable).IsEmpty();
    await Assert.That(_gets(objects) - before).IsEqualTo(0);
  }

  [Test]
  public async Task Read_ObjectPositions_WithNoObjectStoreConfigured_AreReportedUnreadableAsync() {
    var (stream, ids, _, _) = await _archivedToObjectsAsync(2);
    var all = (await _source().SelectAsync(_selection(streams: [stream]))).Positions;

    var read = await _source().ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue));

    await Assert.That(read.Unreadable.Select(p => p.EventId)).IsEquivalentTo(ids);
    await Assert.That(read.FailedObjects.Single().Reason).Contains("no archive object store");
  }

  [Test]
  public async Task Select_ANamedStreamWithAnObjectAwaitingItsPositions_IsNamed_UntilTheReadBackReachesItAsync() {
    var (stream, ids, objects, _) = await _archivedToObjectsAsync(2);
    await _executeAsync("DELETE FROM wh_archived_event_positions WHERE stream_id = @s", ("s", stream));
    await _executeAsync("UPDATE wh_archive_manifest SET positions_indexed = false WHERE stream_id = @s", ("s", stream));
    var coordinator = _coordinator(objects);
    var source = _source(coordinator);

    var awaiting = await source.SelectAsync(_selection(streams: [stream]));
    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var indexed = await source.SelectAsync(_selection(streams: [stream]));

    await Assert.That(awaiting.Positions).IsEmpty().Because("an object archived before positions were kept cannot be selected yet (#2708)");
    await Assert.That(awaiting.StreamsAwaitingPositions).IsEquivalentTo([stream]);
    await Assert.That(indexed.Positions.Select(p => p.EventId)).IsEquivalentTo(ids)
      .Because("once the read-back recorded its positions, the next answer reads it through");
    await Assert.That(indexed.StreamsAwaitingPositions).IsEmpty();
  }

  [Test]
  public async Task Select_ByType_SaysAnObjectStillAwaitsItsPositions_UntilTheReadBackCaughtUpAsync() {
    var (stream, ids, objects, _) = await _archivedToObjectsAsync(2);
    await _executeAsync("DELETE FROM wh_archived_event_positions WHERE stream_id = @s", ("s", stream));
    await _executeAsync("UPDATE wh_archive_manifest SET positions_indexed = false WHERE stream_id = @s", ("s", stream));
    var coordinator = _coordinator(objects);
    var source = _source(coordinator);

    var awaiting = await source.SelectAsync(_selection(types: [TYPE]));
    var named = await source.SelectAsync(_selection(streams: [stream]));
    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var indexed = await source.SelectAsync(_selection(types: [TYPE]));

    await Assert.That(awaiting.Positions).IsEmpty();
    await Assert.That(awaiting.PositionsStillAwaited).IsTrue()
      .Because("the request names no stream to report, and what the object holds of the type could not be selected (#2977)");
    await Assert.That(named.PositionsStillAwaited).IsFalse().Because("a request that names its streams is told which of them await");
    await Assert.That(indexed.Positions.Select(p => p.EventId)).IsEquivalentTo(ids);
    await Assert.That(indexed.PositionsStillAwaited).IsFalse();
  }

  [Test]
  public async Task Read_CanceledWhileReadingAnObject_IsNotTakenForAnUnreadableObjectAsync() {
    var (stream, _, objects, _) = await _archivedToObjectsAsync(2);
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;
    using var shutdown = new CancellationTokenSource();
    objects.Faults = (operation, _) => operation == "get" ? throw new OperationCanceledException(shutdown.Token) : InMemoryArchiveObjectStore.Fault.None;

    await Assert.That(async () => await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue)))
      .Throws<OperationCanceledException>().Because("a canceled read is a shutdown, never an object reported lost");
  }

  [Test]
  public async Task Read_AStorageFailureWhileTheAnswerIsCanceled_IsNotTakenForAnUnreadableObjectAsync() {
    var (stream, _, objects, _) = await _archivedToObjectsAsync(2);
    var source = _source(_coordinator(objects));
    var all = (await source.SelectAsync(_selection(streams: [stream]))).Positions;
    using var shutdown = new CancellationTokenSource();
    objects.Faults = (operation, _) => {
      if (operation != "get") {
        return InMemoryArchiveObjectStore.Fault.None;
      }
      shutdown.Cancel();
      return InMemoryArchiveObjectStore.Fault.Before;
    };

    await Assert.That(async () => await source.ReadAsync(all, _selection(streams: [stream]), new ArchivedRedeliveryBudget(10, long.MaxValue), shutdown.Token))
      .Throws<ArchiveObjectStoreException>().Because("a failure that lands as the answer is canceled is the shutdown's, not the object's");
  }

  [Test]
  public async Task SelectSql_ForARequestNamingNoEventStreamOrType_IsRefusedAsync() {
    await Assert.That(() => _source().SelectSql(_selection())).Throws<ArgumentException>();
  }

  /// <summary>Writes <paramref name="count"/> events and archives the stream whole, two events to an object.</summary>
  private async Task<(Guid Stream, Guid[] Ids, InMemoryArchiveObjectStore Objects, Dictionary<Guid, long> Seq)> _archivedToObjectsAsync(int count) {
    var (stream, ids) = await _seedAsync(count);
    var seq = await _sequencesAsync(stream);
    var objects = _objects();
    var written = await _coordinator(objects).WriteAsync(ArchiveBatch.WholeStream(stream));
    await Assert.That(written.Archived).IsTrue().Because("precondition: the stream moved into objects");
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_event_archive WHERE stream_id = @s", ("s", stream))).IsEqualTo(0L)
      .Because("precondition: nothing of it is left in the archive table");
    return (stream, ids, objects, seq);
  }

  private static int _gets(InMemoryArchiveObjectStore objects) => objects.Requests.Count(r => r.StartsWith("get ", StringComparison.Ordinal));

  private static string _pathOf(InMemoryArchiveObjectStore objects, Guid stream, long firstVersion) =>
    objects.Paths.Single(p => p.Contains($"{stream:D}/{firstVersion:D10}-", StringComparison.Ordinal));
}
