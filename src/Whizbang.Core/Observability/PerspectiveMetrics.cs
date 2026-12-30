// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for perspective processing: worker, checkpoint, event loading.
/// Meter name: Whizbang.Perspectives
/// </summary>
/// <docs>operations/observability/metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/PerspectiveMetricsTests.cs</tests>
public sealed class PerspectiveMetrics {
#pragma warning disable CA1707
  /// <summary>The OpenTelemetry meter name for this metrics group.</summary>
  public const string METER_NAME = "Whizbang.Perspectives";
#pragma warning restore CA1707


  // Timing

  /// <summary>Full <c>PerspectiveWorker.ProcessChannelBatchAsync</c> cycle duration.</summary>
  public Histogram<double> BatchDuration { get; }

  /// <summary>
  /// Time of one <c>ClaimWorker</c> claim round trip, in milliseconds. A claim acquires outbox, inbox
  /// and perspective work in one call, so this is the time every worker waits to be handed work.
  /// </summary>
  public Histogram<double> ClaimDuration { get; }

  /// <summary>GetEventsBetweenPolymorphicAsync query duration.</summary>
  public Histogram<double> EventLoadDuration { get; }

  /// <summary>IPerspectiveRunner execution duration per stream.</summary>
  public Histogram<double> RunnerDuration { get; }

  /// <summary>GetPerspectiveCursorAsync duration.</summary>
  public Histogram<double> CheckpointDuration { get; }

  // Throughput

  /// <summary>Events applied to perspectives.</summary>
  public PassiveCounter<long> EventsProcessed { get; }

  /// <summary>Batches completed.</summary>
  public PassiveCounter<long> BatchesProcessed { get; }

  /// <summary>Unique streams updated.</summary>
  public PassiveCounter<long> StreamsUpdated { get; }

  /// <summary>Processing errors.</summary>
  public PassiveCounter<long> Errors { get; }

  /// <summary>Polling cycles with no work.</summary>
  public PassiveCounter<long> EmptyBatches { get; }

  /// <summary>
  /// Rows a perspective could not read. Tags: perspective_name, reason
  /// (<see cref="Perspectives.StoredFormUnreadable.REASON"/> for a stored form no reader takes).
  /// </summary>
  /// <docs>operations/infrastructure/migrations</docs>
  public PassiveCounter<long> ReadFailures { get; }

  /// <summary>
  /// Events skipped because their stream was purged and the Apply did not resurrect it. Tags: perspective_name.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PurgeStaysPurgedTests.cs:LaterBatch_AfterPurge_IsSkipped_AndNoRowIsRecreatedAsync</tests>
  public PassiveCounter<long> PurgedEventsSkipped { get; }

  /// <summary>
  /// Events skipped because their stream's record was soft-deleted and no Apply undeleted it or started a new life
  /// (#3063), by perspective.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs:LaterBatch_AfterDelete_IsSkipped_AndCountedAsync</tests>
  public PassiveCounter<long> DeletedEventsSkipped { get; }

  /// <summary>
  /// Undeletes refused because the stream already had a live record (#3063), by perspective: a reported conflict that
  /// changes nothing.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs:Undelete_OnALiveStream_IsAReportedConflict_AndChangesNothingAsync</tests>
  public PassiveCounter<long> UndeleteConflicts { get; }

  // Batch composition

  /// <summary>Work items claimed per batch.</summary>
  public Histogram<int> BatchWorkItems { get; }

  /// <summary>Events loaded per batch.</summary>
  public Histogram<int> BatchEventCount { get; }

  /// <summary>Distinct streams per batch.</summary>
  public Histogram<int> BatchStreamGroups { get; }

  // Queue depth (reported periodically, not every tick)

  /// <summary>Pending perspective events awaiting processing (observable gauge, updated periodically).</summary>
  private long _pendingEventsValue;

  /// <summary>Updates the cached pending events count for the observable gauge.</summary>
  public void SetPendingEvents(long count) => Interlocked.Exchange(ref _pendingEventsValue, count);

  /// <summary>
  /// Refreshes of <c>whizbang.perspective.pending_events</c> whose statistics query failed (#1865).
  /// </summary>
  /// <remarks>
  /// The gauge keeps the last value it read while its query fails, so a frozen number reads as real lag or real
  /// health. This rising while the gauge holds still says the gauge is stale; the worker's warning names the cause.
  /// </remarks>
  /// <docs>operations/observability/metrics#perspectives</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PendingEventsStatisticsRefreshTests.cs</tests>
  public PassiveCounter<long> PendingEventsRefreshFailures { get; }

  // Rewind

