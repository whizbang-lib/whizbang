-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 793_AWholeHistoryAskWalksTheHistory.sql
-- Date: 2026-11-29
-- Description: A whole-history type-lane repair walks the origin's history instead of repeating its head (#2664), and
--              the one-whole-history-ask-per-origin hold counts an exhausted ask still being answered (#2665).
--
--              #2664. Since 791 the paced drain asks again for a type-lane deficit (the ledger row with the empty stream)
--              whose answer never came. A row with no recorded window is asked over the type's whole history, and the
--              origin answers at most its per-request event cap of it, from the start (an ordinary request selects in
--              (stream, version) order and carries no continuation). Every attempt re-shipped the same first events, the
--              comparison still showed the deficit, and a gap larger than the cap ended exhausted with the rest missing.
--
--              The paced backfill (#2092) already pages a type's history: a request that names a backfill id is one
--              window, selected in commit order from its floor up to the origin's cap, and its answer
--              (BackfillWindowAnswer) says where it stopped and whether more remains. The drain now asks a whole-history
--              type lane as such a window, with the request's own id as the window's id, from where the row's last
--              window stopped, and the row keeps that position:
--
--              1. wh_integrity_ledger.walk_after, walk_request_id (new columns): where the row's walk continues (the
--                 origin commit sequence its last window stopped at; NULL from the beginning) and the walk step awaiting
--                 its window answer (NULL: none).
--              2. idx_integrity_ledger_walk_request (new): the rows awaiting a walk step, by its id, so an answer is one
--                 probe. Only those rows are in it.
--              3. wh_integrity_mark_answer_pending: re-created from 383 with p_walk_request_id (default NULL) folded into
--                 its UPDATE: the type lane's own row records the walk step it awaits, and any other ask of it clears it.
--              4. wh_integrity_record_type_lane_walk (new): applies a window answer to the row awaiting that step: it
--                 continues after the answer's stop when more remains, and starts again from the beginning when the
--                 answer reached the origin's head. A late answer to an earlier step, or one for a row since asked
--                 another way, moves nothing.
--
--              The claim needs no change for the walk: the drain reads walk_after from the claimed row, as it reads the
--              row's missing event. A walk whose origin no longer holds the events reaches the head with nothing shipped
--              and starts again, on the same attempt budget, so the row still ends exhausted (or unhealable, when a whole
--              answer brought nothing new).
--
--              #2665. 791's hold allowed at most one whole-history ask per origin at a time by probing the origin's type
--              lanes awaiting an answer, but only those not exhausted. The claim that spends a row's last attempt marks it
--              exhausted and its ask still leaves, so while the origin was still answering it a second whole-history ask
--              went beside it. wh_integrity_claim_repair_drain: re-created from 791; the hold counts every whole-history
--              ask of the origin with its answer pending, exhausted or not, through
--              idx_integrity_ledger_whole_history_pending (new: the type lanes with no recorded window and an answer
--              pending; few rows, written only when a type lane's wait is recorded or cleared).
--
--              Number 793: 792 is the highest on develop.
--
-- Reversal: reversible (the claim and wh_integrity_mark_answer_pending are restored from 791 and 383, the walk function,
--           both indexes and both columns dropped; a walk in progress then starts again from the beginning)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until), 320 (answer_pending_until), 383
--               (wh_integrity_mark_answer_pending, copied with the delta above), 791 (wh_integrity_claim_repair_drain,
--               copied with the delta above)
-- Objects: wh_integrity_ledger, idx_integrity_ledger_walk_request, idx_integrity_ledger_whole_history_pending,
--          wh_integrity_mark_answer_pending, wh_integrity_record_type_lane_walk, wh_integrity_claim_repair_drain
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger ADD COLUMN IF NOT EXISTS walk_after BIGINT;
ALTER TABLE __SCHEMA__.wh_integrity_ledger ADD COLUMN IF NOT EXISTS walk_request_id UUID;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.walk_after IS
'793 (#2664): on a type lane with no recorded window, the origin commit sequence its whole-history walk continues after (where its last window answer stopped at the origin''s cap); NULL walks from the beginning.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.walk_request_id IS
'793 (#2664): the whole-history walk step (its window''s backfill id) the type lane awaits the answer to; NULL when none.';

CREATE INDEX IF NOT EXISTS idx_integrity_ledger_walk_request
  ON __SCHEMA__.wh_integrity_ledger (walk_request_id)
  WHERE walk_request_id IS NOT NULL;

COMMENT ON INDEX __SCHEMA__.idx_integrity_ledger_walk_request IS
'793 (#2664): the type lanes awaiting a whole-history walk step, by the step''s id, so its window answer is one probe.';

CREATE INDEX IF NOT EXISTS idx_integrity_ledger_whole_history_pending
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, answer_pending_until)
  WHERE stream_id = __EMPTY_UUID__::uuid AND (window_from IS NULL OR window_until IS NULL) AND answer_pending_until IS NOT NULL;

COMMENT ON INDEX __SCHEMA__.idx_integrity_ledger_whole_history_pending IS
'793 (#2665): the type lanes with no recorded window whose answer is pending, exhausted or not: the drain''s one-whole-history-ask-per-origin hold.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_mark_answer_pending: last word 383, copied whole with the 793 delta (the walk step it awaits).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_mark_answer_pending');

