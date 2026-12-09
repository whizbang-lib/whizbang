-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1171_AReArmedTypeLaneIsAskedAgainByTheDrain.sql
-- Date: 2026-12-09
-- Description: A type lane the idle re-check re-armed after repair gave up on it is asked again by the paced drain
--              (#2966).
--
--              The idle re-check re-arms a type lane (the ledger row per origin, tenant and type) that repair gave up on:
--              a fresh ladder (881), which resets its attempts and clears its marks, its answer and its last ask
--              (last_repair_at). After that no claim took the row: the drain's type-lane branch asks again only a lane the
--              comparison asked once (last_repair_at set); its per-stream branch never takes the empty stream; the
--              type-lane re-check takes only a lane that gave up or was answered, and the re-arm cleared both. Only a new
--              windowed comparison escalating the same tenant and type to a bulk backfill over a window reaching the lane
--              could ask it, and a lane above a seal held below it is reached by no audit window: it kept its deficit and
--              the gap stayed open.
--
--              1. wh_integrity_claim_repair_drain: 998's, copied whole with the delta, same signature. Its type-lane branch
--                 also takes a lane re-armed at least once (given_up_rearms > 0) with no ask since (last_repair_at NULL),
--                 under every rule the branch already applies (a deficit or an unanswered checkpoint gap, never a surplus;
--                 under the budget; no answer pending; no per-stream ask of the type awaiting its answer; one
--                 whole-history ask per origin), on its first back-off step: at once. Its claim stamps last_repair_at, so
--                 from then on it is an ordinary retry. Lanes re-armed before this fix (their last ask already cleared) are
--                 asked on the first drain pass after it. A lane neither asked nor re-armed is still the comparison's to
--                 ask first. Re-armed and never-retried lanes come first (NULLS FIRST), as the per-stream branch orders.
--
--              The re-arm itself is unchanged (the per-stream row's drain branch already takes a row with no last ask), so
--              the re-check's claim, its stamps and its counts stay as 881 and 997 left them.
--
--              Cost: one more condition on the branch's probe and read of the origin's type lanes, which
--              idx_integrity_ledger_type_lane_asked (998) covers: its predicate does not name last_repair_at. The type
--              lanes are one row per origin, tenant and type.
--
--              Number 1171: 1170 to 1189 are this change's.
--
-- Reversal: reversible (the down file restores 998's claim)
-- Dependencies: 881 (given_up_rearms, the re-arm), 998 (wh_integrity_claim_repair_drain, copied with the delta above,
--               idx_integrity_ledger_type_lane_asked)
-- Objects: wh_integrity_claim_repair_drain
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_repair_drain: 998's, copied whole with the 1171 delta (a re-armed type lane is asked again).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_repair_drain');

-- 1171 (#2966): and a type lane the idle re-check re-armed (given_up_rearms > 0) that nothing asked since, on its first
-- back-off step.
-- <docs>resilience/stream-integrity#a-re-armed-type-lane-is-asked-again-by-the-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReArmedTypeLaneDrainSqlTests.cs:ALaneThatGaveUp_ReArmedByTheRecheck_IsAskedAgainByTheDrain_WithNoNewAuditAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReArmedTypeLaneDrainSqlTests.cs:ALaneReArmedBeforeThisFix_AsTheCensusFoundIt_IsAskedByTheDrainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReArmedTypeLaneDrainSqlTests.cs:AReArmedLane_AskedByTheDrain_WaitsItsBackOffBeforeTheNextAskAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReArmedTypeLaneDrainSqlTests.cs:ALaneTheComparisonNeverAsked_IsLeftToTheComparisonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReArmedTypeLaneDrainSqlTests.cs:AReArmedLaneFoundASurplus_IsNeverAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityReArmedTypeLaneDrainSqlTests.cs:ManyReArmedWholeHistoryLanes_AreStillAskedOnePerOriginAtATimeAsync</tests>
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
         AND t.origin_service_id = ANY(p_origin_ids) AND (t.last_repair_at IS NOT NULL OR t.given_up_rearms > 0)) THEN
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
        -- Asked once by the comparison; the drain only asks again. 1171 (#2966): or re-armed by the idle re-check, which
        -- gives the lane a fresh ladder and clears its last ask. Nothing else asks such a lane: the re-check takes only a
        -- lane that gave up or was answered, and a new windowed comparison reaches it only when an audit window does,
        -- which never happens for a lane above a seal held below it. A lane neither asked nor re-armed is still the
        -- comparison's to ask first.
        AND (l.last_repair_at IS NOT NULL OR l.given_up_rearms > 0)
        AND l.repair_attempts < p_max_attempts
        AND (l.answer_pending_until IS NULL OR l.answer_pending_until <= p_now)
        AND (l.last_repair_at IS NULL   -- 1171: a re-armed lane is asked on its first back-off step, at once
             OR (p_now - l.last_repair_at) >= make_interval(
                  secs => p_base_backoff_secs * POWER(2, LEAST(GREATEST(l.repair_attempts - 1, 0), 6))))
    ),
    -- The two holds below are probes per candidate, never a join over the ledger (LIMIT 1 keeps each a probe: the
    -- streams' through the primary key's (origin, tenant, type) prefix, the origin's whole-history asks through
    -- idx_integrity_ledger_whole_history_pending, 793): the type lane rows are few, the ledger is not.
    ranked AS (
      SELECT c.*,
             row_number() OVER (PARTITION BY c.origin_service_id, c.whole_history
                                ORDER BY c.last_repair_at ASC NULLS FIRST, c.first_seen_at ASC) AS place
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
      ORDER BY p.last_repair_at ASC NULLS FIRST, p.first_seen_at ASC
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
'1171 (#2966): the type-lane branch also asks a type lane the idle re-check re-armed (given_up_rearms > 0) that nothing asked since, at once, then on its ordinary ladder; a lane neither asked nor re-armed is left to the comparison. 998 (#2907): the type-lane branch also asks again for a type lane a confirmed checkpoint gap opened (is_deficit NULL) that no answer reached, on the same budget, back-off and holds; an answered one is left to the idle re-check (997). 793 (#2665): the one-whole-history-ask-per-origin hold counts every whole-history ask of the origin with its answer still pending, exhausted or not. 791 (#2658): first the type-lane (empty stream) deficit rows the comparison asked for once whose answer never came or left them short: past backoff, under the budget, no wait running, no per-stream row of the type awaiting its answer, and at most one whole-history (no window) ask per origin at a time; then, for the rest of p_limit, the per-stream deficit rows as 320 claims them, least-recently-attempted first. SKIP LOCKED against concurrent drainers, attempt stamped on claim, the claim that spends the last attempt marks the bucket exhausted. Never a bucket marked unhealable (249) or exhausted, or with an answer pending (320).';
