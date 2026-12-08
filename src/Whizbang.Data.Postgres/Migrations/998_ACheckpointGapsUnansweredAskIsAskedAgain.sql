-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 998_ACheckpointGapsUnansweredAskIsAskedAgain.sql
-- Date: 2026-12-07
-- Description: A type lane a confirmed checkpoint gap opened whose ask is never answered is asked again, within its
--              repair budget and on the existing back-off, until it is answered or given up (#2907).
--
--              The checkpoint path opens the type lane (the ledger row per origin, tenant and type) through the repair
--              grant and the pending answer, and reports no deficit, so is_deficit stays NULL. When the answer never comes
--              (a silent origin, a lost request, a restart on either side) the pending answer lapses and answered_at stays
--              NULL, and no path reached the row: the drain's type-lane retry (791, 793) takes only rows a comparison
--              reported as a deficit, the type-lane re-check takes rows given up on or (997) answered, and the per-stream
--              re-check skips type lanes. The checkpoint never counts that window again, so the gap stayed open.
--
--              1. wh_integrity_claim_repair_drain: 793's, copied whole with the delta, same signature. Its type-lane
--                 branch also takes a type lane with is_deficit NULL that no answer reached, under every rule it already
--                 applies: asked once (last_repair_at set), under the attempt budget, the pending answer lapsed, the
--                 back-off passed, no per-stream ask of the type awaiting its answer, one whole-history ask per origin.
--                 The claim spends an attempt and the claim that spends the last marks the row exhausted, so a silent
--                 origin's lane is given up after the budget, and only the given-up re-check's back-off (881) asks again.
--                 An answered one (answered_at set) is left to the idle re-check (997), so the two never ask for one row.
--                 A row a comparison found a surplus (is_deficit false) is never asked for, as before.
--              2. idx_integrity_ledger_type_lane_asked (new): 791's index over the type lanes the drain may ask again,
--                 widened from reported deficits to rows not found a surplus (is_deficit IS NOT FALSE); it replaces
--                 idx_integrity_ledger_type_lane_open. Built inline: one row per origin, tenant and type.
--
--              Cost: the type lanes are few, and the branch reads them through the index as before.
--
-- Reversal: reversible (the down file restores 793's claim and 791's index, and drops 998's index)
-- Dependencies: 791 (idx_integrity_ledger_type_lane_open), 793 (wh_integrity_claim_repair_drain, copied with the delta
--               above), 997 (the answered type lane's re-check)
-- Objects: wh_integrity_claim_repair_drain, idx_integrity_ledger_type_lane_asked, idx_integrity_ledger_type_lane_open
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_ACheckpointGapsTypeLaneWhoseAnswerNeverCame_IsAskedAgainOnceItsWaitLapses_NotBeforeAsync</tests>
CREATE INDEX IF NOT EXISTS idx_integrity_ledger_type_lane_asked
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, last_repair_at)
  WHERE stream_id = __EMPTY_UUID__::uuid AND is_deficit IS NOT FALSE AND unhealable_at IS NULL AND exhausted_at IS NULL;

COMMENT ON INDEX __SCHEMA__.idx_integrity_ledger_type_lane_asked IS
'998 (#2907): the type-lane rows (the empty stream) not found a surplus, not unhealable and not exhausted, which the paced drain may ask again for: a reported deficit, or a confirmed checkpoint gap (no deficit reported). Replaces 791''s idx_integrity_ledger_type_lane_open.';

DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_type_lane_open;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_repair_drain: 793's, copied whole with the 998 delta (a checkpoint gap's unanswered type lane is
-- asked again).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_repair_drain');

-- 998 (#2907): and a type lane a checkpoint gap opened (no deficit reported) whose ask was never answered.
-- Re-created from 791 (#2665): the one-whole-history-ask-per-origin hold counts every such ask with its answer still
-- pending, an exhausted one too. From 320, 791: a type-lane ask whose answer never came is claimed again, ahead of the
-- per-stream rows.
-- <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
-- <docs>resilience/stream-integrity#an-answered-type-lane-is-rechecked-over-the-whole-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_ACheckpointGapsTypeLaneWhoseAnswerNeverCame_IsAskedAgainOnceItsWaitLapses_NotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_ACheckpointGapsTypeLaneASilentOriginNeverAnswers_IsGivenUpOnceItsBudgetIsSpent_NeverAskedForeverAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_ACheckpointGapsTypeLaneThatWasAnswered_IsLeftToTheRecheck_NotAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceRepairedTypeLaneTests.cs:Drain_ACheckpointGapWhoseFirstAskTheOriginDropped_IsAskedAgain_Repaired_AndHealedAsync</tests>
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Claim_AnExhaustedWholeHistoryAsk_StillAwaitingItsAnswer_HoldsTheOriginsNextOneUntilItsTimeoutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_AWholeTypeAskWhoseAnswerNeverCame_IsAskedAgainOverItsWindow_OnceTheWaitLapsesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_AWholeTypeAskThatNeverLeft_IsAskedAgainOverWholeHistory_AfterItsBackoffAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_WholeHistoryAsks_AreOnePerOriginAtATime_WindowedOnesAreNotHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_AWholeTypeAskThatWasNeverMade_OrIsNotADeficit_IsLeftToTheComparisonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_AWholeTypeAsk_StandsDown_WhilePerStreamAsksOfItsTypeAwaitTheirAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_AnAnsweredWholeTypeAsk_IsAskedAgainAfterItsBackoff_UntilTheBudgetEndsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRetrySqlTests.cs:Claim_AnUnhealableOrExhaustedWholeTypeAsk_IsNotAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_ABucketWithItsAnswerPending_IsNotClaimed_UntilTheAnswerTimeoutPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_PastTheAttemptBudget_StopsForGood_AndCountsAsExhaustedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PacedRepairDrainSqlTests.cs:Claim_NeverReturnsTheSyntheticBulkLane_AndOrdersLeastRecentlyAttemptedFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PacedRepairDrainSqlTests.cs:Claim_ALedgerFullOfSurpluses_ReadsOnlyTheDeficitsThroughThePartialIndexAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_repair_drain(
  p_origin_ids        UUID[],
  p_now               TIMESTAMPTZ,
  p_base_backoff_secs INTEGER,
  p_max_attempts      INTEGER,
  p_limit             INTEGER
) RETURNS TABLE (
  origin_service_id UUID,
  tenant_scope      TEXT,
  event_type        TEXT,
  stream_id         UUID,
  window_from       BIGINT,
  window_until      BIGINT
)
LANGUAGE plpgsql
AS $$
DECLARE
  v_type_lane INTEGER := 0;
BEGIN
  -- 791 (#2658): the type lane first. Most passes have no type-lane row to ask again, so one probe of
  -- idx_integrity_ledger_type_lane_asked (998) decides whether the lane runs at all.
  IF EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_integrity_ledger t
       WHERE t.stream_id = __EMPTY_UUID__::uuid AND t.is_deficit IS NOT FALSE AND t.unhealable_at IS NULL AND t.exhausted_at IS NULL
         AND t.origin_service_id = ANY(p_origin_ids) AND t.last_repair_at IS NOT NULL) THEN
    RETURN QUERY
    WITH candidates AS MATERIALIZED (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.last_repair_at, l.first_seen_at,
             (l.window_from IS NULL OR l.window_until IS NULL) AS whole_history
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.stream_id = __EMPTY_UUID__::uuid
        -- 998 (#2907): or a type lane a confirmed checkpoint gap opened, which reports no deficit (is_deficit NULL), and
        -- which no answer reached. Its ask is the checkpoint's; when the answer never comes (a silent origin, a lost
        -- request, a restart) it is asked again here, on the budget and back-off below, until it is answered or given
        -- up. An answered one is the idle re-check's (997), which compares it over the type's whole history.
        AND (l.is_deficit OR (l.is_deficit IS NULL AND l.answered_at IS NULL))
        AND l.unhealable_at IS NULL
        AND l.exhausted_at IS NULL
        AND l.origin_service_id = ANY(p_origin_ids)
        AND l.last_repair_at IS NOT NULL   -- asked once by the comparison; the drain only asks again
        AND l.repair_attempts < p_max_attempts
        AND (l.answer_pending_until IS NULL OR l.answer_pending_until <= p_now)
        AND (p_now - l.last_repair_at) >= make_interval(
              secs => p_base_backoff_secs * POWER(2, LEAST(GREATEST(l.repair_attempts - 1, 0), 6)))
    ),
    -- The two holds below are probes per candidate, never a join over the ledger (LIMIT 1 keeps each a probe: the
    -- streams' through the primary key's (origin, tenant, type) prefix, the origin's whole-history asks through
    -- idx_integrity_ledger_whole_history_pending, 793): the type lane rows are few, the ledger is not.
    ranked AS (
      SELECT c.*,
             row_number() OVER (PARTITION BY c.origin_service_id, c.whole_history
                                ORDER BY c.last_repair_at ASC, c.first_seen_at ASC) AS place
      FROM candidates c
      -- 320 (#2034): the per-stream asks of the type already re-ship its events.
      LEFT JOIN LATERAL (
        SELECT 1 AS waiting FROM __SCHEMA__.wh_integrity_ledger s
        WHERE s.origin_service_id = c.origin_service_id AND s.tenant_scope = c.tenant_scope
          AND s.event_type = c.event_type AND s.stream_id <> __EMPTY_UUID__::uuid
          AND s.answer_pending_until > p_now
        ORDER BY s.stream_id   -- the primary key's order: the probe walks the type's rows in the index, never the table
        LIMIT 1
      ) streams ON true
      WHERE streams.waiting IS NULL
    ),
    picked AS (
      SELECT r.origin_service_id, r.tenant_scope, r.event_type, r.last_repair_at, r.first_seen_at
      FROM ranked r
      -- A whole-history ask re-ships a whole type: one per origin at a time. 793 (#2665): any of the origin's whole-history
      -- asks with its answer still on its way holds the next one, whatever became of the row since it was asked: the
      -- claim that spent a row's last attempt marked it exhausted and still sent its ask, which the origin is answering.
      LEFT JOIN LATERAL (
        SELECT 1 AS waiting FROM __SCHEMA__.wh_integrity_ledger w
        WHERE r.whole_history AND w.origin_service_id = r.origin_service_id AND w.stream_id = __EMPTY_UUID__::uuid
          AND (w.window_from IS NULL OR w.window_until IS NULL)
          AND w.answer_pending_until > p_now   -- idx_integrity_ledger_whole_history_pending
        LIMIT 1
      ) whole ON true
      WHERE NOT r.whole_history OR (r.place = 1 AND whole.waiting IS NULL)
    ),
    eligible AS (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM __SCHEMA__.wh_integrity_ledger l
      JOIN picked p
        ON l.origin_service_id = p.origin_service_id AND l.tenant_scope = p.tenant_scope
       AND l.event_type = p.event_type AND l.stream_id = __EMPTY_UUID__::uuid
      -- The partial index's predicate, so whatever join the planner picks reads the type lane only.
      WHERE l.is_deficit IS NOT FALSE AND l.unhealable_at IS NULL AND l.exhausted_at IS NULL
      ORDER BY p.last_repair_at ASC, p.first_seen_at ASC
      LIMIT p_limit
      FOR UPDATE OF l SKIP LOCKED
    )
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET repair_attempts = l.repair_attempts + 1,
        last_repair_at  = p_now,
        exhausted_at    = CASE WHEN l.repair_attempts + 1 >= p_max_attempts THEN p_now ELSE NULL END,
        answered_at     = NULL,
        last_touched    = p_now
    FROM eligible e
    WHERE l.origin_service_id = e.origin_service_id
      AND l.tenant_scope = e.tenant_scope
      AND l.event_type = e.event_type
      AND l.stream_id = e.stream_id
    RETURNING l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until;

    GET DIAGNOSTICS v_type_lane = ROW_COUNT;
    IF v_type_lane >= p_limit THEN
      RETURN;
    END IF;
  END IF;

  -- The rest of the bound: the per-stream rows, as 320 claims them.
  RETURN QUERY
  WITH eligible AS (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.is_deficit
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.unhealable_at IS NULL  -- 249
      AND l.answered_at IS NULL    -- 320: answered; the next comparison decides
      AND l.exhausted_at IS NULL   -- 320: the budget is spent
      AND l.origin_service_id = ANY(p_origin_ids)
      AND l.repair_attempts < p_max_attempts
      AND (l.answer_pending_until IS NULL OR l.answer_pending_until <= p_now)
      AND (l.last_repair_at IS NULL
           OR (p_now - l.last_repair_at) >= make_interval(
                secs => p_base_backoff_secs * POWER(2, LEAST(GREATEST(l.repair_attempts - 1, 0), 6))))
    ORDER BY l.last_repair_at ASC NULLS FIRST, l.first_seen_at ASC
    LIMIT p_limit - v_type_lane
    FOR UPDATE SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET repair_attempts = l.repair_attempts + 1,
      last_repair_at  = p_now,
      exhausted_at    = CASE WHEN l.repair_attempts + 1 >= p_max_attempts THEN p_now ELSE NULL END,
      last_touched    = p_now
  FROM eligible e
  WHERE l.origin_service_id = e.origin_service_id
    AND l.tenant_scope = e.tenant_scope
    AND l.event_type = e.event_type
    AND l.stream_id = e.stream_id
  RETURNING l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_repair_drain(UUID[], TIMESTAMPTZ, INTEGER, INTEGER, INTEGER) IS
'998 (#2907): the type-lane branch also asks again for a type lane a confirmed checkpoint gap opened (is_deficit NULL) that no answer reached, on the same budget, back-off and holds; an answered one is left to the idle re-check (997). 793 (#2665): the one-whole-history-ask-per-origin hold counts every whole-history ask of the origin with its answer still pending, exhausted or not. 791 (#2658): first the type-lane (empty stream) deficit rows the comparison asked for once whose answer never came or left them short: past backoff, under the budget, no wait running, no per-stream row of the type awaiting its answer, and at most one whole-history (no window) ask per origin at a time; then, for the rest of p_limit, the per-stream deficit rows as 320 claims them, least-recently-attempted first. SKIP LOCKED against concurrent drainers, attempt stamped on claim, the claim that spends the last attempt marks the bucket exhausted. Never a bucket marked unhealable (249) or exhausted, or with an answer pending (320).';
