// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

// NOTE: event ids here use TrackedGuid.New().Value (the same generator Whizbang uses for message/event
// ids) rather than TrackedGuid.New().Value. Medo's UUIDv7 uses a MONOTONIC sub-millisecond counter, so ids
// created in the same millisecond sort in creation order in PostgreSQL. Raw TrackedGuid.New().Value uses RANDOM
// sub-millisecond bits, so a burst of ids sorts randomly under Postgres `uuid` comparison — which made the
// ordering-sensitive tests (GetLatestSnapshotBefore / prune) flaky. Do not swap these back to CreateVersion7().

/// <summary>
/// Integration tests for <see cref="DapperPerspectiveSnapshotStore"/> against real PostgreSQL.
/// Tests CRUD operations, pruning, and edge cases for perspective snapshot storage.
/// </summary>
[Category("Integration")]
public sealed class DapperPerspectiveSnapshotStoreTests {
  private TestFixture _testBase = null!;
  private DapperPerspectiveSnapshotStore _store = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    _testBase = new TestFixture();
    await _testBase.SetupAsync();
    _store = new DapperPerspectiveSnapshotStore(_testBase.TestConnectionString);
  }

  [After(Test)]
  public async Task CleanupAsync() {
    await _testBase.TeardownAsync();
  }

  #region CreateSnapshotAsync Tests

  [Test]
  public async Task CreateSnapshotAsync_NewSnapshot_InsertsSuccessfullyAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";
    var snapshotEventId = TrackedGuid.New().Value;
    var snapshotData = JsonDocument.Parse("""{"totalOrders": 42, "revenue": 1234.56}""");

    await _store.CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, snapshotData);

    var result = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(result.HasValue).IsTrue();
    await Assert.That(result!.Value.SnapshotEventId).IsEqualTo(snapshotEventId);

    var json = result.Value.SnapshotData.RootElement;
    await Assert.That(json.GetProperty("totalOrders").GetInt32()).IsEqualTo(42);
    await Assert.That(json.GetProperty("revenue").GetDouble()).IsEqualTo(1234.56);

    result.Value.SnapshotData.Dispose();
    snapshotData.Dispose();
  }

  [Test]
  public async Task CreateSnapshotAsync_DuplicateEventId_UpsertsDataAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";
    var snapshotEventId = TrackedGuid.New().Value;

    var original = JsonDocument.Parse("""{"count": 1}""");
    await _store.CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, original);

    var updated = JsonDocument.Parse("""{"count": 2}""");
    await _store.CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, updated);

    var result = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(result.HasValue).IsTrue();
    await Assert.That(result!.Value.SnapshotData.RootElement.GetProperty("count").GetInt32()).IsEqualTo(2);

    result.Value.SnapshotData.Dispose();
    original.Dispose();
    updated.Dispose();
  }

  [Test]
  public async Task CreateSnapshotAsync_MultipleSnapshots_IncreasesSequenceNumberAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    for (var i = 1; i <= 3; i++) {
      var eventId = TrackedGuid.New().Value;
      var data = JsonDocument.Parse($$$"""{"batch": {{{i}}}}""");
      await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId, data);
      data.Dispose();
    }

    // Latest should be batch 3
    var result = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(result.HasValue).IsTrue();
    await Assert.That(result!.Value.SnapshotData.RootElement.GetProperty("batch").GetInt32()).IsEqualTo(3);
    result.Value.SnapshotData.Dispose();
  }

  [Test]
  public async Task CreateSnapshotAsync_DifferentStreams_IsolatedAsync() {
    var stream1 = TrackedGuid.New().Value;
    var stream2 = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    var data1 = JsonDocument.Parse("""{"stream": 1}""");
    var data2 = JsonDocument.Parse("""{"stream": 2}""");
    await _store.CreateSnapshotAsync(stream1, perspectiveName, TrackedGuid.New().Value, data1);
    await _store.CreateSnapshotAsync(stream2, perspectiveName, TrackedGuid.New().Value, data2);

    var result1 = await _store.GetLatestSnapshotAsync(stream1, perspectiveName);
    var result2 = await _store.GetLatestSnapshotAsync(stream2, perspectiveName);

    await Assert.That(result1!.Value.SnapshotData.RootElement.GetProperty("stream").GetInt32()).IsEqualTo(1);
    await Assert.That(result2!.Value.SnapshotData.RootElement.GetProperty("stream").GetInt32()).IsEqualTo(2);

    result1.Value.SnapshotData.Dispose();
    result2.Value.SnapshotData.Dispose();
    data1.Dispose();
    data2.Dispose();
  }

  [Test]
  public async Task CreateSnapshotAsync_DifferentPerspectives_IsolatedAsync() {
    var streamId = TrackedGuid.New().Value;

    var data1 = JsonDocument.Parse("""{"perspective": "A"}""");
    var data2 = JsonDocument.Parse("""{"perspective": "B"}""");
    await _store.CreateSnapshotAsync(streamId, "PerspectiveA", TrackedGuid.New().Value, data1);
    await _store.CreateSnapshotAsync(streamId, "PerspectiveB", TrackedGuid.New().Value, data2);

    var resultA = await _store.GetLatestSnapshotAsync(streamId, "PerspectiveA");
    var resultB = await _store.GetLatestSnapshotAsync(streamId, "PerspectiveB");

    await Assert.That(resultA!.Value.SnapshotData.RootElement.GetProperty("perspective").GetString()).IsEqualTo("A");
    await Assert.That(resultB!.Value.SnapshotData.RootElement.GetProperty("perspective").GetString()).IsEqualTo("B");

    resultA.Value.SnapshotData.Dispose();
    resultB.Value.SnapshotData.Dispose();
    data1.Dispose();
    data2.Dispose();
  }

  [Test]
  public async Task CreateSnapshotAsync_ComplexJsonData_PreservedExactlyAsync() {
    var streamId = TrackedGuid.New().Value;
    var snapshotEventId = TrackedGuid.New().Value;
    var data = JsonDocument.Parse("""
      {
        "items": [{"sku": "ABC-123", "quantity": 5}, {"sku": "DEF-456", "quantity": 10}],
        "metadata": {"version": 3, "tags": ["urgent", "priority"]},
        "nullableField": null,
        "nested": {"deep": {"value": true}}
      }
    """);

    await _store.CreateSnapshotAsync(streamId, "TestPerspective", snapshotEventId, data);
    var result = await _store.GetLatestSnapshotAsync(streamId, "TestPerspective");

    var root = result!.Value.SnapshotData.RootElement;
    await Assert.That(root.GetProperty("items").GetArrayLength()).IsEqualTo(2);
    await Assert.That(root.GetProperty("items")[0].GetProperty("sku").GetString()).IsEqualTo("ABC-123");
    await Assert.That(root.GetProperty("metadata").GetProperty("tags").GetArrayLength()).IsEqualTo(2);
    await Assert.That(root.GetProperty("nullableField").ValueKind).IsEqualTo(JsonValueKind.Null);
    await Assert.That(root.GetProperty("nested").GetProperty("deep").GetProperty("value").GetBoolean()).IsTrue();

    result.Value.SnapshotData.Dispose();
    data.Dispose();
  }

  #endregion

  #region GetLatestSnapshotAsync Tests

  [Test]
  public async Task GetLatestSnapshotAsync_NoSnapshots_ReturnsNullAsync() {
    var result = await _store.GetLatestSnapshotAsync(TrackedGuid.New().Value, "NonExistentPerspective");
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task GetLatestSnapshotAsync_MultipleSnapshots_ReturnsLatestBySequenceAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    var eventId1 = TrackedGuid.New().Value;
    var eventId2 = TrackedGuid.New().Value;
    var eventId3 = TrackedGuid.New().Value;

    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId1, JsonDocument.Parse("""{"v": 1}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId2, JsonDocument.Parse("""{"v": 2}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId3, JsonDocument.Parse("""{"v": 3}"""));

    var result = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(result.HasValue).IsTrue();
    await Assert.That(result!.Value.SnapshotEventId).IsEqualTo(eventId3);
    await Assert.That(result.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(3);

    result.Value.SnapshotData.Dispose();
  }

  #endregion


  #region GetLatestSnapshotBeforeEventInStreamOrderAsync Tests

  /// <summary>#2801: the snapshot "before an event" lies before it in the stream (by version), never by id.</summary>
  [Test]
  public async Task GetLatestSnapshotBefore_ASnapshotEarlierInTheStream_IsSelected_WhateverTheIdsAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "StreamOrderPerspective";
    var laterLowerId = TrackedGuid.New().Value;
    var earlierHigherId = TrackedGuid.New().Value;
    await _appendEventAsync(streamId, earlierHigherId, version: 1, commitSequence: 10);
    await _appendEventAsync(streamId, laterLowerId, version: 2, commitSequence: 20);
    await _store.CreateSnapshotAsync(streamId, perspectiveName, earlierHigherId, JsonDocument.Parse("""{"at":1}"""));

    var before = await _store.GetLatestSnapshotBeforeAsync(streamId, perspectiveName, laterLowerId);

    await Assert.That(before.HasValue).IsTrue()
      .Because("the snapshot is at version 1, before the event at version 2, though its id sorts above the event's");
    await Assert.That(before!.Value.SnapshotEventId).IsEqualTo(earlierHigherId);
    before.Value.SnapshotData.Dispose();
  }


  [Test]
  public async Task GetLatestSnapshotBeforeEventInStreamOrder_SnapshotLaterInTheStream_IsNotSelectedAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "StreamOrderPerspective";
    // Stream order runs first, second, third. Commit sequence runs the other way, which is what a
    // retroactive stamping pass produces and what makes commit sequence unusable as stream order.
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    var third = TrackedGuid.New().Value;
    await _appendEventAsync(streamId, first, version: 1, commitSequence: 500);
    await _appendEventAsync(streamId, second, version: 2, commitSequence: 100);
    await _appendEventAsync(streamId, third, version: 3, commitSequence: 200);

    // Written through the store, so this also covers the store recording the snapshot's version.
    await _store.CreateSnapshotAsync(streamId, perspectiveName, second, JsonDocument.Parse("""{"at":2}"""));

    var beforeFirst = await _store.GetLatestSnapshotBeforeEventInStreamOrderAsync(streamId, perspectiveName, first);
    await Assert.That(beforeFirst.HasValue).IsFalse()
      .Because("the only snapshot sits at version 2, which is AFTER the first event in the stream; "
             + "restoring from it and replaying forward would never apply the first event at all. Its "
             + "commit sequence is below the first event's, so answering by commit sequence returns it");

    var beforeThird = await _store.GetLatestSnapshotBeforeEventInStreamOrderAsync(streamId, perspectiveName, third);
    await Assert.That(beforeThird.HasValue).IsTrue()
      .Because("the snapshot at version 2 is genuinely before the third event, so a rewind to the third "
             + "event may restore from it. A selection that never returns anything is not a fix, it is a "
             + "permanent full replay");
    await Assert.That(beforeThird!.Value.SnapshotEventId).IsEqualTo(second);
    await Assert.That(beforeThird.Value.SnapshotVersion).IsEqualTo(2)
      .Because("the store records the version of the event the snapshot was taken at, read from that event");
  }

  [Test]
  public async Task GetLatestSnapshotBeforeEventInStreamOrder_EventTheStoreCannotPlace_FallsBackToEventIdOrderAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "StreamOrderPerspective";
    // No events are appended, so neither the snapshot's event nor the triggering event has a row in the
    // event store: this models a host whose events live somewhere this store cannot see.
    var earlier = TrackedGuid.New().Value;
    var trigger = TrackedGuid.New().Value;
    await _store.CreateSnapshotAsync(streamId, perspectiveName, earlier, JsonDocument.Parse("""{"at":"unknown"}"""));

    var selected = await _store.GetLatestSnapshotBeforeEventInStreamOrderAsync(streamId, perspectiveName, trigger);
    await Assert.That(selected.HasValue).IsTrue()
      .Because("a store that keeps no version for the event keeps none for any event, so it has no "
             + "retroactive stamping to invert against versions either. Event id order is the only order "
             + "it has and is as sound here as it ever was. Refusing would replay every rewind from event "
             + "zero for a store that never had the defect");
    await Assert.That(selected!.Value.SnapshotEventId).IsEqualTo(earlier);
    await Assert.That(selected.Value.SnapshotVersion).IsNull()
      .Because("the snapshot genuinely records no version, and the result says so rather than inventing one");
  }

  /// <summary>
  /// The rewind's snapshot floor carries how far an archive of the stream reaches when one covers the snapshot (#1738).
  /// </summary>
  /// <docs>fundamentals/events/archive-store#rewind-past-an-archived-snapshot</docs>
  [Test]
  public async Task GetSnapshotFloor_CarriesTheArchiveMark_WhenAnArchiveCoversTheSnapshotAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "StreamOrderPerspective";
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    await _appendEventAsync(streamId, first, version: 1, commitSequence: 1);
    await _appendEventAsync(streamId, second, version: 2, commitSequence: 2);
    await _store.CreateSnapshotAsync(streamId, perspectiveName, first, JsonDocument.Parse("""{"at":1}"""));
    var unmarked = await ((IPerspectiveSnapshotStore)_store).GetSnapshotFloorAsync(streamId, perspectiveName, second);
    await using (var connection = new Npgsql.NpgsqlConnection(_testBase.TestConnectionString)) {
      await connection.OpenAsync();
      await using var mark = connection.CreateCommand();
      mark.CommandText = "UPDATE wh_perspective_snapshots SET archived_through_version = 1 WHERE stream_id = @stream";
      mark.Parameters.AddWithValue("stream", streamId);
      await mark.ExecuteNonQueryAsync();
    }
    var marked = await ((IPerspectiveSnapshotStore)_store).GetSnapshotFloorAsync(streamId, perspectiveName, second);

    await Assert.That(unmarked!.SnapshotEventId).IsEqualTo(first);
    await Assert.That(unmarked.SnapshotVersion).IsEqualTo(1);
    await Assert.That(unmarked.ArchivedThroughVersion).IsNull();
    await Assert.That(marked!.ArchivedThroughVersion).IsEqualTo(1L);
  }

  // #1963: the Dapper store records the collectives complete-through mark as the EF Core store does.
  [Test]
  public async Task SnapshotStore_RecordsTheCollectivesCompleteThroughMark_AndTheFloorAndTheNewestSnapshotCarryItAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "StreamOrderPerspective";
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    await _appendEventAsync(streamId, first, version: 1, commitSequence: 1);
    await _appendEventAsync(streamId, second, version: 2, commitSequence: 2);
    var store = _store;
    using var data = JsonDocument.Parse("""{"at":1}""");

    await store.CreateSnapshotAsync(streamId, perspectiveName, first, 1, data, collectivesThroughSequence: 40);
    var marked = await store.GetSnapshotFloorAsync(streamId, perspectiveName, second);
    await store.CreateSnapshotAsync(streamId, perspectiveName, first, 1, data, collectivesThroughSequence: 41);
    var rewritten = await store.GetLatestSnapshotFloorAsync(streamId, perspectiveName);
    // The commit-sequence write, which this store takes from the interface: it records no mark.
    await ((IPerspectiveSnapshotStore)store).CreateSnapshotAsync(streamId, perspectiveName, second, 2, data, CancellationToken.None);
    var unmarked = await store.GetLatestSnapshotFloorAsync(streamId, perspectiveName);

    await Assert.That(marked!.SnapshotEventId).IsEqualTo(first);
    await Assert.That(marked.CollectivesThroughSequence).IsEqualTo(40L);
    await Assert.That(rewritten!.SnapshotEventId).IsEqualTo(first);
    await Assert.That(rewritten.SnapshotVersion).IsEqualTo(1);
    await Assert.That(rewritten.CollectivesThroughSequence).IsEqualTo(41L)
      .Because("the mark describes the data it was written with, so a new write of the snapshot carries its own");
    await Assert.That(unmarked!.SnapshotEventId).IsEqualTo(second);
    await Assert.That(unmarked.CollectivesThroughSequence).IsNull().Because("a write that records no mark stores none");
    await Assert.That(await store.GetLatestSnapshotFloorAsync(TrackedGuid.New().Value, perspectiveName)).IsNull();
  }

  /// <summary>Puts an event in the stream at an explicit version, with a commit sequence of its own.</summary>
  private async Task _appendEventAsync(Guid streamId, Guid eventId, int version, long commitSequence) {
    await using var connection = new Npgsql.NpgsqlConnection(_testBase.TestConnectionString);
    await connection.OpenAsync();
    await using var cmd = connection.CreateCommand();
    // No event_data: migration 078 dropped the inline body columns once bodies moved to wh_event_body.
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence)
      VALUES (@id, @stream, @stream, 'StreamOrderAggregate', 'Whizbang.Tests.StreamOrderEvent', @version, @cs)
      """;
    cmd.Parameters.AddWithValue("id", eventId);
    cmd.Parameters.AddWithValue("stream", streamId);
    cmd.Parameters.AddWithValue(nameof(version), version);
    cmd.Parameters.AddWithValue("cs", commitSequence);
    await cmd.ExecuteNonQueryAsync();
  }

  #endregion

  #region GetLatestSnapshotBeforeAsync Tests

  [Test]
  public async Task GetLatestSnapshotBeforeAsync_NoSnapshots_ReturnsNullAsync() {
    var result = await _store.GetLatestSnapshotBeforeAsync(
      TrackedGuid.New().Value, "TestPerspective", TrackedGuid.New().Value);
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task GetLatestSnapshotBeforeAsync_AllSnapshotsAfter_ReturnsNullAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    // Create a "before" event ID first (smaller UUID7)
    // Use Guid.Empty-like minimum to guarantee it's before any UUID7
    var beforeEventId = Guid.Parse("00000000-0000-7000-8000-000000000001");
    // Snapshot event IDs will be UUID7 (time-based, much larger)
    var eventId1 = TrackedGuid.New().Value;
    var eventId2 = TrackedGuid.New().Value;

    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId1, JsonDocument.Parse("""{"v": 1}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId2, JsonDocument.Parse("""{"v": 2}"""));

    var result = await _store.GetLatestSnapshotBeforeAsync(streamId, perspectiveName, beforeEventId);
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task GetLatestSnapshotBeforeAsync_MixedSnapshots_ReturnsCorrectOneAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    // Create snapshots with guaranteed increasing event IDs using delays
    var eventId1 = TrackedGuid.New().Value;
    await Task.Delay(10);
    var eventId2 = TrackedGuid.New().Value;
    await Task.Delay(10);
    var beforeEventId = TrackedGuid.New().Value; // The "late event"
    await Task.Delay(10);
    var eventId3 = TrackedGuid.New().Value;

    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId1, JsonDocument.Parse("""{"v": 1}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId2, JsonDocument.Parse("""{"v": 2}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId3, JsonDocument.Parse("""{"v": 3}"""));

    // Should return snapshot at eventId2 (latest before beforeEventId)
    var result = await _store.GetLatestSnapshotBeforeAsync(streamId, perspectiveName, beforeEventId);
    await Assert.That(result.HasValue).IsTrue();
    await Assert.That(result!.Value.SnapshotEventId).IsEqualTo(eventId2);
    await Assert.That(result.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(2);

    result.Value.SnapshotData.Dispose();
  }

  [Test]
  public async Task GetLatestSnapshotBeforeAsync_OnlyOneQualifies_ReturnsThatOneAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    var eventId1 = TrackedGuid.New().Value;
    await Task.Delay(10);
    var beforeEventId = TrackedGuid.New().Value;
    await Task.Delay(10);
    var eventId2 = TrackedGuid.New().Value;

    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId1, JsonDocument.Parse("""{"v": 1}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, eventId2, JsonDocument.Parse("""{"v": 2}"""));

    var result = await _store.GetLatestSnapshotBeforeAsync(streamId, perspectiveName, beforeEventId);
    await Assert.That(result.HasValue).IsTrue();
    await Assert.That(result!.Value.SnapshotEventId).IsEqualTo(eventId1);

    result.Value.SnapshotData.Dispose();
  }

  #endregion

  #region HasAnySnapshotAsync Tests

  [Test]
  public async Task HasAnySnapshotAsync_NoSnapshots_ReturnsFalseAsync() {
    var result = await _store.HasAnySnapshotAsync(TrackedGuid.New().Value, "TestPerspective");
    await Assert.That(result).IsFalse();
  }

  [Test]
  public async Task HasAnySnapshotAsync_OneSnapshot_ReturnsTrueAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "TestPerspective";

    await _store.CreateSnapshotAsync(streamId, perspectiveName, TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 1}"""));

    var result = await _store.HasAnySnapshotAsync(streamId, perspectiveName);
    await Assert.That(result).IsTrue();
  }

  [Test]
  public async Task HasAnySnapshotAsync_DifferentStream_ReturnsFalseAsync() {
    var streamId = TrackedGuid.New().Value;
    var otherStreamId = TrackedGuid.New().Value;

    await _store.CreateSnapshotAsync(streamId, "TestPerspective", TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 1}"""));

    var result = await _store.HasAnySnapshotAsync(otherStreamId, "TestPerspective");
    await Assert.That(result).IsFalse();
  }

  [Test]
  public async Task HasAnySnapshotAsync_DifferentPerspective_ReturnsFalseAsync() {
    var streamId = TrackedGuid.New().Value;

    await _store.CreateSnapshotAsync(streamId, "PerspectiveA", TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 1}"""));

    var result = await _store.HasAnySnapshotAsync(streamId, "PerspectiveB");
    await Assert.That(result).IsFalse();
  }

  #endregion

  #region PruneOldSnapshotsAsync Tests

  [Test]
  public async Task PruneOldSnapshotsAsync_FewerThanKeepCount_DeletesNoneAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    await _store.CreateSnapshotAsync(streamId, perspectiveName, TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 1}"""));
    await _store.CreateSnapshotAsync(streamId, perspectiveName, TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 2}"""));

    await _store.PruneOldSnapshotsAsync(streamId, perspectiveName, keepCount: 5);

    // Both should still exist
    await Assert.That(await _store.HasAnySnapshotAsync(streamId, perspectiveName)).IsTrue();
    var latest = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(latest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(2);
    latest.Value.SnapshotData.Dispose();
  }

  [Test]
  public async Task PruneOldSnapshotsAsync_MoreThanKeepCount_DeletesOldestAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    // Create 5 snapshots
    var eventIds = new Guid[5];
    for (var i = 0; i < 5; i++) {
      eventIds[i] = TrackedGuid.New().Value;
      await _store.CreateSnapshotAsync(streamId, perspectiveName, eventIds[i],
        JsonDocument.Parse($$$"""{"v": {{{i + 1}}}}"""));
    }

    // Keep only 2 — should delete the 3 oldest
    await _store.PruneOldSnapshotsAsync(streamId, perspectiveName, keepCount: 2);

    // Latest should still be v5
    var latest = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(latest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(5);
    latest.Value.SnapshotData.Dispose();

    // The oldest snapshots (before eventIds[3]) should be gone
    var beforeOldest = await _store.GetLatestSnapshotBeforeAsync(streamId, perspectiveName, eventIds[3]);
    await Assert.That(beforeOldest).IsNull();
  }

  [Test]
  public async Task PruneOldSnapshotsAsync_ExactKeepCount_DeletesNoneAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    for (var i = 0; i < 3; i++) {
      await _store.CreateSnapshotAsync(streamId, perspectiveName, TrackedGuid.New().Value,
        JsonDocument.Parse($$$"""{"v": {{{i + 1}}}}"""));
    }

    await _store.PruneOldSnapshotsAsync(streamId, perspectiveName, keepCount: 3);

    var latest = await _store.GetLatestSnapshotAsync(streamId, perspectiveName);
    await Assert.That(latest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(3);
    latest.Value.SnapshotData.Dispose();
  }

  /// <summary>
  /// Pruning a stream that has no snapshots must be scoped to that stream. The DELETE keeps rows via
  /// <c>sequence_number NOT IN (…)</c>, and an empty target is exactly the shape where a broken outer
  /// WHERE would silently take the whole table with it — so an unrelated populated stream is the
  /// control that makes "nothing happened" observable.
  /// </summary>
  [Test]
  public async Task PruneOldSnapshotsAsync_NoSnapshots_LeavesOtherStreamsIntactAsync() {
    var populatedStream = TrackedGuid.New().Value;
    var emptyStream = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    var eventIds = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var eventId = TrackedGuid.New().Value;
      eventIds.Add(eventId);
      await _store.CreateSnapshotAsync(populatedStream, perspectiveName, eventId,
        JsonDocument.Parse($$$"""{"v": {{{i + 1}}}}"""));
    }

    // Act - prune a stream that has no snapshots at all
    await _store.PruneOldSnapshotsAsync(emptyStream, perspectiveName, keepCount: 5);

    // Assert - the empty stream is still empty...
    await Assert.That(await _store.HasAnySnapshotAsync(emptyStream, perspectiveName)).IsFalse();

    // ...and the unrelated stream kept every snapshot, oldest included.
    await Assert.That(await _store.HasAnySnapshotAsync(populatedStream, perspectiveName)).IsTrue();

    var latest = await _store.GetLatestSnapshotAsync(populatedStream, perspectiveName);
    await Assert.That(latest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(3);
    latest.Value.SnapshotData.Dispose();

    var oldest = await _store.GetLatestSnapshotBeforeAsync(populatedStream, perspectiveName, eventIds[1]);
    await Assert.That(oldest.HasValue).IsTrue();
    await Assert.That(oldest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(1);
    oldest.Value.SnapshotData.Dispose();
  }

  [Test]
  public async Task PruneOldSnapshotsAsync_DoesNotAffectOtherStreamsAsync() {
    var stream1 = TrackedGuid.New().Value;
    var stream2 = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    // Create 3 snapshots for each stream
    for (var i = 0; i < 3; i++) {
      await _store.CreateSnapshotAsync(stream1, perspectiveName, TrackedGuid.New().Value,
        JsonDocument.Parse($$$"""{"s": 1, "v": {{{i + 1}}}}"""));
      await _store.CreateSnapshotAsync(stream2, perspectiveName, TrackedGuid.New().Value,
        JsonDocument.Parse($$$"""{"s": 2, "v": {{{i + 1}}}}"""));
    }

    // Prune stream1 to keep 1
    await _store.PruneOldSnapshotsAsync(stream1, perspectiveName, keepCount: 1);

    // Stream2 should still have all 3
    var s2Latest = await _store.GetLatestSnapshotAsync(stream2, perspectiveName);
    await Assert.That(s2Latest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(3);
    s2Latest.Value.SnapshotData.Dispose();
  }

  #endregion

  #region DeleteAllSnapshotsAsync Tests

  [Test]
  public async Task DeleteAllSnapshotsAsync_WithSnapshots_RemovesAllAsync() {
    var streamId = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    for (var i = 0; i < 3; i++) {
      await _store.CreateSnapshotAsync(streamId, perspectiveName, TrackedGuid.New().Value,
        JsonDocument.Parse("""{"v": 1}"""));
    }

    await _store.DeleteAllSnapshotsAsync(streamId, perspectiveName);

    var hasAny = await _store.HasAnySnapshotAsync(streamId, perspectiveName);
    await Assert.That(hasAny).IsFalse();
  }

  /// <summary>
  /// Deleting the snapshots of a stream that has none must be scoped to that stream. The unrelated
  /// populated stream is the control: without it, "did not throw" is equally true of a DELETE that
  /// emptied the whole table.
  /// </summary>
  [Test]
  public async Task DeleteAllSnapshotsAsync_NoSnapshots_LeavesOtherStreamsIntactAsync() {
    var populatedStream = TrackedGuid.New().Value;
    var emptyStream = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    await _store.CreateSnapshotAsync(populatedStream, perspectiveName, TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 1}"""));

    // Act - delete snapshots for a stream that has none
    await _store.DeleteAllSnapshotsAsync(emptyStream, perspectiveName);

    // Assert
    await Assert.That(await _store.HasAnySnapshotAsync(emptyStream, perspectiveName)).IsFalse();
    await Assert.That(await _store.HasAnySnapshotAsync(populatedStream, perspectiveName)).IsTrue()
      .Because("the delete is scoped by stream_id; an empty target must not take other streams with it");

    var latest = await _store.GetLatestSnapshotAsync(populatedStream, perspectiveName);
    await Assert.That(latest!.Value.SnapshotData.RootElement.GetProperty("v").GetInt32()).IsEqualTo(1);
    latest.Value.SnapshotData.Dispose();
  }

  [Test]
  public async Task DeleteAllSnapshotsAsync_DoesNotAffectOtherStreamsAsync() {
    var stream1 = TrackedGuid.New().Value;
    var stream2 = TrackedGuid.New().Value;
    const string perspectiveName = "OrderPerspective";

    await _store.CreateSnapshotAsync(stream1, perspectiveName, TrackedGuid.New().Value,
      JsonDocument.Parse("""{"s": 1}"""));
    await _store.CreateSnapshotAsync(stream2, perspectiveName, TrackedGuid.New().Value,
      JsonDocument.Parse("""{"s": 2}"""));

    await _store.DeleteAllSnapshotsAsync(stream1, perspectiveName);

    await Assert.That(await _store.HasAnySnapshotAsync(stream1, perspectiveName)).IsFalse();
    await Assert.That(await _store.HasAnySnapshotAsync(stream2, perspectiveName)).IsTrue();
  }

  #endregion

  #region CancellationToken Tests

  [Test]
  public async Task CreateSnapshotAsync_CanceledToken_ThrowsAsync() {
    using var cts = new CancellationTokenSource();
    await cts.CancelAsync();

    async Task Act() => await _store.CreateSnapshotAsync(
      TrackedGuid.New().Value, "Test", TrackedGuid.New().Value,
      JsonDocument.Parse("""{"v": 1}"""), cts.Token);

    await Assert.That(Act).ThrowsException();
  }

  [Test]
  public async Task GetLatestSnapshotAsync_CanceledToken_ThrowsAsync() {
    using var cts = new CancellationTokenSource();
    await cts.CancelAsync();

    async Task Act() => await _store.GetLatestSnapshotAsync(TrackedGuid.New().Value, "Test", cts.Token);
    await Assert.That(Act).ThrowsException();
  }

  #endregion

  private sealed class TestFixture : PostgresTestBase {
    public string TestConnectionString => ConnectionString;
  }
}
