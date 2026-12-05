-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 907_ARecheckWalksAWideWindow.sql
-- Date: 2026-12-04
-- Description: A stream-level re-check answer proves only the slice of history it covered, and a ledger row wider than
--              that slice is walked to its end over successive re-checks (#2815).
--
--              The idle re-check asks an origin over a row's whole window, and the origin answers at most its audit
--              window cap of it (MaxAuditWindowSequences) from the window's start. A row recorded over a wider window
--              was therefore asked for its first slice on every re-check and never further, so a deficit whose repair
--              landed past that slice stayed open for good. A matched bucket in such a slice was also healed outright,
--              though the slice said nothing of the rest of the row's window.
--
--                wh_integrity_prove_recheck_window (new): of the origin's per-stream rows whose window starts inside the
--                  answered slice [p_since, p_through), the rows the slice proves: a bucket that matched there, or, on
--                  a page whose stream bounds the answer stated, a row of an asked type whose stream lies inside the page
--                  and that the page did not name, when the row is a deficit or this service holds nothing of the
--                  stream (a surplus of a held stream may lie in the slice, which the page compared none of). A proven
--                  row whose window ends inside the slice is removed as healed; one whose window runs past the slice has
--                  its window start moved to the slice's end, so the next re-check asks for what is left of it.
--
--              Rows already open heal on their own as the re-check walks them; nothing is repaired or rewritten.
--
--              Number 907: 904 is the highest on develop, and 905 and 906 are taken by changes in flight.
--
-- Reversal: reversible (the function is dropped; a row whose window start it moved keeps the shorter window, which a
--           later comparison re-stamps as it finds it)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until), 249 (unhealable_at), 251 (is_deficit),
--               087 (wh_stream_digests), 405 (the counted heal shape)
-- Objects: wh_integrity_prove_recheck_window
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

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
