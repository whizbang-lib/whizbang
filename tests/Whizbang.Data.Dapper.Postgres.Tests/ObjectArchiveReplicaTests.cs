// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Fault = Whizbang.Data.Dapper.Postgres.Tests.InMemoryArchiveObjectStore.Fault;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// An archive written to several locations as replicas (#2870), against in-memory object stores and a real database:
/// the quorum (every Required replica in sync holds a verified copy before the live rows go; a Required replica down
/// keeps the stream live; an optional one never holds an archive up), reads and restores that fall back from a missing or
/// corrupt primary copy, the repair step that catches optional replicas up and re-copies bad copies, a replica added after
/// archiving ran (backfilled, rate-limited, resumable, not read from or counted until in sync), deletes and purges across
/// every replica, the per-replica orphan sweep, and pausing and starting a backfill.
/// </summary>
/// <docs>fundamentals/events/archive-store#archive-replicas</docs>
public partial class ObjectArchiveReplicaTests : PostgresTestBase {
  private const string PRIMARY = "primary";
  private const string REPLICA = "replica";
  private const string OPTIONAL = "optional";

  // ── Arrange ────────────────────────────────────────────────────────────────────────────────────────

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  private static readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private static InMemoryArchiveObjectStore _store(string container, int maxEventsPerChunk = 2, TimeSpan? deleteAfter = null,
      int repairObjects = ArchiveObjectStoreSettings.DEFAULT_REPAIR_MAX_OBJECTS_PER_RUN,
      long repairBytes = ArchiveObjectStoreSettings.DEFAULT_REPAIR_MAX_BYTES_PER_RUN, TimeProvider? clock = null) =>
    new(clock ?? new FakeTimeProvider(_start), new ArchiveObjectStoreSettings {
      MaxEventsPerChunk = maxEventsPerChunk,
      DeleteAfter = deleteAfter,
      RepairMaxObjectsPerRun = repairObjects,
      RepairMaxBytesPerRun = repairBytes,
    }, container);

  private PostgresObjectArchiveStore _coordinator(InMemoryArchiveObjectStore primary, IReadOnlyList<ArchiveReplica> replicas,
      TimeProvider? clock = null, ArchiveSweepMetrics? metrics = null) =>
    new(_database(), primary, replicas, logger: null, clock, metrics);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private async Task<Guid> _seedAsync(int count) {
    await using var connection = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    for (var i = 0; i < count; i++) {
      var id = (Guid)TrackedGuid.New();
      var request = $$"""
        {
          "instance_id": "{{(Guid)TrackedGuid.New()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "Whizbang.Tests.LedgerEntry", "EnvelopeType": null,
            "Envelope": {"Payload": {"OrderId": {{i}}}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": {"z": 1}, "Scope": {"t": "tenant-1"}, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """;
      await connection.ExecuteAsync("SELECT commit_handler_result(@Req::jsonb)", new { Req = request });
    }
    await connection.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    return stream;
  }

  private async Task<long> _hotCountAsync(Guid stream) {
    await using var connection = await _openAsync();
    return await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_store WHERE stream_id = @stream", new { stream });
  }

  private static async Task<int> _readCountAsync(PostgresObjectArchiveStore store, Guid stream) {
    var read = 0;
    await foreach (var _ in store.ReadAsync(stream)) {
      read++;
    }
    return read;
  }

  private async Task<long> _locationIdAsync(string container) {
    await using var connection = await _openAsync();
    return await connection.ExecuteScalarAsync<long>(
      "SELECT location_id FROM wh_archive_locations WHERE container = @container", new { container });
  }

  private async Task<List<string>> _copiesAsync(Guid stream, string container) {
    await using var connection = await _openAsync();
    return [.. await connection.QueryAsync<string>(
      "SELECT concat_ws('|', c.relative_path, (c.verified_at IS NOT NULL)::text) FROM wh_archive_object_copies c " +
      "JOIN wh_archive_locations l USING (location_id) WHERE c.stream_id = @stream AND l.container = @container ORDER BY c.relative_path",
      new { stream, container })];
  }

  private async Task<bool> _backfillingAsync(string container) {
    await using var connection = await _openAsync();
    return await connection.ExecuteScalarAsync<bool>("SELECT backfilling FROM wh_archive_locations WHERE container = @container", new { container });
  }

  private static IReadOnlyList<string> _archiveObjects(InMemoryArchiveObjectStore store) =>
    [.. store.Paths.Where(p => p != PostgresObjectArchiveStore.OWNER_MARKER_NAME)];

  private static int _objectRequests(InMemoryArchiveObjectStore store, string operation) =>
    store.Requests.Count(r => r.StartsWith(operation + " ", StringComparison.Ordinal) && !r.EndsWith(PostgresObjectArchiveStore.OWNER_MARKER_NAME, StringComparison.Ordinal));

