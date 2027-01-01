-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 996_AnAnswerNeverComparedIsAskedAgain.sql
-- Date: 2026-12-07
-- Description: An answered ledger row whose re-check answer is never compared is asked again after a short wait, instead
--              of waiting out the re-check threshold (#2903).
--
--              A repair answer stores the missing events and stamps the row answered; the idle re-check's answered lane
--              (404) asks the origin to compare the bucket again, and that comparison removes the row, moves its window or
--              clears answered_at (wh_integrity_report_outcome). The claim stamps rechecked_at when the ask is sent, which
--              takes the row out of the lane. When the answer is never compared (the consumer's compare gate declines it,
--              the pair guard refuses a mixed-version answer during a rolling deploy, the generation guard drops it, the
--              origin stays silent, or either pod restarts in between) nothing returned the row to the lane: it waited
--              LedgerRecheckAfterMinutes (120) and the stale lane, every lost answer repeated the wait, and a healed row
--              was counted an open deficit the whole time.
--
--              1. wh_integrity_claim_ledger_recheck_rearming: 980's, copied whole with the delta: a trailing parameter,
--                 p_answer_wait_before TIMESTAMPTZ DEFAULT NULL (one overload, so an older release's seven-argument call
--                 still resolves and claims as before). The answered lane also takes a row asked about since its answer
--                 whose last ask was at or before p_answer_wait_before while its answer is younger than p_reported_before;
--                 an older answer is the stale lane's, as before. The stale lane leaves out every row the answered lane
--                 takes. A re-asked row is stamped with the clock, so it waits the answer wait again before a third ask.
--              2. idx_integrity_ledger_answered (new): the answered rows by origin and answer time, which the lane now
--                 reads; it replaces 404's idx_integrity_ledger_answered_unrechecked, whose predicate held only the rows
--                 not asked since their answer. Built inline: the ledger holds one row per divergent bucket.
--
--              Cost: the lane reads the origin's answered rows through the index; a row leaves it when a comparison judges
--              its answer or its answer grows older than the threshold.
--
-- Reversal: reversible (the down file restores 980's claim and 404's index, and drops 996's index)
-- Dependencies: 404 (the answered lane, idx_integrity_ledger_answered_unrechecked), 980
--               (wh_integrity_claim_ledger_recheck_rearming, copied with the delta above)
-- Objects: wh_integrity_claim_ledger_recheck_rearming, idx_integrity_ledger_answered, idx_integrity_ledger_answered_unrechecked
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>resilience/stream-integrity#an-answer-never-compared-is-asked-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_TheAnsweredLane_UsesItsIndex_OnAWideLedgerAsync</tests>
CREATE INDEX IF NOT EXISTS idx_integrity_ledger_answered
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, answered_at)
  WHERE answered_at IS NOT NULL
    AND stream_id <> __EMPTY_UUID__::uuid;

COMMENT ON INDEX __SCHEMA__.idx_integrity_ledger_answered IS
'996 (#2903): the per-stream ledger rows an answer stamped, by origin and answer time: the re-check''s answered lane, including a row whose last ask''s answer was never compared. Replaces 404''s idx_integrity_ledger_answered_unrechecked.';

DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_answered_unrechecked;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_ledger_recheck_rearming: 980's, copied whole with the 996 delta (an answer never compared is asked
-- again after the answer wait).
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
        -- 996 (#2903): the answered lane's predicate, so no row is taken by both lanes.
        AND NOT (l.answered_at IS NOT NULL
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
                      OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before)))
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
'996 (#2903): the answered lane also takes a row asked about since its answer whose last ask was at or before p_answer_wait_before while its answer is younger than p_reported_before: that ask''s answer was never compared, so the row is asked again instead of waiting out the threshold. p_answer_wait_before NULL (an older release''s call) claims as before. 980 (#2861): a re-armed row also clears every window''s given-up mark. 881 (#2742): claims per-stream ledger rows for the idle re-check exactly as 404''s wh_integrity_claim_ledger_recheck does, then removes as healed each claimed row repair gave up on that is on a stream archived here with a stored whole-stream digest equal to the origin digest it recorded (healed, was_open), and gives each other one whose back-off has passed a fresh ladder (rearmed, reopened when an unhealable mark was lifted). Rows still being repaired or in their back-off are only stamped.';
