// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Provides perspective rebuild operations in multiple modes.
/// Used internally by the migration system and available to developers for operational needs.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives#rebuild</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildInPlaceAsync_ReplaysAllStreamsAndUpdatesProjectionAndCursorsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildStreamsAsync_WithSubset_UpdatesOnlyTargetedStreamsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/CollectiveReplayRebuildIntegrationTests.cs:Rebuild_FoldsCollectiveEvent_OnlyIntoTheTargetRowAsync</tests>
public interface IPerspectiveRebuilder {
  // The RebuildOrigin overloads carry default bodies that forward to the origin-less ones. An implementation that
  // predates provenance keeps compiling and simply records none, which is the honest outcome: it cannot know who
  // asked. PerspectiveRebuilder overrides all three and does record it.

  /// <summary>
  /// Blue-green rebuild: replays every stream into a shadow table while reads keep being served from the live
  /// table, catches the shadow up with streams written meanwhile, and swaps it in atomically. The previous table
  /// is kept or dropped as <see cref="BlueGreenRebuildOptions.KeepPreviousTable"/> says. Progress, phase included,
  /// is reported through <see cref="GetRebuildStatusAsync"/>. A driver with no <see cref="IPerspectiveTableSwapper"/>
  /// rebuilds in place.
  /// </summary>
  Task<RebuildResult> RebuildBlueGreenAsync(
      string perspectiveName, CancellationToken ct = default);

  /// <summary>
  /// Blue-green rebuild, recording who asked for it. See <see cref="RebuildOrigin"/>: the origin is written onto
  /// the <c>PerspectiveRebuild*</c> events so the rebuild can be accounted for afterwards.
  /// </summary>
  Task<RebuildResult> RebuildBlueGreenAsync(
      string perspectiveName, RebuildOrigin origin, CancellationToken ct = default) =>
    RebuildBlueGreenAsync(perspectiveName, ct);

  /// <summary>
  /// In-place rebuild: truncate the active table and replay all events.
  /// Faster but causes temporary data loss during replay.
  /// </summary>
  Task<RebuildResult> RebuildInPlaceAsync(
      string perspectiveName, CancellationToken ct = default);

  /// <summary>
  /// In-place rebuild, recording who asked for it. See <see cref="RebuildOrigin"/>.
  /// </summary>
  Task<RebuildResult> RebuildInPlaceAsync(
      string perspectiveName, RebuildOrigin origin, CancellationToken ct = default) =>
    RebuildInPlaceAsync(perspectiveName, ct);

  /// <summary>
  /// Rebuild specific streams: replay events only for the given stream IDs.
  /// Useful for fixing individual corrupted/stale projections.
  /// </summary>
  Task<RebuildResult> RebuildStreamsAsync(
      string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default);

  /// <summary>
  /// Rebuild specific streams, recording who asked for it. This is the repair path an operator reaches for, so it
  /// is the one where provenance matters most. See <see cref="RebuildOrigin"/>.
  /// </summary>
  Task<RebuildResult> RebuildStreamsAsync(
      string perspectiveName, IEnumerable<Guid> streamIds, RebuildOrigin origin,
      CancellationToken ct = default) =>
    RebuildStreamsAsync(perspectiveName, streamIds, ct);

  /// <summary>
  /// Rebuilds one stream as part of a multi-stream run: a run of many streams calls this once per stream, so it reports
  /// nothing per stream (no rebuild events, no row digests, no Information log) and the run reports once, when it
  /// completes. A stream that does not rebuild still returns a failed result, so its outcome records why.
  /// </summary>
  /// <param name="perspectiveName">The perspective to rebuild the stream for.</param>
  /// <param name="streamId">The one stream to rebuild.</param>
  /// <param name="origin">Who asked for the run.</param>
  /// <param name="ct">Cancellation token.</param>
  Task<RebuildResult> RebuildStreamOfRunAsync(
      string perspectiveName, Guid streamId, RebuildOrigin origin, CancellationToken ct = default) =>
    RebuildStreamsAsync(perspectiveName, [streamId], origin, ct);

  /// <summary>
  /// Get status of an in-progress rebuild.
  /// </summary>
  Task<RebuildStatus?> GetRebuildStatusAsync(
      string perspectiveName, CancellationToken ct = default);