  /// <summary>
  /// Rewind operations that COMPLETED. Tags: perspective_name, has_snapshot. Reads with
  /// <see cref="RewindsTriggered"/> and <see cref="RewindsFailed"/> as one identity:
  /// triggered = completed + failed + in flight.
  /// </summary>
  /// <remarks>
  /// The instrument keeps the name <c>whizbang.perspective.rewinds</c> although it counts completions
  /// rather than triggers, because renaming a published meter makes every panel built on it read zero,
  /// which is the same thing that misled an operator in the first place (#1362). The description is what
  /// changed.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  public PassiveCounter<long> Rewinds { get; }

  /// <summary>Rewinds started, counted before the replay runs. Tags: perspective_name.</summary>
  /// <remarks>
  /// Separate from <see cref="Rewinds"/> so a rewind that never finishes is still visible. The two
  /// reading apart is the signal: completions lagging triggers means rewinds are failing or queued,
  /// and until a completed rewind retires its trigger this is inflated by re-detection (#1361).
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  public PassiveCounter<long> RewindsTriggered { get; }

  /// <summary>
  /// Rewinds asked for again with the same trigger on a stream that has not changed since the last one, and settled
  /// without running (#2366). Tags: perspective_name.
  /// </summary>
  /// <remarks>
  /// The same input replays to the same state, so running it again could change nothing. A steady rate here names a
  /// stream something keeps flagging; the worker logs it once, with the perspective and the stream, when it repeats
  /// <see cref="Whizbang.Core.Perspectives.PerspectiveRewindOptions.RepeatWarningThreshold"/> times.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#a-repeated-rewind-is-settled</docs>
  public PassiveCounter<long> RewindRepeats { get; }

  /// <summary>
  /// Repair rewinds left pending for a later claim because <see cref="Whizbang.Core.Perspectives.PerspectiveRewindOptions.MaxConcurrentRepairRewinds"/>
  /// already ran on the instance (#3256). Tags: perspective_name.
  /// </summary>
  /// <remarks>
  /// A repair rewind is one a writer flagged on a stream with no new event for the perspective, such as the received-stream
  /// re-sequence's. A steady rate while live lag stays flat is the budget doing its work: a sweep is draining one rewind at a
  /// time behind live traffic.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#repair-rewinds-yield-to-live-work</docs>
  public PassiveCounter<long> RepairRewindsDeferred { get; }

  /// <summary>
  /// Fetched work whose cursor generation was newer than the cursor the worker held (#2788). Tags: perspective_name.
  /// </summary>
  /// <remarks>
  /// A writer asked for a rewind after the worker read the cursor (the receive chain's declaration, the position fill, a
  /// repair). The worker reads the cursor again, once for the pair in that batch. A rate close to the rate of rewinds
  /// asked for by other writers is expected; one far above it names a writer that raises the generation with no rewind
  /// following.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
  public PassiveCounter<long> CursorGenerationMismatches { get; }

  /// <summary>
  /// Rewind flags no queued work carried whose trigger was queued, by the startup scan or the maintenance pass (#2811).
  /// </summary>
  /// <remarks>
  /// A cursor flagged RewindRequired while nothing is queued for its stream (an operator's or a maintenance declaration)
  /// is rewound only once its trigger is queued. A steady rate here names a flag something keeps raising without queuing
  /// work, or a rewind that fails until its row is dead-lettered and is then carried again after the retry interval.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
  public PassiveCounter<long> FlaggedRewindsCarried { get; }

  /// <summary>
  /// Rewind flags cleared because no event at or after the trigger can be replayed (its body and every later one is gone)
  /// (#2811). Each is a rewind that will never happen; the row keeps what it holds.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
  public PassiveCounter<long> FlaggedRewindsCleared { get; }

  // Transitional (#2810): remove before 1.0, with the replay-order catch-up.
  /// <summary>Cursors the replay-order catch-up found applied in an order other than the replay order (#2810, transitional).</summary>
  /// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
  public PassiveCounter<long> ReplayOrderCatchUpOutOfOrder { get; }

  // Transitional (#2810): remove before 1.0, with the replay-order catch-up.
  /// <summary>Rewinds the replay-order catch-up declared (#2810, transitional).</summary>
  /// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
  public PassiveCounter<long> ReplayOrderCatchUpDeclared { get; }

  /// <summary>
  /// Received streams the scheduled re-sequence found out of their origins' order (#2994). Tags: mode (<c>declare</c>,
  /// which stored them, or <c>dry_run</c>, which only counted).
  /// </summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  public PassiveCounter<long> ReceivedStreamResequenceOutOfOrder { get; }

  /// <summary>Perspective rewinds the scheduled received-stream re-sequence declared (#2994).</summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  public PassiveCounter<long> ReceivedStreamResequenceDeclared { get; }

