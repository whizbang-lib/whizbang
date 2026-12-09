// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Data.Dapper.Postgres.Tests;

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

    await Assert.That(selection.Positions.Select(p => p.EventId)).IsEquivalentTo(ids);
    await Assert.That(selection.Positions.Select(p => p.ObjectFirstVersion)).IsEquivalentTo([(long?)1, 1, 3, 3, 5])
      .Because("each position names the object that holds the event, so a read fetches only those objects");
    await Assert.That(selection.Positions.All(p => p.StreamId == stream && p.Version is null)).IsTrue();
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
