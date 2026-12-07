-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 934_ALedgerRowCoversEveryWindowItDivergedIn.sql
-- Date: 2026-12-05
-- Description: A ledger row's window covers every window its bucket diverged in, and a re-check removes or narrows a row
--              only by what it proved of the row as it stands (#2861).
--
--              A ledger row is one per (origin, tenant, type, stream). A windowed audit compares one window at a time
--              (#2813), so the same bucket can diverge in several windows, and each comparison stamped its own window
--              over the row's (097). The gap in the earlier window was forgotten: a redelivery of the later window's
--              stored slice covered the row's window, stored nothing and marked the bucket unhealable, and a re-check
--              that proved the later slice removed the row (907) while the earlier gap was still open. Marks and heals
--              were sound for the window the row named; the row named the wrong window.
--
--              Why one row with a widening window, not a row per window: the primary key is the bucket, every ledger
--              function reads and locks the row by it, and a release still running during a rolling deploy writes by
--              it. Keying by window would change the key under every one of them at once. A window that only widens
--              keeps the key, so an older release's calls land on the same rows with the corrected rule.
--
--              1. wh_integrity_ledger.window_lo, window_hi (new): the origin's digest of exactly the row's window, when
--                 the comparison that stamped it compared the whole window. NULL when the window joins several
--                 comparisons, was narrowed by a re-check, or was stamped by a caller that did not say the digest. A
--                 row with a known window digest can be compared again over its window here (935).
--              2. wh_integrity_stamp_repair_window_digests (new): the stamp, keeping the union of the row's window and
--                 the stamped one (a row with no window takes the stamped one, as before), with each key's origin digest
--                 of the stamped window. The window digest is recorded when the stamped window is the whole resulting
--                 window, and cleared otherwise, with the named missing event (#2103), which describes one comparison's
--                 window and not a joined one. A new name rather than new parameters on 097's function: 097 cannot
--                 change, and its replay under rule 11 would then add a second overload beside this one, which its own
--                 COMMENT (written without a signature) cannot name.
--              3. wh_integrity_stamp_repair_windows: 097's signature, now the new stamp with no digests, so an older
--                 release's call unions too.
--              4. wh_integrity_prove_recheck_window: 907's, with the delta. The rows a slice proves are judged again when
--                 the removal or the move reaches them, on their window as it is then: a comparison that widened a row
--                 after the proof read it (and before the proof locked it) keeps it. A moved row's window digest and
--                 named missing event are cleared, since they described the window before the move. The matched buckets
--                 are found by primary key; the scan of the origin's rows runs only for a page that judges the streams
--                 it did not name.
--
--              Number 934: 930 is the highest on develop, and 932 and 933 are taken by changes in flight.
--
-- Reversal: lossy (the down file restores 097's stamp and 907's proof and drops the two columns; a row keeps the
--           window it has, and a later comparison stamps over it as before)
-- Dependencies: 090 (wh_integrity_ledger), 097 (window_from, window_until, wh_integrity_stamp_repair_windows, copied with
--               the delta above), 251 (is_deficit), 338 (missing_event_id), 087 (wh_stream_digests), 907
--               (wh_integrity_prove_recheck_window, copied with the delta above)
-- Objects: wh_integrity_ledger, wh_integrity_stamp_repair_window_digests, wh_integrity_stamp_repair_windows,
--          wh_integrity_prove_recheck_window
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger
  ADD COLUMN IF NOT EXISTS window_lo BIGINT,
  ADD COLUMN IF NOT EXISTS window_hi BIGINT;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_lo IS
'934 (#2861): the origin''s digest (low half) of exactly [window_from, window_until), when the comparison that stamped the window compared all of it; NULL when the window joins several comparisons, was narrowed, or its digest was not stated.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_hi IS
'934 (#2861): the high half of window_lo''s digest.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_window_digests: the stamp with the window's digests (934: the window widens; its digest is
-- kept when known).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- Stamps the compared window [p_window_from, p_window_until) onto the keyed ledger rows: the dispatch context the paced
-- repair drain sends with. A row that has a window keeps the union of it and the stamped one, so a bucket short in two
-- windows is asked, marked and healed over both. p_origin_los and p_origin_his, element i for key i, are the origin's
-- digest of the stamped window; recorded as the row's window digest when the stamped window is the whole resulting
-- window, and cleared with the named missing event otherwise. Only rows that exist are touched (the report upserts first
-- in the same handler). Each row is found by its primary key, and the union is computed on the row as the update finds
-- it, so two comparisons stamping one row widen it in either order.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:RecordBundleAnswer_ARedeliveryOfOneWindowsStoredSlice_DoesNotMarkABucketThatDivergedInTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:Stamp_AWindowThatJoinsTheRowsWindow_ClearsTheNamedEvent_AndAWindowThatContainsItKeepsItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityStampRepairWindows_WithTheLedgerUnavailable_DoesNotThrowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_origin_los        BIGINT[],   -- the origin's digest of the stamped window, per key; NULL = not stated
  p_origin_his        BIGINT[]
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET window_from      = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL THEN p_window_from
                              ELSE LEAST(l.window_from, p_window_from) END,
      window_until     = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL THEN p_window_until
                              ELSE GREATEST(l.window_until, p_window_until) END,
      -- The stamped window is the whole resulting window: it had none, or the stamped one contains it.
      window_lo        = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
                                   OR (p_window_from <= l.window_from AND p_window_until >= l.window_until)
                              THEN k.lo END,
      window_hi        = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
                                   OR (p_window_from <= l.window_from AND p_window_until >= l.window_until)
                              THEN k.hi END,
      missing_event_id = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
                                   OR (p_window_from <= l.window_from AND p_window_until >= l.window_until)
                              THEN l.missing_event_id END
  FROM (
    SELECT COALESCE(u.scope, '') AS tenant_scope, u.event_type, u.stream_id, u.lo, u.hi
    FROM UNNEST(p_tenant_scopes, p_event_types, p_stream_ids,
                COALESCE(p_origin_los, ARRAY[]::bigint[]), COALESCE(p_origin_his, ARRAY[]::bigint[]))
      AS u(scope, event_type, stream_id, lo, hi)
    WHERE u.stream_id IS NOT NULL
  ) k
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type
    AND l.stream_id = k.stream_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, BIGINT[], BIGINT[]) IS
'934 (#2861): stamps the compared [from, until) origin-sequence window onto the keyed ledger rows, keeping the union with the window a row already has, so a bucket short in several windows is asked, marked and healed over all of them; records the origin''s digest of the stamped window (p_origin_los, p_origin_his) when the stamped window is the row''s whole window, and otherwise clears the window digest and the named missing event. 097: the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_windows: 097's signature, copied with the 934 delta (the window widens), as the stamp above
-- with no digests, so a release that calls it stamps by the same rule.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_windows');
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:ProveRecheckWindow_AWindowWidenedWhileTheProofWaitsOnTheRow_KeepsTheRowAsync</tests>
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
BEGIN
  PERFORM __SCHEMA__.wh_integrity_stamp_repair_window_digests(
    p_origin_service_id, p_tenant_scopes, p_event_types, p_stream_ids, p_window_from, p_window_until, NULL, NULL);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT) IS
'934 (#2861): wh_integrity_stamp_repair_window_digests with no digests: the stamped window joins the row''s window (a row with no window takes it), and no window digest is recorded. 097: persists the compared [from, until) origin-sequence window onto the keyed ledger rows, the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_prove_recheck_window: 907's, copied with the 934 delta (each row judged as it stands when reached).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_prove_recheck_window');

-- What one windowed comparison's answer proves of the origin's per-stream ledger rows (#2815). Answers one row per row it
-- removed (healed true, with the row's age in seconds and whether it was still open) and one per row it moved on (healed
-- false). 934 (#2861): the removal and the move each judge the row's window again as they reach the row, so a row a
-- comparison widened while this answer waited for it keeps what this slice did not prove. The matched buckets are read
-- by primary key; the origin's rows are scanned (090 caps the ledger) only for a page that judges unnamed streams.
-- <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:ADeficitHealedPastTheFirstSlice_IsWalkedToItsEnd_AndClosesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:ASliceProvesOnlyTheRowsItCovers_AndLeavesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:AStreamOutsideThePagesBounds_IsNotJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:WithoutPageBounds_NoUnnamedRowIsJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:WithOnlySomeStreamsAsked_OnlyTheirRowsAreJudgedBySilenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:ProveRecheckWindow_ASliceCoveringOneWindow_KeepsARowThatDivergedInTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:ProveRecheckWindow_AWindowWidenedWhileTheProofWaitsOnTheRow_KeepsTheRowAsync</tests>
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
  WITH proven AS (
    -- A bucket that matched in the slice, found by its primary key.
    SELECT l.tenant_scope, l.event_type, l.stream_id
    FROM (SELECT DISTINCT COALESCE(k.tenant_scope, '') AS tenant_scope, k.event_type, k.stream_id
          FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant_scope, event_type, stream_id)) m
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = p_origin_service_id AND l.tenant_scope = m.tenant_scope
     AND l.event_type = m.event_type AND l.stream_id = m.stream_id
    WHERE l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_from >= p_since AND l.window_from < p_through
    UNION
    -- On a page with stated bounds, a row of an asked type the page did not name.
    SELECT l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE p_page_after IS NOT NULL
      AND l.origin_service_id = p_origin_service_id
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_from >= p_since AND l.window_from < p_through
      AND l.event_type = ANY(COALESCE(p_unnamed_types, ARRAY[]::text[]))
      AND l.stream_id > p_page_after
      AND (p_page_through IS NULL OR l.stream_id <= p_page_through)
      AND NOT (l.stream_id = ANY(COALESCE(p_present_streams, ARRAY[]::uuid[])))
      AND (p_only_streams IS NULL OR l.stream_id = ANY(p_only_streams))
      AND (l.is_deficit IS TRUE
           OR NOT EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = l.origin_service_id AND d.scope_tenant = l.tenant_scope
               AND d.event_type = l.event_type AND d.stream_id = l.stream_id AND d.event_count > 0))
  ),
  cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING proven p
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
      -- 934 (#2861): judged on the row as the removal finds it, which a comparison may have widened since it was read.
      AND l.window_from >= p_since AND l.window_until <= p_through
    RETURNING l.first_seen_at, l.unhealable_at
  ),
  moved AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_from      = p_through,
        -- 934 (#2861): both described the window before the move.
        window_lo        = NULL,
        window_hi        = NULL,
        missing_event_id = NULL
    FROM proven p
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
      -- 934 (#2861): as above; a row whose window now starts before the slice was not proven from its start.
      AND l.window_from >= p_since AND l.window_from < p_through AND l.window_until > p_through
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
'934 (#2861): the removal and the move judge each proven row''s window as they reach it, so a row widened after the proof read it keeps the gap the slice did not prove; a moved row loses its window digest and named missing event; matched buckets are found by primary key. 907 (#2815): of the origin''s per-stream ledger rows whose window starts inside a comparison answer''s slice, removes as healed the rows the slice proves over their whole window and moves the window start of the rest it proves to the slice''s end; a row is proven by a bucket that matched in the slice, or, inside a page with stated bounds, by not being named when it is a deficit or this service holds nothing of its stream.';