  /// <summary>
  /// Received streams the scheduled re-sequence re-sequenced again with no new received event since their previous
  /// re-sequence (#3133). Tags: mode (<c>declare</c> or <c>dry_run</c>).
  /// </summary>
  /// <remarks>
  /// A re-sequenced stream settles, so a steady rate here names streams that never do; the step logs each one as a
  /// warning the first time it repeats, and holds it once it passes
  /// <see cref="Whizbang.Core.Messaging.ReceivedStreamResequenceOptions.MaxRepeatsWithoutNewEvents"/>.
  /// </remarks>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.Guard.cs:AStreamReSequencedAgainWithNoNewReceivedEvents_IsCountedEachTime_AndWarnedOnceAsync</tests>
  public PassiveCounter<long> ReceivedStreamResequenceRepeats { get; }

  /// <summary>
  /// Received streams the scheduled re-sequence held instead of re-sequencing and rewinding them again, past
  /// <see cref="Whizbang.Core.Messaging.ReceivedStreamResequenceOptions.MaxRepeatsWithoutNewEvents"/> (#3133), counted on
  /// every pass that finds them. Tags: mode (<c>declare</c> or <c>dry_run</c>).
  /// </summary>
  /// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ReceivedStreamResequenceStepTests.Guard.cs:AHeldStream_IsCountedEveryPass_AndWarnedOnceWhenItIsFirstHeldAsync</tests>
  public PassiveCounter<long> ReceivedStreamResequenceHeld { get; }

  private long _replayOrderCatchUpRemainingValue;

  // Transitional (#2810): remove before 1.0, with the replay-order catch-up.
  /// <summary>
  /// Sets the cursors the replay-order catch-up's walk has still to read (#2810, transitional), reported on
  /// <c>whizbang.perspective.replay_order_catch_up.remaining</c>. Zero once the walk has read every cursor.
  /// </summary>
  /// <param name="remaining">The cursors left.</param>
  /// <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
  public void UpdateReplayOrderCatchUpRemaining(long remaining) => Interlocked.Exchange(ref _replayOrderCatchUpRemainingValue, remaining);

  /// <summary>Rewinds that threw. Tags: perspective_name.</summary>
  /// <remarks>
  /// Distinct from the generic <see cref="Errors"/> counter, which mixes every processing failure
  /// together and so cannot answer whether rewinds specifically are failing.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  public PassiveCounter<long> RewindsFailed { get; }

  /// <summary>
  /// Late events an ephemeral perspective dropped instead of rewinding for them, because no snapshot floor preceded them
  /// and the bodies a replay would read were reaped. Tags: perspective_name.
  /// </summary>
  /// <remarks>
  /// Each straggler is counted once: its work is retired when it is dropped, so no later claim finds it again (#1862).
  /// A rising count says late events are arriving outside the perspective's reorder window, which a snapshot cadence
  /// or grace period wide enough to cover them would turn back into rewinds.
  /// </remarks>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  public PassiveCounter<long> StragglersDropped { get; }

  /// <summary>
  /// #2601: queued perspective rows leased <see cref="Workers.PerspectiveWorkerOptions.LeasedWithoutFailureWarningAttempts"/>
  /// times or more with no failure recorded, each counted once per process. Tags: perspective_name.
  /// </summary>
  /// <remarks>
  /// A lease ends in an apply, which completes the row, or a failure, which the dead-letter bound counts. A row leased
  /// again and again with neither is one nothing runs, which the dead-letter bound never sees.
  /// </remarks>
  /// <docs>operations/workers/perspective-worker#rows-leased-without-a-failure</docs>
  public PassiveCounter<long> RowsLeasedWithoutFailure { get; }

  /// <summary>
  /// #2601: cursors of perspectives no service runs any more that the maintenance cycle removed, with their queued rows
  /// and snapshots.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#perspectives-no-longer-registered</docs>
  public PassiveCounter<long> UnregisteredCursorsRemoved { get; }

  /// <summary>
  /// Snapshots of a row with collectives that were due and not taken, because a collective of the row was in flight when
  /// the row was read, or moved before the row was written (#1963). Tags: perspective_name.
  /// </summary>
  /// <remarks>
  /// A deferred snapshot stays due, so the next apply of the stream takes it once its collectives are complete. A count
  /// that keeps rising for a perspective says its tenant's collectives are almost never at rest, and its rewinds start
  /// from older snapshots.
  /// </remarks>
  /// <docs>fundamentals/perspectives/snapshots#collectives</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:ALiveSnapshot_IsDeferred_WhenACollectiveOfTheRowIsInFlightBeforeTheReadAsync</tests>
  public PassiveCounter<long> SnapshotsDeferred { get; }

