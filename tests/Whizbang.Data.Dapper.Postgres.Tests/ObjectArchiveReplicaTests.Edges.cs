// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using Fault = Whizbang.Data.Dapper.Postgres.Tests.InMemoryArchiveObjectStore.Fault;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The replica edge cases (#2870): a backfilling replica that cannot be prepared or holds a bad object, a repair source
/// that fails, a stream busy under its lock, a walk in windows, an empty archive, an unknown primary, the deletion queue
/// under each mismatch handling, the position read-back across replicas, and a shutdown during a read or a repair.
/// </summary>
public partial class ObjectArchiveReplicaTests {
  private PostgresObjectArchiveStore _windowed(InMemoryArchiveObjectStore primary, IReadOnlyList<ArchiveReplica> replicas, int scan) =>
    new(_database(), primary, replicas) { RepairScanSize = scan };

  private static InMemoryArchiveObjectStore _withMismatch(string container, ArchiveLocationMismatchHandling handling) =>
    new(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(_start),
      new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2, LocationMismatch = handling }, container);

  [Test]
  public async Task Write_ABackfillingReplicaThatCannotBePrepared_OrHoldsABadObject_DoesNotHoldTheArchiveUpAsync() {
    var primary = _store(PRIMARY);
    var old = await _seedAsync(2);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(old));
    var unprepared = _store(REPLICA);
    unprepared.Faults = static (operation, _) => operation == "prepare" ? Fault.Before : Fault.None;

    var first = await _seedAsync(2);
    _ = await _coordinator(primary, [new(unprepared)]).WriteAsync(ArchiveBatch.WholeStream(first));
    await Assert.That(await _hotCountAsync(first)).IsEqualTo(0L).Because("a backfilling replica that cannot be prepared is left to the repair step");
    await Assert.That(_archiveObjects(unprepared)).IsEmpty();

    // The same events archived again write the same name; a backfilling replica holding other bytes under it is skipped.
    var holder = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(holder)]);
    var name = _archiveObjects(primary).Single(p => p.StartsWith($"{first:D}", StringComparison.Ordinal));
    _ = await coordinator.RestoreAsync(first);
    await Assert.That(primary.Paths).DoesNotContain(name);
    holder.Seed(name, [4, 4]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(first));
    await Assert.That(await _hotCountAsync(first)).IsEqualTo(0L);
    await Assert.That(await _copiesAsync(first, OPTIONAL)).IsEmpty().Because("the bad object is not recorded as a copy");
  }

  [Test]
  public async Task Repair_ASourceThatFails_IsMarked_AndTheNextIsUsed_AndNoGoodSourceLeavesTheObjectAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(replica), new(optional, Required: false)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var name = _archiveObjects(primary).Single();
    primary.Corrupt(name, [5]);

    var repaired = await coordinator.RepairReplicasAsync();

    await Assert.That(_archiveObjects(optional)).Contains(name).Because("the corrupt primary copy was passed over for the replica's");
    await Assert.That(await _copiesAsync(stream, PRIMARY)).Contains($"{name}|false");
    await Assert.That(repaired.ObjectsCopied).IsGreaterThanOrEqualTo(1);

    var other = await _seedAsync(2);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(other));
    var otherName = _archiveObjects(primary).Single(p => p.StartsWith($"{other:D}", StringComparison.Ordinal));
    // One copy missing, the other altered: neither can be the source.
    _ = await primary.DeleteAsync(otherName);
    replica.Corrupt(otherName, [7]);
    var nothing = await coordinator.RepairReplicasAsync();

    await Assert.That(optional.Paths).DoesNotContain(otherName);
    await Assert.That(nothing.ObjectsUnrepairable).IsGreaterThanOrEqualTo(1).Because("every recorded copy failed its check");
  }

  [Test]
  public async Task Repair_AStreamBusyUnderItsLock_IsLeftForALaterRun_AndAReplaceThatDoesNotTakeIsUnavailableAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(optional, Required: false)]);

    await using (var holder = await _openAsync()) {
      await holder.ExecuteAsync("SELECT pg_advisory_lock(hashtext(@key))", new { key = $"wh_event_store:{stream:D}" });
      var busy = await coordinator.RepairReplicasAsync();
      await Assert.That(busy.ObjectsCopied).IsEqualTo(0).Because("a write, restore or delete holds the stream: the copy waits");
      await holder.ExecuteAsync("SELECT pg_advisory_unlock(hashtext(@key))", new { key = $"wh_event_store:{stream:D}" });
    }
    await Assert.That(_archiveObjects(optional)).IsEmpty();

    // A bad copy on the optional replica whose delete is acknowledged and does nothing: the put still finds it there.
    var name = _archiveObjects(primary).Single();
    optional.Seed(name, [8]);
    optional.Faults = (operation, path) => operation == "delete" && path == name ? Fault.NoEffect : Fault.None;
    var unavailable = await coordinator.RepairReplicasAsync();

    await Assert.That(unavailable.ObjectsCopied).IsEqualTo(0);
    await Assert.That(unavailable.ObjectsUnrepairable).IsEqualTo(1);
    optional.Faults = static (_, _) => Fault.None;
    var fixedUp = await _repairUntilQuietAsync(coordinator);
    await Assert.That(fixedUp.ObjectsCopied).IsEqualTo(1);
    await Assert.That(await optional.GetAsync(name)).IsEquivalentTo(await primary.GetAsync(name));
  }

  [Test]
  public async Task Repair_WalksTheManifestInWindows_ResumingWhereTheLastRunStoppedAsync() {
    var primary = _store(PRIMARY);
    for (var i = 0; i < 3; i++) {
      var stream = await _seedAsync(4);
      _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    }
    var replica = _store(REPLICA);
    var coordinator = _windowed(primary, [new(replica)], scan: 2);

    var first = await coordinator.RepairReplicasAsync();
    await Assert.That(first.ObjectsCopied).IsEqualTo(2).Because("a run examines one window of the manifest per location");
    await Assert.That(await _backfillingAsync(REPLICA)).IsTrue();

    var rest = await _repairUntilQuietAsync(coordinator);

    await Assert.That(rest.ObjectsCopied).IsEqualTo(4);
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();
    await Assert.That(_objectRequests(replica, "put")).IsEqualTo(6);
  }

  [Test]
  public async Task AnEmptyArchive_WithReplicas_HasNothingToRepair_AndAnUnknownPrimaryIsReportedAsHoldingNothingAsync() {
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);

    var repaired = await coordinator.RepairReplicasAsync();
    var progress = await coordinator.ReplicaProgressAsync();
    var paused = await coordinator.SetReplicaBackfillPausedAsync(true);

    await Assert.That(repaired).IsEqualTo(new ArchiveReplicaRepairResult(0, 0, 0, 0));
    await Assert.That(progress[0].ObjectsDone).IsEqualTo(0L).Because("the primary is never created by a repair: this database has not written there");
    await Assert.That(progress[1].Backfilling).IsFalse().Because("a replica of an archive that holds nothing is in sync from the start");
    await Assert.That(paused).IsEqualTo(1).Because("only the replica is known; the primary has no row yet");
    await Assert.That(await coordinator.DeleteQueuedObjectsAsync(10)).IsEqualTo(0);
    await Assert.That(primary.Requests).IsEmpty();
  }

  [Test]
  public async Task Drain_WithReplicas_ANeverKnownLocationDrainsNothing_AndAMismatchTheConfigurationAllowsDeletesFromThePrimaryAsync() {
    var never = _coordinator(_store("never-written"), [new(_store("never-replica"))]);
    await Assert.That(await never.DeleteQueuedObjectsAsync(10)).IsEqualTo(0).Because("a database that never knew any configured location deletes nothing");

    var stream = await _seedAsync(2);
    var primary = _withMismatch(PRIMARY, ArchiveLocationMismatchHandling.Warning);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var path = $"{stream:D}/9-9-{new string('b', 64)}.jsonl.br";
    primary.Seed(path, [1]);
    await using (var connection = await _openAsync()) {
      var elsewhere = await connection.ExecuteScalarAsync<long>(
        "SELECT wh_archive_location_id('memory', 'memory://account', 'default', 'elsewhere', true)");
      await connection.ExecuteAsync(
        "INSERT INTO wh_archive_object_deletions (stream_id, location_id, relative_path) VALUES (@stream, @elsewhere, @path)",
        new { stream, elsewhere, path });
    }

    var drained = await coordinator.DeleteQueuedObjectsAsync(10);

    await Assert.That(drained).IsEqualTo(1);
    await Assert.That(primary.Paths).DoesNotContain(path).Because("under Warning a row queued elsewhere is deleted from the primary location");
    await Assert.That(replica.Requests.Any(r => r.StartsWith("delete", StringComparison.Ordinal))).IsFalse();
  }

  [Test]
  public async Task Read_UnderIgnore_ARecordOutsideTheConfiguredLocations_IsReadFromThePrimaryOnly_AndItsFailureThrownAsync() {
    var source = _store("source");
    var stream = await _seedAsync(2);
    _ = await _coordinator(source, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    var primary = _withMismatch(PRIMARY, ArchiveLocationMismatchHandling.Ignore);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);

    await Assert.That(() => _completedAsync(_readCountAsync(coordinator, stream))).Throws<ArchiveObjectStoreException>()
      .Because("the configured primary does not hold it, and a record never redirects a read to another location");
    await Assert.That(_objectRequests(replica, "get")).IsEqualTo(0);
  }

  [Test]
  public async Task PositionReadBack_WithReplicas_ReadsObjectsHomedInAnyConfiguredLocation_FallingBackOnAMissingCopyAsync() {
    var stream = await _seedAsync(3);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await using (var connection = await _openAsync()) {
      await connection.ExecuteAsync("UPDATE wh_archive_manifest SET positions_indexed = false WHERE stream_id = @stream", new { stream });
    }
    _ = await primary.DeleteAsync(_archiveObjects(primary)[0]);

    await Assert.That(await coordinator.CountObjectsToIndexAsync(CancellationToken.None)).IsEqualTo(2L);
    var indexed = await coordinator.IndexArchivedPositionsAsync(10);

    await Assert.That(indexed).IsEqualTo(2).Because("the object missing from the primary is read from the replica");
    await Assert.That(await coordinator.CountObjectsToIndexAsync(CancellationToken.None)).IsEqualTo(0L);
  }

  [Test]
  public async Task AFaultOutsideTheProviderContract_IsNeverTakenForAMissingCopy_AndSurfacesAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(replica), new(optional, Required: false)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    primary.Faults = static (operation, _) => operation == "get" ? Fault.Unexpected : Fault.None;

    await Assert.That(() => _completedAsync(_readCountAsync(coordinator, stream))).Throws<InvalidOperationException>();
    await Assert.That(() => _completedAsync(coordinator.RepairReplicasAsync())).Throws<InvalidOperationException>()
      .Because("the run reads every location's owner marker first (#2899), and a provider bug there surfaces");
    // Past the marker: the provider bug lands on reading an object from its source for the optional replica's copy.
    primary.Faults = static (operation, path) => operation == "get" && path!.Contains('/', StringComparison.Ordinal) ? Fault.Unexpected : Fault.None;
    await Assert.That(() => _completedAsync(coordinator.RepairReplicasAsync())).Throws<InvalidOperationException>()
      .Because("a provider bug reading a repair's source is not a failed copy: it surfaces");
    await Assert.That(_objectRequests(replica, "get")).IsEqualTo(0).Because("a provider bug is not a lost copy: nothing falls back and nothing is marked");
    await Assert.That(await _copiesAsync(stream, PRIMARY)).All(c => c.EndsWith("|true", StringComparison.Ordinal));
  }

  [Test]
  public async Task AShutdownDuringAReadOrARepair_StopsWithoutFallingBack_OrMarkingAnythingAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(replica), new(optional, Required: false)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    using var shutdown = new CancellationTokenSource();
    primary.Faults = (operation, _) => {
      if (operation == "get") {
        shutdown.Cancel();
        return Fault.Before;
      }
      return Fault.None;
    };

    await Assert.That(async () => {
      var read = 0;
      await foreach (var _ in coordinator.ReadAsync(stream, cancellationToken: shutdown.Token)) {
        read++;
      }
      return read;
    }).Throws<ArchiveObjectStoreException>();
    await Assert.That(_objectRequests(replica, "get")).IsEqualTo(0).Because("a read failing under shutdown is not a missing copy");
    await Assert.That(await _copiesAsync(stream, PRIMARY)).All(c => c.EndsWith("|true", StringComparison.Ordinal));

    using var repairShutdown = new CancellationTokenSource();
    primary.Faults = (operation, _) => {
      if (operation == "get") {
        repairShutdown.Cancel();
        return Fault.Before;
      }
      return Fault.None;
    };
    await Assert.That(() => _completedAsync(coordinator.RepairReplicasAsync(repairShutdown.Token))).Throws<ArchiveObjectStoreException>()
      .Because("the run reads every location's owner marker first (#2899), and a marker read failing under shutdown stops it");
    await Assert.That(await _copiesAsync(stream, PRIMARY)).All(c => c.EndsWith("|true", StringComparison.Ordinal));

    // Past the marker: the shutdown lands on reading an object from its source for the optional replica's copy.
    using var downloadShutdown = new CancellationTokenSource();
    primary.Faults = (operation, path) => {
      if (operation == "get" && path!.Contains('/', StringComparison.Ordinal)) {
        downloadShutdown.Cancel();
        return Fault.Before;
      }
      return Fault.None;
    };
    await Assert.That(() => _completedAsync(coordinator.RepairReplicasAsync(downloadShutdown.Token))).Throws<ArchiveObjectStoreException>()
      .Because("a source failing under shutdown is not a failed copy: the run stops");
    await Assert.That(await _copiesAsync(stream, PRIMARY)).All(c => c.EndsWith("|true", StringComparison.Ordinal))
      .Because("the source's copy is not marked failed");

    using var putShutdown = new CancellationTokenSource();
    primary.Faults = static (_, _) => Fault.None;
    optional.Faults = (operation, path) => {
      if (operation == "put" && path!.Contains('/', StringComparison.Ordinal)) {
        putShutdown.Cancel();
        return Fault.Before;
      }
      return Fault.None;
    };
    await Assert.That(() => _completedAsync(coordinator.RepairReplicasAsync(putShutdown.Token))).Throws<ArchiveObjectStoreException>()
      .Because("a target failing under shutdown is not an unavailable location: the run stops");
  }
}
