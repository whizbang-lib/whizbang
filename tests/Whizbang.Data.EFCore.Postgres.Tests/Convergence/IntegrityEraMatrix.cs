// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>What the matrix holds for one mechanism and one era.</summary>
internal enum MatrixCellKind {
  /// <summary>A test exercises the mechanism on data of the era.</summary>
  Test,

  /// <summary>The mechanism cannot meet the era, for the written reason.</summary>
  CannotOccur,

  /// <summary>Neither yet: a known gap, with what it leaves untested. The guard keeps the count from growing.</summary>
  Gap,
}

/// <summary>One cell of the era matrix.</summary>
/// <param name="Kind">Test, cannot occur, or gap.</param>
/// <param name="Text">For a test, its link (<c>tests/&lt;project&gt;/&lt;file&gt;.cs:&lt;method&gt;</c>, a convergence scenario
/// adding <c>#&lt;scenario&gt;</c>); otherwise the reason.</param>
internal sealed record MatrixCell(MatrixCellKind Kind, string Text);

/// <summary>
/// The era matrix (#3010): for every integrity mechanism and every historical data era, a test that exercises the one on
/// the other, or a written reason it cannot occur, or a recorded gap. The guard
/// (<see cref="IntegrityEraMatrixGuardTests"/>) fails when a mechanism or an era has no row, when a linked test does not
/// exist, and when the number of gaps grows.
/// </summary>
internal static class IntegrityEraMatrix {
  private const string P = "tests/Whizbang.Data.EFCore.Postgres.Tests/";
  private const string D = "tests/Whizbang.Data.Dapper.Postgres.Tests/";
  private const string CM = "tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/";
  private const string SCENARIO = P + "Convergence/ConvergenceScenarioTests.cs:" + nameof(ConvergenceScenarioTests.Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync) + "#";

  private const string BY_ID = "an exclusion names events by id and takes them out of every fold, whatever the era wrote around them";
  private const string RECEIVE_BOUNDARY_ONLY =
    "deduplication rows are read only at the receive boundary (store_inbox_messages); this mechanism reads the event stores";
  private const string POSITIONS_NOT_ORDER =
    "folds, windows and epochs key on each event's own position and id, never on its order within its stream";
  private const string NOT_VERSIONS = "it reads positions and ids, never stream versions";

  /// <summary>#3169: why the local rebuild meets no era: it reads the store as it stands and writes no integrity state.</summary>
  private const string LOCAL_ONLY =
    "a local rebuild refolds this service's own perspectives from the events it holds, whatever their origin, position or "
    + "id, and writes no integrity state (no digest, position, ledger row or seal), so no era changes what it does or what integrity sees";

  /// <summary>The number of gaps the matrix holds. Closing one lowers it; the guard fails when it grows.</summary>
  public const int KNOWN_GAPS = 0;

  private static MatrixCell T(string link) => new(MatrixCellKind.Test, link);

  private static MatrixCell S(string scenario) => new(MatrixCellKind.Test, SCENARIO + scenario);

  private static MatrixCell No(string because) => new(MatrixCellKind.CannotOccur, because);

  private static MatrixCell Gap(string what) => new(MatrixCellKind.Gap, what);

  private static MatrixCell Untested(IntegrityMechanism m, string era) => Gap($"{m} has no test against {era}");

  private const string ERA_RUN = P + "Convergence/IntegrityEraFixtureTests.cs:"
    + nameof(IntegrityEraFixtureTests.EachEra_RunThroughTheWholeEngine_ConvergesAsync) + "#";

  /// <summary>
  /// A gap closed by the era's run through the whole engine: every mechanism meets the era's fixture in one convergence run,
  /// which must converge. A cell with a focused test, or a reason it cannot occur, keeps it.
  /// </summary>
  private static MatrixCell _closeByEraRun(IntegrityEra era, MatrixCell cell) =>
    cell.Kind == MatrixCellKind.Gap && IntegrityEras.All.Single(d => d.Era == era).Fixture is not null
      ? new MatrixCell(MatrixCellKind.Test, ERA_RUN + era)
      : cell;

  /// <summary>Every row: an era's cells, one per mechanism.</summary>
  public static IReadOnlyDictionary<IntegrityEra, IReadOnlyDictionary<IntegrityMechanism, MatrixCell>> Rows { get; } = _rows();

