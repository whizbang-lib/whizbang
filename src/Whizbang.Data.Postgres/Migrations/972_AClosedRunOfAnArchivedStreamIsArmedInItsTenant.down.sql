-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 972_AClosedRunOfAnArchivedStreamIsArmedInItsTenant.sql (#2864): wh_scan_closed_saga_runs goes back to its
-- 904 definition, which names a run whose closing event is not in the hot store with no tenant. Nothing was written.

-- ── wh_scan_closed_saga_runs: its last word before 972 (904), whole ──
SELECT __SCHEMA__.drop_all_overloads('wh_scan_closed_saga_runs');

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
