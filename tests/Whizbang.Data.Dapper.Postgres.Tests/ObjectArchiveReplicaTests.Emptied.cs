// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Dapper;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Data.Postgres;
using Fault = Whizbang.Data.Dapper.Postgres.Tests.InMemoryArchiveObjectStore.Fault;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2899: a location whose container was emptied or replaced while the database kept its records, as a disaster-recovery
/// restore that empties the replica leaves it. The container has lost its owner marker while the database records
/// verified copies there, so the coordinator marks those copies unverified (a replica goes back to backfilling), and only
/// then claims the container again: the repair step refills it, and reads use another location meanwhile. A container
/// that still holds its marker, and a new location with nothing recorded, are not emptied.
/// </summary>
/// <docs>operations/deployment/restoring-an-environment-with-an-archive#one-database-per-container</docs>
public partial class ObjectArchiveReplicaTests {
  private const string COPIES_RESET = "whizbang.archive.location.copies_reset";

  // A container emptied outside the platform: every object gone, its owner marker too, while the database keeps its rows.
  private static async Task _emptyAsync(InMemoryArchiveObjectStore store) {
    foreach (var path in store.Paths) {
      _ = await store.DeleteAsync(path);
    }
  }

  private PostgresObjectArchiveStore _logged(InMemoryArchiveObjectStore primary, IReadOnlyList<ArchiveReplica> replicas, WarningLog log,
      ArchiveSweepMetrics? metrics = null) =>
    new(_database(), primary, replicas, log, timeProvider: null, metrics);

  private async Task<string> _archiveDatabaseIdAsync() {
    await using var connection = await _openAsync();
    return await connection.ExecuteScalarAsync<string>("SELECT setting_value FROM wh_settings WHERE setting_key = 'archive_database_id'")
      ?? string.Empty;
  }

  private static string _marker(InMemoryArchiveObjectStore store) =>
    store.Paths.Contains(PostgresObjectArchiveStore.OWNER_MARKER_NAME)
      ? System.Text.Encoding.UTF8.GetString(store.GetAsync(PostgresObjectArchiveStore.OWNER_MARKER_NAME).GetAwaiter().GetResult())
      : string.Empty;