  /// <summary>
  /// Lists the streams an in-place rebuild of <paramref name="perspectiveName"/> would replay: those carrying the events
  /// the perspective folds. A rebuild worked per stream on each stream's owner records these as a run. Null when this
  /// rebuilder cannot list them; the rebuild then runs where it was received.
  /// </summary>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>The streams, or null when they cannot be listed here.</returns>
  /// <docs>fundamentals/perspectives/perspectives#rebuild</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/MultiStream/RebuildPerspectiveStreamsHandlerTests.cs:ResolveStreamIdsAsync_ARebuilderThatCannotList_SaysNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:ResolveStreamIdsAsync_ListsTheStreamsCarryingThisPerspectivesEventsAsync</tests>
  Task<IReadOnlyList<Guid>?> ResolveStreamIdsAsync(string perspectiveName, CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyList<Guid>?>(null);
}

/// <summary>
/// Result of a perspective rebuild operation.
/// </summary>
public record RebuildResult(
    string PerspectiveName,
    int StreamsProcessed,
    int EventsReplayed,
    TimeSpan Duration,
    bool Success,
    string? Error) {
  /// <summary>
  /// How many stream ids the caller named, for a rebuild of selected streams; zero for a whole-perspective rebuild.
  /// </summary>
  /// <remarks>
  /// <see cref="StreamsProcessed"/> alone cannot distinguish "none of the ids you named were rebuilt" from "there was
  /// nothing to do": both report zero. A selected-streams rebuild was observed returning success after rebuilding
  /// none of 32 explicitly requested streams, and no caller could have told (#1162).
  /// </remarks>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildStreamsAsync_ReportsHowManyRequestedStreamsItActuallyFoundAsync</tests>
  public int StreamsRequested { get; init; }

  /// <summary>
  /// The collectives the rebuild could not fold because their payload is gone (#3031): applied before stamping, so no
  /// record says which rows they reached, and their stream later archived and its archive deleted, or purged, by an
  /// operator. Each is recorded once on its apply, alerted once and counted; the rebuild completes without it.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectivePayloadLossTests.cs:ACollectiveAppliedBeforeStamping_WhosePayloadIsGone_IsLeftOut_RecordedOnceNamingIt_AlertedAndCounted_AndTheRebuildReportsItAsync</tests>
  public IReadOnlyList<CollectiveLoss> RecordedLosses { get; init; } = [];

  /// <summary>
  /// How the rebuild ended: failed, completed, or completed with recorded losses (<see cref="RecordedLosses"/>), which is
  /// never reported as a plain success.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayLossesTests.cs:ARebuildResult_SaysHowItEnded_LossesNeverAPlainSuccessAsync</tests>
  public RebuildOutcome Outcome => (Success, RecordedLosses.Count) switch {
    (false, _) => RebuildOutcome.Failed,
    (true, 0) => RebuildOutcome.Completed,
    _ => RebuildOutcome.CompletedWithRecordedLosses,
  };

  /// <summary>
  /// How many of the streams were refused because they are state-based (ephemeral or compacted) and so not a
  /// rebuildable source of truth. Their rows are left as they are.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderTests.cs:RebuildStreamsAsync_WhenEveryNamedStreamIsRefused_ReportsTheRefusalsAsAFailureAsync</tests>
  public int StreamsRefused { get; init; }

  /// <summary>
  /// How many rebuilt rows ended purged. A stream whose last event always purges the row is deleted without folding
  /// the events before it (#1151); each purge is also logged with the event that ended the row.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#terminal-purges</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRebuilderIntegrationTests.cs:RebuildStreamsAsync_WhenTheLastEventAlwaysPurges_DeletesTheRowWithoutFoldingTheStreamAsync</tests>
  public int StreamsPurged { get; init; }

  /// <summary>
  /// How many streams were skipped for their archived data (#1931): under the default
  /// (<see cref="RebuildArchivedData.Skip"/>) a stream archived whole, or one archived through a prefix with no live
  /// snapshot to start from; under <see cref="RebuildArchivedData.IncludeWhileLive"/> a stream archived whole. Their rows
  /// are left as they are. A skipped stream is reported here, never as a failure.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#archived-data</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderArchivedDataTests.cs:Rebuild_ByDefault_SkipsAStreamArchivedWhole_AndReportsItSkippedNotFailedAsync</tests>
  public int StreamsSkipped { get; init; }

  /// <summary>
  /// How many streams folded to exactly the row already stored (#2252), or folded to no model and so owe no row
  /// (#3081): the store wrote nothing because the read model was already right. Each is counted in
  /// <see cref="StreamsProcessed"/> as rebuilt and verified, so the rows the
  /// rebuild actually rewrote are <see cref="StreamsProcessed"/> minus this.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderUnchangedReasonTests.cs:RebuildStreamsAsync_AFoldThatEqualsTheStoredRow_IsRebuiltAndVerified_NotFailedAsync</tests>
  public int StreamsAlreadyCorrect { get; init; }

  /// <summary>
  /// How many streams folded to a row that differs from the stored one, whose write the row's ordering guard refused
  /// (#2252). Their rows are left as they are and they are not rebuilt.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderUnchangedReasonTests.cs:RebuildStreamsAsync_AWriteTheOrderingGuardRefused_FailsAndSaysSoAsync</tests>
  public int StreamsWriteRefused { get; init; }

  /// <summary>
  /// How many streams folded without any event producing a model and had no stored row, so there was nothing to write
  /// (#2252). The perspective owes such a stream no row, so each is also counted in <see cref="StreamsProcessed"/> and
  /// <see cref="StreamsAlreadyCorrect"/>: rebuilt and verified, never a failure (#3081). A stream whose fold produces no
  /// model over a stored row has that stale row removed, and is counted rebuilt, not here.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderUnchangedReasonTests.cs:RebuildOfAStreamWhoseFoldYieldsNoModel_SucceedsAsNoRowOwedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderUnchangedReasonTests.cs:RebuildStreamOfRunAsync_AFoldThatYieldsNoModel_SucceedsSoTheRunDoesNotRetryItAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseLiveApplyTests.cs:ARebuildWhoseFoldYieldsNoModel_OverAStaleStoredRow_RemovesTheRow_AsARepairAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseLiveApplyTests.cs:ARebuildWhoseFoldYieldsNoModel_WithNoStoredRow_IsAlreadyCorrectAsync</tests>
  public int StreamsWithoutModel { get; init; }

  /// <summary>
  /// How many streams had no events for this perspective (#2252).
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderUnchangedReasonTests.cs:RebuildStreamsAsync_AMixedRun_SeparatesRewrittenAlreadyCorrectRefusedNoModelAndNoEventsAsync</tests>
  public int StreamsWithoutEvents { get; init; }

  /// <summary>
  /// How many streams failed to replay (#2376): the runner threw for the stream, or for a row folded from re-keyed
  /// events. The rebuild carries on with the rest and keeps the streams that did rebuild, but a rebuild with any failed
  /// stream reports <see cref="Success"/> false, with an <see cref="Error"/> naming how many failed and the first few
  /// ids. Each failure is also logged with its exception.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#reading-the-result</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderFailedStreamsTests.cs:RebuildStreamsAsync_OneOfThreeStreamsFails_IsNotASuccess_AndKeepsTheOtherTwoAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderFailedStreamsTests.cs:RebuildInPlaceAsync_OneOfThreeStreamsFails_IsNotASuccess_AndKeepsTheOtherTwoAsync</tests>
  public int StreamsFailed { get; init; }

}

/// <summary>
/// Status of an in-progress rebuild operation.
/// </summary>
public record RebuildStatus(
    string PerspectiveName,
    RebuildMode Mode,
    int TotalStreams,
    int ProcessedStreams,
    DateTimeOffset StartedAt) {
  /// <summary>
  /// What the rebuild is doing; <see cref="TotalStreams"/> and <see cref="ProcessedStreams"/> count the streams
  /// of this phase.
  /// </summary>
  public RebuildPhase Phase { get; init; } = RebuildPhase.Replaying;
}

/// <summary>A phase of a perspective rebuild.</summary>
public enum RebuildPhase {
  /// <summary>Replaying every stream.</summary>
  Replaying,
  /// <summary>Blue-green: replaying the streams written while the rebuild ran, into the shadow table.</summary>
  CatchingUp,
  /// <summary>Blue-green: catching up the last streams with the live table closed to writers, then swapping.</summary>
  Swapping
}

/// <summary>
/// Who asked for a rebuild, and under what request. Carried onto the <c>PerspectiveRebuild*</c> events so a
/// rebuild's outcome can be found afterwards instead of being known only to the service's log.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RequestId"/> is the handle that makes a rebuild answerable. A rebuild command is broadcast to
/// every service, and each one independently rebuilds only the perspectives it hosts, so a caller cannot tell
/// from the acknowledgement whether ANY service owned the name it asked for. With a request id on the emitted
/// events, the absence of a <c>PerspectiveRebuildStarted</c> for that id is itself the answer: nothing ran.
/// </para>
/// </remarks>
/// <param name="RequestId">Correlates every service's events for one requested rebuild. Null when unknown.</param>
/// <param name="Trigger">What caused the rebuild.</param>
/// <param name="RequestedBy">Who asked, when the caller supplied it.</param>
/// <docs>fundamentals/perspectives/perspectives#rebuild-events</docs>
public record RebuildOrigin(
    Guid? RequestId = null,
    RebuildTrigger Trigger = RebuildTrigger.Unknown,
    string? RequestedBy = null) {
  /// <summary>
  /// What the rebuild may read of a stream's archived events (#1931). <see cref="RebuildArchivedData.Skip"/> by default:
  /// the rebuild never reads the archive unless it opts in. Carried with the request, so a run recorded for the streams'
  /// owners and the background queue honor it, and recorded on the rebuild's events.
  /// </summary>
  /// <docs>fundamentals/perspectives/rebuild#archived-data</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderArchivedDataTests.cs:RebuildArchivedData_DefaultsToSkip_OnTheEnumAndOnARebuildRequestAsync</tests>
  public RebuildArchivedData ArchivedData { get; init; }
}

/// <summary>
/// What caused a rebuild. Distinguishes an operator repairing data from the framework rebuilding on its own,
/// which is the difference between "someone is waiting on this" and routine background work.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives#rebuild-events</docs>
public enum RebuildTrigger {
  /// <summary>Not recorded. The value an event deserialized from before provenance existed carries.</summary>
  Unknown = 0,
  /// <summary>An operator or an application asked for it, via the rebuild command or the rebuilder directly.</summary>
  Requested = 1,
  /// <summary>A schema or stored-form migration needed the perspective rebuilt.</summary>
  Migration = 2,
  /// <summary>The startup scan found the perspective needed rebuilding.</summary>
  StartupScan = 3,
  /// <summary>
  /// The maintenance cycle rewrote the perspective's table by a blue-green rebuild, because no online rewrite extension
  /// was usable (#2301).
  /// </summary>
  TableRewrite = 4,
  /// <summary>
  /// The erasure cascade (#2980): a subject's keys were destroyed, and the streams that name the subject are rebuilt so a
  /// projection that holds a protected member in plaintext reads it as redacted.
  /// </summary>
  Erasure = 5,
  /// <summary>
  /// The maintenance cycle found two rows of one record, stored because a table rewrite had left blank entries in the
  /// table's index, and rebuilt the stream so that one can go (#3442).
  /// </summary>
  IndexRepair = 6
}

/// <summary>
/// Mode of a perspective rebuild operation.
/// </summary>
public enum RebuildMode {
  /// <summary>Replay into a shadow table while reads use the live one, then swap atomically.</summary>
  BlueGreen,
  /// <summary>Truncate active table, replay events in place.</summary>
  InPlace,
  /// <summary>Replay events for specific streams only.</summary>
  SelectedStreams,
  /// <summary>
  /// Rebuild only the streams the perspective has a coverage gap on (#3294): settled history it should fold and holds no
  /// cursor for. Run by the rebuild queue as one operation that walks the store for the perspective's gap streams and
  /// rebuilds them in batches, each admitted as heavy work. The integrity audit queues one for a perspective whose
  /// backlog passes <c>CoverageCatchUpThreshold</c>; an operator can send it too. A request that names streams rebuilds
  /// those streams.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-large-backlog-is-caught-up-in-bulk</docs>
  CoverageCatchUp,
}
