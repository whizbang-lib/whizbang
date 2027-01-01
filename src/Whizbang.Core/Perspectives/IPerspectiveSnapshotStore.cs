// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Stores and retrieves perspective snapshots for efficient rewind after late-arriving events.
/// Snapshots capture the full model state at a specific event, enabling replay from that point
/// instead of replaying from event zero.
/// </summary>
/// <docs>fundamentals/perspectives/snapshots</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveSnapshotAndRewindTests.cs:GetLatestSnapshotWithCommitSequenceAsync_DefaultImpl_LegacyReturnsNullAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ServiceCollectionExtensions_FullOverloadRegistrationTests.cs:AddWhizbangPostgres_EntriesOverload_ResolvesRealImplementationTypesAsync</tests>
public interface IPerspectiveSnapshotStore {
  /// <summary>True when a real implementation is registered. The framework's null default returns false so
  /// a consumer takes the same skip path an unregistered subsystem produced, without a null check.</summary>
  bool IsConfigured => true;

  /// <summary>
  /// Creates a snapshot of the perspective model state at the given event.
  /// </summary>
  /// <param name="streamId">Stream the snapshot belongs to</param>
  /// <param name="perspectiveName">Perspective name</param>
  /// <param name="snapshotEventId">Last event ID included in this snapshot</param>
  /// <param name="snapshotData">Serialized model state as JSON</param>
  /// <param name="ct">Cancellation token</param>
  Task CreateSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, JsonDocument snapshotData, CancellationToken ct = default);

  /// <summary>
  /// Slice 26.11 — creates a snapshot with both the event_id and the commit_sequence anchor.
  /// Default implementation falls through to <see cref="CreateSnapshotAsync(Guid,string,Guid,JsonDocument,CancellationToken)"/>
  /// so legacy stores keep compiling; the commit-sequence-aware EFCore + Dapper implementations
  /// override to persist <c>snapshot_commit_sequence</c>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  Task CreateSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid snapshotEventId,
      long? snapshotCommitSequence,
      JsonDocument snapshotData,
      CancellationToken ct = default) =>
    CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, snapshotData, ct);

  /// <summary>
  /// Creates a snapshot that also records the commit sequence through which the row's collectives were complete when it
  /// was taken (#1963): a rewind or a rebuild from it folds the collectives past that mark, so a collective in flight when
  /// it was taken is folded, and one the snapshot holds is not folded again. The mark is written with the data it
  /// describes, so writing the same snapshot again replaces it. The default falls through to the commit-sequence write
  /// and stores no mark, so a store written before the mark keeps compiling and its snapshots keep the snapshot-event rule.
  /// </summary>
  /// <param name="streamId">Stream the snapshot belongs to.</param>
  /// <param name="perspectiveName">Perspective name.</param>
  /// <param name="snapshotEventId">Last event included in this snapshot.</param>
  /// <param name="snapshotCommitSequence">That event's commit sequence, or null.</param>
  /// <param name="snapshotData">Serialized model state as JSON.</param>
  /// <param name="collectivesThroughSequence">The commit sequence through which the row's collectives were complete, or
  /// null for none recorded.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <docs>fundamentals/perspectives/snapshots#collectives</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveSnapshotAndRewindTests.cs:CreateSnapshotAsync_WithACollectivesMark_DefaultImpl_WritesTheSnapshotWithoutTheMarkAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SnapshotSelectionFollowsStreamOrderTests.cs:SnapshotStore_RecordsTheCollectivesCompleteThroughMark_AndTheFloorAndTheNewestSnapshotCarryItAsync</tests>
  Task CreateSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid snapshotEventId,
      long? snapshotCommitSequence,
      JsonDocument snapshotData,
      long? collectivesThroughSequence,
      CancellationToken ct = default) =>
    CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, snapshotCommitSequence, snapshotData, ct);

  /// <summary>
  /// Creates a snapshot that records both collective marks (#3028 I5): the commit sequence through which the row's
  /// collectives before stamping were complete (#1963), and the highest stamp it holds, so a replay from it folds the
  /// row's stamps above that mark and no other. The default falls through to the write of the first mark alone, so a
  /// store written before stamp marks keeps compiling, and a replay from its snapshots folds the stamps anchored at the
  /// snapshot's event or after it.
  /// </summary>
  /// <param name="streamId">Stream the snapshot belongs to.</param>
  /// <param name="perspectiveName">Perspective name.</param>
  /// <param name="snapshotEventId">Last event included in this snapshot.</param>
  /// <param name="snapshotCommitSequence">That event's commit sequence, or null.</param>
  /// <param name="snapshotData">Serialized model state as JSON.</param>
  /// <param name="marks">The snapshot's collective marks.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
  Task CreateSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid snapshotEventId,
      long? snapshotCommitSequence,
      JsonDocument snapshotData,
      CollectiveSnapshotMarks marks,
      CancellationToken ct = default) =>
    CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, snapshotCommitSequence, snapshotData,
      marks.CollectivesThroughSequence, ct);

  /// <summary>
  /// Gets the latest snapshot for a stream/perspective pair.
  /// Returns null if no snapshots exist.
  /// </summary>
  /// <param name="streamId">Stream to look up</param>
  /// <param name="perspectiveName">Perspective name</param>
  /// <param name="ct">Cancellation token</param>
  /// <returns>Tuple of (snapshotEventId, snapshotData) or null if no snapshots exist</returns>
  Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default);

  /// <summary>
  /// Production forensic G7 — commit-sequence-aware variant of <see cref="GetLatestSnapshotAsync"/>.
  /// Returns the latest snapshot along with its stamped <c>snapshot_commit_sequence</c>.
  /// Mirrors the slice 26.11 pattern (kept original + added commit-sequence variant) for the
  /// anchored lookup. Default implementation falls through to the legacy method, surfacing
  /// null for <c>SnapshotCommitSequence</c> on stores that don't track it.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  async Task<(Guid SnapshotEventId, long? SnapshotCommitSequence, JsonDocument SnapshotData)?> GetLatestSnapshotWithCommitSequenceAsync(
      Guid streamId, string perspectiveName, CancellationToken ct = default) {
    var legacy = await GetLatestSnapshotAsync(streamId, perspectiveName, ct).ConfigureAwait(false);
    return legacy.HasValue ? (legacy.Value.SnapshotEventId, (long?)null, legacy.Value.SnapshotData) : null;
  }

  /// <summary>
  /// Gets the latest snapshot that was taken BEFORE the specified event ID.
  /// Used during rewind to find a safe restore point before the late event.
  /// Returns null if no qualifying snapshot exists.
  /// </summary>
  /// <param name="streamId">Stream to look up</param>
  /// <param name="perspectiveName">Perspective name</param>
  /// <param name="beforeEventId">Find snapshot taken before this event (UUID7 comparison)</param>
  /// <param name="ct">Cancellation token</param>
  /// <returns>Tuple of (snapshotEventId, snapshotData) or null if no qualifying snapshot exists</returns>
  Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeAsync(Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default);

  /// <summary>
  /// Slice 26.11 — commit-sequence-anchored snapshot lookup. Returns the latest snapshot whose
  /// <c>snapshot_commit_sequence</c> is &lt; <paramref name="beforeCommitSequence"/>. Used by
  /// rewind when an inversion violator's commit_sequence triggers replay: the snapshot
  /// returned by this method represents model state strictly before the violator, so replay
  /// from there reproduces the live-apply order regardless of UUIDv7 generation timing.
  /// Default implementation returns null so legacy stores keep compiling.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  Task<(Guid SnapshotEventId, long? SnapshotCommitSequence, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeCommitSequenceAsync(
      Guid streamId, string perspectiveName, long beforeCommitSequence, CancellationToken ct = default) =>
    Task.FromResult<(Guid SnapshotEventId, long? SnapshotCommitSequence, JsonDocument SnapshotData)?>(null);

  /// <summary>
  /// Returns the latest snapshot of this stream that lies before <paramref name="beforeEventId"/> in the
  /// stream's own order, compared by version rather than by commit sequence or by event id.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A rewind restores the model from the snapshot and replays forward from it, so the snapshot has to sit
  /// before the triggering event in the stream. Neither of the other two anchors gives that order. Commit
  /// sequence is assignment order, and a row stamped after the fact carries a sequence far below rows
  /// written long before it, so "the latest snapshot below this commit sequence" can name a snapshot that is
  /// <em>later</em> in the stream. Event id is a UUIDv7 whose ordering reflects generation time, which races
  /// the same way. Resuming at a snapshot past the triggering event skips every event in between and leaves
  /// the row permanently short of them (#1355, and #1352 for the replay side of the same wrong assumption).
  /// Version is the stream's own counter, unique per stream, and cannot invert.
  /// </para>
  /// <para>
  /// Where the store CAN place the triggering event, a snapshot that records no version is never returned.
  /// Such a snapshot predates the column, nothing can order it against the event, and the honest answer is
  /// "no usable snapshot": that costs a fuller replay and reproduces the row, where the opposite guess
  /// silently skips events and leaves a read model with nothing pending to repair it.
  /// </para>
  /// <para>
  /// Where the store cannot place the triggering event at all, because it keeps no version for it, it falls
  /// back to event id order. That is not the same concession. A store that records no versions is a store
  /// with no retroactive stamping to invert against them, so event id order is the only order it has and is
  /// as sound there as it ever was. Refusing to answer at that point would turn every rewind into a replay
  /// from event zero for a store that never had the defect.
  /// </para>
  /// <para>
  /// The store's answer is a candidate, not the floor (#2379). The rewind restores it only when the events it holds come
  /// first in the order the replay folds the stream (<see cref="ReplayFloor"/>); a single-origin stream replays in origin
  /// order, which version alone does not give. A snapshot with no version cannot be placed in that order and is never
  /// restored: the rewind replays in full.
  /// </para>
  /// <para>Default implementation returns null so stores that do not record a version keep compiling.</para>
  /// </remarks>
  /// <docs>fundamentals/perspectives/snapshots</docs>
  Task<(Guid SnapshotEventId, int? SnapshotVersion, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeEventInStreamOrderAsync(
      Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
    Task.FromResult<(Guid SnapshotEventId, int? SnapshotVersion, JsonDocument SnapshotData)?>(null);

  /// <summary>
  /// The rewind's snapshot floor: the snapshot <see cref="GetLatestSnapshotBeforeEventInStreamOrderAsync"/> selects, with
  /// how far an archive of the stream reaches when one covers it (<c>wh_perspective_snapshots.archived_through_version</c>,
  /// #1738). A rewind from a marked snapshot reads through the archive
  /// (<see cref="Messaging.IEventStore.ReadPolymorphicThroughArchiveAsync"/>), because the events after it may be archived.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="beforeEventId">The triggering event the snapshot must sit before.</param>
  /// <param name="ct">Cancellation.</param>
  /// <returns>The floor, or null when no snapshot sits before the event. The default wraps
  /// <see cref="GetLatestSnapshotBeforeEventInStreamOrderAsync"/> and records no mark: a store that keeps none has no
  /// archive to read through.</returns>
  /// <docs>fundamentals/events/archive-store#rewind-past-an-archived-snapshot</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRewindWriteCheckTests.cs:ARewindFromASnapshotTheArchiveCovers_ReadsThroughTheArchive_AboveTheSnapshotsVersionAsync</tests>
  async Task<PerspectiveSnapshotFloor?> GetSnapshotFloorAsync(
      Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) {
    var snapshot = await GetLatestSnapshotBeforeEventInStreamOrderAsync(streamId, perspectiveName, beforeEventId, ct).ConfigureAwait(false);
    return snapshot is { } s ? new PerspectiveSnapshotFloor(s.SnapshotEventId, s.SnapshotVersion, s.SnapshotData, ArchivedThroughVersion: null) : null;
  }

  /// <summary>
  /// The stream's newest snapshot, as the floor a replay restores from (#1963): with its stream version, its archive mark
  /// and the commit sequence through which its row's collectives were complete. A default rebuild of a stream archived
  /// through a prefix starts from it.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="ct">Cancellation.</param>
  /// <returns>The newest snapshot, or null when the stream has none. The default wraps <see cref="GetLatestSnapshotAsync"/>
  /// and records no version and no marks: a store that keeps none has none to return.</returns>
  /// <docs>fundamentals/perspectives/snapshots#collectives</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveSnapshotAndRewindTests.cs:GetLatestSnapshotFloorAsync_DefaultImpl_WrapsTheNewestSnapshot_WithNoMarkAsync</tests>
  async Task<PerspectiveSnapshotFloor?> GetLatestSnapshotFloorAsync(
      Guid streamId, string perspectiveName, CancellationToken ct = default) {
    var latest = await GetLatestSnapshotAsync(streamId, perspectiveName, ct).ConfigureAwait(false);
    return latest is { } s ? new PerspectiveSnapshotFloor(s.SnapshotEventId, SnapshotVersion: null, s.SnapshotData, ArchivedThroughVersion: null) : null;
  }

  /// <summary>
  /// Checks whether any snapshot exists for a stream/perspective pair.
  /// Cheap index-scan check used for bootstrap detection.
  /// </summary>
  /// <param name="streamId">Stream to check</param>
  /// <param name="perspectiveName">Perspective name</param>
  /// <param name="ct">Cancellation token</param>
  /// <returns>True if at least one snapshot exists</returns>
  Task<bool> HasAnySnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default);

  /// <summary>
  /// Deletes old snapshots, keeping only the most recent N per stream/perspective.
  /// </summary>
  /// <param name="streamId">Stream to prune</param>
  /// <param name="perspectiveName">Perspective name</param>
  /// <param name="keepCount">Number of most recent snapshots to keep</param>
  /// <param name="ct">Cancellation token</param>
  Task PruneOldSnapshotsAsync(Guid streamId, string perspectiveName, int keepCount, CancellationToken ct = default);

  /// <summary>
  /// Deletes all snapshots for a stream/perspective pair.
  /// Used during perspective rebuild to invalidate stale snapshots.
  /// </summary>
  /// <param name="streamId">Stream to clear</param>
  /// <param name="perspectiveName">Perspective name</param>
  /// <param name="ct">Cancellation token</param>
  Task DeleteAllSnapshotsAsync(Guid streamId, string perspectiveName, CancellationToken ct = default);

  /// <summary>
  /// Writes the stream's tip snapshot (#2463): the one snapshot a perspective that applies both ephemeral and durable
  /// events keeps near its cursor, beside its floor. The tip replaces the stream's previous tip, is kept only above the
  /// stream's newest floor, never takes the place of a floor written at the same event, and never counts as a floor for
  /// the reap. The default stores nothing: a store that keeps no tips leaves such a perspective with its floor alone, as
  /// before.
  /// </summary>
  /// <param name="streamId">Stream the snapshot belongs to.</param>
  /// <param name="perspectiveName">Perspective name.</param>
  /// <param name="snapshotEventId">Last event included in this snapshot.</param>
  /// <param name="snapshotCommitSequence">That event's commit sequence, or null.</param>
  /// <param name="snapshotData">Serialized model state as JSON.</param>
  /// <param name="collectivesThroughSequence">The commit sequence through which the row's collectives were complete, or
  /// null for none recorded.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/TipSnapshotRunnerTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveSnapshotAndRewindTests.cs:CreateTipSnapshotAsync_DefaultImpl_StoresNothingAsync</tests>
  Task CreateTipSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid snapshotEventId,
      long? snapshotCommitSequence,
      JsonDocument snapshotData,
      long? collectivesThroughSequence,
      CancellationToken ct = default) =>
    Task.CompletedTask;

  /// <summary>
  /// <see cref="CreateTipSnapshotAsync(Guid, string, Guid, long?, JsonDocument, long?, CancellationToken)"/> with both
  /// collective marks (#3028 I5). The default writes the first mark alone.
  /// </summary>
  /// <param name="streamId">Stream the snapshot belongs to.</param>
  /// <param name="perspectiveName">Perspective name.</param>
  /// <param name="snapshotEventId">Last event included in this snapshot.</param>
  /// <param name="snapshotCommitSequence">That event's commit sequence, or null.</param>
  /// <param name="snapshotData">Serialized model state as JSON.</param>
  /// <param name="marks">The snapshot's collective marks.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
  Task CreateTipSnapshotAsync(
      Guid streamId,
      string perspectiveName,
      Guid snapshotEventId,
      long? snapshotCommitSequence,
      JsonDocument snapshotData,
      CollectiveSnapshotMarks marks,
      CancellationToken ct = default) =>
    CreateTipSnapshotAsync(streamId, perspectiveName, snapshotEventId, snapshotCommitSequence, snapshotData,
      marks.CollectivesThroughSequence, ct);

  /// <summary>
  /// The floor a rewind or the reap-boundary bootstrap restores from, never a tip (#2463): the snapshot
  /// <see cref="GetSnapshotFloorAsync"/> selects among the stream's floors alone. A rewind reads it when the tip placed
  /// before its late event cannot be restored, and the reap-boundary bootstrap folds from it, so the floor never depends
  /// on a tip. The default is <see cref="GetSnapshotFloorAsync"/>: a store that keeps no tips holds only floors.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="beforeEventId">The event the floor must sit before.</param>
  /// <param name="ct">Cancellation.</param>
  /// <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/TipSnapshotRunnerTests.cs</tests>
  Task<PerspectiveSnapshotFloor?> GetFloorSnapshotAsync(
      Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
    GetSnapshotFloorAsync(streamId, perspectiveName, beforeEventId, ct);

  /// <summary>
  /// Removes the stream's tip when it sits at or above <paramref name="eventId"/> in the stream (#2463): a tip taken
  /// before a late event landed below it holds a fold without that event, so a later rewind restoring it would leave the
  /// row short of it. A tip, or an event, the store cannot place in the stream is removed too. The default removes
  /// nothing: a store that keeps no tips has none to remove.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="eventId">The late event.</param>
  /// <param name="ct">Cancellation.</param>
  /// <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/TipSnapshotRunnerTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveSnapshotAndRewindTests.cs:DeleteTipSnapshotFromAsync_DefaultImpl_RemovesNothingAsync</tests>
  Task DeleteTipSnapshotFromAsync(Guid streamId, string perspectiveName, Guid eventId, CancellationToken ct = default) =>
    Task.CompletedTask;
}

