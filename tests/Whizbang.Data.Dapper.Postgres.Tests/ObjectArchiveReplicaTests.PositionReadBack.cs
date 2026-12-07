// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The origin position read-back (#2701, #2863) across replicas (#2870). An object archived before the archive kept
/// positions is read back from any configured location that holds it, and while one is left, the origin answers an event
/// it finds nowhere "not placed yet" rather than "unknown". Which objects count as left must be the same set the
/// read-back reads: an object the read-back will reach is awaited, and an object a read finds is reached.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
public partial class ObjectArchiveReplicaTests {
  // As if the stream's objects were archived before the archive kept positions (800).
  private async Task _asIfArchivedBeforeTheIndexAsync(Guid stream) {
    await using var connection = await _openAsync();
    await connection.ExecuteAsync("DELETE FROM wh_archived_event_positions WHERE stream_id = @stream", new { stream });
    await connection.ExecuteAsync("UPDATE wh_archive_manifest SET positions_indexed = false WHERE stream_id = @stream", new { stream });
  }

  private async Task<Guid[]> _eventIdsAsync(Guid stream) {
    await using var connection = await _openAsync();
    return [.. await connection.QueryAsync<Guid>(
      "SELECT event_id FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })];
  }

  /// <summary>
  /// The archive moved to a new primary with the old location kept as a replica: the objects archived before the archive
  /// kept positions are homed in the replica. The read-back reads them (their home is a configured location), so until it
  /// has, the origin cannot tell an event in one of them from one it never wrote, and must answer "not placed yet". An
  /// "unknown" answer makes the asker record the event as one the origin cannot place, count it toward its resolution,
  /// hand it to another origin and ask again only after the recheck interval.
  /// </summary>
  [Test]
  public async Task PositionsOf_AnObjectHomedInAReplica_AwaitingItsReadBack_IsNotPlacedYet_NotUnknownAsync() {
    var stream = await _seedAsync(3);
    // The ids are read before the archive moves the events out of the live store.
    var ids = await _eventIdsAsync(stream);
    var old = _store(REPLICA);
    _ = await _coordinator(old, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var coordinator = _coordinator(_store(PRIMARY), [new(old)]);
    // The new primary is in use: a later stream is archived to it (and to the replica).
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(await _seedAsync(2)));
    var origin = new OriginPositionStore(_database());

    var awaiting = await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None);
    var whileReading = await origin.PositionsOfAsync(ids, coordinator, CancellationToken.None);
    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var afterReading = await origin.PositionsOfAsync(ids, coordinator, CancellationToken.None);

    await Assert.That(indexed).IsEqualTo(2).Because("precondition: the read-back reads the objects homed in the replica");
    await Assert.That(afterReading.Select(l => l.State).Distinct()).IsEquivalentTo(["archived"]);
    await Assert.That(awaiting).IsTrue()
      .Because("the read-back had objects left to read, homed in a configured replica rather than the primary");
    await Assert.That(whileReading.Select(l => l.State).Distinct()).IsEquivalentTo(["unstamped"])
      .Because("until the read-back reaches them, an event in one of those objects is not placed yet, not unknown");
    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsFalse();
  }

  /// <summary>
  /// The archive moved to a location that was a replica, and the old home was dropped from the configuration: each object
  /// is still held (a verified copy in the configured primary), so a read finds it. The read-back must reach it too, or
  /// its events' positions are never read back and the origin answers them "unknown" for as long as the archive holds
  /// them, though it wrote them.
  /// </summary>
  [Test]
  public async Task PositionReadBack_AnObjectHeldOnlyAsACopyInTheConfiguredLocation_IsAwaited_AndReadBackAsync() {
    var stream = await _seedAsync(3);
    var ids = await _eventIdsAsync(stream);
    var copyHolder = _store(PRIMARY);
    _ = await _coordinator(_store("old-home"), [new(copyHolder)]).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheIndexAsync(stream);
    var coordinator = _coordinator(copyHolder, []);
    var origin = new OriginPositionStore(_database());

    await Assert.That(await _readCountAsync(coordinator, stream)).IsEqualTo(3)
      .Because("precondition: a read finds every object in the configured location, through its copy");
    var awaiting = await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None);
    var toIndex = await coordinator.CountObjectsToIndexAsync(CancellationToken.None);
    var whileReading = await origin.PositionsOfAsync(ids, coordinator, CancellationToken.None);
    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var afterReading = await origin.PositionsOfAsync(ids, coordinator, CancellationToken.None);

    await Assert.That(awaiting).IsTrue().Because("the objects a read finds are left for the read-back");
    await Assert.That(toIndex).IsEqualTo(2L);
    await Assert.That(whileReading.Select(l => l.State).Distinct()).IsEquivalentTo(["unstamped"]);
    await Assert.That(indexed).IsEqualTo(2).Because("the read-back reaches every object a read finds");
    await Assert.That(afterReading.Select(l => l.State).Distinct()).IsEquivalentTo(["archived"])
      .Because("once read back, the events this origin wrote are placed");
    await Assert.That(await coordinator.HasObjectsAwaitingPositionsAsync(CancellationToken.None)).IsFalse();
    await Assert.That(await coordinator.CountObjectsToIndexAsync(CancellationToken.None)).IsEqualTo(0L);
  }
}
