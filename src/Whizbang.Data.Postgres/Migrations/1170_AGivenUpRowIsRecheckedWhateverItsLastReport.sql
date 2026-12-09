-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1170_AGivenUpRowIsRecheckedWhateverItsLastReport.sql
-- Date: 2026-12-09
-- Description: A ledger row repair gave up on is re-checked once per re-check threshold whatever its last report says, so
--              the re-check heals it by its stored digest or re-arms it after its back-off (#2965).
--
--              Only the idle re-check's claim judges a per-stream row repair gave up on (881): it heals one on a stream
--              archived here whose stored digest equals the origin's, and re-arms one whose back-off has passed. Its stale
--              lane took an unanswered row only once COALESCE(last_reported_at, first_seen_at) was older than the threshold
--              (LedgerRecheckAfterMinutes, 120). The hourly audit re-reports a divergence it still sees, refreshing
--              last_reported_at every 60 to 80 minutes (its interval plus the report cooldown), always under the
--              threshold. A given-up row the audit kept seeing was therefore never claimed: never healed although its
--              proof held, never re-armed, and its window pinned the seal.
--
--              1. wh_integrity_claim_ledger_recheck_rearming: 996's, copied whole with the delta, same signature (a release
--                 still running during a rolling deploy calls it as before and gets the new lane). A third lane, between the
--                 answered and the stale lanes, takes a row marked unhealable or exhausted whose last re-check is older than
--                 the threshold, or whose re-arm is due (_wh_integrity_rearm_due), whatever its last report, oldest
--                 re-check first. The judgment and the stamps are 996's: the heal, the re-arm, or a stamp that keeps the
--                 row out of the lane for one more threshold. A row still being repaired (under its budget, no mark) keeps
--                 the report-age rule: the drain asks for it and the audit sees it. A row at the budget without a mark
--                 predates 320's mark and is left to the stale lane, as before. The stale lane leaves out every row this
--                 lane takes.
--              2. idx_integrity_ledger_given_up (new): the marked per-stream rows by origin and re-check time, which the
--                 lane reads, so a ledger of rows still being repaired is never scanned. Built inline: the marked rows are
--                 few, and the ledger holds one row per divergent bucket.
--
--              Cost: one more bounded read per re-check tick, through the partial index; it visits only the origin's
--              marked rows (the test proves the rows visited on a ledger of 20,000 rows still being repaired). No new
--              write: a claimed row is stamped by the claim's existing statement.
--
--              Number 1170: 1170 to 1189 are this change's.
--
-- Reversal: reversible (the down file restores 996's claim and drops the index)
-- Dependencies: 881 (_wh_integrity_gave_up, _wh_integrity_rearm_due, _wh_integrity_archived_stream_heals), 996
--               (wh_integrity_claim_ledger_recheck_rearming, copied with the delta above)
-- Objects: wh_integrity_claim_ledger_recheck_rearming, idx_integrity_ledger_given_up
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>resilience/stream-integrity#a-given-up-row-is-rechecked-whatever-its-last-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_TheGivenUpLane_ReadsOnlyGivenUpRows_OnAWideLedgerAsync</tests>
CREATE INDEX IF NOT EXISTS idx_integrity_ledger_given_up
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, rechecked_at)
  WHERE stream_id <> __EMPTY_UUID__::uuid
    AND (unhealable_at IS NOT NULL OR exhausted_at IS NOT NULL);

COMMENT ON INDEX __SCHEMA__.idx_integrity_ledger_given_up IS
'1170 (#2965): the per-stream ledger rows repair gave up on (marked unhealable or exhausted), by origin and re-check time: the idle re-check''s given-up lane, which judges them whatever their last report.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_ledger_recheck_rearming: 996's, copied whole with the 1170 delta (the given-up lane).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_ledger_recheck_rearming');

