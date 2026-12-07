// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Archival;

/// <summary>
/// The replica half of the database driver's archive coordinator (#2870): an archive written to several locations as
/// replicas. It repairs and backfills the replicas, reports their progress, pauses and starts their filling, and
/// repoints a location row to any configured location. The Postgres drivers' coordinator implements it beside
/// <see cref="IArchiveObjectCoordinator"/>.
/// </summary>
/// <docs>fundamentals/events/archive-store#archive-replicas</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs</tests>
public interface IArchiveReplicaCoordinator {
  /// <summary>The configured replicas, in configured order, without the primary store; empty for a single location.</summary>
  IReadOnlyList<ArchiveReplica> Replicas { get; }

  /// <summary>
  /// One run of the repair step: copies, within the run's budget of objects and bytes
  /// (<see cref="ArchiveObjectStoreSettings.RepairMaxObjectsPerRun"/>, <see cref="ArchiveObjectStoreSettings.RepairMaxBytesPerRun"/>),
  /// every object a configured location lacks or holds a copy of that failed its check, from a verified copy in another
  /// configured location; continues where the previous run stopped, and marks a backfilling replica in sync once it
  /// holds every object. Paused locations are skipped. With no replicas it does nothing.
  /// Each run first checks every location the database knows for its owner marker (#2899): one whose container lost it
  /// while the database records verified copies there (emptied or replaced, as by a restore) has those copies marked
  /// unverified, a replica goes back to backfilling, and the run refills it.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the run copied and could not copy.</returns>
  /// <docs>fundamentals/events/archive-store#repairing-replicas</docs>
  Task<ArchiveReplicaRepairResult> RepairReplicasAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Each configured location's progress: objects and bytes it holds a verified copy of, and those it still lacks, with
  /// whether it is backfilling or paused. The primary comes first. Empty with no replicas.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The progress of every configured location.</returns>
  /// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
  Task<IReadOnlyList<ArchiveReplicaProgress>> ReplicaProgressAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Pauses or starts the filling of the configured locations <paramref name="which"/> selects (every one when
  /// <see langword="null"/>). The state is kept in the database, so it holds on every instance and across restarts.
  /// </summary>
  /// <param name="paused">Whether to pause (<see langword="true"/>) or start (<see langword="false"/>).</param>
  /// <param name="which">Selects the locations by their configured location; <see langword="null"/> for all.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many locations changed.</returns>
  /// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
  Task<int> SetReplicaBackfillPausedAsync(bool paused, Func<ArchiveLocation, bool>? which = null, CancellationToken cancellationToken = default);

  /// <summary>
  /// Acknowledges that the objects of a location now live at the configured location <paramref name="target"/> (the primary
  /// or a replica): the one location row is updated, or merged into <paramref name="target"/>'s when that exists. No record's
  /// path is rewritten and no object is moved or deleted.
  /// </summary>
  /// <param name="fromLocationId">The location to repoint.</param>
  /// <param name="target">A configured location.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The id of the location the records now name.</returns>
  /// <docs>fundamentals/events/archive-store#repointing-an-environment</docs>
  Task<long> RepointLocationAsync(long fromLocationId, ArchiveLocation target, CancellationToken cancellationToken = default);
}

/// <summary>What one run of the replica repair step did (#2870).</summary>
/// <param name="ObjectsCopied">Objects copied onto a location that lacked them or held a bad copy.</param>
/// <param name="BytesCopied">Their bytes.</param>
/// <param name="ObjectsUnrepairable">Objects no configured location holds a verified copy of, or that a location could
/// not take; left for a later run.</param>
/// <param name="ReplicasInSync">Backfilling replicas this run marked in sync.</param>
/// <docs>fundamentals/events/archive-store#repairing-replicas</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs</tests>
public sealed record ArchiveReplicaRepairResult(int ObjectsCopied, long BytesCopied, int ObjectsUnrepairable, int ReplicasInSync);

/// <summary>One configured location's replica progress (#2870), as metrics and the replica report show it.</summary>
/// <param name="Location">The configured location.</param>
/// <param name="Primary">Whether it is the primary store's.</param>
/// <param name="Required">Whether it is part of the quorum (the primary always is).</param>
/// <param name="Backfilling">Whether it is still being filled: never counted toward the quorum, never read from.</param>
/// <param name="Paused">Whether its filling is paused.</param>
/// <param name="ObjectsDone">Objects it holds a verified copy of.</param>
/// <param name="BytesDone">Their bytes.</param>
/// <param name="ObjectsRemaining">Objects it lacks, or holds a copy of that failed its check.</param>
/// <param name="BytesRemaining">Their bytes.</param>
/// <docs>fundamentals/events/archive-store#backfilling-a-replica-added-later</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.cs</tests>
public sealed record ArchiveReplicaProgress(
  ArchiveLocation Location, bool Primary, bool Required, bool Backfilling, bool Paused,
  long ObjectsDone, long BytesDone, long ObjectsRemaining, long BytesRemaining);