-- Records that requests for these buckets left. A type-lane key (the empty stream) is the bulk or checkpoint request
-- for the whole type: its own row, and the per-stream rows of the type whose stamped window lies inside
-- [p_window_from, p_window_until] (every per-stream row of the type when either bound is NULL). 383 (#2211): the type
-- lane's own row keeps the request's window when both bounds are given, so its answer is judged against what was asked.
-- 793 (#2664): and records p_walk_request_id as the whole-history walk step it awaits (NULL: none), so the step's window
-- answer (wh_integrity_record_type_lane_walk) finds the row, and an answer to an earlier step does not.
-- <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_ABucketWithItsAnswerPending_IsNotClaimed_UntilTheAnswerTimeoutPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:MarkAnswerPending_OnTheTypeLane_CoversThePerStreamRowsInsideItsWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:TryBeginRepair_WhileItsOwnAnswerIsPending_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.cs:MarkAnswerPending_OnTheTypeLane_StampsTheRequestsWindowOnItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerToAStepNoLongerAwaited_MovesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_mark_answer_pending(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_now               TIMESTAMPTZ,
  p_timeout_secs      INTEGER,
  p_walk_request_id   UUID DEFAULT NULL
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
                                  THEN p_window_until ELSE l.window_until END,
      -- 793 (#2664): the type lane's own row records the walk step it now awaits; any other ask of it awaits none.
      walk_request_id      = CASE WHEN l.stream_id = __EMPTY_UUID__::uuid THEN p_walk_request_id ELSE l.walk_request_id END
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

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_mark_answer_pending(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, TIMESTAMPTZ, INTEGER, UUID) IS
'793 (#2664): the type lane''s own row records p_walk_request_id as the whole-history walk step it awaits (NULL clears it). 383 (#2211): the type lane''s own row keeps the request''s window when both bounds are given. 320 (#2029, #2034): records that repair requests for the keyed buckets left, so neither grant path asks again for p_timeout_secs or until a bundle answers. A type-lane key also covers the per-stream rows of its type inside the request''s window. Returns the rows marked.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_record_type_lane_walk (new): a whole-history walk step's window answer.
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_type_lane_walk');

-- Applies the origin's window answer (BackfillWindowAnswer) to the type lane awaiting that walk step: the walk continues
-- after p_stopped_at when more remains (p_has_more), and starts again from the beginning when the answer reached the
-- origin's head. The step stops being awaited either way. Returns the rows that took it: 0 for an answer to anything
-- else (a subscription backfill, a later step, a row since asked another way).
-- <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatReachedTheHead_StartsTheNextWalkFromTheBeginningAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerToAStepNoLongerAwaited_MovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceTypeLaneWalkTests.cs:Drain_AWindowlessTypeLaneDeficitLargerThanTheOriginsCap_IsWalked_AndHealsWithinTheBudgetAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_type_lane_walk(
  p_origin_service_id UUID,
  p_request_id        UUID,
  p_stopped_at        BIGINT,
  p_has_more          BOOLEAN,
  p_now               TIMESTAMPTZ
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_taken INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET walk_after      = CASE WHEN p_has_more THEN COALESCE(p_stopped_at, l.walk_after) ELSE NULL END,
      walk_request_id = NULL,
      last_touched    = p_now
  WHERE l.walk_request_id = p_request_id   -- idx_integrity_ledger_walk_request
    AND l.origin_service_id = p_origin_service_id
    AND l.stream_id = __EMPTY_UUID__::uuid;
  GET DIAGNOSTICS v_taken = ROW_COUNT;
  RETURN v_taken;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_type_lane_walk(UUID, UUID, BIGINT, BOOLEAN, TIMESTAMPTZ) IS
'793 (#2664): applies a whole-history walk step''s window answer to the type lane of p_origin_service_id awaiting step p_request_id: walk_after moves to p_stopped_at when p_has_more, and is cleared (the next walk starts at the beginning) when the answer reached the origin''s head; the step stops being awaited. Returns the rows that took it (0 or 1).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_repair_drain: last word 791, copied whole with the 793 delta (the hold counts exhausted asks).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_repair_drain');

-- Re-created from 791 (#2665): the one-whole-history-ask-per-origin hold counts every such ask with its answer still
-- pending, an exhausted one too. From 320, 791: a type-lane ask whose answer never came is claimed again, ahead of the
-- per-stream rows.
-- <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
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
'793 (#2665): the one-whole-history-ask-per-origin hold counts every whole-history ask of the origin with its answer still pending, exhausted or not. 791 (#2658): first the type-lane (empty stream) deficit rows the comparison asked for once whose answer never came or left them short: past backoff, under the budget, no wait running, no per-stream row of the type awaiting its answer, and at most one whole-history (no window) ask per origin at a time; then, for the rest of p_limit, the per-stream deficit rows as 320 claims them, least-recently-attempted first. SKIP LOCKED against concurrent drainers, attempt stamped on claim, the claim that spends the last attempt marks the bucket exhausted. Never a bucket marked unhealable (249) or exhausted, or with an answer pending (320).';
