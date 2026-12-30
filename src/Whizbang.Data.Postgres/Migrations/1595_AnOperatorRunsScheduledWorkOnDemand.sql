-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1595_AnOperatorRunsScheduledWorkOnDemand.sql
-- Date: 2026-12-23
-- Description: An operator can run, on demand, the work Whizbang otherwise runs only on a schedule or when the service is
--              idle (#3290): the maintenance cycle's tasks and steps, the integrity checks and the other timed workers.
--
--              wh_run_requests carries each run, so a request survives a restart and its outcome is readable afterwards.
--              The instance that receives the command records the row, keyed by the request id (the command's, or its
--              message id), so a redelivered command is one request. The duty holder claims it on its next tick, woken by
--              the run-request doorbell (wh_run_request on the signal bus), runs what it names, and records each task's
--              outcome (results, JSONB) on the same row.
--
--                status          Pending, then Running, then Done, Failed or Refused. A refusal on receipt (unknown name,
--                                paused service, authorization) is recorded at once with its reason in error.
--                lease_until     a claim holds until it; a Running request past it is reclaimed by the next claim, so a
--                                holder that died mid-run does not strand it. Renewed after each task.
--                coalesced_into  a request for work already Pending or Running (same kind, role, names, origin and
--                                idle-gate choice) is recorded under its own id but runs with the open one, and ends with
--                                it, with the same outcome.
--                waits_for_idle_gate  a maintenance request that does not pass over the idle gate is claimed only in a
--                                pass the gate admits; every other request is claimed on the next tick.
--                kind, target_role  a registered name and a duty role, not enums, so later kinds and targets need no new
--                                table (#3291).
--
--              Finished rows roll off under the Queues retention: wh_sweep_operational_retention is 535's, copied whole,
--              with that section added. The exclusion and archive-restore request tables are unchanged.
--
--              Cost: nothing on the store, receive, claim or drain paths. One row per operator request; one probe of the
--              open index per maintenance tick on the duty holder.
--
--              Number 1595: 1590 to 1594 are #3289's.
--
-- Reversal: reversible (the down file drops the table and its functions and restores 535's sweep)
-- Dependencies: 330 (wh_publish_signal), 535 (wh_sweep_operational_retention, copied with the delta)
-- Objects: wh_run_requests, wh_submit_run_request, wh_claim_run_requests, wh_run_requests_waiting,
--          wh_renew_run_request_lease, wh_complete_run_request, wh_sweep_operational_retention
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_run_requests (
  request_id          UUID        NOT NULL PRIMARY KEY,
  kind                TEXT        NOT NULL,                  -- a registered name: maintenance, integrity, worker
  target_role         TEXT        NOT NULL,                  -- the duty role whose holder runs it: maintainer
  targets             TEXT[]      NOT NULL DEFAULT '{}',     -- the names it runs, sorted; empty for all of its kind
  origin_service_id   UUID,                                  -- an integrity check limited to one origin
  skip_idle_gate      BOOLEAN     NOT NULL DEFAULT false,
  waits_for_idle_gate BOOLEAN     NOT NULL DEFAULT false,
  report_back         BOOLEAN     NOT NULL DEFAULT false,
  reason              TEXT,
  requested_by        TEXT,
  requested_at        TIMESTAMPTZ NOT NULL,
  status              TEXT        NOT NULL DEFAULT 'Pending',
  coalesced_into      UUID,
  claimed_by          UUID,
  lease_until         TIMESTAMPTZ,
  started_at          TIMESTAMPTZ,
  completed_at        TIMESTAMPTZ,
  results             JSONB,
  error               TEXT,
  CONSTRAINT ck_run_requests_status CHECK (status IN ('Pending', 'Running', 'Done', 'Failed', 'Refused'))
);

COMMENT ON TABLE __SCHEMA__.wh_run_requests IS
'1595 (#3290): on-demand runs of scheduled and idle-gated work, one row per request (keyed by the command''s request or message id). Recorded by the receiving instance, claimed by the duty holder under a lease, ended with each task''s outcome in results. Finished rows roll off under the Queues retention.';

-- The claim: the open requests of a role, oldest first, by whether they wait for the idle gate.
CREATE INDEX IF NOT EXISTS idx_run_requests_open
  ON __SCHEMA__.wh_run_requests (target_role, waits_for_idle_gate, requested_at)
  WHERE status IN ('Pending', 'Running') AND coalesced_into IS NULL;

-- The coalesced requests of an open one, ended with it.
CREATE INDEX IF NOT EXISTS idx_run_requests_coalesced
  ON __SCHEMA__.wh_run_requests (coalesced_into) WHERE coalesced_into IS NOT NULL;

-- The retention sweep: finished requests by when they ended.
CREATE INDEX IF NOT EXISTS idx_run_requests_finished
  ON __SCHEMA__.wh_run_requests (completed_at) WHERE status IN ('Done', 'Failed', 'Refused');

SELECT __SCHEMA__.drop_all_overloads('wh_submit_run_request');
-- ── wh_submit_run_request ──────────────────────────────────────────────────────────────────
-- Records a request once per id: a second call under an id already recorded changes nothing and answers the stored row
-- with recorded = false. A refusal (p_refused) is recorded ended, with its reason. Otherwise the request coalesces with an
-- open request for the same work, or is recorded Pending and rings the run-request doorbell at commit. The same work is
-- serialized by a transaction-scoped advisory lock, so two submissions of it at once never both become open requests.
-- <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Submit_RecordsAPendingRequest_AndARedeliveredOneRecordsNothingNewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Submit_ARequestForOpenWork_CoalescesWithIt_AndEndsWithItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Submit_ARefusal_IsRecordedEnded_WithItsReasonAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_submit_run_request(
  p_request_id   UUID,
  p_kind         TEXT,
  p_target_role  TEXT,
  p_targets      TEXT[],
  p_origin       UUID,
  p_skip_idle    BOOLEAN,
  p_waits        BOOLEAN,
  p_report_back  BOOLEAN,
  p_reason       TEXT,
  p_requested_by TEXT,
  p_now          TIMESTAMPTZ,
  p_refused      TEXT
) RETURNS TABLE (recorded BOOLEAN, stored_id UUID)
LANGUAGE plpgsql
AS $$
DECLARE
  v_primary UUID;
  v_status  TEXT;
BEGIN
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_requests q WHERE q.request_id = p_request_id) THEN
    RETURN QUERY SELECT false, p_request_id;
    RETURN;
  END IF;

  IF p_refused IS NOT NULL THEN
    INSERT INTO __SCHEMA__.wh_run_requests (request_id, kind, target_role, targets, origin_service_id, skip_idle_gate,
      waits_for_idle_gate, report_back, reason, requested_by, requested_at, status, completed_at, results, error)
    VALUES (p_request_id, p_kind, p_target_role, COALESCE(p_targets, '{}'), p_origin, p_skip_idle, p_waits, p_report_back,
      p_reason, p_requested_by, p_now, 'Refused', p_now, '[]'::jsonb, p_refused)
    ON CONFLICT (request_id) DO NOTHING;
    RETURN QUERY SELECT FOUND, p_request_id;
    RETURN;
  END IF;

  PERFORM pg_advisory_xact_lock(hashtextextended('wh_run_requests:' || p_kind || ':' || p_target_role, 0));
  SELECT q.request_id, q.status INTO v_primary, v_status
  FROM __SCHEMA__.wh_run_requests q
  WHERE q.target_role = p_target_role AND q.kind = p_kind AND q.coalesced_into IS NULL
    AND q.status IN ('Pending', 'Running')
    AND q.targets = COALESCE(p_targets, '{}')
    AND q.origin_service_id IS NOT DISTINCT FROM p_origin
    AND q.skip_idle_gate = p_skip_idle
  ORDER BY q.requested_at
  LIMIT 1;

  INSERT INTO __SCHEMA__.wh_run_requests (request_id, kind, target_role, targets, origin_service_id, skip_idle_gate,
    waits_for_idle_gate, report_back, reason, requested_by, requested_at, status, coalesced_into)
  VALUES (p_request_id, p_kind, p_target_role, COALESCE(p_targets, '{}'), p_origin, p_skip_idle, p_waits, p_report_back,
    p_reason, p_requested_by, p_now, COALESCE(v_status, 'Pending'), v_primary)
  ON CONFLICT (request_id) DO NOTHING;
  IF NOT FOUND THEN
    RETURN QUERY SELECT false, p_request_id;
    RETURN;
  END IF;
  IF v_primary IS NULL THEN
    PERFORM __SCHEMA__.wh_publish_signal('wh_run_request', p_request_id::TEXT);
  END IF;
  RETURN QUERY SELECT true, p_request_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_submit_run_request(UUID, TEXT, TEXT, TEXT[], UUID, BOOLEAN, BOOLEAN, BOOLEAN, TEXT, TEXT, TIMESTAMPTZ, TEXT) IS
'1595 (#3290): records a run request once per id; a refusal ended with its reason; otherwise coalesced with an open request for the same work, or Pending with the run-request doorbell rung at commit. Answers whether this call recorded it.';

SELECT __SCHEMA__.drop_all_overloads('wh_claim_run_requests');
-- ── wh_claim_run_requests ──────────────────────────────────────────────────────────────────
-- Claims a role's open requests for p_waits, oldest first, up to p_max: those Pending and those Running past their lease
-- (their holder died). Each claimed request is Running under p_owner with a fresh lease and start time; the requests
-- coalesced with it move with it. Rows another claim holds are skipped, so two claims never take the same request.
-- <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Claim_TakesThePendingRequestsOldestFirst_AndNeverTheSameOneTwiceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Claim_ARunningRequestPastItsLease_IsReclaimed_AndOneInsideItIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Claim_ARequestThatWaitsForTheIdleGate_IsClaimedOnlyWhenTheGateAdmittedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_claim_run_requests(
  p_owner         UUID,
  p_target_role   TEXT,
  p_waits         BOOLEAN,
  p_now           TIMESTAMPTZ,
  p_lease_seconds INTEGER,
  p_max           INTEGER
) RETURNS SETOF __SCHEMA__.wh_run_requests
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH picked AS (
    SELECT q.request_id FROM __SCHEMA__.wh_run_requests q
    WHERE q.target_role = p_target_role AND q.waits_for_idle_gate = p_waits AND q.coalesced_into IS NULL
      AND (q.status = 'Pending' OR (q.status = 'Running' AND q.lease_until < p_now))
    ORDER BY q.requested_at, q.request_id
    LIMIT GREATEST(p_max, 1)
    FOR UPDATE SKIP LOCKED
  ), claimed AS (
    UPDATE __SCHEMA__.wh_run_requests q
    SET status = 'Running', claimed_by = p_owner, started_at = p_now,
        lease_until = p_now + make_interval(secs => GREATEST(p_lease_seconds, 1))
    FROM picked
    WHERE q.request_id = picked.request_id
    RETURNING q.*
  ), followers AS (
    UPDATE __SCHEMA__.wh_run_requests f
    SET status = 'Running', claimed_by = p_owner, started_at = p_now
    FROM claimed c
    WHERE f.coalesced_into = c.request_id AND f.status IN ('Pending', 'Running')
    RETURNING 1
  )
  SELECT c.* FROM claimed c ORDER BY c.requested_at, c.request_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_claim_run_requests(UUID, TEXT, BOOLEAN, TIMESTAMPTZ, INTEGER, INTEGER) IS
'1595 (#3290): claims a duty role''s open run requests (Pending, or Running past their lease), oldest first, under a fresh lease; the requests coalesced with each move with it.';

SELECT __SCHEMA__.drop_all_overloads('wh_run_requests_waiting');
-- ── wh_run_requests_waiting ────────────────────────────────────────────────────────────────
-- Whether a claim for p_waits would take a request now: the cheap question a request tick asks before it asks the idle gate.
-- <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Waiting_SaysWhetherAClaimWouldTakeARequestNowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_run_requests_waiting(
  p_target_role TEXT,
  p_waits       BOOLEAN,
  p_now         TIMESTAMPTZ
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_run_requests q
    WHERE q.target_role = p_target_role AND q.waits_for_idle_gate = p_waits AND q.coalesced_into IS NULL
      AND (q.status = 'Pending' OR (q.status = 'Running' AND q.lease_until < p_now)));
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_run_requests_waiting(TEXT, BOOLEAN, TIMESTAMPTZ) IS
'1595 (#3290): whether a claim of a duty role''s run requests for the given idle-gate choice would take one now.';

SELECT __SCHEMA__.drop_all_overloads('wh_renew_run_request_lease');
-- ── wh_renew_run_request_lease ─────────────────────────────────────────────────────────────
-- Extends the lease of a request p_owner still holds; false when another claim has taken it since.
-- <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:RenewLease_ExtendsTheOwnersClaim_AndNoOneElsesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_renew_run_request_lease(
  p_request_id  UUID,
  p_owner       UUID,
  p_lease_until TIMESTAMPTZ
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
BEGIN
  UPDATE __SCHEMA__.wh_run_requests q
  SET lease_until = p_lease_until
  WHERE q.request_id = p_request_id AND q.claimed_by = p_owner AND q.status = 'Running';
  RETURN FOUND;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_renew_run_request_lease(UUID, UUID, TIMESTAMPTZ) IS
'1595 (#3290): extends the lease of a run request its owner still holds; false when another claim took it.';

SELECT __SCHEMA__.drop_all_overloads('wh_complete_run_request');
-- ── wh_complete_run_request ────────────────────────────────────────────────────────────────
-- Ends a request p_owner still holds with its status, each task's outcome and an error, and ends every request coalesced
-- with it the same way. Answers every request it ended; nothing when another claim has taken the request since (that
-- claim's outcome is the one recorded).
-- <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Complete_RecordsEachTasksOutcome_AndEndsTheCoalescedRequestsWithItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:Complete_ByAnOwnerWhoseClaimWasTaken_ChangesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_run_request(
  p_request_id UUID,
  p_owner      UUID,
  p_status     TEXT,
  p_results    JSONB,
  p_error      TEXT,
  p_now        TIMESTAMPTZ
) RETURNS SETOF __SCHEMA__.wh_run_requests
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH ended AS (
    UPDATE __SCHEMA__.wh_run_requests q
    SET status = p_status, results = COALESCE(p_results, '[]'::jsonb), error = p_error, completed_at = p_now, lease_until = NULL
    WHERE q.request_id = p_request_id AND q.claimed_by = p_owner AND q.status = 'Running'
    RETURNING q.*
  ), followers AS (
    UPDATE __SCHEMA__.wh_run_requests f
    SET status = p_status, results = COALESCE(p_results, '[]'::jsonb), error = p_error, completed_at = p_now,
        claimed_by = p_owner, lease_until = NULL
    FROM ended e
    WHERE f.coalesced_into = e.request_id AND f.status IN ('Pending', 'Running')
    RETURNING f.*
  )
  SELECT * FROM ended
  UNION ALL
  SELECT * FROM followers;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_complete_run_request(UUID, UUID, TEXT, JSONB, TEXT, TIMESTAMPTZ) IS
'1595 (#3290): ends a run request its owner still holds, and every request coalesced with it, with the status, each task''s outcome and the error; answers the requests it ended.';

-- ── wh_sweep_operational_retention: last word 535, copied whole; 1595 adds finished run requests (Queues) ──
SELECT __SCHEMA__.drop_all_overloads('wh_sweep_operational_retention');

-- One batch of the operational retention sweep. p_retention_seconds maps a category name (OperationalCategory) to its
-- resting period in seconds; a category it does not name removes nothing and is still reported. Returns one row per
-- swept table: the category, the table, the rows this batch removed, the Rolling rows left and the age of the oldest
-- one left (NULL when none is).
-- <docs>operations/infrastructure/operational-retention</docs>
-- <docs>operations/infrastructure/run-on-demand#the-request-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunRequests/RunRequestStoreSqlTests.cs:AFinishedRequest_RollsOffPastTheQueuesRetention_AndAnOpenOneStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:TheRewriteLog_LosesItsRowsPastTheRetention_AndItsStartMovesWithThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:TheRewriteLog_IsRemovedOldestGenerationFirst_InBoundedBatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:ARestoredRequest_IsRemovedPastTheRetention_AndAnOpenOrFailedOneStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:ACategoryWithNoRetentionGiven_RemovesNothing_ButIsStillReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:AnEmptyTable_ReportsNoRows_AndNoAgeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalTableRegistryGuardTests.cs:TheSweep_RemovesExactlyTheTablesTheRegistryMarksSweptHereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:AnAdvisoryFinding_UntouchedPastTheRetention_GoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:ADeadLetterSummary_GoesOnlyOnceItsDeadLettersAreGoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:AFinishedProbeCampaign_GoesOnceItsCohortIsGone_ARunningOneNeverAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:AStack_GoesWithItsLinks_OnceNothingNamesIt_AndThenItsUnusedFramesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:ASignalCursor_OfAGoneInstance_GoesPastTheRetention_ALivePodsNeverAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:AFinishedSubscriptionBackfill_IsNeverSwept_ItIsTheAlreadyDoneMarkerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperationalRetentionSweepSqlTests.cs:AResumedPairHalt_GoesPastThePairHistoryRetention_AnOpenOneNeverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_sweep_operational_retention(
  p_now               TIMESTAMPTZ,
  p_retention_seconds JSONB,
  p_batch             INTEGER
) RETURNS TABLE (category TEXT, table_name TEXT, rows_expired INTEGER, rows_remaining BIGINT, oldest_age_seconds DOUBLE PRECISION)
LANGUAGE plpgsql
AS $$
DECLARE
  v_keep    BIGINT;
  v_through BIGINT;
  v_removed INTEGER;
  v_max_gen BIGINT;
  v_links   INTEGER;
BEGIN
  -- ── the rewrite log (RewriteLog) ─────────────────────────────────────────────────────────
  v_removed := 0;
  v_keep := (p_retention_seconds ->> 'RewriteLog')::bigint;
  IF v_keep IS NOT NULL THEN
    -- The newest generation old enough to go; everything at or below it goes, oldest first, so the log stays
    -- contiguous and its start is exact.
    SELECT MAX(r.generation) INTO v_through
    FROM __SCHEMA__.wh_integrity_origin_rewrites r
    WHERE r.rewritten_at < p_now - make_interval(secs => v_keep);
    IF v_through IS NOT NULL THEN
      WITH doomed AS (
        SELECT r.generation FROM __SCHEMA__.wh_integrity_origin_rewrites r
        WHERE r.generation <= v_through
        ORDER BY r.generation
        LIMIT GREATEST(p_batch, 1)
      ), gone AS (
        DELETE FROM __SCHEMA__.wh_integrity_origin_rewrites r
        USING doomed d
        WHERE r.generation = d.generation
        RETURNING r.generation
      )
      SELECT COUNT(*)::int, MAX(g.generation) INTO v_removed, v_max_gen FROM gone g;
      IF v_max_gen IS NOT NULL THEN
        UPDATE __SCHEMA__.wh_settings s
        SET setting_value = GREATEST(COALESCE(NULLIF(s.setting_value, '')::bigint, 0), v_max_gen)::text
        WHERE s.setting_key = 'integrity_origin_rewrite_log_from';
      END IF;
    END IF;
  END IF;
  RETURN QUERY
    SELECT 'RewriteLog'::text, 'wh_integrity_origin_rewrites'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(r.rewritten_at)))::double precision
    FROM __SCHEMA__.wh_integrity_origin_rewrites r;

  -- ── finished restore requests (Queues) ──────────────────────────────────────────────────
  v_removed := 0;
  v_keep := (p_retention_seconds ->> 'Queues')::bigint;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT q.stream_id FROM __SCHEMA__.wh_archive_restore_requests q
      WHERE q.state = 'Restored' AND q.updated_at < p_now - make_interval(secs => v_keep)
      ORDER BY q.updated_at
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_archive_restore_requests q
      USING doomed d
      WHERE q.stream_id = d.stream_id AND q.state = 'Restored'
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Queues'::text, 'wh_archive_restore_requests'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(q.updated_at)))::double precision
    FROM __SCHEMA__.wh_archive_restore_requests q
    WHERE q.state = 'Restored';

  -- 456 (#2359): records nothing else removed, all Reports. Each goes only once nothing still relies on it.
  v_keep := (p_retention_seconds ->> 'Reports')::bigint;

  -- ── advisory findings no scan touched for the retention (Reports) ────────────────────────
  -- A finding still detected is touched on every scan, so its row stays and a repeat inside the cooldown stays quiet.
  v_removed := 0;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT a.finding_key FROM __SCHEMA__.wh_advisory_ledger a
      WHERE a.last_touched < p_now - make_interval(secs => v_keep)
      ORDER BY a.last_touched
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_advisory_ledger a USING doomed d
      WHERE a.finding_key = d.finding_key AND a.last_touched < p_now - make_interval(secs => v_keep)
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Reports'::text, 'wh_advisory_ledger'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(a.last_touched)))::double precision
    FROM __SCHEMA__.wh_advisory_ledger a;

  -- ── dead letter clusters with no dead letter left (Reports) ──────────────────────────────
  -- aggregate_dead_letters only upserts, so a cluster whose dead letters were all purged kept its row for good. While
  -- one dead letter of the cluster is left, the next aggregation would write the row back, so it stays.
  v_removed := 0;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT s.error_fingerprint, s.source_table, s.message_type FROM __SCHEMA__.wh_dead_letter_summary s
      WHERE s.last_seen_at < p_now - make_interval(secs => v_keep)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_dead_letters dl
                        WHERE dl.error_fingerprint = s.error_fingerprint
                          AND dl.source_table = s.source_table AND dl.message_type = s.message_type)
      ORDER BY s.last_seen_at
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_dead_letter_summary s USING doomed d
      WHERE s.error_fingerprint = d.error_fingerprint AND s.source_table = d.source_table
        AND s.message_type = d.message_type
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Reports'::text, 'wh_dead_letter_summary'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(s.last_seen_at)))::double precision
    FROM __SCHEMA__.wh_dead_letter_summary s;

  -- ── finished probe campaigns whose cohort is gone (Reports) ──────────────────────────────
  -- A running campaign (verdict 0) is work. A finished one is evidence while its cohort has dead letters: a failed
  -- campaign spends the cohort's generation budget, a passed one lets its rows be re-driven. Once no dead letter of
  -- the fingerprint is left, neither can matter.
  v_removed := 0;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT c.fingerprint, c.generation FROM __SCHEMA__.wh_dlq_probe_campaigns c
      WHERE c.verdict <> 0 AND c.verdict_at < p_now - make_interval(secs => v_keep)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_dead_letters dl WHERE dl.error_fingerprint = c.fingerprint)
      ORDER BY c.verdict_at
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_dlq_probe_campaigns c USING doomed d
      WHERE c.fingerprint = d.fingerprint AND c.generation = d.generation AND c.verdict <> 0
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Reports'::text, 'wh_dlq_probe_campaigns'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(c.verdict_at)))::double precision
    FROM __SCHEMA__.wh_dlq_probe_campaigns c
    WHERE c.verdict <> 0;

  -- ── stacks nothing names, with their links, then unused frames (Reports) ──────────────────
  -- A stack goes only when neither a dead letter nor the daily history (its own 90-day window) names it; its links go
  -- with it. A frame goes once it is past the retention and no link names it. If a removed stack recurs it is recorded
  -- afresh and counted as new, which after the retention with nothing naming it is what it is.
  v_removed := 0;
  v_links   := 0;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT st.stack_id FROM __SCHEMA__.wh_stacks st
      WHERE COALESCE(st.last_seen, st.first_seen) < p_now - make_interval(secs => v_keep)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_dead_letters dl WHERE dl.stack_id = st.stack_id)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stack_daily sd WHERE sd.stack_id = st.stack_id)
      ORDER BY COALESCE(st.last_seen, st.first_seen)
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone_links AS (
      DELETE FROM __SCHEMA__.wh_stack_links l USING doomed d WHERE l.stack_id = d.stack_id
      RETURNING 1
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_stacks st USING doomed d WHERE st.stack_id = d.stack_id
      RETURNING 1
    )
    SELECT (SELECT COUNT(*) FROM gone)::int, (SELECT COUNT(*) FROM gone_links)::int INTO v_removed, v_links;
  END IF;
  RETURN QUERY
    SELECT 'Reports'::text, 'wh_stacks'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(COALESCE(st.last_seen, st.first_seen))))::double precision
    FROM __SCHEMA__.wh_stacks st;
  RETURN QUERY
    SELECT 'Reports'::text, 'wh_stack_links'::text, v_links, COUNT(*)::bigint, NULL::double precision
    FROM __SCHEMA__.wh_stack_links l;

  v_removed := 0;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT f.frame_id FROM __SCHEMA__.wh_stack_frames f
      WHERE f.first_seen < p_now - make_interval(secs => v_keep)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stack_links l WHERE l.frame_id = f.frame_id)
      ORDER BY f.first_seen
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_stack_frames f USING doomed d
      WHERE f.frame_id = d.frame_id
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stack_links l WHERE l.frame_id = f.frame_id)
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Reports'::text, 'wh_stack_frames'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(f.first_seen)))::double precision
    FROM __SCHEMA__.wh_stack_frames f;

  -- ── 457 (#2360): signal cursors of instances that are gone (Deliveries) ──────────────────
  -- Every pod start adds a cursor and nothing removed one. A cursor goes once its instance is no longer registered
  -- and it has not moved for the retention. A live pod's cursor is never removed: the signal log is kept down to the
  -- lowest live cursor, and a removed live cursor would let its pod miss signals.
  v_removed := 0;
  v_keep := (p_retention_seconds ->> 'Deliveries')::bigint;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT c.instance_id FROM __SCHEMA__.wh_signal_cursors c
      WHERE c.updated_at < p_now - make_interval(secs => v_keep)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances i WHERE i.instance_id = c.instance_id)
      ORDER BY c.updated_at
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_signal_cursors c USING doomed d
      WHERE c.instance_id = d.instance_id
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances i WHERE i.instance_id = c.instance_id)
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Deliveries'::text, 'wh_signal_cursors'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(c.updated_at)))::double precision
    FROM __SCHEMA__.wh_signal_cursors c
    WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances i WHERE i.instance_id = c.instance_id);
  -- ── 535 (#2377): the pair guard's resumed halts (PairHistory) ────────────────────────────
  -- A resumed halt is history: how long a pair was halted and how often. An open halt is state (the alert clock of a
  -- pair still halted) and is never removed, however old.
  v_removed := 0;
  v_keep := (p_retention_seconds ->> 'PairHistory')::bigint;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT h.halt_id FROM __SCHEMA__.wh_integrity_pair_halts h
      WHERE h.resumed_at < p_now - make_interval(secs => v_keep)
      ORDER BY h.resumed_at
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_integrity_pair_halts h USING doomed d
      WHERE h.halt_id = d.halt_id AND h.resumed_at IS NOT NULL
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'PairHistory'::text, 'wh_integrity_pair_halts'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(h.resumed_at)))::double precision
    FROM __SCHEMA__.wh_integrity_pair_halts h
    WHERE h.resumed_at IS NOT NULL;

  -- ── 1595 (#3290): finished run requests (Queues) ─────────────────────────────────────────
  -- A Done, Failed or Refused request is the record of what ran and how; it rests, then goes. A Pending or Running one
  -- is work and stays, however old.
  v_removed := 0;
  v_keep := (p_retention_seconds ->> 'Queues')::bigint;
  IF v_keep IS NOT NULL THEN
    WITH doomed AS (
      SELECT q.request_id FROM __SCHEMA__.wh_run_requests q
      WHERE q.status IN ('Done', 'Failed', 'Refused') AND q.completed_at < p_now - make_interval(secs => v_keep)
      ORDER BY q.completed_at
      LIMIT GREATEST(p_batch, 1)
      FOR UPDATE SKIP LOCKED
    ), gone AS (
      DELETE FROM __SCHEMA__.wh_run_requests q USING doomed d
      WHERE q.request_id = d.request_id AND q.status IN ('Done', 'Failed', 'Refused')
      RETURNING 1
    )
    SELECT COUNT(*)::int INTO v_removed FROM gone;
  END IF;
  RETURN QUERY
    SELECT 'Queues'::text, 'wh_run_requests'::text, v_removed, COUNT(*)::bigint,
           EXTRACT(EPOCH FROM (p_now - MIN(q.completed_at)))::double precision
    FROM __SCHEMA__.wh_run_requests q
    WHERE q.status IN ('Done', 'Failed', 'Refused');
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_sweep_operational_retention(TIMESTAMPTZ, JSONB, INTEGER) IS
'Issue #2354: one batch of the operational retention sweep over the Rolling tables it covers; removes closed rows past their category''s resting period and reports what is left per table. 456 (#2359): also advisory findings, dead letter clusters, probe campaigns and stacks that nothing relies on any more. 457 (#2360): signal cursors of instances that are gone. 535 (#2377): resumed pair guard halts (PairHistory). 1595 (#3290): finished run requests (Queues).';