  private static async Task _completedAsync<T>(Task<T> call) => _ = await call;

  private static async Task<ArchiveReplicaRepairResult> _repairUntilQuietAsync(PostgresObjectArchiveStore coordinator) {
    var copied = 0;
    var bytes = 0L;
    var inSync = 0;
    var unrepairable = 0;
    // Each run copies within its budget and continues where the last stopped; a lap ends when a run finds nothing.
    for (var run = 0; run < 100; run++) {
      var result = await coordinator.RepairReplicasAsync();
      copied += result.ObjectsCopied;
      bytes += result.BytesCopied;
      inSync += result.ReplicasInSync;
      unrepairable += result.ObjectsUnrepairable;
      if (result.ObjectsCopied == 0 && result.ReplicasInSync == 0 && run > 0) {
        break;
      }
    }
    return new ArchiveReplicaRepairResult(copied, bytes, unrepairable, inSync);
  }

  // ── The quorum ─────────────────────────────────────────────────────────────────────────────────────

  [Test]
  public async Task Write_PutsEveryObjectOnThePrimaryAndEveryRequiredReplica_RecordsEachCopy_AndLeavesOptionalOnesToRepairAsync() {
    var stream = await _seedAsync(5);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(replica), new(optional, Required: false)]);

    var written = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));

    await Assert.That(written.EventsArchived).IsEqualTo(5L);
    await Assert.That(_archiveObjects(primary)).Count().IsEqualTo(3);
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
    await Assert.That(_archiveObjects(optional)).IsEmpty().Because("an optional replica never holds an archive up: the repair step fills it");
    await Assert.That(await _copiesAsync(stream, REPLICA)).Count().IsEqualTo(3);
    await Assert.That((await _copiesAsync(stream, REPLICA)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue();
    await Assert.That(replica.Paths).Contains(PostgresObjectArchiveStore.OWNER_MARKER_NAME).Because("each replica is claimed for this database");
    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(0L);
    await Assert.That(await _readCountAsync(coordinator, stream)).IsEqualTo(5);
    await Assert.That(_objectRequests(replica, "get")).IsEqualTo(0).Because("reads try the primary first");
    await Assert.That(coordinator.Replicas).Count().IsEqualTo(2);

    var repaired = await _repairUntilQuietAsync(coordinator);
    await Assert.That(repaired.ObjectsCopied).IsEqualTo(3);
    await Assert.That(_archiveObjects(optional)).IsEquivalentTo(_archiveObjects(primary));
    await Assert.That(await _copiesAsync(stream, OPTIONAL)).Count().IsEqualTo(3);
  }

  [Test]
  public async Task Write_ARequiredReplicaDown_KeepsTheStreamLive_AndARetryArchivesItEverywhereAsync() {
    var stream = await _seedAsync(3);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var down = true;
    replica.Faults = (operation, path) => down && operation == "put" && path!.Contains('/', StringComparison.Ordinal) ? Fault.Before : Fault.None;
    var coordinator = _coordinator(primary, [new(replica)]);

    await Assert.That(() => _completedAsync(coordinator.WriteAsync(ArchiveBatch.WholeStream(stream)))).Throws<ArchiveObjectStoreException>();
    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(3L).Because("the live rows go only once every Required replica holds the objects");
    await using (var connection = await _openAsync()) {
      await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archive_manifest WHERE stream_id = @stream", new { stream }))
        .IsEqualTo(0L);
    }

    down = false;
    var retried = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));

    await Assert.That(retried.EventsArchived).IsEqualTo(3L);
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
  }

  [Test]
  public async Task Write_AnOptionalReplicaDown_ArchivesAnyway_AndRepairCatchesItUpOnceItIsBack_VerifyingTheChecksumAsync() {
    var stream = await _seedAsync(3);
    var primary = _store(PRIMARY);
    var optional = _store(OPTIONAL);
    var down = true;
    optional.Faults = (operation, _) => down ? Fault.Before : Fault.None;
    var coordinator = _coordinator(primary, [new(optional, Required: false)]);

    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var whileDown = await coordinator.RepairReplicasAsync();

    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(0L);
    await Assert.That(whileDown.ObjectsCopied).IsEqualTo(0);
    await Assert.That(whileDown.ObjectsUnrepairable).IsGreaterThanOrEqualTo(1);

    down = false;
    var repaired = await _repairUntilQuietAsync(coordinator);

    await Assert.That(repaired.ObjectsCopied).IsEqualTo(2);
    await Assert.That(_archiveObjects(optional)).IsEquivalentTo(_archiveObjects(primary));
    foreach (var path in _archiveObjects(optional)) {
      await Assert.That(await optional.GetAsync(path)).IsEquivalentTo(await primary.GetAsync(path));
    }
  }

  [Test]
  public async Task Write_ACorruptObjectAlreadyOnARequiredReplica_RefusesTheArchive_TheStreamStaysLiveAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var name = _archiveObjects(replica)[0];
    _ = await coordinator.RestoreAsync(stream);
    replica.Seed(name, [1, 2, 3]);

    await Assert.That(() => _completedAsync(coordinator.WriteAsync(ArchiveBatch.WholeStream(stream)))).Throws<ArchiveObjectCorruptedException>();
    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(2L);
  }

  // ── Reads and restores across replicas ─────────────────────────────────────────────────────────────

  [Test]
  public async Task Read_AnObjectMissingFromThePrimary_FallsBackToAReplica_CountsIt_AndRepairPutsItBackAsync() {
    var stream = await _seedAsync(3);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    using var meters = new MeterRecorder();
    var coordinator = _coordinator(primary, [new(replica)], metrics: meters.Metrics);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var lost = _archiveObjects(primary)[0];
    _ = await primary.DeleteAsync(lost);

    await Assert.That(await _readCountAsync(coordinator, stream)).IsEqualTo(3);
    await Assert.That(meters.Fallbacks).IsEqualTo(1L);
    await Assert.That(await _copiesAsync(stream, PRIMARY)).Contains($"{lost}|false")
      .Because("a copy that failed is marked, so the repair step puts it back");
    await Assert.That(await _readCountAsync(coordinator, stream)).IsEqualTo(3);
    await Assert.That(meters.Fallbacks).IsEqualTo(1L).Because("a copy that failed its check is tried last, so the next read starts at the replica");

    var repaired = await _repairUntilQuietAsync(coordinator);

    await Assert.That(repaired.ObjectsCopied).IsEqualTo(1);
    await Assert.That(primary.Paths).Contains(lost);
    await Assert.That(await _copiesAsync(stream, PRIMARY)).Contains($"{lost}|true");
  }

  [Test]
  public async Task Restore_WithACorruptObjectOnThePrimary_RestoresFromAReplica_AndRemovesTheObjectsEverywhereAsync() {
    var stream = await _seedAsync(3);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    primary.Corrupt(_archiveObjects(primary)[0], [9, 9, 9]);

    var restored = await coordinator.RestoreAsync(stream);

    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(3L);
    await Assert.That(_archiveObjects(primary)).IsEmpty();
    await Assert.That(_archiveObjects(replica)).IsEmpty().Because("a restore removes the objects from every location that holds them");
  }

  [Test]
  public async Task Repair_ACorruptCopy_IsReplacedFromAVerifiedOne_AndEveryCopyEndsIdenticalAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var name = _archiveObjects(primary)[0];
    primary.Corrupt(name, [7, 7]);
    await Assert.That(await _readCountAsync(coordinator, stream)).IsEqualTo(2);

    var repaired = await _repairUntilQuietAsync(coordinator);

    await Assert.That(repaired.ObjectsCopied).IsEqualTo(1);
    await Assert.That(await primary.GetAsync(name)).IsEquivalentTo(await replica.GetAsync(name));
    await Assert.That(primary.Requests).Contains($"delete {name}").Because("a copy that fails its check is the one object ever replaced");
  }

  [Test]
  public async Task Read_WithEveryCopyBad_ThrowsTheCorruption_AsASingleLocationDoesAsync() {
    var stream = await _seedAsync(2);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var coordinator = _coordinator(primary, [new(replica)]);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var name = _archiveObjects(primary)[0];
    primary.Corrupt(name, [1]);
    replica.Corrupt(name, [2]);

    await Assert.That(() => _completedAsync(_readCountAsync(coordinator, stream))).Throws<ArchiveObjectCorruptedException>();
    var nothing = await coordinator.RepairReplicasAsync();
    await Assert.That(nothing.ObjectsUnrepairable).IsGreaterThanOrEqualTo(1).Because("no location holds a verified copy to repair from");
  }

  // ── A replica added after archiving ran ────────────────────────────────────────────────────────────

  [Test]
  public async Task ReplicaAddedLater_IsBackfilledWithEveryEarlierObject_NotReadOrCountedUntilInSync_ThenIsAsync() {
    var primary = _store(PRIMARY);
    var streams = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var stream = await _seedAsync(3);
      _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
      streams.Add(stream);
    }
    var earlier = _archiveObjects(primary);
    await Assert.That(earlier).Count().IsEqualTo(6);

    var replica = _store(REPLICA);
    var added = _coordinator(primary, [new(replica)]);

    var progress = await added.ReplicaProgressAsync();
    var replicaProgress = progress.Single(p => p.Location.Container == REPLICA);
    await Assert.That(replicaProgress.Backfilling).IsTrue();
    await Assert.That(replicaProgress.ObjectsRemaining).IsEqualTo(6L);
    await Assert.That(replicaProgress.ObjectsDone).IsEqualTo(0L);
    await Assert.That(progress[0].Primary).IsTrue().Because("the primary comes first");
    await Assert.That(progress[0].ObjectsDone).IsEqualTo(6L);

    // A new stream counts the backfilling replica as soon as it is reachable: its object is put and recorded there.
    var fresh = await _seedAsync(1);
    _ = await added.WriteAsync(ArchiveBatch.WholeStream(fresh));
    var freshObject = _archiveObjects(replica).Single();
    await Assert.That(await _copiesAsync(fresh, REPLICA)).IsEquivalentTo([$"{freshObject}|true"]);

    // Reads never fall back to it while it fills, even for an object it holds a verified copy of.
    var freshBytes = await primary.GetAsync(freshObject);
    _ = await primary.DeleteAsync(freshObject);
    await Assert.That(() => _completedAsync(_readCountAsync(added, fresh))).Throws<ArchiveObjectStoreException>();
    primary.Seed(freshObject, freshBytes);
    var lost = earlier[0];
    var lostStream = Guid.Parse(lost[..36]);

    var repaired = await _repairUntilQuietAsync(added);

    await Assert.That(repaired.ObjectsCopied).IsEqualTo(6);
    await Assert.That(repaired.ReplicasInSync).IsEqualTo(1);
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
    var done = (await added.ReplicaProgressAsync()).Single(p => p.Location.Container == REPLICA);
    await Assert.That(done.ObjectsRemaining).IsEqualTo(0L);
    await Assert.That(done.ObjectsDone).IsEqualTo(7L);
    await Assert.That(done.BytesRemaining).IsEqualTo(0L);
    await Assert.That(done.BytesDone).IsGreaterThan(0L);

    // In sync, it is read from when the primary loses an object.
    _ = await primary.DeleteAsync(lost);
    await Assert.That(await _readCountAsync(added, lostStream)).IsEqualTo(3);
  }

  [Test]
  public async Task Backfill_IsRateLimited_AndResumesAfterARestart_WithNoObjectCopiedTwiceAsync() {
    var primary = _store(PRIMARY);
    for (var i = 0; i < 2; i++) {
      var stream = await _seedAsync(4);
      _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    }
    var replica = _store(REPLICA);
    var limited = _store(PRIMARY, repairObjects: 3);
    // The objects live in the primary store; the budget comes from the settings of the store the coordinator writes through.
    foreach (var path in primary.Paths) {
      limited.Seed(path, await primary.GetAsync(path));
    }

    var first = await _coordinator(limited, [new(replica)]).RepairReplicasAsync();
    await Assert.That(first.ObjectsCopied).IsEqualTo(3).Because("a run copies at most its budget of objects");

    // A restart: a new coordinator, no memory of where the last one stopped.
    var restarted = _coordinator(limited, [new(replica)]);
    var rest = await _repairUntilQuietAsync(restarted);

    await Assert.That(rest.ObjectsCopied).IsEqualTo(1);
    await Assert.That(_objectRequests(replica, "put")).IsEqualTo(4).Because("each copy is recorded as it lands, so none is repeated");
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();

    var byBytes = _store(OPTIONAL);
    var oneByteBudget = _store(PRIMARY, repairBytes: 1);
    foreach (var path in primary.Paths) {
      oneByteBudget.Seed(path, await primary.GetAsync(path));
    }
    var single = await _coordinator(oneByteBudget, [new(replica), new(byBytes, Required: false)]).RepairReplicasAsync();
    await Assert.That(single.ObjectsCopied).IsEqualTo(1).Because("a run always copies one object, and stops once its byte budget is spent");
  }

  [Test]
  public async Task Write_ABackfillingRequiredReplicaThatIsDown_DoesNotHoldTheArchiveUp_AndIsFilledLaterAsync() {
    var primary = _store(PRIMARY);
    var old = await _seedAsync(2);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(old));
    var replica = _store(REPLICA);
    var down = true;
    replica.Faults = (operation, path) => down && operation == "put" ? Fault.Before : Fault.None;
    var coordinator = _coordinator(primary, [new(replica)]);

    var stream = await _seedAsync(2);
    var written = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));

    await Assert.That(written.EventsArchived).IsEqualTo(2L).Because("a backfilling replica is never counted toward the quorum");
    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(0L);
    down = false;
    var repaired = await _repairUntilQuietAsync(coordinator);
    await Assert.That(repaired.ObjectsCopied).IsEqualTo(2);
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();
  }

  [Test]
  public async Task Pause_SkipsTheNamedReplica_AndStartResumesItAsync() {
    var primary = _store(PRIMARY);
    var stream = await _seedAsync(2);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(optional, Required: false)]);

    await Assert.That(await coordinator.SetReplicaBackfillPausedAsync(true, location => location.Container == OPTIONAL)).IsEqualTo(1);
    var paused = await _repairUntilQuietAsync(coordinator);
    var progress = await coordinator.ReplicaProgressAsync();

    await Assert.That(paused.ObjectsCopied).IsEqualTo(0);
    await Assert.That(_archiveObjects(optional)).IsEmpty();
    await Assert.That(progress.Single(p => p.Location.Container == OPTIONAL).Paused).IsTrue();
    await Assert.That(progress.Single(p => p.Location.Container == OPTIONAL).Required).IsFalse();
    await Assert.That(progress.Single(p => p.Location.Container == OPTIONAL).ObjectsRemaining).IsEqualTo(1L);

    await Assert.That(await coordinator.SetReplicaBackfillPausedAsync(false)).IsEqualTo(1).Because("only the paused location changes");
    await Assert.That(await coordinator.SetReplicaBackfillPausedAsync(false)).IsEqualTo(0);
    var started = await _repairUntilQuietAsync(coordinator);

    await Assert.That(started.ObjectsCopied).IsEqualTo(1);
    await Assert.That(_archiveObjects(optional)).IsEquivalentTo(_archiveObjects(primary));
  }

  // ── Deletes, purges and the orphan sweep across replicas ───────────────────────────────────────────

  [Test]
  public async Task DeleteAndPurge_RemoveTheObjectsFromEveryReplica_AndNothingOutsideAConfiguredLocationAsync() {
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(replica), new(optional, Required: false)]);
    var deleted = await _seedAsync(2);
    var purged = await _seedAsync(2);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(deleted));
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(purged));
    _ = await _repairUntilQuietAsync(coordinator);
    await Assert.That(_archiveObjects(optional)).Count().IsEqualTo(2);

    _ = await coordinator.DeleteAsync(deleted);
    await Assert.That(_archiveObjects(primary).Any(p => p.StartsWith($"{deleted:D}", StringComparison.Ordinal))).IsFalse();
    await Assert.That(_archiveObjects(replica).Any(p => p.StartsWith($"{deleted:D}", StringComparison.Ordinal))).IsFalse();
    await Assert.That(_archiveObjects(optional).Any(p => p.StartsWith($"{deleted:D}", StringComparison.Ordinal))).IsFalse();

    // A queued deletion in a location no longer configured stays queued, untouched.
    var unconfigured = _store("unconfigured");
    await using (var connection = await _openAsync()) {
      await connection.ExecuteAsync("DELETE FROM wh_stream_lifecycle WHERE stream_id = @purged", new { purged });
      var elsewhere = await connection.ExecuteScalarAsync<long>(
        "SELECT wh_archive_location_id('memory', 'memory://account', 'default', 'unconfigured', true)");
      await connection.ExecuteAsync(
        "INSERT INTO wh_archive_object_deletions (stream_id, location_id, relative_path) VALUES (@purged, @elsewhere, @path)",
        new { purged, elsewhere, path = $"{purged:D}/1-2-x.jsonl.br" });
    }
    var drained = await coordinator.DeleteQueuedObjectsAsync(100);

    await Assert.That(drained).IsEqualTo(3);
    await Assert.That(_archiveObjects(primary)).IsEmpty();
    await Assert.That(_archiveObjects(replica)).IsEmpty();
    await Assert.That(_archiveObjects(optional)).IsEmpty();
    await Assert.That(unconfigured.Requests).IsEmpty();
    await using var after = await _openAsync();
    await Assert.That(await after.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archive_object_deletions")).IsEqualTo(1L);
  }

  [Test]
  public async Task Sweep_RunsForEveryConfiguredLocation_ClaimingEachAsync() {
    var clock = new FakeTimeProvider(_start);
    var delay = TimeSpan.FromDays(7);
    var primary = _store(PRIMARY, deleteAfter: delay, clock: clock);
    var replica = _store(REPLICA, clock: clock);
    var coordinator = _coordinator(primary, [new(replica)], clock);
    var stream = await _seedAsync(2);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var orphan = $"{(Guid)TrackedGuid.New():D}/1-1-{new string('a', 64)}.jsonl.br";
    replica.Seed(orphan, [1], _start);
    primary.Seed(orphan, [1], _start);
    clock.Advance(delay + TimeSpan.FromDays(1));

    var swept = await coordinator.SweepOrphanedObjectsAsync();

    await Assert.That(swept).IsEqualTo(2);
    await Assert.That(replica.Paths).DoesNotContain(orphan);
    await Assert.That(primary.Paths).DoesNotContain(orphan);
    await Assert.That(_archiveObjects(replica)).Count().IsEqualTo(1).Because("an object a manifest row names is never an orphan");
  }

  // ── The mismatch check, the repoint and the registration ───────────────────────────────────────────

  [Test]
  public async Task AStreamRecordedOnlyOutsideTheConfiguredLocations_IsStillRefused_AndARepointToAReplicaMakesItReadableAsync() {
    var source = _store("source");
    var stream = await _seedAsync(2);
    _ = await _coordinator(source, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    foreach (var path in source.Paths) {
      replica.Seed(path, await source.GetAsync(path));
    }
    var coordinator = _coordinator(primary, [new(replica)]);

    await Assert.That(() => _completedAsync(_readCountAsync(coordinator, stream))).Throws<ArchiveLocationMismatchException>();

    var to = await coordinator.RepointLocationAsync(await _locationIdAsync("source"), replica.Location);

    await Assert.That(to).IsEqualTo(await _locationIdAsync(REPLICA));
    await Assert.That(await _readCountAsync(coordinator, stream)).IsEqualTo(2);
    await Assert.That(() => _completedAsync(coordinator.RepointLocationAsync(to, _store("not-configured").Location)))
      .Throws<ArgumentException>().Because("a location row is only repointed to a configured location");
  }

  [Test]
  public async Task Coordinator_RefusesReplicasThatAreNotAnotherPlace_AndASingleLocationHasNoReplicaWorkAsync() {
    await Assert.That(() => _coordinator(_store(PRIMARY), [new(_store(PRIMARY))])).Throws<ArgumentException>();
    await Assert.That(() => _coordinator(_store(PRIMARY), null!)).Throws<ArgumentNullException>();

    var single = _store(PRIMARY);
    var coordinator = _coordinator(single, []);
    var stream = await _seedAsync(2);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var before = single.Requests.Count;

    await Assert.That(await coordinator.RepairReplicasAsync()).IsEqualTo(new ArchiveReplicaRepairResult(0, 0, 0, 0));
    await Assert.That(await coordinator.ReplicaProgressAsync()).IsEmpty();
    await Assert.That(await coordinator.SetReplicaBackfillPausedAsync(true)).IsEqualTo(0);
    await Assert.That(single.Requests.Count).IsEqualTo(before).Because("a single location does exactly what it did before");
    await Assert.That(coordinator.Replicas).IsEmpty();
  }

  [Test]
  public async Task Registration_TheDriverHandsTheSelectionsReplicasToTheCoordinator_AndRegistersTheRepairStepAsync() {
    var replica = new ArchiveReplica(_store(REPLICA), Required: false);
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton(_database());
    services.TryAddWhizbangArchiveObjectStore(_ => new ArchiveObjectStoreSelection(_store(PRIMARY), "code") { Replicas = [replica] });
    services.AddWhizbangArchiveReplicas();
    services.AddWhizbangArchiveReplicas();
    services.AddSingleton<IArchiveStore>(PostgresArchiveStores.Create);
    await using var provider = services.BuildServiceProvider();

    var coordinator = (IArchiveReplicaCoordinator)provider.GetRequiredService<IArchiveStore>();

    await Assert.That(coordinator.Replicas).IsEquivalentTo([replica]);
    await using (var scope = provider.CreateAsyncScope()) {
      await Assert.That(scope.ServiceProvider.GetServices<Whizbang.Core.Workers.IMaintenanceStep>().OfType<ArchiveReplicaRepairStep>()).Count().IsEqualTo(1);
    }
    await Assert.That(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<ArchiveReplicaBackfillReceptorRegistrar>()).Count().IsEqualTo(1);
    await Assert.That(services.Count(d => d.ServiceType == typeof(Whizbang.Core.Workers.IMaintenanceStep)
      && d.ImplementationFactory?.Method.ReturnType == typeof(ArchiveReplicaRepairStep))).IsEqualTo(1)
      .Because("the step is registered once, however many times the drivers register it");
  }

  [Test]
  public async Task Registration_WithoutReplicas_TheStepNeverBuildsTheArchiveStoreAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IArchiveStore>(_ => throw new InvalidOperationException("never built without replicas"));
    services.AddWhizbangArchiveReplicas();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var step = scope.ServiceProvider.GetServices<Whizbang.Core.Workers.IMaintenanceStep>().OfType<ArchiveReplicaRepairStep>().Single();
    await step.RunAsync(provider, CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("archive-replica-repair").Because("resolving the step built nothing, and running it does nothing");
  }

  [Test]
  public async Task Metrics_ReportEachLocationsProgress_AfterARepairRunAsync() {
    var primary = _store(PRIMARY);
    var stream = await _seedAsync(2);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    using var meters = new MeterRecorder();
    var coordinator = _coordinator(primary, [new(_store(REPLICA), Required: false)], metrics: meters.Metrics);

    _ = await _repairUntilQuietAsync(coordinator);
    meters.Collect();

    await Assert.That(meters.Gauge("whizbang.archive.replica.objects_remaining", REPLICA)).IsEqualTo(0L);
    await Assert.That(meters.Gauge("whizbang.archive.replica.objects_done", REPLICA)).IsEqualTo(1L);
    await Assert.That(meters.Gauge("whizbang.archive.replica.bytes_done", REPLICA) ?? 0L).IsGreaterThan(0L);
    await Assert.That(meters.Gauge("whizbang.archive.replica.bytes_remaining", REPLICA)).IsEqualTo(0L);
  }

  // ── The backfill command ───────────────────────────────────────────────────────────────────────────

  [Test]
  public async Task BackfillCommand_PausesAndStartsTheNamedReplica_AndAStartRepairsAtOnceAsync() {
    var primary = _store(PRIMARY);
    var stream = await _seedAsync(2);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    var optional = _store(OPTIONAL);
    var services = new ServiceCollection();
    services.AddSingleton<IArchiveStore>(_coordinator(primary, [new(optional, Required: false)]));
    await using var provider = services.BuildServiceProvider();
    var receptor = new ArchiveReplicaBackfillReceptor(provider, NullLogger<ArchiveReplicaBackfillReceptor>.Instance);

    await receptor.HandleAsync(new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Pause, Container: OPTIONAL));
    var progress = await ((IArchiveReplicaCoordinator)provider.GetRequiredService<IArchiveStore>()).ReplicaProgressAsync();
    await Assert.That(progress.Single(p => p.Location.Container == OPTIONAL).Paused).IsTrue();
    await Assert.That(_archiveObjects(optional)).IsEmpty();

    await receptor.HandleAsync(new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Start, Container: OPTIONAL));

    await Assert.That(_archiveObjects(optional)).IsEquivalentTo(_archiveObjects(primary))
      .Because("a start runs one repair at once rather than waiting for the maintenance cycle");
    await Assert.That(async () => await receptor.HandleAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task BackfillCommand_OnAnInstanceWhoseTurnItIsNot_StartsTheReplica_AndLeavesTheRepairToTheMaintainerAsync() {
    var primary = _store(PRIMARY);
    var stream = await _seedAsync(2);
    _ = await _coordinator(primary, []).WriteAsync(ArchiveBatch.WholeStream(stream));
    var optional = _store(OPTIONAL);
    var coordinator = _coordinator(primary, [new(optional, Required: false)]);
    _ = await coordinator.SetReplicaBackfillPausedAsync(true);
    // A stood-down instance: the maintainer duty's question (MaintainerDuty.IsThisInstancesTurn) answers no.
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Paused, CancellationToken.None);
    var services = new ServiceCollection();
    services.AddSingleton<IArchiveStore>(coordinator);
    services.AddSingleton(permit);
    await using var provider = services.BuildServiceProvider();

    await new ArchiveReplicaBackfillReceptor(provider, NullLogger<ArchiveReplicaBackfillReceptor>.Instance)
      .HandleAsync(new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Start));

    var progress = await coordinator.ReplicaProgressAsync();
    await Assert.That(progress.Single(p => p.Location.Container == OPTIONAL).Paused).IsFalse()
      .Because("the start is recorded for the fleet on any instance");
    await Assert.That(_archiveObjects(optional)).IsEmpty()
      .Because("only the maintainer-duty holder repairs, so two instances never copy onto the same location at once");
  }

  [Test]
  public async Task BackfillCommand_OnAServiceWithoutReplicas_OrWithoutAnArchive_DoesNothingAsync() {
    var single = _store(PRIMARY);
    var services = new ServiceCollection();
    services.AddSingleton<IArchiveStore>(_coordinator(single, []));
    await using var withOne = services.BuildServiceProvider();
    await using var withNone = new ServiceCollection().BuildServiceProvider();

    await new ArchiveReplicaBackfillReceptor(withOne, NullLogger<ArchiveReplicaBackfillReceptor>.Instance)
      .HandleAsync(new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Start));
    await new ArchiveReplicaBackfillReceptor(withNone, NullLogger<ArchiveReplicaBackfillReceptor>.Instance)
      .HandleAsync(new ArchiveReplicaBackfillCommand(ArchiveReplicaBackfillAction.Pause));

    await Assert.That(single.Requests).IsEmpty();
    await Assert.That(() => new ArchiveReplicaBackfillReceptor(null!, NullLogger<ArchiveReplicaBackfillReceptor>.Instance)).Throws<ArgumentNullException>();
    await Assert.That(() => new ArchiveReplicaBackfillReceptor(withNone, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task BackfillRegistrar_RegistersTheReceptorAtTheThreeDefaultStages_AndNothingWithoutARegistryAsync() {
    var registry = new CapturingRegistry();
    var services = new ServiceCollection();
    services.AddSingleton<IReceptorRegistry>(registry);
    await using var provider = services.BuildServiceProvider();
    await using var bare = new ServiceCollection().BuildServiceProvider();
    var nullServices = new ServiceCollection();
    nullServices.AddSingleton<IReceptorRegistry>(NullReceptorRegistry.Instance);
    await using var nullDefault = nullServices.BuildServiceProvider();

    var registrar = new ArchiveReplicaBackfillReceptorRegistrar(provider, NullLogger<ArchiveReplicaBackfillReceptor>.Instance);
    await registrar.StartAsync(CancellationToken.None);
    await registrar.StopAsync(CancellationToken.None);
    await new ArchiveReplicaBackfillReceptorRegistrar(bare, NullLogger<ArchiveReplicaBackfillReceptor>.Instance).StartAsync(CancellationToken.None);
    await new ArchiveReplicaBackfillReceptorRegistrar(nullDefault, NullLogger<ArchiveReplicaBackfillReceptor>.Instance).StartAsync(CancellationToken.None);

    await Assert.That(registry.Stages).IsEquivalentTo([LifecycleStage.LocalImmediateInline, LifecycleStage.PreOutboxInline, LifecycleStage.PostInboxInline]);
  }

  private sealed class CapturingRegistry : IReceptorRegistry {
    public List<LifecycleStage> Stages { get; } = [];
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => Stages.Add(stage);
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => Stages.Add(stage);
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  // The tests in this class run in parallel, each with its own recorder, and every one of them names its locations
  // "primary" and "replica". A recorder that listened by meter name alone also read the meters of the tests running
  // beside it: a test asserting that nothing reset "replica" read another test's reset of 3 copies.
  [Test]
  public async Task MeterRecorder_ReadsOnlyItsOwnMeter_NotOneOfATestRunningBesideItAsync() {
    using var beside = new MeterRecorder();
    using var meters = new MeterRecorder();
    beside.Metrics.LocationCopiesReset.Add(3, new KeyValuePair<string, object?>("container", REPLICA));
    beside.Metrics.ReplicaReadFallbacks.Add(1, new KeyValuePair<string, object?>("container", REPLICA));
    meters.Metrics.LocationCopiesReset.Add(2, new KeyValuePair<string, object?>("container", PRIMARY));

    meters.Collect();
    beside.Collect();

    await Assert.That(meters.Gauge(COPIES_RESET, REPLICA)).IsNull()
      .Because("the reset was recorded on another recorder's meter");
    await Assert.That(meters.Gauge(COPIES_RESET, PRIMARY)).IsEqualTo(2L);
    await Assert.That(meters.Fallbacks).IsEqualTo(0L);
    await Assert.That(beside.Gauge(COPIES_RESET, REPLICA)).IsEqualTo(3L);
    await Assert.That(beside.Gauge(COPIES_RESET, PRIMARY)).IsNull();
    await Assert.That(beside.Fallbacks).IsEqualTo(1L);
  }

  // Records the archive meter's measurements: the fallback counter and the progress gauges, tagged by container.
  private sealed class MeterRecorder : IDisposable {
    private readonly ServiceProvider _services;
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _gauges = new(StringComparer.Ordinal);
    private long _fallbacks;

    public MeterRecorder() {
      _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
      var factory = _services.GetRequiredService<IMeterFactory>();
      Metrics = new ArchiveSweepMetrics(new WhizbangMetrics(factory));
      // A MeterListener sees every meter in the process, and the tests running beside this one create the same meter
      // and tag the same containers: only this recorder's factory's meter is read.
      _listener.InstrumentPublished = (instrument, listener) => {
        if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Meter.Name == ArchiveSweepMetrics.METER_NAME) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
        if (instrument.Name == "whizbang.archive.replica.read_fallbacks") {
          Interlocked.Exchange(ref _fallbacks, value);
          return;
        }
        foreach (var tag in tags) {
          if (tag.Key == "container") {
            _gauges[$"{instrument.Name}|{tag.Value}"] = value;
          }
        }
      });
      _listener.Start();
    }

    public ArchiveSweepMetrics Metrics { get; }

    // An observable counter: its cumulative value, as the last collection read it.
    public long Fallbacks {
      get {
        Collect();
        return Interlocked.Read(ref _fallbacks);
      }
    }

    public void Collect() => _listener.RecordObservableInstruments();

    public long? Gauge(string name, string container) => _gauges.TryGetValue($"{name}|{container}", out var value) ? value : null;

    public void Dispose() {
      _listener.Dispose();
      _services.Dispose();
    }
  }
}
