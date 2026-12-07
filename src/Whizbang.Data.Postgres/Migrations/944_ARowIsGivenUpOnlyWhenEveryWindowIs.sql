-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 944_ARowIsGivenUpOnlyWhenEveryWindowIs.sql
-- Date: 2026-12-06
-- Description: A ledger row is healed and given up on window by window: a window whose gap closed leaves the row, a
--              window an answer covered is given up on by itself, and the row is given up on only when every window it
--              holds is (#2861, after 943).
--
--              Before, an answer that covered one window of a row joining several marked nothing (the row's whole
--              window was not covered), so the drain asked for that window again on every pass; and an answer that
--              covered them all marked the whole row even when one window's gap had closed in the meantime.
--
--              1. _wh_integrity_parts_marked (new): the given-up marks of a row's windows after an answer that brought
--                 nothing: each window the answer covered is marked, the others keep theirs.
--              2. wh_integrity_record_bundle_answer_with_heals: 935's, copied whole with the delta. Before any mark, each
--                 window of a per-stream row joining several comparisons, of a bucket the bundle carried whole with
--                 every event present, is folded over itself (935's fold) against the origin digest its comparison
--                 reported (943); a window that matches leaves the row with its deficit, and a row every window of
--                 which matched is removed as healed. Then an unchanged row that holds its windows gives up on each
--                 window the answer covered, and is marked (and returned as marked) only when every window it holds is
--                 given up on. A row without windows (no window, a type lane, or one stamped before 942) is marked as
--                 before.
--              3. wh_integrity_mark_unhealable_covered_batch: 935's, copied whole with the same delta, for the reconcile.
--              4. wh_integrity_claim_ledger_recheck_rearming: 881's, copied whole with the delta: a row re-armed after its
--                 back-off clears every window's mark too, so it is asked again over all of them.
--
--              The repair attempts and the exhausted mark stay the row's: the drain asks for the row's whole window, so
--              an exhausted row has had every window asked for. Every caller keeps its name and result, so a release
--              still running during a rolling deploy reaches the rules through its calls.
--
--              Number 944: 943 is this branch's.
--
-- Reversal: reversible (the down file restores 935's two functions and 881's claim and drops the helper; the windows'
--           marks stay as they are, read by nothing)
-- Dependencies: 357 (_wh_integrity_answer_covers), 881 (wh_integrity_claim_ledger_recheck_rearming, copied with the delta
--               above), 935 (wh_integrity_record_bundle_answer_with_heals, wh_integrity_mark_unhealable_covered_batch,
--               _wh_integrity_window_matches_origin, copied with the delta above), 943 (the windows' digests and marks,
--               _wh_integrity_parts_keep, _wh_integrity_every_part_marked)
-- Objects: _wh_integrity_parts_marked, wh_integrity_record_bundle_answer_with_heals,
--          wh_integrity_mark_unhealable_covered_batch, wh_integrity_claim_ledger_recheck_rearming
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_parts_marked: the windows of a row an answer gives up on (944).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_parts_marked');

-- The given-up marks of the row's windows after an answer that brought nothing: each window the answer covered
-- (_wh_integrity_answer_covers over the window's bounds) is marked at p_now unless it already was; with the row's named
-- missing event in the answer and the row's window one comparison's, every window is. NULL when the row holds no
-- windows. Reads the row by its primary key.
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_parts_marked(
  p_origin_service_id   UUID,
  p_tenant_scope        TEXT,
  p_event_type          TEXT,
  p_stream_id           UUID,
  p_answer_window_known BOOLEAN,
  p_answer_from         BIGINT,
  p_answer_to           BIGINT,
  p_event_ids           UUID[],
  p_now                 TIMESTAMPTZ
) RETURNS TIMESTAMPTZ[]
LANGUAGE sql STABLE
AS $$
  SELECT (SELECT array_agg(CASE WHEN x.m IS NULL
                                 AND (__SCHEMA__._wh_integrity_answer_covers(
                                        p_answer_window_known, p_answer_from, p_answer_to, x.f, x.u, NULL, NULL)
                                      OR (l.window_lo IS NOT NULL AND l.missing_event_id IS NOT NULL
                                          AND l.missing_event_id = ANY(COALESCE(p_event_ids, ARRAY[]::uuid[]))))
                                THEN p_now ELSE x.m END ORDER BY x.o)
          FROM unnest(l.window_parts_from, l.window_parts_until, l.window_parts_unhealable_at)
                 WITH ORDINALITY AS x(f, u, m, o))
  FROM __SCHEMA__.wh_integrity_ledger l
  WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p_tenant_scope
    AND l.event_type = p_event_type AND l.stream_id = p_stream_id
    AND COALESCE(cardinality(l.window_parts_from), 0) > 0;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_parts_marked(UUID, TEXT, TEXT, UUID, BOOLEAN, BIGINT, BIGINT, UUID[], TIMESTAMPTZ) IS
'944 (#2861): the given-up marks of a row''s windows after an answer that brought nothing: each window the answer covered is marked at p_now unless it already was (every window when the answer carried the row''s named missing event and its window is one comparison''s); NULL when the row holds no windows. Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_record_bundle_answer_with_heals: 935's, copied whole with the 944 delta (each window healed and given up
-- on by itself).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_bundle_answer_with_heals');

-- What a committed redelivery bundle answered, judged when its children commit. Per (stream, tenant, type) bucket:
-- the bundle's events the event store already held, those it did not (the bundle stores them), those the inbox
-- refused to restore because the stream was truncated here (252), and the present events the bundle could give an
-- origin or an origin sequence (the reconcile adopts them). A bucket keyed by a child the store holds takes the
-- stored event's key; one keyed by a child it does not takes the inbox row's, normalized as every digest fold keys
-- it. A child known to neither is counted in the row with NULL keys. marked says why this call marked the bucket
-- unhealable: refused_truncated (always), unchanged (every child was present or refused and none adoptable). 383
-- (#2211): a bundle that changed nothing and says the window it answered also marks the type lane (the empty stream) of
-- each (tenant, type) it carried whose whole-type request was awaiting its answer, when that window covered the one the
-- request asked for, and returns that row with zero counts, so a whole-type request whose answer brings nothing new is
-- not granted again. 410 (#2149): a stream the bundle names in p_partial_streams (it carried only part of the
-- stream's answer: the rest is in another bundle, on another page of the origin's selection, or beyond the origin's cap)
-- is answered but its bucket is never marked unchanged, and the type lane of a (tenant, type) with such a stream in the
-- bundle is not marked either, whatever window the bundle claims. 431 (#2311): a bundle that says more of its answer
-- follows (p_answer_continues) and changed nothing leaves the type lanes it carried awaiting the rest of the answer, so
-- only the answer's last bundle can mark one, and only when no bundle before it brought anything (such a bundle answers
-- the type lane, and an answered type lane is no longer awaiting, so it cannot be marked). 530 (#2340, #2341): a bundle
-- that names its answer (p_answer_id, p_bundle_index, and on the answer's last bundle p_bundle_count) is judged with
-- the rest of its answer, whatever order the bundles commit in. A bundle of an answer to a request for named streams
-- (p_answers_whole_type false) neither answers nor marks a type lane. A bundle of a whole-type answer records itself in
-- wh_integrity_answer_progress; one that brought something answers its type lanes at once, one that changed nothing
-- leaves them waiting, and the bundle that completes the count answers every type lane the answer carried and no bundle
-- answered, and marks those the answer as a whole covered (the union of its bundles' windows) and the last bundle did
-- not carry in part. A bundle that names no answer is judged as 431 judged it. 798 (#2699): before a row is marked, a
-- row compared over the whole history (no window) is folded again: when this service's stored digest of its bucket
-- (the stream, or every stream of the type for a type lane) equals the origin digest the row recorded, the gap had
-- closed before the answer came, and the row is removed as healed instead. Only a bucket the bundle carried whole
-- with every event present is folded (a type lane: every event of its (tenant, type) in the bundle, or a type lane a
-- completed whole-type answer settles). healed says the row was removed: true when it was still open (one close),
-- false when a mark had already closed it, NULL when not healed.
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
-- <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
-- <docs>resilience/stream-integrity#a-whole-type-answer-that-brings-nothing-stops-the-asking</docs>
-- <docs>resilience/stream-integrity#a-whole-type-answer-is-judged-as-a-whole</docs>
-- <docs>resilience/stream-integrity#a-whole-type-answer-is-judged-once-all-of-it-is-in</docs>
-- <docs>resilience/stream-integrity#only-a-whole-type-answer-marks-the-type-lane</docs>
-- <docs>resilience/stream-integrity#an-answer-heals-a-gap-already-closed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ClearsThePending_AndTheBucketWaitsForTheNextComparisonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ABundleWhoseEventsWereAllStoredAlready_MarksTheBucketAtCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ChildrenTheBundleJustBrought_AreAbsentAtCommit_ThoughAReconcileAfterTheyAreStoredFindsThemPresentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_AStoredEventWithoutItsOrigin_IsLeftForTheReconcile_NotMarkedAtCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:RecordBundleAnswer_ASecondCallOnTheConnection_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:RecordBundleAnswer_AfterTheSessionIsReset_WritesNothingToTheSystemCatalogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RedeliveryBundleCatalogChurnSqlTests.cs:RecordBundleAnswer_TwiceInOneTransaction_AnswersEachBundleForItsOwnEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityBundleAnswerPlanShapeTests.cs:RecordBundleAnswer_UnderAGenericPlan_FindsTheCoveredLedgerRowsByPrimaryKey_NotALedgerScanAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityBundleAnswerPlanShapeTests.cs:RecordBundleAnswer_LocksTheRowsItWrites_InPrimaryKeyOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityBundleAnswerPlanShapeTests.cs:RecordBundleAnswer_ARowAlreadyAnswered_IsNotRewrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityBundleAnswerPlanShapeTests.cs:RecordBundleAnswer_ARowWithItsAnswerPending_IsStillAnsweredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs:RecordBundleAnswer_AWindowedAnswer_LeavesAWholeHistoryBucketRepairable_ButAnsweredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs:RecordBundleAnswer_AWholeHistoryAnswerThatStoredNothing_MarksAWholeHistoryBucketAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs:RecordBundleAnswer_AWindowedBucket_IsMarkedOnlyByAnAnswerThatCoversItsWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs:RecordBundleAnswer_AnAnswerCarryingTheNamedMissingEvent_MarksHoweverNarrowItsWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_AnAnswerThatStoredNothing_CoveringTheTypeLanesRequest_MarksTheTypeLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_AnAnswerThatStoredSomething_LeavesTheTypeLaneRepairableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_AnAnswerNarrowerThanTheTypeLanesRequest_LeavesItRepairableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_ATypeLaneWithNoRequestedWindow_IsMarkedOnlyByAWholeHistoryAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_AnotherTypesLane_IsNotMarkedByThisTypesAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_ATypeLaneNotAwaitingAnAnswer_IsNotMarkedByAnotherRequestsAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:RecordBundleAnswer_AnAnswerThatDoesNotSayItsWindow_LeavesTheTypeLaneRepairableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.PartialStreams.cs:RecordBundleAnswer_AStreamTheBundleCarriedOnlyInPart_IsAnsweredButStaysRepairableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.PartialStreams.cs:RecordBundleAnswer_AnotherStreamCarriedInPart_DoesNotStopTheMarkOfAStreamCarriedWholeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.PartialStreams.cs:RecordBundleAnswer_ABundleThatCarriedAStreamOfTheTypeInPart_LeavesTheTypeLaneRepairableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.WholeAnswer.cs:RecordBundleAnswer_AMultiBundleAnswerWhoseFirstBundleChangedNothing_DoesNotMarkTheTypeLaneBeforeItsLastBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.WholeAnswer.cs:RecordBundleAnswer_AMultiBundleAnswerThatChangedNothingAnywhere_MarksTheTypeLaneOnItsLastBundleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.WholeAnswer.cs:RecordBundleAnswer_AnEarlierBundleThatStoredSomething_LeavesTheTypeLaneUnmarkedByTheLastAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_ANamedStreamAnswerThatChangedNothing_LeavesAWaitingWholeTypeLaneUnmarkedAndWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_ANamedStreamAnswerThatBroughtSomething_LeavesAWaitingWholeTypeLaneWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AMultiBundleNamedStreamAnswerThatChangedNothing_NeverMarksTheTypeLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AOneBundleWholeTypeAnswerThatChangedNothing_MarksTheTypeLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AWholeTypeAnswerThatChangedNothing_MarksTheTypeLaneOnlyOnceAllItsBundlesAreInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AWholeTypeAnswerWithABundleThatBroughtSomething_NeverMarksTheTypeLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AnAnswerWhoseBundlesCarryDifferentScopes_MarksEveryTenantsLaneOnlyOnceAllOfItIsInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AnAnswerThatBroughtSomethingForOneTenant_MarksOnlyTheOtherTenantsLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_ABundleCommittedTwice_DoesNotStandInForAMissingOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AnAnswerWithABundleNeverCommitted_LeavesTheTypeLaneWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_PagesThatEachAnswerPartOfTheWindow_AreJudgedByTheWindowTheyAnsweredTogetherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AnAnswerThatCoveredLessThanTheRequest_AnswersTheTypeLaneWithoutMarkingItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_ALastBundleThatCarriedAStreamInPart_LeavesTheTypeLaneUnmarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AnEarlierBundleThatCarriedAStreamInPart_StillLetsTheWholeAnswerMarkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_AnAnswerLeftIncompleteForADay_IsForgottenWhenAnotherAnswerStartsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.AnswerParts.cs:RecordBundleAnswer_ConcurrentBundlesOfOneAnswer_JudgeTheAnswerOnceBothHaveCommittedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_AWholeTypeRowWhoseEventsAreStoredHere_IsHealedByAnAnswerThatBringsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_AWholeTypeAnswerJudgedOnceAllOfItIsIn_HealsTheTypeLaneItSettlesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_AWholeTypeRowWhoseLocalFoldDiffers_IsStillMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_APerStreamRowComparedOverTheWholeHistory_IsHealedWhenItsFoldMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_ARowAlreadyMarked_IsHealedWhenItsFoldMatches_WithoutClosingItTwiceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_ARowWithAWindow_IsNotHealedByTheWholeHistoryFoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_ABucketTheAnswerBroughtAnEventFor_IsNotHealedAtCommitAsync</tests>
-- <docs>resilience/stream-integrity#a-windowed-gap-already-closed-is-healed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_AWindowedRowWhoseGapAlreadyClosed_IsHealedNotMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_AWindowedRowWhoseWindowFoldDiffers_IsStillMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_ARowWhoseWindowJoinsTwoComparisons_IsNotFoldedByEitherDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_TheNamedMissingEventOfOneComparison_DoesNotMarkARowWhoseWindowJoinsTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_TheNamedMissingEventOfARowWithOneComparisonsWindow_StillMarksItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:RecordBundleAnswer_ARedeliveryOfOneWindowsStoredSlice_DoesNotMarkABucketThatDivergedInTwoAsync</tests>
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_OneWindowHealsWhileTheOtherIsMarked_InOneAnswerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_with_heals(
  p_origin_service_id UUID,
  p_event_ids         UUID[],
  p_commit_sequences  BIGINT[],
  p_now               TIMESTAMPTZ,
  p_answer_window_known BOOLEAN DEFAULT false,
  p_answer_from       BIGINT DEFAULT NULL,
  p_answer_to         BIGINT DEFAULT NULL,
  p_partial_streams   UUID[] DEFAULT NULL,
  p_answer_continues  BOOLEAN DEFAULT false,
  p_answer_id         UUID DEFAULT NULL,
  p_bundle_index      INTEGER DEFAULT NULL,
  p_bundle_count      INTEGER DEFAULT NULL,
  p_answers_whole_type BOOLEAN DEFAULT false
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, absent_count INTEGER,
                refused_truncated_count INTEGER, adoptable_count INTEGER, marked TEXT, healed BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_local_service_id UUID;
  v_adoptable        BOOLEAN;
  v_children         INTEGER;
  v_present          INTEGER;
  v_refused          INTEGER;
  v_adoptable_count  INTEGER;
  v_unchanged        BOOLEAN;
  -- 369: the bundle's children, one element per distinct event, in parallel arrays (was a temporary table).
  v_w_streams        UUID[];
  v_w_tenants        TEXT[];
  v_w_types          TEXT[];
  v_w_present        BOOLEAN[];
  v_w_refused        BOOLEAN[];
  v_w_adoptable      BOOLEAN[];
  v_key_tenants      TEXT[];
  v_key_types        TEXT[];
  v_key_streams      UUID[];
  v_mark_tenants     TEXT[];
  v_mark_types       TEXT[];
  v_mark_streams     UUID[];
  v_mark_reasons     TEXT[];
  -- 383 (#2211): the type lanes of the bundle's (tenant, type)s whose whole-type request was awaiting its answer.
  v_lane_tenants     TEXT[];
  v_lane_types       TEXT[];
  -- 530 (#2340, #2341): the bundle names its answer (v_tracked), which is to a whole-type request (v_whole); the
  -- answer's progress as this call leaves it, and, when this call completes the answer, the type lanes it settles.
  v_tracked          BOOLEAN;
  v_whole            BOOLEAN;
  v_complete         BOOLEAN := false;
  v_bl_tenants       TEXT[];
  v_bl_types         TEXT[];
  v_bl_states        TEXT[];
  v_p_count          INTEGER;
  v_p_in             INTEGER[];
  v_p_known          BOOLEAN;
  v_p_from           BIGINT;
  v_p_to             BIGINT;
  v_p_tenants        TEXT[];
  v_p_types          TEXT[];
  v_p_states         TEXT[];
  v_done_tenants     TEXT[];
  v_done_types       TEXT[];
  v_done_marks       BOOLEAN[];
  -- 798 (#2699): the rows found healed when folded again, and those this call removed (with whether each was open).
  v_heal_tenants     TEXT[];
  v_heal_types       TEXT[];
  v_heal_streams     UUID[];
  v_cured_tenants    TEXT[];
  v_cured_types      TEXT[];
  v_cured_streams    UUID[];
  v_cured_open       BOOLEAN[];
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_commit_sequences) THEN
    RAISE EXCEPTION 'wh_integrity_record_bundle_answer_with_heals: % event ids but % commit sequences',
      cardinality(p_event_ids), cardinality(p_commit_sequences);
  END IF;

  -- The emit chain's normalization (087), as the reconcile applies it: the local service and the empty id adopt nothing.
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;
  v_adoptable := p_origin_service_id IS NOT NULL
    AND p_origin_service_id <> __EMPTY_UUID__::uuid
    AND p_origin_service_id IS DISTINCT FROM v_local_service_id;

  -- 369: the children are gathered into arrays, with the bundle's totals, by one statement. The temporary working
  -- table this replaced (320, kept per connection by 321) was dropped by every session reset, and a pooled connection
  -- is reset each time it is handed out, so in practice it was created again on almost every call: catalog rows written
  -- and deleted, an invalidation for every other session of the database, a fresh plan for each statement that read it,
  -- and, because the table's identity changed, new statement-statistics entries on every call.
  SELECT array_agg(w.sid), array_agg(w.tenant), array_agg(w.etype),
         array_agg(w.present), array_agg(w.refused), array_agg(w.adoptable),
         COUNT(*), COUNT(*) FILTER (WHERE w.present), COUNT(*) FILTER (WHERE w.refused), COUNT(*) FILTER (WHERE w.adoptable)
  INTO v_w_streams, v_w_tenants, v_w_types, v_w_present, v_w_refused, v_w_adoptable,
       v_children, v_present, v_refused, v_adoptable_count
  FROM (
    SELECT
      COALESCE(es.stream_id, i.stream_id) AS sid,
      CASE WHEN es.event_id IS NOT NULL THEN COALESCE(es.scope ->> 't', '')
           WHEN i.message_id IS NOT NULL THEN COALESCE(i.scope ->> 't', '') END AS tenant,
      CASE WHEN es.event_id IS NOT NULL THEN es.event_type::text
           WHEN i.message_id IS NOT NULL THEN __SCHEMA__.normalize_event_type(i.message_type) END AS etype,
      es.event_id IS NOT NULL AS present,
      es.event_id IS NULL AND COALESCE(ist.error = __REPAIR_REFUSED_TRUNCATED__, false) AS refused,
      es.event_id IS NOT NULL AND v_adoptable AND (
        es.origin_service_id IS NULL
        OR (es.origin_service_id = p_origin_service_id AND es.origin_commit_sequence IS NULL AND COALESCE(m.seq, 0) > 0))
        AS adoptable
    FROM (SELECT DISTINCT ON (u.eid) u.eid, u.seq FROM unnest(p_event_ids, p_commit_sequences) AS u(eid, seq) ORDER BY u.eid) m
    LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
    LEFT JOIN __SCHEMA__.wh_inbox i ON i.message_id = m.eid AND es.event_id IS NULL
    LEFT JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = i.message_id
  ) w;
  v_unchanged := v_children > 0 AND v_present + v_refused >= v_children AND v_adoptable_count = 0;

  -- 530 (#2340): a bundle of a whole-type answer is judged with the rest of its answer. Its bundles can ride several
  -- broker sessions (one per stream, or one per scope), so they commit in any order, and the bundle that says it is the
  -- last can commit first. Each bundle records the (tenant, type)s it carried in the answer's progress row: answered (it
  -- brought something, so it answers their type lanes now), unmarkable (it is the answer's last bundle and carried a
  -- stream of the type in part, or it found none of the type's events present), or unchanged. The row is locked by its
  -- upsert, before any ledger row, so two bundles of one answer are judged one after the other and exactly one of them
  -- sees the count complete. 530 (#2341): a bundle of an answer to named streams keeps no progress: it marks no type lane.
  v_tracked := p_answer_id IS NOT NULL AND p_bundle_index IS NOT NULL;
  v_whole := v_tracked AND COALESCE(p_answers_whole_type, false);
  IF v_whole THEN
    SELECT array_agg(g.tenant_scope), array_agg(g.event_type), array_agg(g.state)
    INTO v_bl_tenants, v_bl_types, v_bl_states
    FROM (SELECT r.tenant_scope, r.event_type,
                 CASE WHEN NOT v_unchanged THEN 'answered'
                      WHEN NOT bool_or(r.present)
                        OR (p_bundle_count IS NOT NULL
                            AND bool_or(r.stream_id = ANY(COALESCE(p_partial_streams, ARRAY[]::uuid[])))) THEN 'unmarkable'
                      ELSE 'unchanged' END AS state
          FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present) AS r(stream_id, tenant_scope, event_type, present)
          WHERE r.stream_id IS NOT NULL AND r.stream_id <> __EMPTY_UUID__::uuid
          GROUP BY r.tenant_scope, r.event_type) g;

    -- A bundle recorded before (a redelivered copy) adds nothing: the answer is counted by distinct places.
    INSERT INTO __SCHEMA__.wh_integrity_answer_progress AS p
      (origin_service_id, answer_id, bundle_count, bundles_in, window_known, answer_from, answer_to,
       lane_tenants, lane_types, lane_states, last_touched)
    VALUES (p_origin_service_id, p_answer_id, p_bundle_count, ARRAY[p_bundle_index], COALESCE(p_answer_window_known, false),
            p_answer_from, p_answer_to, COALESCE(v_bl_tenants, ARRAY[]::text[]), COALESCE(v_bl_types, ARRAY[]::text[]),
            COALESCE(v_bl_states, ARRAY[]::text[]), p_now)
    ON CONFLICT (origin_service_id, answer_id) DO UPDATE
    SET bundle_count = COALESCE(p.bundle_count, EXCLUDED.bundle_count),
        bundles_in   = CASE WHEN p_bundle_index = ANY(p.bundles_in) THEN p.bundles_in ELSE p.bundles_in || p_bundle_index END,
        window_known = p.window_known AND EXCLUDED.window_known,
        -- The answer covers the union of its bundles' windows: a backfill window's pages are contiguous, and every
        -- bundle of an ordinary answer echoes the same window. NULL is unbounded.
        answer_from  = CASE WHEN p.answer_from IS NULL OR EXCLUDED.answer_from IS NULL THEN NULL
                            ELSE LEAST(p.answer_from, EXCLUDED.answer_from) END,
        answer_to    = CASE WHEN p.answer_to IS NULL OR EXCLUDED.answer_to IS NULL THEN NULL
                            ELSE GREATEST(p.answer_to, EXCLUDED.answer_to) END,
        lane_tenants = CASE WHEN p_bundle_index = ANY(p.bundles_in) THEN p.lane_tenants ELSE p.lane_tenants || EXCLUDED.lane_tenants END,
        lane_types   = CASE WHEN p_bundle_index = ANY(p.bundles_in) THEN p.lane_types ELSE p.lane_types || EXCLUDED.lane_types END,
        lane_states  = CASE WHEN p_bundle_index = ANY(p.bundles_in) THEN p.lane_states ELSE p.lane_states || EXCLUDED.lane_states END,
        last_touched = EXCLUDED.last_touched
    RETURNING p.bundle_count, p.bundles_in, p.window_known, p.answer_from, p.answer_to,
              p.lane_tenants, p.lane_types, p.lane_states
    INTO v_p_count, v_p_in, v_p_known, v_p_from, v_p_to, v_p_tenants, v_p_types, v_p_states;

    v_complete := v_p_count IS NOT NULL AND cardinality(v_p_in) >= v_p_count;
    IF v_complete THEN
      -- The answer is in. Its type lanes no bundle answered are settled now; those it never carried in part (in its last
      -- bundle) and always found present may be marked.
      SELECT array_agg(g.tenant_scope), array_agg(g.event_type), array_agg(g.markable)
      INTO v_done_tenants, v_done_types, v_done_marks
      FROM (SELECT t.tenant_scope, t.event_type, NOT bool_or(t.state = 'unmarkable') AS markable
            FROM unnest(v_p_tenants, v_p_types, v_p_states) AS t(tenant_scope, event_type, state)
            GROUP BY t.tenant_scope, t.event_type
            HAVING NOT bool_or(t.state = 'answered')) g;
      DELETE FROM __SCHEMA__.wh_integrity_answer_progress p
      WHERE p.origin_service_id = p_origin_service_id AND p.answer_id = p_answer_id;
    END IF;

    -- An answer whose bundles stopped coming (expired at the broker, or lost) can never complete; its type lanes wait
    -- out their answer timeout and are asked for again. Its progress is forgotten a day after its last bundle.
    DELETE FROM __SCHEMA__.wh_integrity_answer_progress p WHERE p.last_touched < p_now - interval '1 day';
  END IF;

  -- 333 (#2093): the covered keys, each bucket once with its stream and once with the empty id (its type lane), are
  -- collected into arrays first, so each key is one primary key probe of the ledger.
  SELECT array_agg(k.tenant_scope), array_agg(k.event_type), array_agg(k.sid)
  INTO v_key_tenants, v_key_types, v_key_streams
  FROM (SELECT DISTINCT r.tenant_scope, r.event_type, ks.sid
        FROM unnest(v_w_streams, v_w_tenants, v_w_types) AS r(stream_id, tenant_scope, event_type)
        CROSS JOIN LATERAL (VALUES (r.stream_id), (__EMPTY_UUID__::uuid)) AS ks(sid)
        WHERE r.stream_id IS NOT NULL) k;

  -- 530 (#2340): the type lanes the completed answer settles are written below too, so they are locked with the rest,
  -- in one primary key order.
  IF v_complete THEN
    SELECT array_agg(k.tenant_scope), array_agg(k.event_type), array_agg(k.sid)
    INTO v_key_tenants, v_key_types, v_key_streams
    FROM (SELECT b.tenant_scope, b.event_type, b.sid
          FROM unnest(v_key_tenants, v_key_types, v_key_streams) AS b(tenant_scope, event_type, sid)
          UNION
          SELECT d.tenant_scope, d.event_type, __EMPTY_UUID__::uuid
          FROM unnest(v_done_tenants, v_done_types) AS d(tenant_scope, event_type)) k;
  END IF;

  -- 333 (#2093): the ledger rows either statement below may write are locked first, in primary key order, so two
  -- bundles that cover the same type lanes or buckets queue on them in one order instead of deadlocking (the joins
  -- below visit them in whatever order their plans choose). Rows neither statement will write are not locked.
  PERFORM COUNT(*) FROM (
    SELECT 1
    FROM unnest(v_key_tenants, v_key_types, v_key_streams) AS b(tenant_scope, event_type, sid)
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = p_origin_service_id
     AND l.tenant_scope = b.tenant_scope AND l.event_type = b.event_type AND l.stream_id = b.sid
    WHERE l.answered_at IS NULL OR l.answer_pending_until IS NOT NULL
       OR (l.stream_id <> __EMPTY_UUID__::uuid AND l.unhealable_at IS NULL)
    ORDER BY l.tenant_scope, l.event_type, l.stream_id
    FOR UPDATE OF l
  ) locked;

  -- 383 (#2211): which of the bundle's type lanes had a whole-type request (a bulk backfill or a checkpoint gap) awaiting
  -- its answer, read before the answer below clears the wait. Only those can be marked: a bundle answering a request for
  -- named streams says nothing about the rest of the type. Read from the rows the statement above locked.
  SELECT array_agg(l.tenant_scope), array_agg(l.event_type)
  INTO v_lane_tenants, v_lane_types
  FROM unnest(v_key_tenants, v_key_types, v_key_streams) AS b(tenant_scope, event_type, sid)
  JOIN __SCHEMA__.wh_integrity_ledger l
    ON l.origin_service_id = p_origin_service_id
   AND l.tenant_scope = b.tenant_scope AND l.event_type = b.event_type AND l.stream_id = b.sid
  WHERE b.sid = __EMPTY_UUID__::uuid AND l.answer_pending_until IS NOT NULL AND l.unhealable_at IS NULL;

  -- The answer landed: every bucket the bundle covered stops waiting, and its type lane too. 431 (#2311): except a type
  -- lane, when the bundle changed nothing and more of its answer follows; the type lane waits for the rest.
  -- 333 (#2093): matched on all four primary key columns by equality; a row already answered with no answer pending
  -- is not rewritten (answered_at is read only as set or not set, and the type lane row is shared by every bundle of
  -- its type).
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET answer_pending_until = NULL,
      answered_at          = p_now,
      last_touched         = p_now
  FROM unnest(v_key_tenants, v_key_types, v_key_streams) AS b(tenant_scope, event_type, sid)
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = b.tenant_scope AND l.event_type = b.event_type AND l.stream_id = b.sid
    AND (l.answered_at IS NULL OR l.answer_pending_until IS NOT NULL)
    AND (b.sid <> __EMPTY_UUID__::uuid
         -- A bundle that names no answer: as 431.
         OR (NOT v_tracked AND NOT (v_unchanged AND COALESCE(p_answer_continues, false)))
         -- 530 (#2340): a bundle of a whole-type answer that brought something answers its type lanes now, and the
         -- bundle that completes the answer answers the ones it settles. 530 (#2341): an answer to named streams, none.
         OR (v_whole AND NOT v_unchanged)
         OR (v_complete AND EXISTS (SELECT 1 FROM unnest(v_done_tenants, v_done_types) AS d(tenant_scope, event_type)
                                    WHERE d.tenant_scope = b.tenant_scope AND d.event_type = b.event_type)));

  -- The buckets to mark, collected the same way (333, #2093): a refused bucket, and every bucket of a bundle that
  -- changed nothing. 383 (#2211): and, for a bundle that changed nothing and says the window it answered, the type
  -- lane of each (tenant, type) it carried whose whole-type request was awaiting this answer; the marking below holds it
  -- to the window that request asked for.
  SELECT array_agg(t.tenant_scope), array_agg(t.event_type), array_agg(t.stream_id), array_agg(t.reason)
  INTO v_mark_tenants, v_mark_types, v_mark_streams, v_mark_reasons
  FROM (
    SELECT g.tenant_scope, g.event_type, g.stream_id,
           CASE WHEN g.refused > 0 THEN 'refused_truncated' ELSE 'unchanged' END AS reason
    FROM (SELECT r.stream_id, r.tenant_scope, r.event_type,
                 COUNT(*) FILTER (WHERE r.present) AS present, COUNT(*) FILTER (WHERE r.refused) AS refused
          FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present, v_w_refused)
                 AS r(stream_id, tenant_scope, event_type, present, refused)
          WHERE r.stream_id IS NOT NULL
          GROUP BY r.stream_id, r.tenant_scope, r.event_type) g
    WHERE g.refused > 0
       OR (v_unchanged AND g.present > 0 AND NOT (g.stream_id = ANY(COALESCE(p_partial_streams, ARRAY[]::uuid[]))))
    UNION ALL
    SELECT DISTINCT r.tenant_scope, r.event_type, __EMPTY_UUID__::uuid, 'unchanged'
    FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present) AS r(stream_id, tenant_scope, event_type, present)
    WHERE NOT v_tracked AND v_unchanged AND p_answer_window_known AND r.present AND r.stream_id IS NOT NULL
      -- 431 (#2311): only the answer's last bundle can show the whole answer brought nothing.
      AND NOT COALESCE(p_answer_continues, false)
      AND r.stream_id <> __EMPTY_UUID__::uuid
      AND EXISTS (SELECT 1 FROM unnest(v_lane_tenants, v_lane_types) AS p(tenant_scope, event_type)
                  WHERE p.tenant_scope = r.tenant_scope AND p.event_type = r.event_type)
      -- 410 (#2149): a bundle that carried a stream of the type only in part has not shown the type has nothing missing.
      AND NOT EXISTS (SELECT 1 FROM unnest(v_w_streams, v_w_tenants, v_w_types) AS x(stream_id, tenant_scope, event_type)
                      WHERE x.stream_id = ANY(COALESCE(p_partial_streams, ARRAY[]::uuid[]))
                        AND x.tenant_scope = r.tenant_scope AND x.event_type = r.event_type)
    UNION ALL
    -- 530 (#2340): the completed whole-type answer marks each type lane it settles that brought nothing, was carried
    -- whole and was awaiting it; the marking below holds it to the union of the answer's windows.
    SELECT d.tenant_scope, d.event_type, __EMPTY_UUID__::uuid, 'unchanged'
    FROM unnest(v_done_tenants, v_done_types, v_done_marks) AS d(tenant_scope, event_type, markable)
    WHERE v_complete AND d.markable AND v_p_known
      AND EXISTS (SELECT 1 FROM unnest(v_lane_tenants, v_lane_types) AS p(tenant_scope, event_type)
                  WHERE p.tenant_scope = d.tenant_scope AND p.event_type = d.event_type)
  ) t;

  -- 798 (#2699): before any row is marked, a row compared over the whole history is folded again. The answer brought
  -- nothing new for its bucket; when this service's stored digest of the bucket now equals the origin digest the row
  -- recorded, the gap closed before the answer came (ordinary delivery, or a checkpoint that overtook data still in
  -- transit), and marking it would leave it open for good. Only buckets the bundle carried whole with every event present
  -- are folded, and a type lane only when every event of its (tenant, type) in the bundle was present, or when the
  -- completed whole-type answer settles it; a row with a window recorded the digest of its window, which this fold does
  -- not measure. Found by primary key, as the rows above. 935 (#2861): a per-stream row with a window whose origin digest
  -- is known (934) is folded over its window instead, and healed the same way when that fold equals it; a row whose
  -- window digest is not known (its window joins several comparisons) is not folded.
  SELECT array_agg(c.tenant_scope), array_agg(c.event_type), array_agg(c.stream_id)
  INTO v_heal_tenants, v_heal_types, v_heal_streams
  FROM (
    SELECT l.tenant_scope, l.event_type, l.stream_id
    FROM (SELECT r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype
          FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present) AS r(stream_id, tenant_scope, event_type, present)
          WHERE r.stream_id IS NOT NULL AND r.stream_id <> __EMPTY_UUID__::uuid
            AND NOT (r.stream_id = ANY(COALESCE(p_partial_streams, ARRAY[]::uuid[])))
          GROUP BY r.stream_id, r.tenant_scope, r.event_type
          HAVING bool_and(r.present)
          UNION
          SELECT __EMPTY_UUID__::uuid, g.tenant_scope, g.event_type
          FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present) AS g(stream_id, tenant_scope, event_type, present)
          WHERE g.stream_id IS NOT NULL AND g.stream_id <> __EMPTY_UUID__::uuid
          GROUP BY g.tenant_scope, g.event_type
          HAVING bool_and(g.present) AND NOT bool_or(g.stream_id = ANY(COALESCE(p_partial_streams, ARRAY[]::uuid[])))
          UNION
          SELECT __EMPTY_UUID__::uuid, d.tenant_scope, d.event_type
          FROM unnest(v_done_tenants, v_done_types) AS d(tenant_scope, event_type)
          WHERE v_complete) k
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = p_origin_service_id
     AND l.tenant_scope = k.tenant AND l.event_type = k.etype AND l.stream_id = k.sid
    WHERE CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
               THEN __SCHEMA__._wh_integrity_local_matches_origin(
                      p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi)
               WHEN l.stream_id <> __EMPTY_UUID__::uuid AND l.window_lo IS NOT NULL AND l.window_hi IS NOT NULL
               THEN __SCHEMA__._wh_integrity_window_matches_origin(
                      p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
                      l.window_lo, l.window_hi)
               ELSE false END
  ) c;

  -- Only when a row was found: the rows are locked in primary key order first, as above, and removed as healed.
  IF v_heal_streams IS NOT NULL THEN
    PERFORM COUNT(*) FROM (
      SELECT 1
      FROM unnest(v_heal_tenants, v_heal_types, v_heal_streams) AS h(tenant_scope, event_type, sid)
      JOIN __SCHEMA__.wh_integrity_ledger l
        ON l.origin_service_id = p_origin_service_id
       AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
      ORDER BY l.tenant_scope, l.event_type, l.stream_id
      FOR UPDATE OF l
    ) cured_locked;

    WITH cured AS (
      DELETE FROM __SCHEMA__.wh_integrity_ledger l
      USING unnest(v_heal_tenants, v_heal_types, v_heal_streams) AS h(tenant_scope, event_type, sid)
      WHERE l.origin_service_id = p_origin_service_id
        AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
      RETURNING l.tenant_scope AS tenant, l.event_type AS etype, l.stream_id AS sid, l.unhealable_at IS NULL AS was_open
    )
    SELECT array_agg(c.tenant), array_agg(c.etype), array_agg(c.sid), array_agg(c.was_open)
    INTO v_cured_tenants, v_cured_types, v_cured_streams, v_cured_open
    FROM cured c;
  END IF;

  -- 944 (#2861): a row whose window joins several comparisons keeps each window's origin digest (943). Each window of a
  -- bucket the bundle carried whole with every event present is folded over itself; a window whose fold equals its
  -- origin digest had closed before the answer came and leaves the row, and a row every window of which closed is
  -- removed as healed. The row's window, deficit and window digest are then those of the windows left. Only a row still
  -- open: the lock above took every such row of the bundle in primary key order, so this takes no lock of its own (a
  -- row already given up on is healed by the re-check, window by window).
  WITH cand AS MATERIALIZED (
    SELECT l.tenant_scope, l.event_type, l.stream_id, true AS was_open,
           (SELECT array_agg(NOT COALESCE(__SCHEMA__._wh_integrity_window_matches_origin(
                     p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, x.f, x.u, x.olo, x.ohi), false)
                   ORDER BY x.o)
            FROM unnest(l.window_parts_from, l.window_parts_until, l.window_parts_origin_lo, l.window_parts_origin_hi)
                   WITH ORDINALITY AS x(f, u, olo, ohi, o)) AS keep
    FROM (SELECT r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype
          FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present) AS r(stream_id, tenant_scope, event_type, present)
          WHERE r.stream_id IS NOT NULL AND r.stream_id <> __EMPTY_UUID__::uuid
            AND NOT (r.stream_id = ANY(COALESCE(p_partial_streams, ARRAY[]::uuid[])))
          GROUP BY r.stream_id, r.tenant_scope, r.event_type
          HAVING bool_and(r.present)) k
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = p_origin_service_id
     AND l.tenant_scope = k.tenant AND l.event_type = k.etype AND l.stream_id = k.sid
    WHERE l.window_from IS NOT NULL AND l.window_until IS NOT NULL AND l.window_lo IS NULL
      AND l.unhealable_at IS NULL
      AND COALESCE(cardinality(l.window_parts_from), 0) > 0
  ),
  closed AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING cand c
    WHERE l.origin_service_id = p_origin_service_id
      AND l.tenant_scope = c.tenant_scope AND l.event_type = c.event_type AND l.stream_id = c.stream_id
      AND l.unhealable_at IS NULL
      AND NOT (true = ANY(c.keep))
    RETURNING l.tenant_scope AS tenant, l.event_type AS etype, l.stream_id AS sid, c.was_open
  ),
  narrowed AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_parts_from      = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_from, c.keep),
        window_parts_until     = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_until, c.keep),
        window_parts_deficit   = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_deficit, c.keep),
        window_parts_origin_lo = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_origin_lo, c.keep),
        window_parts_origin_hi = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_origin_hi, c.keep),
        window_parts_local_lo  = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_local_lo, c.keep),
        window_parts_local_hi  = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_local_hi, c.keep),
        window_parts_unhealable_at = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_unhealable_at, c.keep),
        window_from    = (SELECT min(x) FROM unnest(__SCHEMA__._wh_integrity_parts_keep(l.window_parts_from, c.keep)) AS x),
        window_until   = (SELECT max(x) FROM unnest(__SCHEMA__._wh_integrity_parts_keep(l.window_parts_until, c.keep)) AS x),
        -- One window left: its origin digest is the digest of the row's window.
        window_lo      = CASE WHEN cardinality(__SCHEMA__._wh_integrity_parts_keep(l.window_parts_from, c.keep)) = 1
                              THEN (__SCHEMA__._wh_integrity_parts_keep(l.window_parts_origin_lo, c.keep))[1] END,
        window_hi      = CASE WHEN cardinality(__SCHEMA__._wh_integrity_parts_keep(l.window_parts_from, c.keep)) = 1
                              THEN (__SCHEMA__._wh_integrity_parts_keep(l.window_parts_origin_hi, c.keep))[1] END,
        deficit_events = COALESCE((SELECT sum(x)::bigint
                                   FROM unnest(__SCHEMA__._wh_integrity_parts_keep(l.window_parts_deficit, c.keep)) AS x),
                                  l.deficit_events),
        last_touched   = p_now
    FROM cand c
    WHERE l.origin_service_id = p_origin_service_id
      AND l.tenant_scope = c.tenant_scope AND l.event_type = c.event_type AND l.stream_id = c.stream_id
      AND true = ANY(c.keep) AND false = ANY(c.keep)
    RETURNING l.stream_id
  )
  SELECT v_cured_tenants || COALESCE(array_agg(c.tenant), ARRAY[]::text[]),
         v_cured_types || COALESCE(array_agg(c.etype), ARRAY[]::text[]),
         v_cured_streams || COALESCE(array_agg(c.sid), ARRAY[]::uuid[]),
         v_cured_open || COALESCE(array_agg(c.was_open), ARRAY[]::boolean[])
  INTO v_cured_tenants, v_cured_types, v_cured_streams, v_cured_open
  FROM closed c;

  RETURN QUERY
  WITH buckets AS (
    SELECT r.stream_id AS sid, r.tenant_scope AS tenant, r.event_type AS etype,
           (COUNT(*) FILTER (WHERE r.present))::int AS present,
           (COUNT(*) FILTER (WHERE NOT r.present AND NOT r.refused))::int AS absent,
           (COUNT(*) FILTER (WHERE r.refused))::int AS refused,
           (COUNT(*) FILTER (WHERE r.adoptable))::int AS adoptable
    FROM unnest(v_w_streams, v_w_tenants, v_w_types, v_w_present, v_w_refused, v_w_adoptable)
           AS r(stream_id, tenant_scope, event_type, present, refused, adoptable)
    GROUP BY r.stream_id, r.tenant_scope, r.event_type
  ),
  marked_rows AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    -- 944 (#2861): an unchanged per-stream row that holds its windows (943) gives up on each window the answer covered,
    -- and is given up on itself only when every window it holds is; any other row is marked as before.
    SET window_parts_unhealable_at = CASE WHEN w.part_mode THEN w.marks ELSE l.window_parts_unhealable_at END,
        unhealable_at = CASE WHEN NOT w.part_mode THEN p_now
                             WHEN __SCHEMA__._wh_integrity_every_part_marked(l.window_parts_until, w.marks) THEN p_now
                             ELSE l.unhealable_at END,
        last_touched  = p_now
    FROM unnest(v_mark_tenants, v_mark_types, v_mark_streams, v_mark_reasons) AS t(tenant, etype, sid, reason)
    CROSS JOIN LATERAL (
      SELECT CASE WHEN t.reason = 'unchanged' AND t.sid <> __EMPTY_UUID__::uuid
                  THEN __SCHEMA__._wh_integrity_parts_marked(
                         p_origin_service_id, t.tenant, t.etype, t.sid, p_answer_window_known, p_answer_from, p_answer_to,
                         p_event_ids, p_now) END AS marks
    ) pm
    CROSS JOIN LATERAL (SELECT pm.marks IS NOT NULL AS part_mode, pm.marks) w
    WHERE l.origin_service_id = p_origin_service_id
      AND l.tenant_scope = t.tenant AND l.event_type = t.etype AND l.stream_id = t.sid
      AND l.unhealable_at IS NULL
      -- 357 (#2143): an unchanged bucket is marked only when the answer covered its deficit. A refusal is about the
      -- refused event itself, which no further request restores, so it marks whatever the window.
      AND (t.reason = 'refused_truncated'
           -- 530 (#2340): a type lane a completed answer settles is held to the window the whole answer covered.
           OR (v_complete AND t.sid = __EMPTY_UUID__::uuid
               AND __SCHEMA__._wh_integrity_answer_covers(v_p_known, v_p_from, v_p_to,
                                                          l.window_from, l.window_until, l.missing_event_id, NULL))
           -- 935 (#2861): the named missing event counts only for a row whose window is one comparison's.
           OR (NOT (v_complete AND t.sid = __EMPTY_UUID__::uuid)
               AND __SCHEMA__._wh_integrity_answer_covers(p_answer_window_known, p_answer_from, p_answer_to,
                                                          l.window_from, l.window_until,
                                                          CASE WHEN l.stream_id = __EMPTY_UUID__::uuid
                                                                 OR l.window_from IS NULL OR l.window_until IS NULL
                                                                 OR l.window_lo IS NOT NULL
                                                               THEN l.missing_event_id END,
                                                          p_event_ids)
           -- 944 (#2861): or, for a row that holds its windows, the answer covered one of them not yet given up on.
           OR (w.part_mode AND w.marks IS DISTINCT FROM l.window_parts_unhealable_at)))
    RETURNING l.tenant_scope AS tenant, l.event_type AS etype, l.stream_id AS sid, t.reason,
              l.unhealable_at IS NOT NULL AS row_marked
  )
  SELECT o.sid, o.tenant, o.etype, o.present, o.absent, o.refused, o.adoptable, o.reason, o.cured_open
  FROM (
    SELECT b.sid, b.tenant, b.etype, b.present, b.absent, b.refused, b.adoptable, m.reason, h.was_open AS cured_open
    FROM buckets b
    -- 944 (#2861): a row only some windows of which this call gave up on is not a marked bucket.
    LEFT JOIN (SELECT * FROM marked_rows WHERE row_marked) m ON m.sid = b.sid AND m.tenant = b.tenant AND m.etype = b.etype
    -- 798 (#2699): a bucket this call removed as healed.
    LEFT JOIN unnest(v_cured_tenants, v_cured_types, v_cured_streams, v_cured_open) AS h(tenant, etype, sid, was_open)
      ON h.sid = b.sid AND h.tenant = b.tenant AND h.etype = b.etype
    UNION ALL
    -- 383 (#2211): a type lane this call marked is returned with zero counts, so it is reported once like any marked
    -- bucket; the bundle's events are already counted on their own buckets.
    SELECT m.sid, m.tenant, m.etype, 0, 0, 0, 0, m.reason, NULL::boolean
    FROM marked_rows m
    WHERE m.sid = __EMPTY_UUID__::uuid
    UNION ALL
    -- 798 (#2699): a type lane this call removed as healed, with zero counts in the same way.
    SELECT h.sid, h.tenant, h.etype, 0, 0, 0, 0, NULL::text, h.was_open
    FROM unnest(v_cured_tenants, v_cured_types, v_cured_streams, v_cured_open) AS h(tenant, etype, sid, was_open)
    WHERE h.sid = __EMPTY_UUID__::uuid
  ) o
  ORDER BY o.sid, o.tenant, o.etype;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_with_heals(UUID, UUID[], BIGINT[], TIMESTAMPTZ, BOOLEAN, BIGINT, BIGINT, UUID[], BOOLEAN, UUID, INTEGER, INTEGER, BOOLEAN) IS
'944 (#2861): a per-stream row that holds its windows (943) folds each window the bundle carried whole and drops the windows that closed (removing the row when every one did), then gives up on each window the answer covered and on the row only when every window it holds is; a bucket only some windows of which were given up on is not returned as marked. 935 (#2861): a per-stream row with a window whose origin digest is known (window_lo, 934) is folded over its window before it is marked, and removed as healed when that fold equals it; a row whose window joins several comparisons is not folded; the row''s named missing event counts toward the mark only when its window is one comparison''s. 798 (#2699): before a row compared over the whole history is marked, this service''s stored digest of its bucket (the stream, or every stream of the type for a type lane) is folded again, and a row whose fold equals the origin digest it recorded is removed as healed instead (healed: true when it was still open, false when a mark had already closed it); only a bucket the bundle carried whole with every event present, or a type lane a completed whole-type answer settles, is folded. 530 (#2340, #2341): a bundle that names its answer (p_answer_id, p_bundle_index, and on the last bundle p_bundle_count) is judged with the rest of the answer, whatever order its bundles commit in: a bundle of an answer to named streams (p_answers_whole_type false) neither answers nor marks a type lane; a bundle of a whole-type answer is recorded in wh_integrity_answer_progress, answers its type lanes at once only when it brought something, and the bundle that completes the count answers every type lane of the answer no bundle answered and marks those the union of the answer''s windows covered, that were awaiting it and that its last bundle did not carry in part. A bundle that names no answer is judged as 431 judged it. 431 (#2311): a bundle that says more of its answer follows (p_answer_continues) and changed nothing neither answers nor marks the type lanes it carried, which keep waiting for the rest of the answer; only the answer''s last bundle marks a type lane, and a bundle that brought something answers it, so a later bundle of the answer cannot mark it. 410 (#2149): a stream named in p_partial_streams (carried by the bundle only in part) is answered but never marked unchanged, and the type lane of a (tenant, type) with such a stream in the bundle is not marked. 383 (#2211): a bundle that changed nothing and says its answered window also marks the type lane of each (tenant, type) it carried whose whole-type request was awaiting the answer, when that window covered the one the request asked for (stamped by wh_integrity_mark_answer_pending), and returns it with zero counts, so a whole-type request whose answer brings nothing new is not granted again. 369: the bundle''s children are gathered into arrays by one statement, with no temporary table, so a call on a freshly reset pooled connection writes nothing to the system catalog. 357 (#2143): a bucket of a bundle that changed nothing is marked unhealable only when the answer covered its deficit: the answered window (p_answer_from exclusive, p_answer_to inclusive) includes the row''s compared window, or the bundle carried the row''s named missing event; p_answer_window_known false (an origin or caller that does not say) marks as before. Other buckets are answered and stay repairable. 333 (#2093): the covered ledger rows are found by primary key (no ledger scan), and a row already answered with no answer pending is not rewritten. 320 (#2029, #2033): records a committed redelivery bundle''s answer when its children commit. Per bucket: the events present in the event store, absent (the bundle stores them), refused as truncated (252) and adoptable; the covered ledger rows and their type lane stop waiting (answered); and every refused bucket is marked unhealable, returned with the reason so each is reported once.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_mark_unhealable_covered_batch: 935's, copied whole with the 944 delta (each window given up on by itself).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_mark_unhealable_covered_batch');
-- <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerCoverageSqlTests.cs:MarkUnhealable_WithAWindow_MarksOnlyTheRowsTheAnswerCoveredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:RecordBundleAnswer_TheNamedMissingEventOfOneComparison_DoesNotMarkARowWhoseWindowJoinsTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_mark_unhealable_covered_batch(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_now               TIMESTAMPTZ,
  p_answer_from       BIGINT,
  p_answer_to         BIGINT,
  p_event_ids         UUID[]
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH keys AS (
    SELECT DISTINCT COALESCE(k.tenant, '') AS tenant, k.etype, k.sid
    FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant, etype, sid)
  ),
  changed AS (
  UPDATE __SCHEMA__.wh_integrity_ledger l
  -- 944 (#2861): a per-stream row that holds its windows gives up on each window the answer covered, and is given up on
  -- itself only when every window it holds is.
  SET window_parts_unhealable_at = CASE WHEN w.marks IS NOT NULL THEN w.marks ELSE l.window_parts_unhealable_at END,
      unhealable_at = CASE WHEN w.marks IS NULL THEN p_now
                           WHEN __SCHEMA__._wh_integrity_every_part_marked(l.window_parts_until, w.marks) THEN p_now
                           ELSE l.unhealable_at END,
      last_touched  = p_now
  FROM keys k
  CROSS JOIN LATERAL (
    SELECT CASE WHEN k.sid <> __EMPTY_UUID__::uuid THEN __SCHEMA__._wh_integrity_parts_marked(
             p_origin_service_id, k.tenant, k.etype, k.sid, true, p_answer_from, p_answer_to, p_event_ids, p_now) END AS marks
  ) w
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = k.tenant
    AND l.event_type = k.etype
    AND l.stream_id = k.sid
    AND l.unhealable_at IS NULL
    -- 935 (#2861): the named missing event counts only for a row whose window is one comparison's.
    AND (__SCHEMA__._wh_integrity_answer_covers(true, p_answer_from, p_answer_to,
                                               l.window_from, l.window_until,
                                               CASE WHEN l.stream_id = __EMPTY_UUID__::uuid
                                                      OR l.window_from IS NULL OR l.window_until IS NULL
                                                      OR l.window_lo IS NOT NULL
                                                    THEN l.missing_event_id END,
                                               p_event_ids)
         OR (w.marks IS NOT NULL AND w.marks IS DISTINCT FROM l.window_parts_unhealable_at))
  RETURNING l.tenant_scope, l.event_type, l.stream_id, l.unhealable_at IS NOT NULL AS row_marked
  )
  SELECT c.tenant_scope, c.event_type, c.stream_id FROM changed c WHERE c.row_marked;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_mark_unhealable_covered_batch(UUID, TEXT[], TEXT[], UUID[], TIMESTAMPTZ, BIGINT, BIGINT, UUID[]) IS
'944 (#2861): a per-stream row that holds its windows gives up on each window the answer covered and on the row only when every window it holds is; only rows given up on are returned. 935 (#2861): the row''s named missing event counts toward the mark only when its window is one comparison''s (no window, or a known window digest). 357 (#2143): wh_integrity_mark_unhealable_batch for an answer whose window is known: marks only the tracked rows whose deficit the answer covered (_wh_integrity_answer_covers) and returns the rows this call marked, so each is reported once.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_ledger_recheck_rearming: 881's, copied whole with the 944 delta (a re-arm clears every window's mark).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_ledger_recheck_rearming');

-- Claims up to p_limit per-stream ledger rows for the idle re-check exactly as 404's wh_integrity_claim_ledger_recheck
-- does (first the rows answered and not re-checked since the answer, oldest answer first; then rows last reported before
-- p_reported_before and not re-checked since, oldest report first; never the type lane; SKIP LOCKED), stamping each as
-- 404 does. Then, for each claimed row repair gave up on (_wh_integrity_gave_up): when
-- _wh_integrity_archived_stream_heals holds, the row is removed as healed (healed true; was_open says it was not marked
-- unhealable, one close); otherwise, when _wh_integrity_rearm_due says so, it takes a fresh ladder (attempts, last
-- repair, both marks, a pending or recorded answer, a whole-history walk; window and missing event kept) and one more
-- given_up_rearms (rearmed true; reopened says an unhealable mark was lifted). Every other claimed row is only stamped.
-- <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnExhaustedRowPastItsBackOff_IsReArmed_AndRepairAsksAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnUnhealableRowPastItsBackOff_IsReArmed_AndCountedReopenedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_ARowReArmedBefore_WaitsTwiceAsLongPerReArm_UpToTheCapAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_LeavesARowStillBeingRepaired_ARowAwaitingItsAnswer_AndOneInItsBackOffAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnAnsweredRowRepairGaveUpOn_IsReArmedFromTheAnsweredLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AGivenUpRowOnAStreamArchivedHere_WhoseStoredDigestMatches_IsHealed_WindowOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnUnhealableRowOnAStreamArchivedHere_IsHealed_WithoutClosingItAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_ARecentlyReportedRowWhoseRepairWasAnswered_IsClaimedBeforeOlderStaleRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_ARowReCheckedBeforeItsAnswer_IsClaimedAgainOnTheNextPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowReCheckedSinceItsAnswer_WaitsLikeAnyOtherRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnsweredRows_ComeOldestAnswerFirst_AndOnlyForTheOriginsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_TakesTheStalestRowsFirst_BoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_ARowItClaimed_IsNotClaimedAgainUntilTheThresholdPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_SkipsRowsItCannotAsk_AndSpendsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_ARowWithNoWindow_IsClaimed_AndComesBackWithoutOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:ClaimLedgerRecheck_ReArmingAGivenUpRow_ClearsEveryWindowsMarkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(
  p_origin_ids      UUID[],
  p_reported_before TIMESTAMPTZ,
  p_now             TIMESTAMPTZ,
  p_limit           INTEGER,
  p_max_attempts    INTEGER,
  p_rearm_first     INTERVAL,
  p_rearm_max       INTERVAL
) RETURNS TABLE (
  origin_service_id UUID,
  tenant_scope      TEXT,
  event_type        TEXT,
  stream_id         UUID,
  window_from       BIGINT,
  window_until      BIGINT,
  healed            BOOLEAN,
  was_open          BOOLEAN,
  rearmed           BOOLEAN,
  reopened          BOOLEAN
)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
DECLARE
  v_origins UUID[];
  v_tenants TEXT[];
  v_types   TEXT[];
  v_streams UUID[];
  v_claimed INTEGER;
BEGIN
  -- 404 (#2259): the answered lane first. Its predicate is idx_integrity_ledger_answered_unrechecked's.
  SELECT array_agg(a.origin_service_id), array_agg(a.tenant_scope), array_agg(a.event_type), array_agg(a.stream_id)
  INTO v_origins, v_tenants, v_types, v_streams
  FROM (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.answered_at IS NOT NULL
      AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at)
    ORDER BY l.answered_at ASC, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  ) a;
  v_claimed := COALESCE(cardinality(v_streams), 0);

  -- The rest of the bound: the stale rows, as 375 claims them. SKIP LOCKED does not skip the rows this call just locked,
  -- so the answered lane's rows are left out by its predicate: with room left, that lane took every row it could.
  IF v_claimed < p_limit THEN
    SELECT v_origins || COALESCE(array_agg(s.origin_service_id), ARRAY[]::uuid[]),
           v_tenants || COALESCE(array_agg(s.tenant_scope), ARRAY[]::text[]),
           v_types || COALESCE(array_agg(s.event_type), ARRAY[]::text[]),
           v_streams || COALESCE(array_agg(s.stream_id), ARRAY[]::uuid[])
    INTO v_origins, v_tenants, v_types, v_streams
    FROM (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.origin_service_id = ANY(p_origin_ids)
        AND l.stream_id <> __EMPTY_UUID__::uuid
        AND COALESCE(l.last_reported_at, l.first_seen_at) < p_reported_before
        AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before)
        AND NOT (l.answered_at IS NOT NULL AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at))
      ORDER BY COALESCE(l.last_reported_at, l.first_seen_at) ASC, l.first_seen_at ASC
      LIMIT p_limit - v_claimed
      FOR UPDATE SKIP LOCKED
    ) s;
  END IF;

  IF COALESCE(cardinality(v_streams), 0) = 0 THEN
    RETURN;
  END IF;

  -- 881 (#2742): one statement judges and writes every claimed row, by primary key: a row repair gave up on is healed
  -- by its stored digest on a stream archived here, or re-armed when its back-off has passed.
  RETURN QUERY
  WITH judged AS MATERIALIZED (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id,
           l.unhealable_at IS NOT NULL AS was_unhealable,
           -- A stamp as 404's: an answered row at the answer's time when that is later than the clock.
           CASE WHEN l.answered_at IS NOT NULL AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at)
                THEN GREATEST(p_now, l.answered_at) ELSE p_now END AS stamp,
           CASE WHEN __SCHEMA__._wh_integrity_gave_up(l.unhealable_at, l.exhausted_at, l.repair_attempts, p_max_attempts)
                THEN __SCHEMA__._wh_integrity_archived_stream_heals(
                       l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi)
                ELSE false END AS heals,
           __SCHEMA__._wh_integrity_rearm_due(
             l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
             l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now) AS due
    FROM unnest(v_origins, v_tenants, v_types, v_streams) AS k(origin, tenant, etype, sid)
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = k.origin AND l.tenant_scope = k.tenant AND l.event_type = k.etype AND l.stream_id = k.sid
  ),
  cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING judged j
    WHERE j.heals
      AND l.origin_service_id = j.origin_service_id AND l.tenant_scope = j.tenant_scope
      AND l.event_type = j.event_type AND l.stream_id = j.stream_id
    RETURNING l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
              true AS healed, NOT j.was_unhealable AS was_open, false AS rearmed, false AS reopened
  ),
  stamped AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET rechecked_at         = j.stamp,
        repair_attempts      = CASE WHEN j.due THEN 0 ELSE l.repair_attempts END,
        last_repair_at       = CASE WHEN j.due THEN NULL ELSE l.last_repair_at END,
        unhealable_at        = CASE WHEN j.due THEN NULL ELSE l.unhealable_at END,
        exhausted_at         = CASE WHEN j.due THEN NULL ELSE l.exhausted_at END,
        answer_pending_until = CASE WHEN j.due THEN NULL ELSE l.answer_pending_until END,
        answered_at          = CASE WHEN j.due THEN NULL ELSE l.answered_at END,
        walk_after           = CASE WHEN j.due THEN NULL ELSE l.walk_after END,
        walk_request_id      = CASE WHEN j.due THEN NULL ELSE l.walk_request_id END,
        given_up_rearms      = l.given_up_rearms + CASE WHEN j.due THEN 1 ELSE 0 END,
        -- 944 (#2861): a fresh ladder for every window the row holds.
        window_parts_unhealable_at = CASE WHEN j.due THEN NULL ELSE l.window_parts_unhealable_at END,
        last_touched         = CASE WHEN j.due THEN p_now ELSE l.last_touched END
    FROM judged j
    WHERE NOT j.heals
      AND l.origin_service_id = j.origin_service_id AND l.tenant_scope = j.tenant_scope
      AND l.event_type = j.event_type AND l.stream_id = j.stream_id
    RETURNING l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
              false AS healed, false AS was_open, j.due AS rearmed, j.due AND j.was_unhealable AS reopened
  )
  SELECT c.origin_service_id, c.tenant_scope, c.event_type, c.stream_id, c.window_from, c.window_until,
         c.healed, c.was_open, c.rearmed, c.reopened
  FROM cured c
  UNION ALL
  SELECT s.origin_service_id, s.tenant_scope, s.event_type, s.stream_id, s.window_from, s.window_until,
         s.healed, s.was_open, s.rearmed, s.reopened
  FROM stamped s;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(UUID[], TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL) IS
'944 (#2861): a re-armed row also clears every window''s given-up mark. 881 (#2742): claims per-stream ledger rows for the idle re-check exactly as 404''s wh_integrity_claim_ledger_recheck does, then removes as healed each claimed row repair gave up on that is on a stream archived here with a stored whole-stream digest equal to the origin digest it recorded (healed, was_open), and gives each other one whose back-off has passed a fresh ladder (rearmed, reopened when an unhealable mark was lifted). Rows still being repaired or in their back-off are only stamped.';