-- 996 (#2903): and the answered lane re-takes a row whose answer was never compared once its last ask is older than the
-- answer wait (p_answer_wait_before), while the answer is younger than the threshold.
-- Claims up to p_limit per-stream ledger rows for the idle re-check exactly as 404's wh_integrity_claim_ledger_recheck
-- does (first the rows answered and not re-checked since the answer, oldest answer first; then rows last reported before
-- p_reported_before and not re-checked since, oldest report first; never the type lane; SKIP LOCKED), stamping each as
-- 404 does. Then, for each claimed row repair gave up on (_wh_integrity_gave_up): when
-- _wh_integrity_archived_stream_heals holds, the row is removed as healed (healed true; was_open says it was not marked
-- unhealable, one close); otherwise, when _wh_integrity_rearm_due says so, it takes a fresh ladder (attempts, last
-- repair, both marks, a pending or recorded answer, a whole-history walk; window and missing event kept) and one more
-- given_up_rearms (rearmed true; reopened says an unhealable mark was lifted). Every other claimed row is only stamped.
-- 1170 (#2965): and, between the two lanes, the given-up lane: a row marked unhealable or exhausted whose last re-check
-- is older than p_reported_before, or whose re-arm is due, whatever its last report says.
-- <docs>resilience/stream-integrity#a-given-up-row-is-rechecked-whatever-its-last-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_AGivenUpRowOnAStreamArchivedHere_TheAuditKeepsReReporting_IsHealedByItsStoredDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_AGivenUpRowTheAuditKeepsReReporting_IsReArmedOnceItsBackOffPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_AGivenUpRowReCheckedWithinTheThreshold_InItsBackOff_WaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_AGivenUpRowReCheckedWithinTheThreshold_WhoseReArmIsDue_IsReArmedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_ARowStillBeingRepaired_TheAuditKeepsReReporting_IsLeftToItsRepairAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_AGivenUpRowAlsoAnswered_IsClaimedOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpReReportedRecheckSqlTests.cs:Claim_TheGivenUpLane_ReadsOnlyGivenUpRows_OnAWideLedgerAsync</tests>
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnsweredRows_ComeOldestAnswerFirst_AndOnlyForTheOriginsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_TakesTheStalestRowsFirst_BoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_ARowItClaimed_IsNotClaimedAgainUntilTheThresholdPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_SkipsRowsItCannotAsk_AndSpendsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_ARowWithNoWindow_IsClaimed_AndComesBackWithoutOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:ClaimLedgerRecheck_ReArmingAGivenUpRow_ClearsEveryWindowsMarkAsync</tests>
-- <docs>resilience/stream-integrity#an-answer-never-compared-is-asked-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowReCheckedSinceItsAnswer_WaitsLikeAnyOtherRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowAskedSinceItsAnswer_WaitsTheAnswerWait_ThenIsAskedAgainWithNoComparisonInBetweenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowWhoseReAskIsAnswered_IsHealed_AndNotClaimedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowAComparisonJudged_IsNotAskedAgainAfterTheAnswerWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowOlderThanTheThreshold_IsLeftToTheStaleLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_WithoutAnAnswerWait_AsAnOlderReleaseCallsIt_AnAnsweredRowAskedSinceItsAnswer_IsNotAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_TheAnsweredLane_UsesItsIndex_OnAWideLedgerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(
  p_origin_ids      UUID[],
  p_reported_before TIMESTAMPTZ,
  p_now             TIMESTAMPTZ,
  p_limit           INTEGER,
  p_max_attempts    INTEGER,
  p_rearm_first     INTERVAL,
  p_rearm_max       INTERVAL,
  -- 996 (#2903): an answered row last asked at or before this instant is asked again; NULL (an older release's call)
  -- leaves the lane as 404 drew it.
  p_answer_wait_before TIMESTAMPTZ DEFAULT NULL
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
  -- 404 (#2259): the answered lane first, through idx_integrity_ledger_answered (996). 996 (#2903): a row asked about
  -- since its answer is in the lane again once that ask is older than the answer wait while the answer is younger than the
  -- threshold. A compared answer removes the row, moves its window or clears answered_at, so a row still answered after an
  -- ask is one whose answer was never compared: refused by the compare gate or the pair guard, dropped by the generation
  -- guard, never sent, or lost to a restart. Without this it waited out the threshold although the repair had healed it.
  SELECT array_agg(a.origin_service_id), array_agg(a.tenant_scope), array_agg(a.event_type), array_agg(a.stream_id)
  INTO v_origins, v_tenants, v_types, v_streams
  FROM (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.answered_at IS NOT NULL
      AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
           OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before))
    ORDER BY l.answered_at ASC, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  ) a;
  v_claimed := COALESCE(cardinality(v_streams), 0);

  -- 1170 (#2965): the given-up lane. Only this claim judges a row repair gave up on (the stored-digest heal on a stream
  -- archived here, the re-arm after its back-off), and the stale lane takes a row only once its last report is older than
  -- the threshold. The hourly audit re-reports a divergence it still sees every 60 to 80 minutes, always under the
  -- threshold, so a given-up row the audit kept seeing was never judged, and its window pinned the seal. This lane takes
  -- such a row once its last re-check is older than the threshold (so at most once per threshold, as the stale lane does),
  -- or at once when its re-arm is due, whatever its last report. Through idx_integrity_ledger_given_up (1170): the marked
  -- rows only. A row at the attempt budget without a mark predates 320's mark and is left to the stale lane, as before.
  -- The answered lane's predicate is left out, so no row is taken twice.
  IF v_claimed < p_limit THEN
    SELECT v_origins || COALESCE(array_agg(g.origin_service_id), ARRAY[]::uuid[]),
           v_tenants || COALESCE(array_agg(g.tenant_scope), ARRAY[]::text[]),
           v_types || COALESCE(array_agg(g.event_type), ARRAY[]::text[]),
           v_streams || COALESCE(array_agg(g.stream_id), ARRAY[]::uuid[])
    INTO v_origins, v_tenants, v_types, v_streams
    FROM (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.origin_service_id = ANY(p_origin_ids)
        AND l.stream_id <> __EMPTY_UUID__::uuid
        AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
        AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before
             OR __SCHEMA__._wh_integrity_rearm_due(
                  l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
                  l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now))
        AND NOT (l.answered_at IS NOT NULL
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
                      OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before)))
      ORDER BY l.rechecked_at ASC NULLS FIRST, l.first_seen_at ASC
      LIMIT p_limit - v_claimed
      FOR UPDATE SKIP LOCKED
    ) g;
    v_claimed := COALESCE(cardinality(v_streams), 0);
  END IF;

  -- The rest of the bound: the stale rows, as 375 claims them. SKIP LOCKED does not skip the rows this call just locked,
  -- so the answered lane's rows are left out by its predicate: with room left, that lane took every row it could. 1170: and
  -- so are the given-up lane's.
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
        -- 996 (#2903): the answered lane's predicate, so no row is taken by both lanes.
        AND NOT (l.answered_at IS NOT NULL
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
                      OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before)))
        -- 1170 (#2965): the given-up lane's predicate, so no row is taken by both lanes.
        AND NOT ((l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before
                      OR __SCHEMA__._wh_integrity_rearm_due(
                           l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until,
                           l.first_seen_at, l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now)))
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
        -- 980 (#2861): a fresh ladder for every window the row holds.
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

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(UUID[], TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL, TIMESTAMPTZ) IS
'1170 (#2965): between the answered and the stale lanes, takes a row marked unhealable or exhausted whose last re-check is older than p_reported_before, or whose re-arm is due, whatever its last report, so the audit re-reporting a divergence it still sees no longer keeps a given-up row from its heal or its re-arm. 996 (#2903): the answered lane also takes a row asked about since its answer whose last ask was at or before p_answer_wait_before while its answer is younger than p_reported_before: that ask''s answer was never compared, so the row is asked again instead of waiting out the threshold. p_answer_wait_before NULL (an older release''s call) claims as before. 980 (#2861): a re-armed row also clears every window''s given-up mark. 881 (#2742): claims per-stream ledger rows for the idle re-check exactly as 404''s wh_integrity_claim_ledger_recheck does, then removes as healed each claimed row repair gave up on that is on a stream archived here with a stored whole-stream digest equal to the origin digest it recorded (healed, was_open), and gives each other one whose back-off has passed a fresh ladder (rearmed, reopened when an unhealable mark was lifted). Rows still being repaired or in their back-off are only stamped.';
