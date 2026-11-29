-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 791_AnUnansweredWholeTypeAskIsAskedAgain.sql
-- Date: 2026-11-29
-- Description: The paced repair drain asks again for a whole-type repair whose answer never came (#2658).
--
--              A whole-type ask (a bulk backfill of one tenant and type over a compared window, or a confirmed
--              checkpoint gap) is recorded on the type lane: the ledger row with the empty stream id. Only the
--              type-level comparison that found the deficit granted it, and the drain (320) and the idle re-check
--              (404) both leave the type lane out. So an ask whose answer never came was asked again only if a later
--              type-level comparison of the same window sighted the bucket again, and once that comparison stopped
--              recurring (the window was sealed past, or fell out of the windows an audit asks for) nothing asked again
--              and nothing marked the row exhausted or unhealable. The row stayed open for good. Two shapes were left:
--              a lapsed wait (answer_pending_until passed, answered_at NULL), and an ask granted whose send was
--              skipped (no origin request topic was known yet), which recorded one attempt and no wait and no window.
--
--              wh_integrity_claim_repair_drain: re-created from 320 with a type-lane lane claimed first. A type-lane
--              DEFICIT row the comparison has asked for at least once (last_repair_at set), not unhealable and not
--              exhausted, under the budget and past its backoff, with no wait still running, is claimed again; an
--              answered one too, since the comparison that would judge its answer may never come, so the budget is
--              what ends it. Never while a per-stream row of the same type awaits its answer (the per-stream asks
--              already re-ship those events, as the grant path rules, 320). A row with a recorded window is asked over
--              that window. A row without one is asked over the whole history, bounded at the origin by its per-request
--              event cap: at most one such ask per origin at a time, and none while one of the origin's is still
--              waiting for its answer. The claim stamps the attempt exactly as the per-stream lane does, clears
--              answered_at as the grant path does, and spends the last attempt into exhausted_at. The per-stream lane
--              fills the rest of the bound exactly as 320 claims it.
--
--              idx_integrity_ledger_type_lane_open (new): the type-lane rows the lane may claim, so the lane reaches
--              them without walking an origin's per-stream rows.
--
--              Rows already stuck need no data step: the first drain tick after deploy claims them through this lane.
--
--              Number 791: 790 is the highest on develop.
--
-- Reversal: reversible (the index is dropped and the claim restored from 320; attempts the type lane spent stay spent,
--           as any claimed attempt does)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until), 249 (unhealable_at), 251 (is_deficit),
--               320 (answer_pending_until, answered_at, exhausted_at, wh_integrity_claim_repair_drain, copied with the
--               delta above), 383 (the type lane keeps its requested window)
-- Objects: wh_integrity_claim_repair_drain, idx_integrity_ledger_type_lane_open
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE INDEX IF NOT EXISTS idx_integrity_ledger_type_lane_open
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, last_repair_at)
  WHERE stream_id = __EMPTY_UUID__::uuid AND is_deficit AND unhealable_at IS NULL AND exhausted_at IS NULL;

COMMENT ON INDEX __SCHEMA__.idx_integrity_ledger_type_lane_open IS
'791 (#2658): the type-lane deficit rows (the empty stream) not unhealable and not exhausted, which the paced drain may ask again for.';

-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_repair_drain');

-- Re-created from 320; a type-lane ask whose answer never came is claimed again, ahead of the per-stream rows.
-- <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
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
  -- idx_integrity_ledger_type_lane_open decides whether the lane runs at all.
  IF EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_integrity_ledger t
       WHERE t.stream_id = __EMPTY_UUID__::uuid AND t.is_deficit AND t.unhealable_at IS NULL AND t.exhausted_at IS NULL
         AND t.origin_service_id = ANY(p_origin_ids) AND t.last_repair_at IS NOT NULL) THEN
    RETURN QUERY
    WITH candidates AS MATERIALIZED (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.last_repair_at, l.first_seen_at,
             (l.window_from IS NULL OR l.window_until IS NULL) AS whole_history
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.stream_id = __EMPTY_UUID__::uuid
        AND l.is_deficit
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
    -- idx_integrity_ledger_type_lane_open): the type lane rows are few, the ledger is not.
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
      -- A whole-history ask re-ships a whole type: one per origin at a time.
      LEFT JOIN LATERAL (
        SELECT 1 AS waiting FROM __SCHEMA__.wh_integrity_ledger w
        WHERE r.whole_history AND w.origin_service_id = r.origin_service_id AND w.stream_id = __EMPTY_UUID__::uuid
          AND w.is_deficit AND w.unhealable_at IS NULL AND w.exhausted_at IS NULL   -- idx_integrity_ledger_type_lane_open
          AND (w.window_from IS NULL OR w.window_until IS NULL)
          AND w.answer_pending_until > p_now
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
      WHERE l.is_deficit AND l.unhealable_at IS NULL AND l.exhausted_at IS NULL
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
'791 (#2658): first the type-lane (empty stream) deficit rows the comparison asked for once whose answer never came or left them short: past backoff, under the budget, no wait running, no per-stream row of the type awaiting its answer, and at most one whole-history (no window) ask per origin at a time; then, for the rest of p_limit, the per-stream deficit rows as 320 claims them, least-recently-attempted first. SKIP LOCKED against concurrent drainers, attempt stamped on claim, the claim that spends the last attempt marks the bucket exhausted. Never a bucket marked unhealable (249) or exhausted, or with an answer pending (320).';