  /// <summary>
  /// Collective specs a rebuild or rewind folded into a row, by whether the replay compiled the spec for that fold or
  /// reused the form it compiled for an earlier row (#3048), and, reused, whether it reused the spec's values too
  /// (#3055). Tags: result (<c>compiled</c>, <c>reused</c>, <c>shared</c>).
  /// </summary>
  /// <remarks>
  /// A replay compiles each collective's predicate and setters once and reuses them for every row after the first, so
  /// over a rebuild <c>reused</c> grows with the rows and <c>compiled</c> with the collectives. A <c>compiled</c> count
  /// that keeps pace with <c>reused</c> says the replay's cache is smaller than the collectives one row folds
  /// (<c>CollectiveReplaySpecCacheCapacity</c>), and each fold pays the compile again. A <c>reused</c> fold of a row in
  /// the cohort still has the handler build that row's spec, so the row gets its own copy of the event's values; a
  /// <c>shared</c> fold is of a collective whose every value is immutable, so no row builds it again and every row
  /// folds the values it was compiled from.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#replay-compiles-each-collective-once</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:AReplay_CompilesEachCollectiveOnce_AndReusesIt_ForEveryRowAfterTheFirstAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplaySpecCacheTests.cs:ACollectiveSettingOnlyImmutableValues_IsBuiltOnce_AndItsValuesFoldEveryRowAsync</tests>
  public PassiveCounter<long> CollectiveReplaySpecs { get; }

  /// <summary>
  /// Collectives the rebuilds and rewinds of this process read, by whether the replay holds a payload of its own or the
  /// one another replay holds. Tags: result (<c>own</c>, <c>shared</c>).
  /// </summary>
  /// <remarks>
  /// Replays that run together hold one copy of each collective, so while many run <c>shared</c> grows and <c>own</c>
  /// stays near the number of collectives. An <c>own</c> count that keeps pace with the replays says the model's
  /// collectives set values a row could change in place (a list, a class), which each replay must hold its own copy of.
  /// </remarks>
  /// <docs>fundamentals/messaging/collective-events#replays-hold-one-copy-of-each-collective</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayEventsTests.cs:TheCounter_TellsCopiesReadFromCopiesSharedAsync</tests>
  public PassiveCounter<long> CollectiveReplayEvents { get; }

  /// <summary>
  /// Collectives recorded as lost (#3031): applied before stamping, so no stamp says which rows they reached, and their
  /// payload gone (their stream archived and the archive deleted, or purged, by an operator). Counted once each, when the
  /// first replay that meets one records it on its apply; that replay also raises the collective's one alert.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#a-collective-whose-payload-is-gone</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectivePayloadLossTests.cs:ACollectiveAppliedBeforeStamping_WhosePayloadIsGone_IsLeftOut_RecordedOnceNamingIt_AlertedAndCounted_AndTheRebuildReportsItAsync</tests>
  public PassiveCounter<long> CollectivesLost { get; }

  /// <summary>
  /// Cycles of the deleted-lives archive step (#3063), by <c>outcome</c>: <c>draining</c> when the cycle spent its budget
  /// and more deleted records may be waiting, else <c>done</c>. A step that keeps draining is falling behind.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesSqlTests.cs:TheStep_CountsEachCycle_ByWhetherItWasDrainingAsync</tests>
  public PassiveCounter<long> DeletedLivesArchiveCycles { get; }

  /// <summary>
  /// How many applies each rewind decided again after a history change (#3028 I3), by model. A rewind past
  /// <c>CollectiveDefaults.RedecisionWarnThreshold</c> also warns, naming its row.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveStampedReplayTests.cs:ARewindThatDecidesAgain_RecordsHowMany_AndWarnsNamingTheRow_AboveTheThresholdAsync</tests>
  public Histogram<long> CollectiveRedecisions { get; }

  /// <summary>
  /// Stamps the stamp prune deleted because their record's replay floor had passed them (#3028 D4): no replay of the record
  /// can start below the floor, so no replay folds them again.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:TheStep_RecordsTheStampsTotal_ThePrunableAndPruned_AndTheOldestHeldAgeAsync</tests>
  public PassiveCounter<long> CollectiveStampsPruned { get; }

  /// <summary>
  /// Operator purges of a collective's stream refused because an apply of the collective still needs it (#3028 D8), one per
  /// refused request. An archive deletion refused for the same reason is logged as a warning naming the applies.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync</tests>
  public PassiveCounter<long> CollectiveStreamPurgesRefused { get; }

  /// <summary>
  /// Applies whose collective's stream an operator purged anyway (<c>StreamPurgeRequest.ForceCollectiveLoss</c>), each
  /// recorded in the loss report (#3028 D8).
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#forcing-a-purge</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:AForcedPurge_RecordsALossReport_AndPurgesAsync</tests>
  public PassiveCounter<long> CollectiveStreamLossesForced { get; }