  [Test]
  public async Task AReplicaEmptiedByARestore_GoesBackToBackfilling_IsRefilledWithEveryChecksumVerified_ThenIsInSyncAsync() {
    var stream = await _seedAsync(5);
    var primary = _store(PRIMARY, repairObjects: 1);
    var replica = _store(REPLICA);
    _ = await _coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _emptyAsync(replica);
    var log = new WarningLog();
    using var meters = new MeterRecorder();
    var restarted = _logged(primary, [new(replica)], log, meters.Metrics);

    var first = await restarted.RepairReplicasAsync();

    await Assert.That(await _backfillingAsync(REPLICA)).IsTrue()
      .Because("an emptied replica is not read or counted in sync until it holds every object again");
    await Assert.That(first.ObjectsCopied).IsEqualTo(1).Because("the refill runs within the repair budget, as a new replica's backfill");
    await Assert.That((await _copiesAsync(stream, REPLICA)).Count(c => c.EndsWith("|false", StringComparison.Ordinal))).IsEqualTo(2);
    await Assert.That(log.Emptied).Count().IsEqualTo(1);
    await Assert.That(log.Emptied[0]).Contains(REPLICA).And.Contains("3");
    meters.Collect();
    await Assert.That(meters.Gauge(COPIES_RESET, REPLICA)).IsEqualTo(3L);
    await Assert.That(await _readCountAsync(restarted, stream)).IsEqualTo(5);
    await Assert.That(meters.Fallbacks).IsEqualTo(0L).Because("a backfilling replica is never read, so no read misses on it");

    var rest = await _repairUntilQuietAsync(restarted);

    await Assert.That(rest.ObjectsCopied).IsEqualTo(2);
    await Assert.That(rest.ReplicasInSync).IsEqualTo(1);
    await Assert.That(rest.ObjectsUnrepairable).IsEqualTo(0);
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
    foreach (var path in _archiveObjects(replica)) {
      await Assert.That(await replica.GetAsync(path)).IsEquivalentTo(await primary.GetAsync(path));
    }
    await Assert.That((await _copiesAsync(stream, REPLICA)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue();
    await Assert.That(_marker(replica)).IsEqualTo(await _archiveDatabaseIdAsync()).Because("the container is claimed again once its records are reset");
    await Assert.That(log.Emptied).Count().IsEqualTo(1).Because("a container claimed again is not emptied");
  }

  [Test]
  public async Task APrimaryEmptiedByARestore_IsRefilledFromTheReplica_AndReadsUseTheReplicaMeanwhileAsync() {
    var stream = await _seedAsync(5);
    var primary = _store(PRIMARY, repairObjects: 1);
    var replica = _store(REPLICA);
    _ = await _coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _emptyAsync(primary);
    var log = new WarningLog();
    using var meters = new MeterRecorder();
    var restarted = _logged(primary, [new(replica)], log, meters.Metrics);

    var first = await restarted.RepairReplicasAsync();

    await Assert.That(first.ObjectsCopied).IsEqualTo(1);
    await Assert.That(log.Emptied).Count().IsEqualTo(1);
    await Assert.That(log.Emptied[0]).Contains(PRIMARY).And.Contains("3");
    await Assert.That(await _backfillingAsync(PRIMARY)).IsFalse().Because("the primary is always read and written; only its copies are unverified");
    await Assert.That(await _readCountAsync(restarted, stream)).IsEqualTo(5);
    await Assert.That(meters.Fallbacks).IsEqualTo(0L).Because("reads go first to a location holding a verified copy, the replica, not the emptied primary");

    var rest = await _repairUntilQuietAsync(restarted);

    await Assert.That(rest.ObjectsCopied).IsEqualTo(2);
    await Assert.That(_archiveObjects(primary)).IsEquivalentTo(_archiveObjects(replica));
    await Assert.That((await _copiesAsync(stream, PRIMARY)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue();
    await Assert.That(_marker(primary)).IsEqualTo(await _archiveDatabaseIdAsync());
    await Assert.That(await _readCountAsync(restarted, stream)).IsEqualTo(5);
    await Assert.That(meters.Fallbacks).IsEqualTo(0L);
  }

  [Test]
  public async Task TwoInstancesFindingTheSameEmptiedReplica_ResetItOnce_AndEveryCopyEndsVerifiedAsync() {
    var stream = await _seedAsync(5);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    _ = await _coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _emptyAsync(replica);
    var log = new WarningLog();
    using var meters = new MeterRecorder();
    var first = _logged(primary, [new(replica)], log, meters.Metrics);
    var second = _logged(primary, [new(replica)], log, meters.Metrics);
    // The first instance stops between its reset and its claim; the second runs a whole repair meanwhile.
    var atClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var secondDone = new ManualResetEventSlim();
    var held = 1;
    replica.Faults = (operation, path) => {
      if (operation == "put" && path == PostgresObjectArchiveStore.OWNER_MARKER_NAME && Interlocked.Exchange(ref held, 0) == 1) {
        atClaim.SetResult();
        // A guard against a hang only: the second instance sets it as soon as its repair returns.
        _ = secondDone.Wait(TimeSpan.FromMinutes(2));
      }
      return Fault.None;
    };

    var firstRun = Task.Run(() => first.RepairReplicasAsync());
    // Either the first instance reaches its claim, or its run ends without one: never a wait on a step that cannot come.
    await Assert.That(await Task.WhenAny(atClaim.Task, firstRun) == atClaim.Task).IsTrue()
      .Because("the first instance finds the marker missing and claims the replica again");
    var secondRun = await _repairUntilQuietAsync(second);
    secondDone.Set();
    var firstResult = await firstRun;
    var afterBoth = await _repairUntilQuietAsync(first);

    await Assert.That(secondRun.ObjectsCopied).IsEqualTo(3);
    await Assert.That(secondRun.ReplicasInSync).IsEqualTo(1);
    await Assert.That(firstResult.ObjectsCopied + afterBoth.ObjectsCopied).IsEqualTo(0)
      .Because("the first instance finds the marker the second created, and nothing left to copy");
    await Assert.That(log.Emptied).Count().IsEqualTo(1).Because("the second reset found nothing left verified to reset");
    meters.Collect();
    await Assert.That(meters.Gauge(COPIES_RESET, REPLICA)).IsEqualTo(3L);
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
    await Assert.That((await _copiesAsync(stream, REPLICA)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue();
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();
  }

  [Test]
  public async Task ACrashAfterTheResetBeforeTheMarker_OnlyRepeatsTheReset_AndTheNextRunRefillsTheReplicaAsync() {
    var stream = await _seedAsync(5);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    _ = await _coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(stream));
    await _emptyAsync(replica);
    var crash = true;
    // The process dies on the marker's put, after the reset committed.
    replica.Faults = (operation, path) =>
      crash && operation == "put" && path == PostgresObjectArchiveStore.OWNER_MARKER_NAME ? Fault.Unexpected : Fault.None;
    var log = new WarningLog();

    await Assert.That(() => _completedAsync(_logged(primary, [new(replica)], log).RepairReplicasAsync())).Throws<InvalidOperationException>();
    await Assert.That(await _backfillingAsync(REPLICA)).IsTrue().Because("the reset committed before the marker was put");
    await Assert.That((await _copiesAsync(stream, REPLICA)).All(c => c.EndsWith("|false", StringComparison.Ordinal))).IsTrue();
    await Assert.That(replica.Paths).DoesNotContain(PostgresObjectArchiveStore.OWNER_MARKER_NAME);

    crash = false;
    var recovered = await _repairUntilQuietAsync(_logged(primary, [new(replica)], log));

    await Assert.That(recovered.ObjectsCopied).IsEqualTo(3);
    await Assert.That(recovered.ReplicasInSync).IsEqualTo(1);
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
    await Assert.That((await _copiesAsync(stream, REPLICA)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue();
    await Assert.That(_marker(replica)).IsEqualTo(await _archiveDatabaseIdAsync());
    await Assert.That(log.Emptied).Count().IsEqualTo(1).Because("the repeated reset found nothing verified left to reset");
  }

  [Test]
  public async Task ARequiredReplicaEmptied_IsFoundByTheFirstWrite_WhichArchivesAnyway_AndRepairRefillsItAsync() {
    var before = await _seedAsync(5);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    _ = await _coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(before));
    await _emptyAsync(replica);
    var log = new WarningLog();
    using var meters = new MeterRecorder();
    var restarted = _logged(primary, [new(replica)], log, meters.Metrics);
    var after = await _seedAsync(2);

    var written = await restarted.WriteAsync(ArchiveBatch.WholeStream(after));

    await Assert.That(written.EventsArchived).IsEqualTo(2L).Because("an emptied Required replica is backfilling, so it does not hold a write up");
    await Assert.That(log.Emptied).Count().IsEqualTo(1);
    await Assert.That(await _backfillingAsync(REPLICA)).IsTrue();
    await Assert.That((await _copiesAsync(before, REPLICA)).All(c => c.EndsWith("|false", StringComparison.Ordinal))).IsTrue();
    await Assert.That((await _copiesAsync(after, REPLICA)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue()
      .Because("a backfilling replica still takes each new object it can");

    var repaired = await _repairUntilQuietAsync(restarted);

    await Assert.That(repaired.ObjectsCopied).IsEqualTo(3);
    await Assert.That(repaired.ReplicasInSync).IsEqualTo(1);
    await Assert.That(_archiveObjects(replica)).IsEquivalentTo(_archiveObjects(primary));
    await Assert.That(log.Emptied).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ASingleLocationEmptied_IsReportedByTheNextWrite_AndItsCopiesAreUnverifiedAsync() {
    var before = await _seedAsync(3);
    var single = _store(PRIMARY);
    _ = await _coordinator(single, []).WriteAsync(ArchiveBatch.WholeStream(before));
    await _emptyAsync(single);
    var log = new WarningLog();

    _ = await _logged(single, [], log).WriteAsync(ArchiveBatch.WholeStream(await _seedAsync(1)));

    await Assert.That(log.Emptied).Count().IsEqualTo(1).Because("the objects archived before are gone, and an operator is told so");
    await Assert.That(log.Emptied[0]).Contains("2");
    await Assert.That((await _copiesAsync(before, PRIMARY)).All(c => c.EndsWith("|false", StringComparison.Ordinal))).IsTrue();
    await Assert.That(_marker(single)).IsEqualTo(await _archiveDatabaseIdAsync());
  }

  [Test]
  public async Task AContainerStillHoldingItsMarker_IsNotEmptied_AndANewLocationIsAPlainFirstClaimAsync() {
    var log = new WarningLog();
    var stream = await _seedAsync(5);
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    _ = await _logged(primary, [new(replica)], log).WriteAsync(ArchiveBatch.WholeStream(stream));
    // An object lost while the marker stays: the read that misses it marks the copy, as before (#2870).
    _ = await replica.DeleteAsync(_archiveObjects(replica)[0]);
    var fresh = _store(OPTIONAL);
    using var meters = new MeterRecorder();
    var restarted = _logged(primary, [new(replica), new(fresh, Required: false)], log, meters.Metrics);

    _ = await _repairUntilQuietAsync(restarted);

    await Assert.That(log.Emptied).IsEmpty()
      .Because("a container with its marker is not emptied, and a location the database records nothing in is simply claimed");
    await Assert.That((await _copiesAsync(stream, REPLICA)).All(c => c.EndsWith("|true", StringComparison.Ordinal))).IsTrue();
    await Assert.That(await _backfillingAsync(REPLICA)).IsFalse();
    await Assert.That(_archiveObjects(fresh)).IsEquivalentTo(_archiveObjects(primary)).Because("the new location is backfilled as any replica added later");
    await Assert.That(_marker(fresh)).IsEqualTo(await _archiveDatabaseIdAsync());
    meters.Collect();
    await Assert.That(meters.Gauge(COPIES_RESET, REPLICA) ?? 0L).IsEqualTo(0L);
    await Assert.That(meters.Gauge(COPIES_RESET, OPTIONAL) ?? 0L).IsEqualTo(0L);
  }

  [Test]
  public async Task Write_ARequiredReplicaInSyncThatCannotBePrepared_KeepsTheStreamLiveAsync() {
    var primary = _store(PRIMARY);
    var replica = _store(REPLICA);
    _ = await _coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(await _seedAsync(2)));
    replica.Faults = static (operation, _) => operation == "prepare" ? Fault.Before : Fault.None;
    var stream = await _seedAsync(2);

    await Assert.That(() => _completedAsync(_coordinator(primary, [new(replica)]).WriteAsync(ArchiveBatch.WholeStream(stream))))
      .Throws<ArchiveObjectStoreException>();
    await Assert.That(await _hotCountAsync(stream)).IsEqualTo(2L).Because("a Required replica in sync must take every object");
  }

  // Captures the coordinator's warnings; Emptied holds those reporting an emptied location.
  private sealed class WarningLog : ILogger<PostgresObjectArchiveStore> {
    private readonly ConcurrentQueue<string> _warnings = new();

    public IReadOnlyList<string> Emptied => [.. _warnings.Where(w => w.Contains("has no owner marker", StringComparison.Ordinal))];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        _warnings.Enqueue(formatter(state, exception));
      }
    }
  }
}