/// <summary>
/// The framework's null default for <see cref="IPerspectiveSnapshotStore"/>: reports
/// <see cref="IPerspectiveSnapshotStore.IsConfigured"/> false, so perspective rewinds and bootstraps run without
/// snapshots exactly as they did when no store was registered. Callers check the flag first and this implementation
/// throws if they do not.
/// </summary>
public sealed class NullPerspectiveSnapshotStore : IPerspectiveSnapshotStore, INullDefault {
  private const string NOT_REGISTERED = "No perspective snapshot store is registered; a storage driver supplies one. Check IsConfigured before calling.";

  private NullPerspectiveSnapshotStore() { }

  /// <summary>The shared instance.</summary>
  public static NullPerspectiveSnapshotStore Instance { get; } = new();

  /// <inheritdoc />
  public bool IsConfigured => false;

  /// <inheritdoc />
  public Task CreateSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, JsonDocument snapshotData, CancellationToken ct = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeAsync(Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task<bool> HasAnySnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task PruneOldSnapshotsAsync(Guid streamId, string perspectiveName, int keepCount, CancellationToken ct = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);

  /// <inheritdoc />
  public Task DeleteAllSnapshotsAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
    throw new InvalidOperationException(NOT_REGISTERED);
}

/// <summary>
/// The snapshot a rewind restores from, and whether an archive covers it (#1738).
/// </summary>
/// <param name="SnapshotEventId">The event the snapshot was taken at.</param>
/// <param name="SnapshotVersion">The stream version the snapshot was taken at, or null for a snapshot that records none.</param>
/// <param name="SnapshotData">The stored snapshot.</param>
/// <param name="ArchivedThroughVersion">The last version an archive of the stream holds, when an archive covers this
/// snapshot; null when everything after the snapshot is hot.</param>
/// <docs>fundamentals/events/archive-store#rewind-past-an-archived-snapshot</docs>
public sealed record PerspectiveSnapshotFloor(Guid SnapshotEventId, int? SnapshotVersion, JsonDocument SnapshotData, long? ArchivedThroughVersion) {
  /// <summary>
  /// The commit sequence through which the row's collectives were complete when the snapshot was taken (#1963), or null for
  /// a snapshot that records none, which keeps the snapshot-event rule.
  /// </summary>
  /// <docs>fundamentals/perspectives/snapshots#collectives</docs>
  public long? CollectivesThroughSequence { get; init; }

