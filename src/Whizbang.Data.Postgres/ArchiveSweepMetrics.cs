// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Metrics of the archive coordinator's orphan sweep (#2367) and of its read-back of objects whose event positions are not
/// recorded yet (#2708). Meter name: <c>Whizbang.Archive.AzureBlob</c>, kept when the
/// coordinator moved into the Postgres driver (#2503) so dashboards and meter subscriptions keep working.
/// </summary>
/// <remarks>
/// <b>SweepsRefused</b> counts every sweep that ran with a deletion delay set and deleted nothing because it could not
/// prove the container is this database's alone, tagged <c>reason</c>: <c>unknown_location</c>, <c>foreign_marker</c>
/// or <c>marker_unclaimable</c> (<see cref="PostgresObjectArchiveStore.SweepRefusal"/>). Every reason exists at zero from
/// construction. <b>PositionIndexObjectsUnreadable</b> counts every archived object the position read-back could not read
/// or check; sustained non-zero means objects storage lost or altered, whose events their origin cannot place.
/// <b>PositionIndexObjectsRemaining</b> reports, after each maintenance cycle of the read-back, the archived objects of
/// the configured location still to read for their events' positions or their carried events (#2727); it reports nothing
/// until the first cycle measured it, and falls to zero once the read-back caught up. <b>LocationCopiesReset</b> counts the
/// copies marked unverified when a location's container is found emptied (#2899).
/// </remarks>
/// <docs>operations/deployment/restoring-an-environment-with-an-archive#one-database-per-container</docs>
/// <tests>tests/Whizbang.Archive.AzureBlob.Integration.Tests/AzureBlobArchiveStoreOwnerMarkerTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveCoordinatorTests.cs:ArchiveSweepMetrics_KeepsItsMeterName_AndIsListedInWhizbangMetersAsync</tests>
public sealed class ArchiveSweepMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.Archive.AzureBlob";
#pragma warning restore CA1707

  /// <summary>Orphan sweeps refused, tagged by <c>reason</c>.</summary>
  public PassiveCounter<long> SweepsRefused { get; }

  /// <summary>
  /// Archived objects the position read-back (<see cref="PostgresObjectArchiveStore.IndexArchivedPositionsAsync"/>) could
  /// not read or check, each left unindexed and read again on a later lap (#2708).
  /// </summary>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_AnUnreadableObject_IsCounted_NotMarkedIndexed_DoesNotHoldBackTheRest_AndIsReadAgainNextLapAsync</tests>
  public PassiveCounter<long> PositionIndexObjectsUnreadable { get; }

  /// <summary>
  /// The archived objects still to read for their events' positions (#2701) or for the received events a cut carried
  /// without a position (#2727), as the last read-back cycle measured them.
  /// </summary>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Step_ReportsTheObjectsLeftToRead_AndNothingBeforeItMeasuredAsync</tests>
  public ObservableGauge<long> PositionIndexObjectsRemaining { get; }

  /// <summary>
  /// Reads that fell back from one location to the next because a copy was missing or failed its check (#2870), tagged
  /// <c>container</c> with the location that failed.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#reading-across-replicas</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Read_AnObjectMissingFromThePrimary_FallsBackToAReplica_CountsIt_AndRepairPutsItBackAsync</tests>
  public PassiveCounter<long> ReplicaReadFallbacks { get; }

  /// <summary>
  /// Object copies marked unverified because their location's container lost its owner marker while the database recorded
  /// them (#2899): emptied or replaced, as by a restore. Tagged <c>container</c> and <c>endpoint</c>; any increase means
  /// a location is being refilled by the repair step.
  /// </summary>
  /// <docs>operations/deployment/restoring-an-environment-with-an-archive#one-database-per-container</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:AReplicaEmptiedByARestore_GoesBackToBackfilling_IsRefilledWithEveryChecksumVerified_ThenIsInSyncAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.Emptied.cs:TwoInstancesFindingTheSameEmptiedReplica_ResetItOnce_AndEveryCopyEndsVerifiedAsync</tests>
  public PassiveCounter<long> LocationCopiesReset { get; }

  /// <summary>Objects each configured location still lacks, as the last repair run measured them (#2870), tagged <c>container</c> and <c>endpoint</c>.</summary>
  /// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Metrics_ReportEachLocationsProgress_AfterARepairRunAsync</tests>
  public ObservableGauge<long> ReplicaObjectsRemaining { get; }

  /// <summary>Bytes of the objects each configured location still lacks (#2870).</summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Metrics_ReportEachLocationsProgress_AfterARepairRunAsync</tests>
  public ObservableGauge<long> ReplicaBytesRemaining { get; }

  /// <summary>Objects each configured location holds a verified copy of (#2870).</summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Metrics_ReportEachLocationsProgress_AfterARepairRunAsync</tests>
  public ObservableGauge<long> ReplicaObjectsDone { get; }

  /// <summary>Bytes of the objects each configured location holds a verified copy of (#2870).</summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs:Metrics_ReportEachLocationsProgress_AfterARepairRunAsync</tests>
  public ObservableGauge<long> ReplicaBytesDone { get; }

  // -1 until a cycle measured it; read and written whole.
  private long _objectsRemaining = -1;

  // The last repair run's progress, swapped whole; empty until one measured it.
  private IReadOnlyList<Whizbang.Core.Archival.ArchiveReplicaProgress> _replicaProgress = [];

  /// <summary>Creates the metrics on the host's meter factory.</summary>
  /// <param name="whizbangMetrics">The host's metrics root.</param>
  public ArchiveSweepMetrics(WhizbangMetrics whizbangMetrics) {
    ArgumentNullException.ThrowIfNull(whizbangMetrics);
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);
    SweepsRefused = meter.CreatePassiveCounter<long>(
      "whizbang.archive.orphan_sweep.refused",
      description: "Orphan sweeps that deleted nothing because the container could not be proven this database's, tagged by reason");
    SweepsRefused.Touch("reason", _reasons);
    PositionIndexObjectsUnreadable = meter.CreatePassiveCounter<long>(
      "whizbang.archive.position_index.unreadable",
      description: "Archived objects the event-position read-back could not read or check, left for a later lap");
    PositionIndexObjectsRemaining = meter.CreateObservableGauge(
      "whizbang.archive.position_index.remaining", _remaining, unit: "{object}",
      description: "Archived objects still to read for their events' positions or the received events a cut carried without one");
    ReplicaReadFallbacks = meter.CreatePassiveCounter<long>(
      "whizbang.archive.replica.read_fallbacks",
      description: "Archive reads that fell back to the next location because a copy was missing or failed its check, tagged by the container that failed");
    LocationCopiesReset = meter.CreatePassiveCounter<long>(
      "whizbang.archive.location.copies_reset", unit: "{copy}",
      description: "Archive object copies marked unverified because their location's container lost its owner marker (emptied or replaced, as by a restore), tagged by the location");
    ReplicaObjectsRemaining = meter.CreateObservableGauge(
      "whizbang.archive.replica.objects_remaining", () => _replica(p => p.ObjectsRemaining), unit: "{object}",
      description: "Archived objects a configured archive location still lacks, as the last repair run measured them");
    ReplicaBytesRemaining = meter.CreateObservableGauge(
      "whizbang.archive.replica.bytes_remaining", () => _replica(p => p.BytesRemaining), unit: "By",
      description: "Bytes of the archived objects a configured archive location still lacks");
    ReplicaObjectsDone = meter.CreateObservableGauge(
      "whizbang.archive.replica.objects_done", () => _replica(p => p.ObjectsDone), unit: "{object}",
      description: "Archived objects a configured archive location holds a verified copy of");
    ReplicaBytesDone = meter.CreateObservableGauge(
      "whizbang.archive.replica.bytes_done", () => _replica(p => p.BytesDone), unit: "By",
      description: "Bytes of the archived objects a configured archive location holds a verified copy of");
  }

  /// <summary>Records each configured location's progress, reported on the replica gauges (#2870).</summary>
  /// <param name="progress">The progress the last repair run measured.</param>
  internal void RecordReplicaProgress(IReadOnlyList<Whizbang.Core.Archival.ArchiveReplicaProgress> progress) =>
    Volatile.Write(ref _replicaProgress, progress);

  private IEnumerable<Measurement<long>> _replica(Func<Whizbang.Core.Archival.ArchiveReplicaProgress, long> value) {
    foreach (var place in Volatile.Read(ref _replicaProgress)) {
      yield return new Measurement<long>(value(place),
        new KeyValuePair<string, object?>("container", place.Location.Container),
        new KeyValuePair<string, object?>("endpoint", place.Location.Endpoint));
    }
  }

  /// <summary>Records what the read-back's last cycle left to read, reported on <see cref="PositionIndexObjectsRemaining"/>.</summary>
  /// <param name="objects">The objects still to read.</param>
  internal void RecordObjectsRemaining(long objects) => Interlocked.Exchange(ref _objectsRemaining, objects);

  private IEnumerable<Measurement<long>> _remaining() {
    var objects = Interlocked.Read(ref _objectsRemaining);
    if (objects >= 0) {
      yield return new Measurement<long>(objects);
    }
  }

  private static readonly string[] _reasons = [
    PostgresObjectArchiveStore.SweepRefusal.UNKNOWN_LOCATION,
    PostgresObjectArchiveStore.SweepRefusal.FOREIGN_MARKER,
    PostgresObjectArchiveStore.SweepRefusal.MARKER_UNCLAIMABLE,
  ];
}
