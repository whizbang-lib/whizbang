-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 934_ALedgerRowCoversEveryWindowItDivergedIn.down.sql
-- Restores wh_integrity_stamp_repair_windows to its last word before 934 (097) and wh_integrity_prove_recheck_window to
-- its last word before 934 (907), then drops the window digest columns 934 added. A row keeps the window it has.
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- The digest stamp 934 added goes; 097's six-argument stamp takes its place again.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- wh_integrity_stamp_repair_windows: its last word before 934 (097).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_windows');
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_n INTEGER := COALESCE(array_length(p_stream_ids, 1), 0);
BEGIN
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET window_from = p_window_from, window_until = p_window_until
  FROM (
    SELECT COALESCE(u.scope, '') AS tenant_scope, u.event_type, u.stream_id
    FROM UNNEST(p_tenant_scopes, p_event_types, p_stream_ids) AS u(scope, event_type, stream_id)
  ) k
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type
    AND l.stream_id = k.stream_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows IS
'Persists the compared [from, until] origin-sequence window onto the keyed ledger rows: the dispatch context the paced repair drain sends with, without the in-flight manifest.';

-- wh_integrity_prove_recheck_window: its last word before 934 (907).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_prove_recheck_window');

-- What one stream-level re-check answer proves of the origin's per-stream ledger rows (#2815). Answers one row per row it
-- removed (healed true, with the row's age in seconds and whether it was still open) and one per row it moved on (healed
-- false). The rows are read through the primary key's origin prefix (090 caps the ledger), once per answer.
-- <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:ADeficitHealedPastTheFirstSlice_IsWalkedToItsEnd_AndClosesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:ASliceProvesOnlyTheRowsItCovers_AndLeavesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:AStreamOutsideThePagesBounds_IsNotJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:WithoutPageBounds_NoUnnamedRowIsJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:WithOnlySomeStreamsAsked_OnlyTheirRowsAreJudgedBySilenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityProveRecheckWindow_WithTheLedgerUnavailable_ReturnsNullAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_prove_recheck_window(
  p_origin_service_id UUID,
  p_since             BIGINT,
  p_through           BIGINT,
  p_tenant_scopes     TEXT[],   -- the matched buckets, one element each
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_unnamed_types     TEXT[],   -- the asked types whose unnamed rows the page judges
  p_page_after        UUID,     -- the page's exclusive lower stream bound; NULL judges no unnamed row
  p_page_through      UUID,     -- the page's inclusive upper stream bound; NULL runs to the last stream
  p_present_streams   UUID[],   -- every stream the page named
  p_only_streams      UUID[]    -- the streams the answer was asked for; NULL = every stream inside the page's bounds
) RETURNS TABLE (healed BOOLEAN, age_seconds DOUBLE PRECISION, was_open BOOLEAN)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH matched AS (
    SELECT DISTINCT COALESCE(k.tenant_scope, '') AS tenant_scope, k.event_type, k.stream_id
    FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant_scope, event_type, stream_id)
  ),
  proven AS (
    SELECT l.tenant_scope, l.event_type, l.stream_id, l.window_until <= p_through AS covered
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_from >= p_since AND l.window_from < p_through
      AND (
        EXISTS (SELECT 1 FROM matched m
                WHERE m.tenant_scope = l.tenant_scope AND m.event_type = l.event_type AND m.stream_id = l.stream_id)
        OR (p_page_after IS NOT NULL
            AND l.event_type = ANY(COALESCE(p_unnamed_types, ARRAY[]::text[]))
            AND l.stream_id > p_page_after
            AND (p_page_through IS NULL OR l.stream_id <= p_page_through)
            AND NOT (l.stream_id = ANY(COALESCE(p_present_streams, ARRAY[]::uuid[])))
            AND (p_only_streams IS NULL OR l.stream_id = ANY(p_only_streams))
            AND (l.is_deficit IS TRUE
                 OR NOT EXISTS (
                   SELECT 1 FROM __SCHEMA__.wh_stream_digests d
                   WHERE d.origin_service_id = l.origin_service_id AND d.scope_tenant = l.tenant_scope
                     AND d.event_type = l.event_type AND d.stream_id = l.stream_id AND d.event_count > 0))))
  ),
  cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING proven p
    WHERE p.covered
      AND l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
    RETURNING l.first_seen_at, l.unhealable_at
  ),
  moved AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_from = p_through
    FROM proven p
    WHERE NOT p.covered
      AND l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
    RETURNING l.stream_id
  )
  SELECT TRUE, GREATEST(EXTRACT(EPOCH FROM (NOW() - c.first_seen_at)), 0)::DOUBLE PRECISION, c.unhealable_at IS NULL
  FROM cured c
  UNION ALL
  SELECT FALSE, NULL::DOUBLE PRECISION, NULL::BOOLEAN
  FROM moved;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_prove_recheck_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], UUID[], TEXT[], UUID, UUID, UUID[], UUID[]) IS
'907 (#2815): of the origin''s per-stream ledger rows whose window starts inside a re-check answer''s slice, removes as healed the rows the slice proves over their whole window and moves the window start of the rest it proves to the slice''s end; a row is proven by a bucket that matched in the slice, or, inside a page with stated bounds, by not being named when it is a deficit or this service holds nothing of its stream.';

-- RECLAIM: not required: the two columns are 8-byte nullable values set only on rows a comparison stamped after 934,
--          and the ledger is capped (090), so the dropped bytes are bounded by the cap.
ALTER TABLE __SCHEMA__.wh_integrity_ledger
  DROP COLUMN IF EXISTS window_lo,
  DROP COLUMN IF EXISTS window_hi;
