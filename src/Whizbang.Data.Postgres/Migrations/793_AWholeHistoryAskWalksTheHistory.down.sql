-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 793_AWholeHistoryAskWalksTheHistory.sql (#2664, #2665): wh_integrity_claim_repair_drain as 791 defined
-- it, wh_integrity_mark_answer_pending as 383 defined it, the walk function, both indexes and both columns dropped. A
-- walk in progress is forgotten, so its row is asked from the beginning again, as before 793.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_type_lane_walk');

-- ---------------------------------------------------------------------------------------------
-- wh_integrity_mark_answer_pending: 383's definition, whole.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_mark_answer_pending');

-- Records that requests for these buckets left. A type-lane key (the empty stream) is the bulk or checkpoint request
-- for the whole type: its own row, and the per-stream rows of the type whose stamped window lies inside
-- [p_window_from, p_window_until] (every per-stream row of the type when either bound is NULL). 383 (#2211): the type
-- lane's own row keeps the request's window when both bounds are given, so its answer is judged against what was asked.
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_ABucketWithItsAnswerPending_IsNotClaimed_UntilTheAnswerTimeoutPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:MarkAnswerPending_OnTheTypeLane_CoversThePerStreamRowsInsideItsWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:TryBeginRepair_WhileItsOwnAnswerIsPending_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:MarkAnswerPending_OnTheTypeLane_StampsTheRequestsWindowOnItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_mark_answer_pending(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_now               TIMESTAMPTZ,
  p_timeout_secs      INTEGER
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_marked INTEGER;
BEGIN
  WITH keys AS (
    SELECT DISTINCT COALESCE(k.tenant, '') AS tenant, k.etype, k.sid
    FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant, etype, sid)
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET answer_pending_until = p_now + make_interval(secs => p_timeout_secs),
      answered_at          = NULL,
      last_touched         = p_now,
      -- 383 (#2211): the type lane's own row keeps the window its request asked for (the ledger's units: the request's
      -- exclusive floor plus one, its inclusive ceiling plus one), which its answer is judged against.
      window_from          = CASE WHEN l.stream_id = __EMPTY_UUID__::uuid AND p_window_from IS NOT NULL AND p_window_until IS NOT NULL
                                  THEN p_window_from ELSE l.window_from END,
      window_until         = CASE WHEN l.stream_id = __EMPTY_UUID__::uuid AND p_window_from IS NOT NULL AND p_window_until IS NOT NULL
                                  THEN p_window_until ELSE l.window_until END
  WHERE l.origin_service_id = p_origin_service_id
    AND EXISTS (
      SELECT 1 FROM keys k
      WHERE l.tenant_scope = k.tenant AND l.event_type = k.etype
        AND (l.stream_id = k.sid
             OR (k.sid = __EMPTY_UUID__::uuid
                 AND (p_window_from IS NULL OR p_window_until IS NULL
                      OR (l.window_from >= p_window_from AND l.window_until <= p_window_until)))));
  GET DIAGNOSTICS v_marked = ROW_COUNT;
  RETURN v_marked;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_mark_answer_pending(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, TIMESTAMPTZ, INTEGER) IS
'383 (#2211): the type lane''s own row keeps the request''s window when both bounds are given. 320 (#2029, #2034): records that repair requests for the keyed buckets left, so neither grant path asks again for p_timeout_secs or until a bundle answers. A type-lane key also covers the per-stream rows of its type inside the request''s window. Returns the rows marked.';

-- ---------------------------------------------------------------------------------------------
-- wh_integrity_claim_repair_drain: 791's definition, whole.
-- ---------------------------------------------------------------------------------------------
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

DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_whole_history_pending;
DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_walk_request;
-- RECLAIM: not required: both columns are NULL on every row but the few type lanes with a walk in progress, so the
--          dropped bytes are a handful of rows' worth.
ALTER TABLE __SCHEMA__.wh_integrity_ledger DROP COLUMN IF EXISTS walk_request_id;
-- RECLAIM: not required, as above.
ALTER TABLE __SCHEMA__.wh_integrity_ledger DROP COLUMN IF EXISTS walk_after;
