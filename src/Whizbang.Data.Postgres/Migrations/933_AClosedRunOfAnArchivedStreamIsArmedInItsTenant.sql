-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 933_AClosedRunOfAnArchivedStreamIsArmedInItsTenant.sql
-- Date: 2026-12-05
-- Description: The closed-run scan names a run whose stream is archived with its stream's tenant, so the reclaim trigger
--              the stranded-saga sweep arms for it is published in the run's tenant (#2864).
--
--              The failure. wh_scan_closed_saga_runs (904) read a run's tenant from its closing event in the hot store.
--              A run whose stream was archived whole has none there, so the run was named with no tenant, the sweep ran
--              its publish in the maintenance step's own context, which is none, and the trigger was stored with no
--              scope. Under a strict security policy every lifecycle stage of the flush (PreDistribute, Distribute and
--              PostDistribute, inline and detached) then failed to establish a security context for it, one error per
--              stage per trigger; the append itself was refused because the stream is archived (AutoRestore), and the
--              trigger recovered after the restore carried the same empty scope into the receptor days later.
--
--              Now a run whose closing event is not in the hot store is named with the tenant the stream ledger keeps
--              for its stream (wh_stream_lifecycle.tenant, the tenant of the stream's first event, written once), which
--              an archived stream always has. A run whose closing event is hot is named with that event's tenant, as
--              before. The sweep's no-tenant case is closed separately, in code: with no tenant and no context of the
--              caller's, the work runs as the system for all tenants, never in no context.
--
--                wh_scan_closed_saga_runs   904's definition, with the ledger's tenant when the closing event is not hot.
--
--              Cost: not on a hot path (the maintenance cycle's stranded-saga sweep, once per pass). One primary-key
--              probe of wh_stream_lifecycle per unarmed run whose closing event is not hot; no write anywhere.
--
--              Rolling deploys: the signature and the columns are unchanged; an older instance reads the same shape.
--
--              Number 933: 932 is this change's other half (#2860), and 934 and above belong to other branches.
--
-- Dependencies: 904 (wh_scan_closed_saga_runs), 260 (wh_stream_lifecycle.tenant)
-- Objects: wh_scan_closed_saga_runs
-- Reversal: reversible (the down file restores 904's definition; nothing is written)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── wh_scan_closed_saga_runs: last word 904, copied whole; 933 names an archived run with its stream's tenant ──
SELECT __SCHEMA__.drop_all_overloads('wh_scan_closed_saga_runs');

-- <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Scan_ARunWhoseStreamIsArchived_IsNamedWithItsStreamsTenantAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Scan_NamesTheClosedRunsWithNoReclaimClaim_WithTheirTenantAndEntityAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Scan_ReadsOneWindowPerCall_AndResumesWhereItEndedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs:Scan_ARunWhoseStreamIsArchived_IsNamedWithItsStreamsTenantAsync</tests>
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
         -- 933 (#2864): a closing event not in the hot store (the stream archived whole) leaves the ledger's tenant.
         CASE WHEN e.found THEN NULLIF(e.scope ->> 't', '') ELSE NULLIF(l.tenant, '') END,
         CASE WHEN e.entity ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
              THEN e.entity::uuid END
  FROM runs r
  LEFT JOIN LATERAL (
    SELECT TRUE AS found, es.scope, COALESCE(b.event_data ->> 'EntityId', b.event_data ->> 'entityId') AS entity
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body b ON b.event_id = es.event_id
    WHERE NOT r.reclaim_armed
      AND es.stream_id = r.run_id
      AND es.event_type = p_closing_event_type
    ORDER BY es.version DESC
    LIMIT 1
  ) e ON TRUE
  LEFT JOIN __SCHEMA__.wh_stream_lifecycle l
    ON e.found IS NULL AND NOT r.reclaim_armed AND l.stream_id = r.run_id
  ORDER BY (r.claim_key COLLATE "C");
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_scan_closed_saga_runs(TEXT, INTEGER, TEXT) IS
'One window of saga runs'' retained closed claims after p_after (at most p_window, armed or not), each with whether its reclaim claim is held, and for one that is not, its closing event''s tenant and entity. Read only; the stranded-saga sweep arms the missing triggers (#2762). 933 (#2864): a run whose closing event is not in the hot store (its stream archived whole) is named with the stream ledger''s tenant.';