  /// <summary>
  /// The highest stamp the snapshot holds (#3028 I5), or null for a snapshot that records none (one an earlier release
  /// wrote).
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
  public long? StampMark { get; init; }

  /// <summary>
  /// True when this is the stream's tip snapshot (#2463), the one a perspective applying both ephemeral and durable
  /// events keeps near its cursor; false for a floor. A rewind that cannot restore a tip falls back to the floor.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
  public bool IsTip { get; init; }

  /// <summary>
  /// True when no archived event lies after the snapshot (#1734): no archive covers it, or it was taken at the last version
  /// the archive holds (the base a stream's new generation continues from, so everything after it is hot). A rebuild that
  /// reads no archived data starts only from such a snapshot; one strictly inside the archive, or one that records no
  /// version, would leave archived events unfolded.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#archived-data</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveSnapshotFloorTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchiveReadThroughIntegrationTests.cs:Rebuild_ByDefault_AfterANewGeneration_StartsFromTheSnapshotAtTheArchiveBoundary_AndReplaysOnlyTheLiveTailAsync</tests>
  public bool IsLive => ArchivedThroughVersion is not { } through || (SnapshotVersion is { } version && version >= through);
}

/// <summary>
/// The marks a snapshot of a row with collectives records (#1963, #3028 I5).
/// </summary>
/// <param name="CollectivesThroughSequence">The commit sequence through which the row's collectives before stamping were
/// complete, or null for none recorded.</param>
/// <param name="StampMark">The highest stamp the snapshot holds (zero for none), or null for none recorded.</param>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
public readonly record struct CollectiveSnapshotMarks(long? CollectivesThroughSequence, long? StampMark);
