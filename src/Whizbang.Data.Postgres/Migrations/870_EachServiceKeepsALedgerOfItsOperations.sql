-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 870_EachServiceKeepsALedgerOfItsOperations.sql
-- Date: 2026-12-01
-- Description: Each service keeps a durable ledger of the long-running operations it was asked to run, starting with
--              perspective rebuilds (#2724, decided on #1374; fixes #2721).
--
--              One row per requested operation: what was asked for (kind, perspective, mode, the streams or all of
--              them, the caller's request id and archive choice), who asked, where it stands (requested, running,
--              succeeded, failed, refused, abandoned), how many times it was started, the counts its last attempt
--              reported, why it failed, and when it was requested, started, finished and is next due.
--
--              The rebuild request handler records every rebuild it accepts, so every caller gets a row:
--                * a whole-perspective blue-green rebuild is recorded 'requested', and the background rebuild worker
--                  claims it from here instead of an in-memory queue, so it survives a stopping host;
--                * a rebuild run where it was received is recorded 'running', leased to that instance;
--                * a rebuild recorded as a multi-stream run (208) is recorded 'running' and routed: its run's streams
--                  are worked by their owners, and the run's completion settles the row.
--
--              The lease: lease_instance_id holds a running row while that instance is live by the one liveness rule
--              (316, wh_instance_is_live). An instance that stops without finishing leaves its row to be claimed by
--              the next claim on any instance; a graceful stop hands the row back at once without counting the
--              attempt. A row that has lost its holder after its last attempt is abandoned rather than claimed again.
--              Claims take one row FOR UPDATE SKIP LOCKED, so two instances never run the same operation.
--
--              Cost: one insert per requested operation and a few updates per run. Nothing here is on the claim,
--              inbox or outbox paths. The claim and settle scans read only unfinished rows (idx_operations_open), the
--              reap only finished ones (idx_operations_finished).
--
--              Number 870: the first of the range reserved for #2724.
--
-- Reversal: lossy (the down file drops the functions and the table, with the operations it recorded)
-- Dependencies: 316 (wh_instance_is_live), 208 (wh_multi_stream_runs, wh_multi_stream_run_streams), the event store
-- Objects: wh_operations, wh_operation_request, wh_operation_claim, wh_operation_finish, wh_operation_release,
--          wh_operation_settle_runs, wh_operation_reap, wh_operation_read, wh_operation_last_stream_rebuild
-- Constants: none.

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operations (
  operation_id UUID PRIMARY KEY,
  kind TEXT NOT NULL,
  perspective_name TEXT NOT NULL,
  rebuild_mode SMALLINT NOT NULL,
  stream_ids UUID[] NULL,
  request_id UUID NULL,
  archived_data SMALLINT NOT NULL DEFAULT 0,
  requested_by TEXT NOT NULL,
  routed BOOLEAN NOT NULL DEFAULT FALSE,
  state TEXT NOT NULL CHECK (state IN ('requested', 'running', 'succeeded', 'failed', 'refused', 'abandoned')),
  attempts INTEGER NOT NULL DEFAULT 0,
  outcome_rebuilt INTEGER NULL,
  outcome_already_correct INTEGER NULL,
  outcome_refused INTEGER NULL,
  outcome_purged INTEGER NULL,
  outcome_write_refused INTEGER NULL,
  outcome_skipped INTEGER NULL,
  outcome_failed INTEGER NULL,
  last_reason TEXT NULL,
  requested_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
  started_at TIMESTAMPTZ NULL,
  finished_at TIMESTAMPTZ NULL,
  next_attempt_at TIMESTAMPTZ NULL,
  lease_instance_id UUID NULL,
  leased_at TIMESTAMPTZ NULL
);

COMMENT ON TABLE __SCHEMA__.wh_operations IS
  '870 (#2724): one row per long-running operation this service was asked to run (a perspective rebuild). '
  'state is requested, running, succeeded, failed, refused or abandoned; a running row is held by lease_instance_id '
  'while that instance is live, or by its multi-stream run when routed. Finished rows are reaped after the configured '
  'retention (Whizbang:Operations:FinishedRetention).';

-- The claim and the settle: unfinished rows, oldest first.
CREATE INDEX IF NOT EXISTS idx_operations_open
ON __SCHEMA__.wh_operations (requested_at, operation_id)
WHERE finished_at IS NULL;

-- The reap: finished rows by when they finished.
CREATE INDEX IF NOT EXISTS idx_operations_finished
ON __SCHEMA__.wh_operations (finished_at)
WHERE finished_at IS NOT NULL;

-- The last rebuild of a stream: a perspective's rows, newest first.
CREATE INDEX IF NOT EXISTS idx_operations_perspective
ON __SCHEMA__.wh_operations (perspective_name, requested_at DESC);

-- <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:RequestAsync_Queued_IsRecordedRequested_AndOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:RequestAsync_RunHere_IsRecordedRunningAndLeasedToThisInstanceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:RequestAsync_Routed_IsRecordedRunning_AndNeverClaimedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_request(
  p_operation_id UUID,
  p_kind TEXT,
  p_perspective_name TEXT,
  p_rebuild_mode SMALLINT,
  p_stream_ids UUID[],
  p_request_id UUID,
  p_archived_data SMALLINT,
  p_requested_by TEXT,
  p_start TEXT,
  p_instance_id UUID
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := clock_timestamp();
BEGIN
  IF p_start NOT IN ('queued', 'here', 'routed') THEN
    RAISE EXCEPTION 'wh_operation_request: p_start must be queued, here or routed, not %', p_start;
  END IF;

  INSERT INTO __SCHEMA__.wh_operations (
    operation_id, kind, perspective_name, rebuild_mode, stream_ids, request_id, archived_data, requested_by, routed,
    state, attempts, requested_at, started_at, lease_instance_id, leased_at)
  VALUES (
    p_operation_id, p_kind, p_perspective_name, p_rebuild_mode, p_stream_ids, p_request_id, p_archived_data,
    p_requested_by, p_start = 'routed',
    CASE WHEN p_start = 'queued' THEN 'requested' ELSE 'running' END,
    CASE WHEN p_start = 'here' THEN 1 ELSE 0 END,
    v_now,
    CASE WHEN p_start = 'queued' THEN NULL ELSE v_now END,
    CASE WHEN p_start = 'here' THEN p_instance_id END,
    CASE WHEN p_start = 'here' THEN v_now END)
  ON CONFLICT (operation_id) DO NOTHING;
  -- A repeat delivery of the same request: the first recording stands.
  RETURN FOUND;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_request(UUID, TEXT, TEXT, SMALLINT, UUID[], UUID, SMALLINT, TEXT, TEXT, UUID) IS
  '870 (#2724): records one requested operation, idempotent on its id; returns false for one already recorded. '
  'queued is recorded requested; here is recorded running and leased to the caller; routed is recorded running for '
  'its multi-stream run to settle.';

-- <docs>fundamentals/perspectives/rebuild#claimed-by-lease</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ClaimAsync_TakesTheOldestQueuedOperation_AndLeasesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ClaimAsync_TwoInstances_NeverClaimTheSameOperationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ClaimAsync_ARunningOperationWhoseHolderIsNoLongerLive_IsClaimedByAnotherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ClaimAsync_AnOperationThatLostItsHolderOnItsLastAttempt_IsAbandonedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:FinishAsync_WithARetry_QueuesItAgain_AndItIsNotClaimedBeforeItIsDueAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_claim(
  p_instance_id UUID,
  p_max_attempts INTEGER
) RETURNS TABLE (
  operation_id UUID,
  perspective_name TEXT,
  rebuild_mode SMALLINT,
  stream_ids UUID[],
  request_id UUID,
  archived_data SMALLINT,
  requested_by TEXT,
  attempts INTEGER
)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
DECLARE
  v_now TIMESTAMPTZ := clock_timestamp();
BEGIN
  -- A row whose holder stopped without finishing it on its last attempt is given up, not started again: a rebuild that
  -- takes its host down every time would otherwise take down every host in turn.
  UPDATE __SCHEMA__.wh_operations o
  SET state = 'abandoned',
      finished_at = v_now,
      lease_instance_id = NULL,
      leased_at = NULL,
      last_reason = format('The instance running it stopped without finishing it on each of its %s attempts.', o.attempts)
  WHERE o.finished_at IS NULL
    AND o.state = 'running'
    AND NOT o.routed
    AND o.attempts >= p_max_attempts
    AND o.lease_instance_id IS DISTINCT FROM p_instance_id
    AND (o.lease_instance_id IS NULL OR NOT __SCHEMA__.wh_instance_is_live(o.lease_instance_id));

  RETURN QUERY
  WITH candidate AS (
    SELECT o.operation_id
    FROM __SCHEMA__.wh_operations o
    WHERE o.finished_at IS NULL
      AND NOT o.routed
      AND (
        (o.state = 'requested' AND (o.next_attempt_at IS NULL OR o.next_attempt_at <= v_now))
        OR (o.state = 'running'
            AND o.lease_instance_id IS DISTINCT FROM p_instance_id
            AND (o.lease_instance_id IS NULL OR NOT __SCHEMA__.wh_instance_is_live(o.lease_instance_id))))
    ORDER BY o.requested_at, o.operation_id
    LIMIT 1
    FOR UPDATE OF o SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_operations o
  SET state = 'running',
      attempts = o.attempts + 1,
      started_at = v_now,
      next_attempt_at = NULL,
      lease_instance_id = p_instance_id,
      leased_at = v_now
  FROM candidate c
  WHERE o.operation_id = c.operation_id
  RETURNING o.operation_id, o.perspective_name, o.rebuild_mode, o.stream_ids, o.request_id, o.archived_data,
            o.requested_by, o.attempts;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_claim(UUID, INTEGER) IS
  '870 (#2724): abandons running rows whose holder is not live after p_max_attempts attempts, then claims the oldest '
  'due row for p_instance_id: a requested one past next_attempt_at, or a running one whose holder is not live. One '
  'row, FOR UPDATE SKIP LOCKED; routed rows are never claimed.';

-- <docs>fundamentals/perspectives/rebuild#reading-an-operation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_ReturnsTheRecordedOutcomeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:FinishAsync_ByAnInstanceThatDoesNotHoldIt_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:FinishAsync_WithARetry_QueuesItAgain_AndItIsNotClaimedBeforeItIsDueAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_finish(
  p_operation_id UUID,
  p_instance_id UUID,
  p_state TEXT,
  p_reason TEXT,
  p_rebuilt INTEGER,
  p_already_correct INTEGER,
  p_refused INTEGER,
  p_purged INTEGER,
  p_write_refused INTEGER,
  p_skipped INTEGER,
  p_failed INTEGER,
  p_retry_after INTERVAL
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := clock_timestamp();
BEGIN
  IF p_state NOT IN ('succeeded', 'failed', 'refused') THEN
    RAISE EXCEPTION 'wh_operation_finish: p_state must be succeeded, failed or refused, not %', p_state;
  END IF;

  UPDATE __SCHEMA__.wh_operations o
  SET state = CASE WHEN p_retry_after IS NULL THEN p_state ELSE 'requested' END,
      finished_at = CASE WHEN p_retry_after IS NULL THEN v_now END,
      next_attempt_at = CASE WHEN p_retry_after IS NOT NULL THEN v_now + p_retry_after END,
      outcome_rebuilt = p_rebuilt,
      outcome_already_correct = p_already_correct,
      outcome_refused = p_refused,
      outcome_purged = p_purged,
      outcome_write_refused = p_write_refused,
      outcome_skipped = p_skipped,
      outcome_failed = p_failed,
      last_reason = p_reason,
      lease_instance_id = NULL,
      leased_at = NULL
  WHERE o.operation_id = p_operation_id
    AND o.state = 'running'
    AND o.lease_instance_id = p_instance_id;
  RETURN FOUND;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_finish(UUID, UUID, TEXT, TEXT, INTEGER, INTEGER, INTEGER, INTEGER, INTEGER, INTEGER, INTEGER, INTERVAL) IS
  '870 (#2724): records how the holder''s attempt ended: finished in p_state with its counts and reason, or, with '
  'p_retry_after, queued again for then. Only the instance holding the row may record it.';

-- <docs>fundamentals/perspectives/rebuild#claimed-by-lease</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReleaseAsync_HandsTheOperationBack_WithoutCountingTheAttemptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_release(
  p_operation_id UUID,
  p_instance_id UUID
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
BEGIN
  UPDATE __SCHEMA__.wh_operations o
  SET state = 'requested',
      attempts = GREATEST(o.attempts - 1, 0),
      lease_instance_id = NULL,
      leased_at = NULL
  WHERE o.operation_id = p_operation_id
    AND o.state = 'running'
    AND o.lease_instance_id = p_instance_id;
  RETURN FOUND;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_release(UUID, UUID) IS
  '870 (#2724): a stopping holder hands its running row back to the queue without counting the attempt.';

-- <docs>fundamentals/perspectives/rebuild#routed-rebuilds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:SettleRunsAsync_ACompletedRun_FinishesItsOperationFromTheStreamsOutcomesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:SettleRunsAsync_ARunWithAFailedStream_FinishesItFailedWithTheErrorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:SettleRunsAsync_ARunNoLongerRecorded_AbandonsItsOperation_AndAnUnfinishedRunIsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_settle_runs()
RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := clock_timestamp();
  v_count INTEGER;
BEGIN
  WITH open_routed AS (
    SELECT o.operation_id, r.run_id, r.completed_at
    FROM __SCHEMA__.wh_operations o
    LEFT JOIN __SCHEMA__.wh_multi_stream_runs r ON r.run_id = o.operation_id
    WHERE o.routed
      AND o.finished_at IS NULL
      AND (r.run_id IS NULL OR r.completed_at IS NOT NULL)
    FOR UPDATE OF o SKIP LOCKED
  ),
  counts AS (
    SELECT s.run_id,
           count(*) FILTER (WHERE s.outcome = 1)::INTEGER AS succeeded,
           count(*) FILTER (WHERE s.outcome = 2)::INTEGER AS failed,
           min(s.error) FILTER (WHERE s.outcome = 2) AS first_error
    FROM __SCHEMA__.wh_multi_stream_run_streams s
    WHERE s.run_id IN (SELECT x.run_id FROM open_routed x WHERE x.run_id IS NOT NULL)
    GROUP BY s.run_id
  )
  UPDATE __SCHEMA__.wh_operations o
  SET state = CASE
        WHEN x.run_id IS NULL THEN 'abandoned'
        WHEN COALESCE(c.failed, 0) = 0 THEN 'succeeded'
        ELSE 'failed'
      END,
      finished_at = COALESCE(x.completed_at, v_now),
      attempts = GREATEST(o.attempts, 1),
      outcome_rebuilt = CASE WHEN x.run_id IS NULL THEN NULL ELSE COALESCE(c.succeeded, 0) END,
      outcome_already_correct = CASE WHEN x.run_id IS NULL THEN NULL ELSE 0 END,
      outcome_refused = CASE WHEN x.run_id IS NULL THEN NULL ELSE 0 END,
      outcome_purged = CASE WHEN x.run_id IS NULL THEN NULL ELSE 0 END,
      outcome_write_refused = CASE WHEN x.run_id IS NULL THEN NULL ELSE 0 END,
      outcome_skipped = CASE WHEN x.run_id IS NULL THEN NULL ELSE 0 END,
      outcome_failed = CASE WHEN x.run_id IS NULL THEN NULL ELSE COALESCE(c.failed, 0) END,
      last_reason = CASE
        WHEN x.run_id IS NULL THEN 'The multi-stream run it was recorded as is no longer recorded.'
        ELSE c.first_error
      END
  FROM open_routed x
  LEFT JOIN counts c ON c.run_id = x.run_id
  WHERE o.operation_id = x.operation_id;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  RETURN v_count;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_settle_runs() IS
  '870 (#2724): finishes each routed row whose multi-stream run completed (succeeded when no stream failed, else '
  'failed with the first error; rebuilt and failed counts from the run''s streams), and abandons one whose run is no '
  'longer recorded. Returns how many rows it finished.';

-- <docs>fundamentals/perspectives/rebuild#ledger-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReapAsync_DeletesOnlyFinishedOperationsPastTheRetention_UpToTheLimitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_reap(
  p_retention INTERVAL,
  p_limit INTEGER
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_count INTEGER;
BEGIN
  DELETE FROM __SCHEMA__.wh_operations o
  WHERE o.operation_id IN (
    SELECT x.operation_id
    FROM __SCHEMA__.wh_operations x
    WHERE x.finished_at IS NOT NULL
      AND x.finished_at < clock_timestamp() - p_retention
    ORDER BY x.finished_at
    LIMIT p_limit);
  GET DIAGNOSTICS v_count = ROW_COUNT;
  RETURN v_count;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_reap(INTERVAL, INTEGER) IS
  '870 (#2724): deletes up to p_limit finished rows that finished more than p_retention ago, oldest first. '
  'Unfinished rows are never deleted.';

-- <docs>fundamentals/perspectives/rebuild#reading-an-operation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_ReturnsTheRecordedOutcomeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_AnUnknownId_IsNullAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_read(
  p_operation_id UUID
) RETURNS SETOF __SCHEMA__.wh_operations
LANGUAGE sql
STABLE
AS $$
  SELECT o.* FROM __SCHEMA__.wh_operations o WHERE o.operation_id = p_operation_id;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_read(UUID) IS
  '870 (#2724): one recorded operation by its id; no row when none is recorded (or it was reaped).';

-- <docs>fundamentals/perspectives/rebuild#the-last-rebuild-of-a-stream</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadLastStreamRebuildAsync_ReturnsTheLatestOperationCoveringTheStream_AndWhetherEventsArrivedSinceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadLastStreamRebuildAsync_AWholePerspectiveRebuild_CoversEveryStreamAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_operation_last_stream_rebuild(
  p_perspective_name TEXT,
  p_stream_id UUID
) RETURNS TABLE (
  operation_id UUID,
  kind TEXT,
  perspective_name TEXT,
  rebuild_mode SMALLINT,
  stream_ids UUID[],
  requested_by TEXT,
  state TEXT,
  attempts INTEGER,
  outcome_rebuilt INTEGER,
  outcome_already_correct INTEGER,
  outcome_refused INTEGER,
  outcome_purged INTEGER,
  outcome_write_refused INTEGER,
  outcome_skipped INTEGER,
  outcome_failed INTEGER,
  last_reason TEXT,
  requested_at TIMESTAMPTZ,
  started_at TIMESTAMPTZ,
  finished_at TIMESTAMPTZ,
  next_attempt_at TIMESTAMPTZ,
  events_since BOOLEAN
)
LANGUAGE sql
STABLE
AS $$
  SELECT o.operation_id, o.kind, o.perspective_name, o.rebuild_mode, o.stream_ids, o.requested_by, o.state, o.attempts,
         o.outcome_rebuilt, o.outcome_already_correct, o.outcome_refused, o.outcome_purged, o.outcome_write_refused,
         o.outcome_skipped, o.outcome_failed, o.last_reason, o.requested_at, o.started_at, o.finished_at,
         o.next_attempt_at,
         EXISTS (
           SELECT 1 FROM __SCHEMA__.wh_event_store e
           WHERE e.stream_id = p_stream_id
             AND e.created_at > COALESCE(o.started_at, o.requested_at)) AS events_since
  FROM __SCHEMA__.wh_operations o
  WHERE o.perspective_name = p_perspective_name
    AND (o.stream_ids IS NULL OR p_stream_id = ANY (o.stream_ids))
  ORDER BY o.requested_at DESC, o.operation_id DESC
  LIMIT 1;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_operation_last_stream_rebuild(TEXT, UUID) IS
  '870 (#2724): the most recently requested rebuild of the perspective that named the stream or every stream, '
  'whatever its state, and whether the stream has events stored after that rebuild started (or was requested).';
