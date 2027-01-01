-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 791_AnUnansweredWholeTypeAskIsAskedAgain.sql (#2658): wh_integrity_claim_repair_drain as 320 defined
-- it, with no type-lane lane, and the type lane's partial index dropped. 791 stored no data of its own: the attempts its
-- lane spent are ordinary claimed attempts.

DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_type_lane_open;

-- ---------------------------------------------------------------------------------------------
-- wh_integrity_claim_repair_drain: 320's definition, whole.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_repair_drain');

-- Re-created from 251; the eligibility adds the answer and exhaustion states and drops the terminal cadence.
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_ABucketWithItsAnswerPending_IsNotClaimed_UntilTheAnswerTimeoutPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Claim_PastTheAttemptBudget_StopsForGood_AndCountsAsExhaustedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ClearsThePending_AndTheBucketWaitsForTheNextComparisonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PacedRepairDrainSqlTests.cs:Claim_PastCap_RetriesAtTerminalCadenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PacedRepairDrainSqlTests.cs:Claim_ALedgerFullOfSurpluses_ReadsOnlyTheDeficitsThroughThePartialIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PacedRepairDrainSqlTests.cs:Claim_NeverReturnsTheSyntheticBulkLane_AndOrdersLeastRecentlyAttemptedFirstAsync</tests>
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
BEGIN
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
    LIMIT p_limit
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
'Atomically claims up to p_limit repair-eligible DEFICIT ledger rows for the paced drain, least-recently-attempted first, SKIP LOCKED against concurrent drainers, attempt stamped on claim. Never a bucket marked unhealable (249), answered or exhausted, or with an answer pending (320); the backoff doubles up to 6 times and the claim that spends the last attempt marks the bucket exhausted. There is no terminal cadence.';