  private long _collectiveStampsTotalValue;
  private long _collectiveStampsPrunableValue;
  private long _collectiveStampsOldestHeldAgeSeconds;

  /// <summary>
  /// Sets the stamp gauges the stamp prune reads each cycle (#3028 bounds rows 8 and 9): the stamps' estimated total, the
  /// prunable stamps the cycle found (those it pruned and those it left in the stream it stopped in), and the age of the
  /// oldest apply still holding a stamp, in seconds (zero when none holds one). The age grows while floors do not advance.
  /// </summary>
  /// <param name="total">The stamps' estimated total.</param>
  /// <param name="prunable">The prunable stamps the cycle found.</param>
  /// <param name="oldestHeldAgeSeconds">The oldest held stamp's apply age, in seconds.</param>
  /// <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:TheStep_RecordsTheStampsTotal_ThePrunableAndPruned_AndTheOldestHeldAgeAsync</tests>
  public void SetCollectiveStamps(long total, long prunable, long oldestHeldAgeSeconds) {
    Interlocked.Exchange(ref _collectiveStampsTotalValue, total);
    Interlocked.Exchange(ref _collectiveStampsPrunableValue, prunable);
    Interlocked.Exchange(ref _collectiveStampsOldestHeldAgeSeconds, oldestHeldAgeSeconds);
  }

  /// <summary>
  /// Recorded collective applies whose recorded fingerprints differ from what today's code and defaults resolve (#3028
  /// addendum A.5), by kind: <c>options</c> (informational: the recorded coverage is used), <c>predicate</c> (a warning:
  /// recorded decisions stand, a re-decision uses today's predicate) or <c>setters</c> (a warning: the model is reported
  /// rebuild advised). Counted once per apply per process, the first time a replay folds it.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs</tests>
  public PassiveCounter<long> CollectiveFingerprintMismatches { get; }

  /// <summary>
  /// Records a recapture's delta decided again, by result: <c>added</c>, <c>dropped</c>, <c>unchanged</c> or
  /// <c>frozen</c> (below the replay floor, whose decision is final) (#3028 addendum A.6). A dry run counts too.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
  public PassiveCounter<long> CollectiveRecaptureRows { get; }

  /// <summary>Records the legacy settling pass settled (#3028 D5): its replay wrote them with their legacy applies stamped.</summary>
  /// <docs>fundamentals/messaging/collective-events#settling-legacy-applies</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs</tests>
  public PassiveCounter<long> CollectiveLegacySettledRows { get; }

  // Collective applies recorded before stamping and not settled yet, as the settling pass last counted them (#3028 D5).
  private long _collectiveLegacyUnsettledValue;

  /// <summary>Sets the gauge of collective applies recorded before stamping and not settled yet (#3028 D5).</summary>
  /// <param name="unsettled">The count the settling pass read.</param>
  /// <docs>fundamentals/messaging/collective-events#settling-legacy-applies</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveLegacySettlingTests.cs</tests>
  public void UpdateCollectiveLegacyUnsettled(long unsettled) => Interlocked.Exchange(ref _collectiveLegacyUnsettledValue, unsettled);

  /// <summary>Rewinds running right now (observable gauge).</summary>
  private long _rewindsInFlightValue;

  /// <summary>Records that a rewind has started and is now in flight.</summary>
  public void RewindStarted() => Interlocked.Increment(ref _rewindsInFlightValue);

  /// <summary>Records that a rewind has left flight, whether it completed or threw.</summary>
  public void RewindFinished() => Interlocked.Decrement(ref _rewindsInFlightValue);

  /// <summary>Rewind replay duration in milliseconds. Tags: perspective_name.</summary>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  public Histogram<double> RewindDuration { get; }

  /// <summary>Events replayed per rewind. Tags: perspective_name.</summary>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  public Histogram<int> RewindEventsReplayed { get; }

  /// <summary>Perspective events behind cursor when rewind triggered. Tags: perspective_name.</summary>
  /// <docs>fundamentals/perspectives/rewind#metrics</docs>
  public Histogram<int> RewindEventsBehind { get; }

  // Write-behind (#2247)

  /// <summary>
  /// Pairs a write-behind batch prepared on a model it held (a hit) or read from the database (a miss); the hit rate is
  /// hits over both. Tags: perspective_name, result (<c>hit</c> or <c>miss</c>).
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind-metrics</docs>
  public PassiveCounter<long> WriteBehindLookups { get; }

  /// <summary>Time from a model's first held batch to its flush, in milliseconds. Tags: reason.</summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind-metrics</docs>
  public Histogram<double> WriteBehindFlushLag { get; }

