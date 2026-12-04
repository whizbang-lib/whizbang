-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 904_EveryClosedSagaRunIsFoundFromItsClosedClaim.sql
-- Date: 2026-12-04
-- Description: Every closed saga run whose reclaim trigger was never armed is found straight from the claim table
--              (#2762), whatever saga it belongs to: a [Saga]-declared saga, which the stranded-saga sweep never
--              enumerated, and a hand-written service whose own listing returns only open runs.
--
--              wh_scan_closed_saga_runs reads one window of the retained closed claims (saga-closed:{sagaName}:{runId}),
--              in key order after p_after, at most p_window of them, armed or not, and returns each with whether its
--              reclaim claim (saga-reclaim:{sagaName}:{runId}) is held. For a run that has none it also returns the
--              tenant and the entity of the run's closing event (the newest event of p_closing_event_type on the run's
--              stream): the scope its trigger is published in. The caller arms the trigger under the reclaim claim, so
--              this function decides nothing and changes nothing. A closed claim whose key does not end in a run id is
--              returned with a null run id and never armed.
--
--              Bounded: a call reads at most p_window closed claims, and the next resumes after the last key it read,
--              so its cost is its window however many closed and reclaim claims are kept for good. The closed claims are
--              read through idx_wh_unique_emission_claims_saga_closed, a partial index holding only them, ordered by
--              the key's bytes (COLLATE "C"), so a window is one range scan. Only the insert of a closed claim, once per
--              run when its books close, writes to it; every other claim's insert evaluates the predicate and writes
--              nothing more. The reclaim claim and the closing event are each one primary-key or stream-index probe.
--
--              Not on a hot path: called by the maintenance cycle's stranded-saga sweep, once per pass. It adds no write
--              to the claim, inbox, outbox or emit paths. Rolling deploys: a new function and an index; an older
--              instance never calls the function and keeps claiming exactly as before. Building the index takes the
--              claim table's SHARE lock for as long as the build lasts, once, while the migration runs.
--
--              Number 904: above develop's 900 and the 901-903 an open pull request takes.
--
-- Dependencies: 060 (wh_unique_emission_claims), 072/078 (wh_event_body), wh_event_store (scope)
-- Objects: wh_scan_closed_saga_runs, idx_wh_unique_emission_claims_saga_closed
-- Reversal: reversible (the down file drops the function and the index; neither holds data)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Scan_ReadsTheClosedClaimIndex_NotTheClaimTableAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Scan_ReadsTheClosedClaimIndex_NotTheClaimTableAsync</tests>
CREATE INDEX IF NOT EXISTS idx_wh_unique_emission_claims_saga_closed
ON __SCHEMA__.wh_unique_emission_claims ((claim_key COLLATE "C"))
WHERE starts_with(claim_key, 'saga-closed:');

COMMENT ON INDEX __SCHEMA__.idx_wh_unique_emission_claims_saga_closed IS
'The retained closed claims of saga runs (saga-closed:), in key byte order: read a window at a time by wh_scan_closed_saga_runs. Written only when a run closes.';

-- <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_scan_closed_saga_runs(
  p_after TEXT,
  p_window INTEGER,
  p_closing_event_type TEXT
) RETURNS TABLE(closed_claim_key TEXT, saga_name TEXT, run_id UUID, closed_at TIMESTAMPTZ, reclaim_armed BOOLEAN, tenant_id TEXT, entity_id UUID)
LANGUAGE sql STABLE AS $$
  WITH window_claims AS (
    SELECT c.claim_key, c.claimed_at
    FROM __SCHEMA__.wh_unique_emission_claims c
    WHERE starts_with(c.claim_key, 'saga-closed:')
      AND (c.claim_key COLLATE "C") > (COALESCE(p_after, '') COLLATE "C")
    ORDER BY (c.claim_key COLLATE "C")
    LIMIT p_window
  ),
  runs AS (
    SELECT w.claim_key,
           w.claimed_at,
           -- saga-closed: is 12 characters; the run id is the 36 after the last colon.
           CASE WHEN w.claim_key ~ '^saga-closed:.+:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
                THEN substr(w.claim_key, 13, length(w.claim_key) - 49) END AS saga_name,
           CASE WHEN w.claim_key ~ '^saga-closed:.+:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
                THEN right(w.claim_key, 36)::uuid END AS run_id,
           EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims r
             WHERE r.claim_key = 'saga-reclaim:' || substr(w.claim_key, 13)) AS reclaim_armed
    FROM window_claims w
  )
  SELECT r.claim_key,
         r.saga_name,
         r.run_id,
         r.claimed_at,
         r.reclaim_armed,
         NULLIF(e.scope ->> 't', ''),
         CASE WHEN e.entity ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
              THEN e.entity::uuid END
  FROM runs r
  LEFT JOIN LATERAL (
    SELECT es.scope, COALESCE(b.event_data ->> 'EntityId', b.event_data ->> 'entityId') AS entity
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body b ON b.event_id = es.event_id
    WHERE NOT r.reclaim_armed
      AND es.stream_id = r.run_id
      AND es.event_type = p_closing_event_type
    ORDER BY es.version DESC
    LIMIT 1
  ) e ON TRUE
  ORDER BY (r.claim_key COLLATE "C");
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_scan_closed_saga_runs(TEXT, INTEGER, TEXT) IS
'One window of saga runs'' retained closed claims after p_after (at most p_window, armed or not), each with whether its reclaim claim is held, and for one that is not, its closing event''s tenant and entity. Read only; the stranded-saga sweep arms the missing triggers (#2762).';