  private static Dictionary<IntegrityEra, IReadOnlyDictionary<IntegrityMechanism, MatrixCell>> _rows() {
    var rows = new Dictionary<IntegrityEra, IReadOnlyDictionary<IntegrityMechanism, MatrixCell>>();
    void row(IntegrityEra era, MatrixCell folds, MatrixCell checkpoint, MatrixCell audit, MatrixCell repair, MatrixCell recheck,
        MatrixCell fill, MatrixCell placement, MatrixCell exclusion, MatrixCell? localRebuild = null) =>
      rows[era] = new Dictionary<IntegrityMechanism, MatrixCell> {
        [IntegrityMechanism.Folds] = _closeByEraRun(era, folds),
        [IntegrityMechanism.Checkpoint] = _closeByEraRun(era, checkpoint),
        [IntegrityMechanism.AuditSealAndReAnswer] = _closeByEraRun(era, audit),
        [IntegrityMechanism.RepairAndRedelivery] = _closeByEraRun(era, repair),
        [IntegrityMechanism.Recheck] = _closeByEraRun(era, recheck),
        [IntegrityMechanism.PositionFill] = _closeByEraRun(era, fill),
        [IntegrityMechanism.Placement] = _closeByEraRun(era, placement),
        [IntegrityMechanism.Exclusion] = _closeByEraRun(era, exclusion),
        [IntegrityMechanism.LocalRebuild] = localRebuild ?? No(LOCAL_ONLY),
      };
    MatrixCell[] untested(string era, params IntegrityMechanism[] mechanisms) => [.. mechanisms.Select(m => Untested(m, era))];

    row(IntegrityEra.CommitSequencesBeforeMigration197,
      No(POSITIONS_NOT_ORDER),
      No("the checkpoint announces the highest stamped position and counts stamped events; neither depends on order within a stream"),
      No(POSITIONS_NOT_ORDER + ", so an inverted pair lands where its stamps put it, on both sides alike"),
      Gap("a redelivered stream is stored in its origin's sequence order, so a pre-197 inversion is stored inverted (#2994)"),
      No(POSITIONS_NOT_ORDER),
      No("the fill copies each event's own position; the order the positions imply is the replay rule's concern (#2994)"),
      Gap("verified placement bounds an event by its neighbours' versions; #2994 says inverted stamps make it place nothing, never wrongly: untested"),
      No(BY_ID));

    row(IntegrityEra.ReceivedWithoutOriginStreamVersion,
      No("no fold reads the origin stream version: " + NOT_VERSIONS),
      No("the checkpoint " + NOT_VERSIONS),
      No("the compare " + NOT_VERSIONS),
      T(P + "TwoServiceRedeliveredEventOriginStreamVersionTests.cs:ARepairedEvent_IsStoredWithTheVersionTheOriginAppendedItAt_AsALiveOneIsAsync"),
      No("the re-check reads ledger rows and digests: " + NOT_VERSIONS),
      T(P + "OriginPositionFillSqlTests.cs:Fill_WhereTheOriginVersionAlreadyPlacedTheEvent_RewindsNothingAsync"),
      Gap("verified placement bounds an event between neighbours by stream version; neighbours with no origin stream version are untested"),
      No(BY_ID));

    row(IntegrityEra.ReceivedWithoutOriginPosition,
      T(P + "UnsequencedReceivedDigestSqlTests.cs:ByStream_FoldsOnlyTheOriginsSequencelessEventsOfTheNamedStreams_AsTheDigestFoldsDoAsync"),
      T(P + "IntegrityCheckpointReceptorTests.cs:AShortWindow_TheEventsHeldWithoutASequenceCanFill_IsNoGapAsync"),
      T(P + "OriginPositionFillE2ETests.cs:UnpositionedHistory_HoldsTheSealAndTheCut_UntilTheFillAsksTheOrigin_ThenTheAuditConfirmsAndTheCutProceedsAsync"),
      T(P + "RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventWithTheOriginButNoSequence_TakesOnlyTheSequenceAsync"),
      Gap("the re-check of a ledger row whose events the consumer holds without positions is untested"),
      T(P + "OriginPositionFillSqlTests.cs:Fill_FillsOnlyNullPositions_AndNeverOverwritesAsync"),
      No("placement acts only on events the origin answers unknown; an event the origin still holds is positioned by the fill"),
      T(P + "CutWaitsForOriginPositionSqlTests.cs:Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync"));

    row(IntegrityEra.LegacyCompositeChildIds,
      S("legacy-children-placed-under-their-legacy-ids"),
      No("a legacy child is held without a position, which the checkpoint counts as it counts any (era ReceivedWithoutOriginPosition)"),
      S("legacy-children-beside-an-excluded-duplicate"),
      Gap("a redelivery of a stream whose children the consumer holds under legacy ids stores the origin's copies beside them; only the #2818 rule that follows is tested"),
      Gap("the re-check of a window holding legacy children is untested"),
      T(P + "OriginPositionFillSqlTests.cs:Step_SendsEveryEventHeldFromTheOriginUnderThePrefixOfEachUnknownAnswer_AndLeavesOutAPrefixAtTheBoundAsync"),
      T(P + "LegacyChildPlacementE2ETests.cs:TheNullGapShape_AnsweredUnknownThreeTimes_IsPlacedChildByChildOnTheNextDailyAskAsync"),
      S("legacy-children-beside-an-excluded-duplicate"));

    row(IntegrityEra.PurgedBeforePositionsKept,
      T(P + "VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync"),
      Gap("the checkpoint's count over a range holding events purged without positions is untested"),
      S("purged-before-positions-kept"),
      Gap("a purged stream cannot be redelivered; the refusal is tested only for purges since migration 1175"),
      T(P + "VerifiedPlacementSqlTests.cs:Settlement_ReadsTheStoreOnlyForAWindowedTypeRecheckWithARequestId_AndOnlyWithAStoreAsync"),
      T(P + "VerifiedPlacementSqlTests.cs:ThePositionAsk_PassesAPlacedEvent_SoItIsNotReportedForAnOperatorAgainAsync"),
      T(P + "TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync"),
      Gap("an operator's exclusion of an event its origin answered unknown removes nothing from the origin's side (#2979): untested"));

    row(IntegrityEra.ObjectArchivesBeforePositionsKept,
      T(D + "ObjectArchivedCarriedEventsTests.cs:Index_AReceivedEventArchivedToAnObjectWithoutItsPosition_IsPlacedInItsClosedWindowOnceTheOriginAnswersAsync"),
      Gap("the checkpoint over history archived to objects that await their position index is untested"),
      Gap("the audit over a window holding objects that await their position index is untested"),
      T(P + "RedeliveryArchiveReadThroughTests.cs:Ordinary_ANamedStreamWhoseArchiveAwaitsItsPositions_IsCarriedOnlyInPartAsync"),
      Gap("the re-check of a row over objects awaiting their index is untested"),
      T(D + "ArchivedEventPositionsTests.cs:PositionsOf_WhileObjectsAwaitTheirPositions_AnEventNotFoundIsNotPlacedYet_NotUnknownAsync"),
      T(D + "ArchivedEventPositionsTests.cs:PositionsOf_WhileObjectsAwaitTheirPositions_ALegacyChildIdIsStillPlaced_AndOnlyAnEventFoundNowhereWaitsAsync"),
      Gap("an exclusion of an event archived to an unindexed object is untested"));

    row(IntegrityEra.StreamsArchivedBeforeHistoryArrived,
      Gap("#2969: the consumer's windowed fold of a stream archived here counts none of its carried events: untested"),
      Gap("the checkpoint's count over a stream archived here before its history arrived is untested"),
      T(P + "ArchivedPartialWindowLedgerRowSqlTests.cs:Floor_TheRowPinsTheSealAtZero_UntilTheRecheckProvesItAsync"),
      S("stream-archived-before-its-history-arrived"),
      T(P + "IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_AGivenUpRowOnAStreamArchivedHere_TheAuditKeepsReReporting_IsHealedByItsStoredDigestAsync"),
      Gap("events the consumer archived without their origin's position are placed as carried events; the fill's ask of them is untested"),
      No("placement acts on events the consumer holds and the origin cannot position; an event the consumer never received has nothing to place"),
      Gap("an exclusion of an event of a stream archived here is untested"));

    row(IntegrityEra.DeduplicationRowsPastRetention,
      No(RECEIVE_BOUNDARY_ONLY), No(RECEIVE_BOUNDARY_ONLY), No(RECEIVE_BOUNDARY_ONLY),
      S("seal-re-answer-older-than-the-deduplication-window"),
      No(RECEIVE_BOUNDARY_ONLY), No(RECEIVE_BOUNDARY_ONLY), No(RECEIVE_BOUNDARY_ONLY), No(RECEIVE_BOUNDARY_ONLY));

    row(IntegrityEra.IntegrityExcludedDuplicates,
      T(P + "IntegrityExcludedFoldTests.cs:TheEpochFold_LeavesOutAnExcludedEventAsync"),
      T(P + "IntegrityExclusionCheckpointTests.cs:AnExcludedEventTheCheckpointCounts_IsNotAGap_WhetherHeldOrPendingAsync"),
      T(P + "SealAdvancesBelowGapSqlTests.cs:Floor_LeavesOutAGapWhoseStoredEventsAnOperatorExcludedAsync"),
      T(P + "IntegrityExclusionSqlTests.cs:Exclude_TakesTheEventOutOfItsDigestEpochAndHeldFold_RecordsWhereTheOriginHoldsIt_AndForgetsItsLedgerRowsAsync"),
      Gap("the re-check of a ledger row whose window holds an excluded duplicate is untested"),
      T(P + "OriginPositionFillSqlTests.UnknownResolution.cs:AnAnswerAfterTheBound_ExcludesThePhantomAndRecordsNoUnknownAgain_AndAPhantomWithNoCopyIsReportedAsync"),
      S("legacy-children-beside-an-excluded-duplicate"),
      T(P + "OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync"));

    row(IntegrityEra.WrittenHereUnderAnotherOrigin,
      T(P + "WrittenHereOriginRestorationSqlTests.cs:Restore_ReturnsTheSealedEpochItLeft_ToTheStoreAsync"),
      Gap("the checkpoint's count with events written here stored under another origin is untested"),
      T(P + "IntegrityManifestReceptorTests.WrittenHere.cs:ManifestReceptor_AnAnswerThatNamesEventsHeldAsReceivedFromHere_ReturnsThemToTheLocalLaneAsync"),
      T(P + "RedeliveredOriginAdoptionSqlTests.cs:Adopt_AnEventWhoseFirstHopNamesThisService_IsRefusedAndStaysLocalAsync"),
      T(P + "TwoServiceWrittenHereProofTests.cs:Recheck_AnEventTheOriginHoldsAsReceivedFromHere_IsReturnedToTheLocalLane_AndTheSurplusClearsAsync"),
      T(P + "WrittenHereOriginRestorationSqlTests.cs:Restore_CleansTheBookkeepingTheRowsPolluted_AndNoOtherAsync"),
      Gap("placement of an event written here but held as received without a position is untested"),
      T(P + "IntegrityExclusionSqlTests.cs:Exclude_RefusesOwnEventsEventsWrittenHereMissingAndSupersedingOnes_AndMarksTheRestAsync"));

    row(IntegrityEra.MisattributedOrigin,
      T(P + "MisattributedOriginCorrectionSqlTests.cs:Correct_ARowUnderAnOriginThatDoesNotOwnItsType_TakesTheOwner_AndItsDigestMovesLanesAsync"),
      Gap("the checkpoint's count with events recorded under an origin that does not own their type is untested"),
      Gap("the audit of an origin some of whose events are recorded under another origin is untested"),
      T(CM + "MisattributedOriginTests.cs:ForBundle_AnswersEachChildTypeAgainstTheBundlesOriginAsync"),
      T(P + "MisattributedOriginCorrectionSqlTests.cs:Correct_RefoldsTheWrongOriginsSealedEpoch_AndReArmsBothLanesAsync"),
      T(P + "OriginFirstHopCorrectionSqlTests.cs:Correct_ARowMovedToTheOwner_ReturnsToTheWriterItsFirstHopNames_AndForgetsTheOwnersUnknownAnswerAsync"),
      Gap("placement of an event asked of an origin that does not own it is untested"),
      Gap("an exclusion recorded under the wrong origin is untested"));

    row(IntegrityEra.OriginHistoryOnlyInArchive,
      T(P + "ArchivedHistoryWindowSqlTests.cs:ASettledHead_ReachesHistoryOnlyAnArchiveHolds_AndTheWindowCountsItAsync"),
      T(P + "ThreeServiceTwoOriginsTests.cs:AnOriginThatArchivedEveryStreamItHolds_IsSealedPastTheHistoryItAnnouncedAsync"),
      T(P + "ThreeServiceArchivedRedeliveryTests.cs:AnArchivedEventTheOriginCanNoLongerRead_StaysADeficit_AndTheSealNeverPassesItAsync"),
      T(P + "ThreeServiceArchivedRedeliveryTests.cs:AConsumerMissingPartOfAStreamTheOriginArchived_IsRepairedFromTheArchive_AndItsSealPassesItAsync"),
      T(P + "TwoServiceLaneSplitRealShapeTests.cs:AStreamArchivedWholeAtTheOrigin_SplitAcrossItsLanes_ReturnsTheConsumersEventsAndHealsAsync"),
      T(P + "OriginPositionFillSqlTests.cs:PositionsOf_AnswersStamped_Unstamped_Archived_AndUnknownAsync"),
      T(P + "LegacyCompositeChildPositionSqlTests.Correspondence.cs:PositionsOf_AnArchivedAndAnUnstampedCopy_AreAnsweredWithTheirStatesAsync"),
      T(P + "IntegrityExclusionSqlTests.cs:PositionsOf_NamesTheBucketOfAnArchivedEventAsync"));

    const string noOrigin = "an event stored with no origin is asked of no origin, so it is never positioned or placed by one";
    var receivedWithoutOrigin = untested("events stored with no origin", IntegrityMechanism.Folds, IntegrityMechanism.Checkpoint,
      IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.Recheck, IntegrityMechanism.Exclusion);
    row(IntegrityEra.ReceivedWithoutOrigin,
      receivedWithoutOrigin[0], receivedWithoutOrigin[1], receivedWithoutOrigin[2],
      T(P + "RedeliveredOriginAdoptionSqlTests.cs:Adopt_EventsStoredWithoutAnOrigin_TakeTheBundlesOriginAndSequencesAsync"),
      receivedWithoutOrigin[3], No(noOrigin), No(noOrigin), receivedWithoutOrigin[4]);

    var uncarried = untested("history cut before cuts carried their digest", IntegrityMechanism.Checkpoint,
      IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery, IntegrityMechanism.Recheck,
      IntegrityMechanism.PositionFill, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.ArchivedBeforeCutsCarriedDigest,
      T(P + "CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync"),
      uncarried[0], uncarried[1], uncarried[2], uncarried[3], uncarried[4], uncarried[5], uncarried[6]);

    var unmarked = untested("streams purged before purge markers were kept", IntegrityMechanism.Folds, IntegrityMechanism.Checkpoint,
      IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery, IntegrityMechanism.Recheck,
      IntegrityMechanism.PositionFill, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.PurgedBeforeMarkersKept, unmarked[0], unmarked[1], unmarked[2], unmarked[3], unmarked[4], unmarked[5], unmarked[6], unmarked[7]);

    row(IntegrityEra.ReceivedStreamsOutOfOriginOrder,
      No(POSITIONS_NOT_ORDER), No(POSITIONS_NOT_ORDER), No(POSITIONS_NOT_ORDER),
      Gap("a redelivered stream is stored by origin sequence; the re-sequencer's agreement with it is #2994's rule, untested here"),
      No(POSITIONS_NOT_ORDER),
      Gap("the fill reorders the streams it positions (#2544); its order rule is #2994's, untested against a stream already out of order"),
      Gap("verified placement bounds by stream version; a received stream stored out of its origin's order is untested (#2994)"),
      No(BY_ID));

    var undeclaredSuperseding = untested("superseding history stored before its declaration", IntegrityMechanism.Folds,
      IntegrityMechanism.Checkpoint, IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery,
      IntegrityMechanism.Recheck, IntegrityMechanism.PositionFill, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.SupersedingHistoryBeforeDeclaration, undeclaredSuperseding[0], undeclaredSuperseding[1], undeclaredSuperseding[2],
      undeclaredSuperseding[3], undeclaredSuperseding[4], undeclaredSuperseding[5], undeclaredSuperseding[6], undeclaredSuperseding[7]);

    var placeless = untested("superseding events stored before their places were recorded", IntegrityMechanism.Folds,
      IntegrityMechanism.Checkpoint, IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery,
      IntegrityMechanism.Recheck, IntegrityMechanism.PositionFill, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.SupersedingPlacesBeforeMigration461, placeless[0], placeless[1], placeless[2], placeless[3], placeless[4],
      placeless[5], placeless[6], placeless[7]);

    var undeclaredEphemeral = untested("ephemeral history stored before its declaration", IntegrityMechanism.Folds,
      IntegrityMechanism.Checkpoint, IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery,
      IntegrityMechanism.Recheck, IntegrityMechanism.PositionFill, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.EphemeralHistoryBeforeDeclaration, undeclaredEphemeral[0], undeclaredEphemeral[1], undeclaredEphemeral[2],
      undeclaredEphemeral[3], undeclaredEphemeral[4], undeclaredEphemeral[5], undeclaredEphemeral[6], undeclaredEphemeral[7]);

    const string noLifecycle = "it does not read lifecycle rows";
    row(IntegrityEra.StreamsBeforeLifecycleRows,
      No("the folds read the event store and the digests; " + noLifecycle),
      No("the checkpoint counts stamped events; " + noLifecycle),
      Gap("the audit's archived-here paths read the lifecycle row; a stream with none is untested"),
      Gap("an archive refusal reads the lifecycle row, so a repair of a stream with none is never refused: untested"),
      Gap("the re-check's archived-stream proof reads the lifecycle row; a stream with none is untested"),
      No("the fill asks by event; " + noLifecycle),
      No("placement reads digests, positions and the origin's answers; " + noLifecycle),
      No(BY_ID));

    var laneless = untested("stream digests folded before id lanes were kept", IntegrityMechanism.Folds,
      IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery, IntegrityMechanism.Recheck,
      IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.DigestsBeforeIdLanes,
      laneless[0], No("the checkpoint counts events; it reads no digest"), laneless[1], laneless[2], laneless[3],
      No("the fill asks by event; it reads no digest"), laneless[4], laneless[5]);

    var split = untested("an origin holding a consumer's events under the consumer's lane", IntegrityMechanism.Folds,
      IntegrityMechanism.Checkpoint, IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery,
      IntegrityMechanism.PositionFill, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.OriginLaneSplitByEarlierRepair,
      split[0], split[1], split[2], split[3],
      T(P + "TwoServiceLaneSplitRealShapeTests.cs:AStreamArchivedWholeAtTheOrigin_SplitAcrossItsLanes_ReturnsTheConsumersEventsAndHealsAsync"),
      split[4], split[5], split[6]);

    var doubled = untested("a stream restored after roll-off under the restore before 1255", IntegrityMechanism.AuditSealAndReAnswer,
      IntegrityMechanism.RepairAndRedelivery, IntegrityMechanism.Recheck, IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.RestoredAfterRollOffUnderTheLegacyUncarry,
      T(P + "CutsCarryTheirDigestSqlTests.DoubledBuckets.cs:AMarkedBucket_IsRecomputedFromTheStreamsEvents_AndVerifiedBeforeItIsWrittenAsync"),
      No("the checkpoint counts events; it reads no digest"), doubled[0], doubled[1], doubled[2],
      No("the fill asks by event; it reads no digest"), doubled[3], doubled[4]);

    var unpositioned = untested("received events cut without positions and restored under the restore before 1255",
      IntegrityMechanism.AuditSealAndReAnswer, IntegrityMechanism.RepairAndRedelivery, IntegrityMechanism.Recheck,
      IntegrityMechanism.Placement, IntegrityMechanism.Exclusion);
    row(IntegrityEra.ReceivedUnpositionedArchivedThenRestoredUnderTheLegacyUncarry,
      T(P + "CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ADoubledEventCutWithoutItsPosition_IsGivenBackFromTheOpenWindow_NotFromTheEpochItsPositionNowNamesAsync"),
      No("the checkpoint counts events; it reads no digest"), unpositioned[0], unpositioned[1], unpositioned[2],
      No("the fill asks by event; it reads no digest"), unpositioned[3], unpositioned[4]);

    // #3163: every mechanism the whole engine runs meets the sibling in one run, which must pin the pair at it, named.
    var sibling = T(P + "Convergence/ConvergenceSiblingIdTests.cs:"
      + nameof(ConvergenceSiblingIdTests.ASiblingIdAtTheOriginsPosition_WithoutASiblingMatch_PinsThePairAtIt_AndSealsOverNothingAsync));
    const string positioned = "the sibling is held with the origin's position, which it ";
    row(IntegrityEra.ReceivedUnderASiblingId,
      sibling,
      No("the checkpoint counts the origin's positions; the sibling sits at one, so it is counted as the origin counts it"),
      sibling, sibling, sibling,
      No(positioned + "received with, so the fill never asks for it"),
      No(positioned + "received with; placement acts only on events held without one"),
      sibling);

    return rows;
  }
}