  /// <summary>
  /// Models flushed before their interval: over a bound, at the batch cap, for a sync wait, for a rewind, per-pair apply
  /// or drain that needs the row current, when a rebuild of the perspective starts, on request, or at stop. Tags: reason.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind-metrics</docs>
  public PassiveCounter<long> WriteBehindForcedFlushes { get; }

  /// <summary>Models dropped without a write because their rows' lease ran out before they could be flushed.</summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind-metrics</docs>
  public PassiveCounter<long> WriteBehindDropped { get; }

  private long _writeBehindModelsValue;
  private long _writeBehindBytesValue;

  /// <summary>Sets the write-behind cache's size, which the models and bytes gauges report.</summary>
  /// <param name="models">The models held.</param>
  /// <param name="bytes">The bytes they take.</param>
  /// <docs>fundamentals/perspectives/write-modes#write-behind-metrics</docs>
  public void SetWriteBehindSize(long models, long bytes) {
    Interlocked.Exchange(ref _writeBehindModelsValue, models);
    Interlocked.Exchange(ref _writeBehindBytesValue, bytes);
  }

  /// <summary>Initializes a new instance of the <see cref="PerspectiveMetrics"/> class.</summary>
  /// <param name="whizbangMetrics">The shared metrics factory providing the meter.</param>
  public PerspectiveMetrics(WhizbangMetrics whizbangMetrics) {
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    BatchDuration = meter.CreateHistogram<double>("whizbang.perspective.batch.duration", "ms", "Full PerspectiveWorker.ProcessChannelBatchAsync cycle");
    ClaimDuration = meter.CreateHistogram<double>("whizbang.perspective.claim.duration", "ms", "Time of one claim round trip, which acquires outbox, inbox and perspective work");
    EventLoadDuration = meter.CreateHistogram<double>("whizbang.perspective.event_load.duration", "ms", "GetEventsBetweenPolymorphicAsync query");
    RunnerDuration = meter.CreateHistogram<double>("whizbang.perspective.runner.duration", "ms", "IPerspectiveRunner execution per stream");
    CheckpointDuration = meter.CreateHistogram<double>("whizbang.perspective.checkpoint.duration", "ms", "GetPerspectiveCursorAsync");

    EventsProcessed = meter.CreatePassiveCounter<long>("whizbang.perspective.events_processed", description: "Events applied to perspectives");
    BatchesProcessed = meter.CreatePassiveCounter<long>("whizbang.perspective.batches_processed", description: "Batches completed");
    StreamsUpdated = meter.CreatePassiveCounter<long>("whizbang.perspective.streams_updated", description: "Unique streams updated");
    Errors = meter.CreatePassiveCounter<long>("whizbang.perspective.errors", description: "Processing errors");
    EmptyBatches = meter.CreatePassiveCounter<long>("whizbang.perspective.empty_batches", description: "Polling cycles with no work");
    ReadFailures = meter.CreatePassiveCounter<long>("whizbang.perspective.read_failures", description: "Rows a perspective could not read, by perspective and reason");
    PurgedEventsSkipped = meter.CreatePassiveCounter<long>("whizbang.perspective.purged_events_skipped", description: "Events skipped because their stream was purged, by perspective");
    DeletedEventsSkipped = meter.CreatePassiveCounter<long>("whizbang.perspective.deleted_events_skipped", description: "Events skipped because their stream's record was soft-deleted, by perspective");
    UndeleteConflicts = meter.CreatePassiveCounter<long>("whizbang.perspective.undelete_conflicts", description: "Undeletes refused because the stream already had a live record, by perspective");

    BatchWorkItems = meter.CreateHistogram<int>("whizbang.perspective.batch.work_items", description: "Work items claimed per batch");
    BatchEventCount = meter.CreateHistogram<int>("whizbang.perspective.batch.event_count", description: "Events loaded per batch");
    BatchStreamGroups = meter.CreateHistogram<int>("whizbang.perspective.batch.stream_groups", description: "Distinct streams per batch");

    meter.CreateObservableGauge("whizbang.perspective.pending_events",
      observeValue: () => Interlocked.Read(ref _pendingEventsValue),
      description: "Pending perspective events awaiting processing");
    PendingEventsRefreshFailures = meter.CreatePassiveCounter<long>("whizbang.perspective.pending_events_refresh_failures",
      description: "Refreshes of the pending events gauge whose statistics query failed, leaving the gauge at its last value");

    Rewinds = meter.CreatePassiveCounter<long>("whizbang.perspective.rewinds", description: "Rewind operations that completed");
    RewindsTriggered = meter.CreatePassiveCounter<long>("whizbang.perspective.rewinds_triggered", description: "Rewinds started");
    RewindsFailed = meter.CreatePassiveCounter<long>("whizbang.perspective.rewinds_failed", description: "Rewinds that threw");
    CursorGenerationMismatches = meter.CreatePassiveCounter<long>("whizbang.perspective.cursor_generation_mismatches",
      description: "Fetched work whose cursor generation was newer than the cursor the worker held");
    FlaggedRewindsCarried = meter.CreatePassiveCounter<long>("whizbang.perspective.flagged_rewinds_carried",
      description: "Rewind flags no queued work carried whose trigger was queued");
    FlaggedRewindsCleared = meter.CreatePassiveCounter<long>("whizbang.perspective.flagged_rewinds_cleared",
      description: "Rewind flags cleared because nothing at or after the trigger can be replayed");
    // Transitional (#2810): remove before 1.0, with the replay-order catch-up.
    ReplayOrderCatchUpOutOfOrder = meter.CreatePassiveCounter<long>("whizbang.perspective.replay_order_catch_up.out_of_order",
      description: "Cursors the replay-order catch-up found applied in an order other than the replay order");
    ReplayOrderCatchUpDeclared = meter.CreatePassiveCounter<long>("whizbang.perspective.replay_order_catch_up.declared",
      description: "Rewinds the replay-order catch-up declared");
    ReceivedStreamResequenceOutOfOrder = meter.CreatePassiveCounter<long>("whizbang.perspective.received_stream_resequence.out_of_order",
      description: "Received streams the scheduled re-sequence found out of their origins' order; tagged by mode (declare | dry_run)");
    ReceivedStreamResequenceDeclared = meter.CreatePassiveCounter<long>("whizbang.perspective.received_stream_resequence.declared",
      description: "Perspective rewinds the scheduled received-stream re-sequence declared");
    ReceivedStreamResequenceRepeats = meter.CreatePassiveCounter<long>("whizbang.perspective.received_stream_resequence.repeats",
      description: "Received streams re-sequenced again with no new received event since their previous re-sequence; tagged by mode");
    ReceivedStreamResequenceHeld = meter.CreatePassiveCounter<long>("whizbang.perspective.received_stream_resequence.held",
      description: "Received streams held instead of re-sequenced again, past the bound on repeats without new received events; tagged by mode");
    meter.CreateObservableGauge("whizbang.perspective.replay_order_catch_up.remaining",
      observeValue: () => Interlocked.Read(ref _replayOrderCatchUpRemainingValue),
      description: "Cursors the replay-order catch-up's walk has still to read");
    RewindRepeats = meter.CreatePassiveCounter<long>("whizbang.perspective.rewind_repeats",
      description: "Rewinds asked for again with the same trigger on an unchanged stream, settled without running");
    RepairRewindsDeferred = meter.CreatePassiveCounter<long>("whizbang.perspective.repair_rewinds_deferred",
      description: "Repair rewinds left pending for a later claim while the instance's budget of repair rewinds ran");
    StragglersDropped = meter.CreatePassiveCounter<long>("whizbang.perspective.stragglers_dropped",
      description: "Late events an ephemeral perspective dropped instead of rewinding for them");
    RowsLeasedWithoutFailure = meter.CreatePassiveCounter<long>("whizbang.perspective.rows_leased_without_failure",
      description: "Queued perspective rows leased past the warning bound with no failure recorded, each counted once per process");
    UnregisteredCursorsRemoved = meter.CreatePassiveCounter<long>("whizbang.perspective.unregistered_cursors_removed",
      description: "Cursors of perspectives no service runs that the maintenance cycle removed, with their queued rows and snapshots");
    SnapshotsDeferred = meter.CreatePassiveCounter<long>("whizbang.perspective.snapshots_deferred",
      description: "Due snapshots of a row with collectives not taken because a collective of the row was in flight");
    CollectiveReplaySpecs = meter.CreatePassiveCounter<long>("whizbang.perspective.collective_replay.specs",
      description: "Collective specs a replay folded into a row, by whether it compiled the spec, reused an earlier row's, or reused it with its immutable values");
    CollectiveReplaySpecs.Touch("result", ["compiled", "reused", "shared"]);
    CollectiveReplayEvents = meter.CreatePassiveCounter<long>("whizbang.perspective.collective_replay.events",
      description: "Collectives a replay read, by whether it holds a payload of its own or the one another replay holds");
    CollectiveReplayEvents.Touch("result", ["own", "shared"]);
    CollectiveRedecisions = meter.CreateHistogram<long>("whizbang.collective.redecisions_per_rewind", "{apply}",
      "Applies one rewind decided again after its row's history changed");
    CollectivesLost = meter.CreatePassiveCounter<long>("whizbang.perspective.collective_replay.collectives_lost",
      description: "Collectives applied before stamping whose payload is gone, recorded once each by the first replay that met them");
    DeletedLivesArchiveCycles = meter.CreatePassiveCounter<long>("whizbang.perspective.deleted_lives.archive_cycles",
      description: "Cycles of the deleted-lives archive step, by whether the cycle spent its budget (draining) or not (done)");
    DeletedLivesArchiveCycles.Touch("outcome", ["draining", "done"]);
    CollectiveStampsPruned = meter.CreatePassiveCounter<long>("whizbang.collective.stamps.pruned", "{stamp}",
      description: "Stamps the stamp prune deleted because their record's replay floor had passed them");
    CollectiveStreamPurgesRefused = meter.CreatePassiveCounter<long>("whizbang.collective.stream_purge_refused",
      description: "Operator purges of a collective's stream refused because an apply of the collective still needs it");
    CollectiveStreamLossesForced = meter.CreatePassiveCounter<long>("whizbang.collective.stream_purge_forced", "{apply}",
      description: "Applies whose collective's stream an operator purged anyway, each recorded in the loss report");
    meter.CreateObservableGauge("whizbang.collective.stamps.total",
      observeValue: () => Interlocked.Read(ref _collectiveStampsTotalValue), unit: "{stamp}",
      description: "Collective stamps held, as the planner estimates them");
    meter.CreateObservableGauge("whizbang.collective.stamps.prunable",
      observeValue: () => Interlocked.Read(ref _collectiveStampsPrunableValue), unit: "{stamp}",
      description: "Prunable stamps the last stamp-prune cycle found: those it pruned and those it left in the stream it stopped in");
    meter.CreateObservableGauge("whizbang.collective.stamps.oldest_above_floor_age",
      observeValue: () => Interlocked.Read(ref _collectiveStampsOldestHeldAgeSeconds), unit: "s",
      description: "Age of the oldest apply still holding a stamp; it grows while records' replay floors do not advance");
    CollectiveFingerprintMismatches = meter.CreatePassiveCounter<long>("whizbang.collective.apply.fingerprint_mismatch",
      description: "Recorded collective applies whose options, predicate or setters differ from today's, counted once per apply per process");
    CollectiveFingerprintMismatches.Touch("kind", ["options", "predicate", "setters"]);
    CollectiveRecaptureRows = meter.CreatePassiveCounter<long>("whizbang.collective.recapture.rows",
      description: "Records a recapture decided again, by result: added, dropped, unchanged or frozen");
    CollectiveRecaptureRows.Touch("result", ["added", "dropped", "unchanged", "frozen"]);
    CollectiveLegacySettledRows = meter.CreatePassiveCounter<long>("whizbang.collective.legacy.settled_rows",
      description: "Records the legacy settling pass wrote with their applies recorded before stamping settled");
    meter.CreateObservableGauge("whizbang.collective.legacy.unsettled_applies",
      observeValue: () => Interlocked.Read(ref _collectiveLegacyUnsettledValue),
      description: "Collective applies recorded before stamping and not settled yet");

    // Pinned at the concurrency limit means rewinds are queueing behind it, which no counter shows.
    meter.CreateObservableGauge("whizbang.perspective.rewinds_in_flight",
      observeValue: () => Interlocked.Read(ref _rewindsInFlightValue),
      description: "Rewinds running right now");
    RewindDuration = meter.CreateHistogram<double>("whizbang.perspective.rewind.duration", "ms", "Rewind replay duration");
    RewindEventsReplayed = meter.CreateHistogram<int>("whizbang.perspective.rewind.events_replayed", description: "Events replayed per rewind");
    RewindEventsBehind = meter.CreateHistogram<int>("whizbang.perspective.rewind.events_behind", description: "Events behind cursor when rewind triggered");

    WriteBehindLookups = meter.CreatePassiveCounter<long>("whizbang.perspective.write_behind.lookups",
      description: "Write-behind pairs prepared on a held model (hit) or a database read (miss)");
    WriteBehindFlushLag = meter.CreateHistogram<double>("whizbang.perspective.write_behind.flush_lag", "ms",
      "Time from a model's first held batch to its flush");
    WriteBehindForcedFlushes = meter.CreatePassiveCounter<long>("whizbang.perspective.write_behind.forced_flushes",
      description: "Held models flushed before their interval, by reason");
    WriteBehindDropped = meter.CreatePassiveCounter<long>("whizbang.perspective.write_behind.dropped",
      description: "Held models dropped unwritten: their lease ran out, or their partition's ownership moved on (#2556)");
    meter.CreateObservableGauge("whizbang.perspective.write_behind.models",
      observeValue: () => Interlocked.Read(ref _writeBehindModelsValue),
      description: "Models the write-behind cache holds");
    meter.CreateObservableGauge("whizbang.perspective.write_behind.bytes",
      observeValue: () => Interlocked.Read(ref _writeBehindBytesValue), unit: "By",
      description: "Bytes the write-behind cache's models take");
  }
}
