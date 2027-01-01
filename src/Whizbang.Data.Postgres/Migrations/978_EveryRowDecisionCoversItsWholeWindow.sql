-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 978_EveryRowDecisionCoversItsWholeWindow.sql
-- Date: 2026-12-05
-- Description: Every decision that ends or sizes a ledger row is held to the row's whole window: an undecided window
--              forgets only a row recorded inside it, an archived stream's stored digest heals a row only against the
--              digest of its whole window, the deficit counts every window the row joins, and a row a whole-history
--              comparison recorded keeps its whole history (#2861, after 973 to 975).
--
--              1. wh_integrity_ledger.window_parts_from, window_parts_until, window_parts_deficit (new): the comparison
--                 windows the row's window joins, each with the deficit its comparison counted. deficit_events is their
--                 sum while they are known. NULL when not known (a row stamped by a caller that did not say a count,
--                 or one whose earlier windows were stamped before 978); deficit_events is then the last report's, as
--                 before.
--              2. wh_integrity_stamp_repair_window_digests: 973's, with the delta (new arity, so 973's eight-argument
--                 form is dropped first). Two trailing parameters: each key's deficit in the window, and the instant the
--                 comparison reported at. The stamp replaces the parts the window contains and adds the window, and
--                 sets deficit_events to their sum. A row with no window that a comparison before this one recorded
--                 (its first sighting is not this comparison's report) was recorded by a whole-history comparison: it
--                 keeps no window, and the window's named missing event is cleared from it. The stamp takes every row
--                 it writes under a lock in primary key order, and computes from the row as locked.
--              3. wh_integrity_stamp_repair_windows: 097's signature, the stamp above with nothing stated, as in 973.
--              4. wh_integrity_prove_recheck_window: 973's, with the delta: a moved row drops the parts the slice proved
--                 and their share of the deficit.
--              5. wh_integrity_forget_undecided_within_window (new): the rows of keys a windowed comparison could not
--                 decide, forgotten only when the row's whole window lies inside the compared window, judged on the
--                 row as the removal finds it. Before, the comparison forgot every such key, so a row whose gap lay in
--                 another window was forgotten while the gap was open.
--              6. _wh_integrity_stored_digest_proves_row (new): whether this service's stored digest of a whole stream
--                 proves a ledger row: equal to the origin digest the row recorded when the row has no window, equal to
--                 the row's window digest (973) when it has one, and never when its window joins several comparisons or
--                 its digest is not known. A whole-stream digest equal to the digest of the row's whole window means
--                 this service holds exactly that window's events; equal to one window's digest of several, it says
--                 nothing of the others.
--              7. _wh_integrity_archived_stream_heals (881's signature) and wh_integrity_record_bundle_answer_healing_archived
--                 (855's, copied whole with the delta) judge an archived stream's row by (6). A row recorded before 973
--                 has no window digest and is not healed by its stored digest; the re-check walks it slice by slice,
--                 and each slice's stored-digest match is proven by window (907, 973).
--
--              Every caller keeps its name and result, so a release still running reaches the rules through its calls.
--
--              Number 978: 971 to 941 are taken by changes in flight.
--
-- Reversal: lossy (the down file restores 973's stamp and proof, 881's and 855's heals, drops the new functions and the
--           three columns; the parts are lost, and deficit_events keeps its last value)
-- Dependencies: 090 (wh_integrity_ledger), 320 (deficit_events), 338 (missing_event_id), 798
--               (_wh_integrity_local_matches_origin), 855 (wh_integrity_record_bundle_answer_healing_archived, copied with
--               the delta above), 881 (_wh_integrity_archived_stream_heals), 973 (window_lo, window_hi,
--               wh_integrity_stamp_repair_window_digests, wh_integrity_prove_recheck_window, copied with the delta above)
-- Objects: wh_integrity_ledger, wh_integrity_stamp_repair_window_digests, wh_integrity_stamp_repair_windows,
--          wh_integrity_prove_recheck_window, wh_integrity_forget_undecided_within_window,
--          _wh_integrity_stored_digest_proves_row, _wh_integrity_archived_stream_heals,
--          wh_integrity_record_bundle_answer_healing_archived
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger
  ADD COLUMN IF NOT EXISTS window_parts_from    BIGINT[],
  ADD COLUMN IF NOT EXISTS window_parts_until   BIGINT[],
  ADD COLUMN IF NOT EXISTS window_parts_deficit BIGINT[];

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_from IS
'978 (#2861): the first sequence of each comparison window the row''s window joins (element i with window_parts_until[i] and window_parts_deficit[i]); NULL when not known.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_until IS
'978 (#2861): the end (exclusive) of each comparison window the row''s window joins.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_deficit IS
'978 (#2861): the deficit each comparison window counted; deficit_events is their sum while they are known.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_window_digests: 973's, copied with the 978 delta (parts, a whole-history row, a lock order).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- Stamps the compared window [p_window_from, p_window_until) onto the keyed ledger rows (973: the union with the row's
-- window; the window digest when the stamped window is the whole window, else the digest and the named missing event
-- cleared). 978: element i of p_deficit_events is key i's deficit in the window; the stamp replaces the parts the window
-- contains, adds the window, and sets deficit_events to the parts' sum. A row with no window whose first sighting is not
-- p_reported_at was recorded by an earlier, whole-history comparison: it keeps no window and loses the window's named
-- missing event. p_reported_at NULL (a caller that does not say) gives every row with no window the stamped one.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:Stamp_AWindowThatJoinsTheRowsWindow_ClearsTheNamedEvent_AndAWindowThatContainsItKeepsItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_TheDeficitOfARowShortInTwoWindows_CountsBoth_AndAProvenWindowDropsItsShareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_ARowAWholeHistoryComparisonRecorded_KeepsItsWholeHistory_AndAFreshRowTakesTheWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityStampRepairWindows_WithTheLedgerUnavailable_DoesNotThrowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_origin_los        BIGINT[],      -- the origin's digest of the stamped window, per key; NULL = not stated
  p_origin_his        BIGINT[],
  p_deficit_events    BIGINT[],      -- 978: each key's deficit in the window; NULL = not stated
  p_reported_at       TIMESTAMPTZ    -- 978: the comparison's report instant; NULL = not stated
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  WITH k AS (
    SELECT DISTINCT ON (COALESCE(u.scope, ''), u.event_type, u.stream_id)
           COALESCE(u.scope, '') AS tenant_scope, u.event_type, u.stream_id, u.lo, u.hi, u.deficit
    FROM UNNEST(p_tenant_scopes, p_event_types, p_stream_ids,
                COALESCE(p_origin_los, ARRAY[]::bigint[]), COALESCE(p_origin_his, ARRAY[]::bigint[]),
                COALESCE(p_deficit_events, ARRAY[]::bigint[]))
      AS u(scope, event_type, stream_id, lo, hi, deficit)
    WHERE u.stream_id IS NOT NULL
  ),
  -- Locked in primary key order and read as locked, so two comparisons stamping one row compute from each other's.
  cur AS MATERIALIZED (
    SELECT l.tenant_scope, l.event_type, l.stream_id, l.window_from AS wf, l.window_until AS wu,
           l.window_parts_from AS pf, l.window_parts_until AS pu, l.window_parts_deficit AS pd,
           (l.window_from IS NULL OR l.window_until IS NULL) AS fresh,
           (l.window_from IS NULL OR l.window_until IS NULL) AND p_reported_at IS NOT NULL
             AND l.first_seen_at IS DISTINCT FROM p_reported_at AS whole,
           (l.window_from IS NOT NULL AND l.window_until IS NOT NULL
             AND p_window_from <= l.window_from AND p_window_until >= l.window_until) AS covers,
           k.lo, k.hi, k.deficit
    FROM __SCHEMA__.wh_integrity_ledger l
    JOIN k ON l.origin_service_id = p_origin_service_id AND l.tenant_scope = k.tenant_scope
          AND l.event_type = k.event_type AND l.stream_id = k.stream_id
    ORDER BY l.tenant_scope, l.event_type, l.stream_id
    FOR UPDATE OF l
  ),
  calc AS (
    SELECT c.*,
           -- The parts the stamped window does not contain, when the row's parts are known.
           kept.f AS kf, kept.u AS ku, kept.d AS kd,
           NOT c.whole AND c.deficit IS NOT NULL AND (c.fresh OR c.covers OR c.pf IS NOT NULL) AS parts_known
    FROM cur c
    LEFT JOIN LATERAL (
      SELECT array_agg(x.f ORDER BY x.f) AS f, array_agg(x.u ORDER BY x.f) AS u, array_agg(x.d ORDER BY x.f) AS d
      FROM unnest(c.pf, c.pu, c.pd) AS x(f, u, d)
      WHERE NOT (x.f >= p_window_from AND x.u <= p_window_until)
    ) kept ON true
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET window_from          = CASE WHEN c.whole THEN NULL WHEN c.fresh THEN p_window_from
                                  ELSE LEAST(c.wf, p_window_from) END,
      window_until         = CASE WHEN c.whole THEN NULL WHEN c.fresh THEN p_window_until
                                  ELSE GREATEST(c.wu, p_window_until) END,
      window_lo            = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN c.lo END,
      window_hi            = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN c.hi END,
      missing_event_id     = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN l.missing_event_id END,
      window_parts_from    = CASE WHEN c.parts_known THEN COALESCE(c.kf, ARRAY[]::bigint[]) || p_window_from END,
      window_parts_until   = CASE WHEN c.parts_known THEN COALESCE(c.ku, ARRAY[]::bigint[]) || p_window_until END,
      window_parts_deficit = CASE WHEN c.parts_known THEN COALESCE(c.kd, ARRAY[]::bigint[]) || c.deficit END,
      deficit_events       = CASE WHEN c.parts_known
                                  THEN COALESCE((SELECT sum(x)::bigint FROM unnest(c.kd) AS x), 0) + c.deficit
                                  ELSE l.deficit_events END
  FROM calc c
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = c.tenant_scope AND l.event_type = c.event_type AND l.stream_id = c.stream_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, BIGINT[], BIGINT[], BIGINT[], TIMESTAMPTZ) IS
'978 (#2861): also keeps the comparison windows the row joins with each one''s deficit (the window replaces the parts it contains), with deficit_events their sum; a row with no window that an earlier, whole-history comparison recorded (first sighting not p_reported_at) keeps no window and loses the named missing event. 973 (#2861): stamps the compared [from, until) window as the union with the row''s window, recording the origin''s digest of it when it is the row''s whole window and otherwise clearing the digest and the named missing event.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_windows: 097's signature, the stamp above with nothing stated (973, 978).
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
    p_origin_service_id, p_tenant_scopes, p_event_types, p_stream_ids, p_window_from, p_window_until,
    NULL, NULL, NULL, NULL);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT) IS
'978 (#2861): wh_integrity_stamp_repair_window_digests with nothing stated: the stamped window joins the row''s window (a row with no window takes it); no window digest, part or count is recorded. 097: persists the compared [from, until) origin-sequence window onto the keyed ledger rows, the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_prove_recheck_window');

-- What one windowed comparison's answer proves of the origin's per-stream ledger rows (#2815). Answers one row per row it
-- removed (healed true, with the row's age in seconds and whether it was still open) and one per row it moved on (healed
-- false). 973 (#2861): the removal and the move each judge the row's window again as they reach the row, so a row a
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_TheDeficitOfARowShortInTwoWindows_CountsBoth_AndAProvenWindowDropsItsShareAsync</tests>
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
      -- 973 (#2861): judged on the row as the removal finds it, which a comparison may have widened since it was read.
      AND l.window_from >= p_since AND l.window_until <= p_through
    RETURNING l.first_seen_at, l.unhealable_at
  ),
  moved AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_from      = p_through,
        -- 973 (#2861): both described the window before the move.
        window_lo        = NULL,
        window_hi        = NULL,
        missing_event_id = NULL,
        -- 978 (#2861): the windows the slice proved leave the row, and with them their share of the deficit.
        window_parts_from    = (SELECT array_agg(x.f ORDER BY x.f) FROM unnest(l.window_parts_from, l.window_parts_until)
                                  AS x(f, u) WHERE x.u > p_through),
        window_parts_until   = (SELECT array_agg(x.u ORDER BY x.f) FROM unnest(l.window_parts_from, l.window_parts_until)
                                  AS x(f, u) WHERE x.u > p_through),
        window_parts_deficit = (SELECT array_agg(x.d ORDER BY x.f)
                                FROM unnest(l.window_parts_from, l.window_parts_until, l.window_parts_deficit)
                                  AS x(f, u, d) WHERE x.u > p_through),
        deficit_events       = COALESCE((SELECT sum(x.d)::bigint
                                         FROM unnest(l.window_parts_until, l.window_parts_deficit) AS x(u, d)
                                         WHERE x.u > p_through), l.deficit_events)
    FROM proven p
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
      -- 973 (#2861): as above; a row whose window now starts before the slice was not proven from its start.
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
'978 (#2861): a moved row drops the windows the slice proved and their share of its deficit. 973 (#2861): the removal and the move judge each proven row''s window as they reach it, so a row widened after the proof read it keeps the gap the slice did not prove; a moved row loses its window digest and named missing event; matched buckets are found by primary key. 907 (#2815): of the origin''s per-stream ledger rows whose window starts inside a comparison answer''s slice, removes as healed the rows the slice proves over their whole window and moves the window start of the rest it proves to the slice''s end; a row is proven by a bucket that matched in the slice, or, inside a page with stated bounds, by not being named when it is a deficit or this service holds nothing of its stream.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_forget_undecided_within_window: an undecided window forgets only what it covered (978).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_undecided_within_window');

-- Removes the per-stream rows of the keys a windowed comparison of [p_since, p_through) could not decide, when the row's
-- whole window lies inside it, judged on the row as the removal finds it. A row with no window, or one whose window
-- reaches outside, is left: the window says nothing of a gap elsewhere. Answers each removed row's age in seconds and
-- whether it was still open. Each row is found by its primary key.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:ForgetUndecided_RemovesOnlyARowRecordedInsideTheWindow_AndCountsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityForgetUndecidedWithinWindow_WithTheLedgerUnavailable_ReturnsNullAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_forget_undecided_within_window(
  p_origin_service_id UUID,
  p_since             BIGINT,
  p_through           BIGINT,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[]
) RETURNS TABLE (age_seconds DOUBLE PRECISION, was_open BOOLEAN)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH forgotten AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING (SELECT DISTINCT COALESCE(k.tenant_scope, '') AS tenant_scope, k.event_type, k.stream_id
           FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant_scope, event_type, stream_id)) k
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = k.tenant_scope
      AND l.event_type = k.event_type AND l.stream_id = k.stream_id
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_from >= p_since AND l.window_until <= p_through
    RETURNING l.first_seen_at, l.unhealable_at
  )
  SELECT GREATEST(EXTRACT(EPOCH FROM (NOW() - f.first_seen_at)), 0)::DOUBLE PRECISION, f.unhealable_at IS NULL
  FROM forgotten f;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_forget_undecided_within_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], UUID[]) IS
'978 (#2861): removes the per-stream ledger rows of the keys a windowed comparison of [p_since, p_through) could not decide, only when the row''s whole window lies inside it (judged on the row as found); answers each removed row''s age in seconds and whether it was still open.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_stored_digest_proves_row: a stored whole-stream digest proves a row only against its whole window (978).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_stored_digest_proves_row');

-- Whether this service's stored digest of the whole stream proves the ledger row described: with no window, equal to the
-- origin digest the row recorded (798's equality); with a window, equal to the row's window digest (973); never when the
-- window's digest is not known (the window joins several comparisons, or was stamped before 973).
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:ClaimLedgerRecheck_AnArchivedRowWhoseWindowJoinsTwo_IsNotHealedByTheLatestWindowsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:RecordBundleAnswer_AnArchivedRefusal_DoesNotHealARowWhoseWindowJoinsTwoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_stored_digest_proves_row(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_window_lo         BIGINT,
  p_window_hi         BIGINT,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT CASE
    WHEN p_window_from IS NULL OR p_window_until IS NULL
      THEN COALESCE(__SCHEMA__._wh_integrity_local_matches_origin(
             p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, p_origin_lo, p_origin_hi), false)
    WHEN p_window_lo IS NOT NULL AND p_window_hi IS NOT NULL
      THEN COALESCE(__SCHEMA__._wh_integrity_local_matches_origin(
             p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, p_window_lo, p_window_hi), false)
    ELSE false
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_stored_digest_proves_row(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT) IS
'978 (#2861): whether this service''s stored digest of the whole stream proves a ledger row: equal to the recorded origin digest for a row with no window, equal to the window digest for a row with one, never when the window''s digest is not known. Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_archived_stream_heals: 881's signature, judged by the row's whole window (978).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_archived_stream_heals');

-- Whether a per-stream bucket is on a stream archived here (its wh_stream_lifecycle row is Archived) and this service's
-- stored digest of the whole stream proves its ledger row (_wh_integrity_stored_digest_proves_row, the row read by its
-- primary key; p_origin_lo and p_origin_hi are the digest the row recorded). A type lane (the empty stream) never.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AGivenUpRowOnAStreamArchivedHere_WhoseStoredDigestMatches_IsHealed_WindowOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_OnlyAGivenUpRowOnAnArchivedStreamWithAnEqualStoredDigest_IsHealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:ClaimLedgerRecheck_AnArchivedRowWhoseWindowJoinsTwo_IsNotHealedByTheLatestWindowsDigestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_archived_stream_heals(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT CASE
    WHEN p_stream_id = __EMPTY_UUID__::uuid THEN false
    WHEN NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = p_stream_id AND sl.state = 'Archived') THEN false
    ELSE COALESCE((
      SELECT __SCHEMA__._wh_integrity_stored_digest_proves_row(
               p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, l.window_from, l.window_until,
               l.window_lo, l.window_hi, p_origin_lo, p_origin_hi)
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p_tenant_scope
        AND l.event_type = p_event_type AND l.stream_id = p_stream_id), false)
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_archived_stream_heals(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT) IS
'978 (#2861): a per-stream bucket on a stream archived here whose ledger row this service''s stored whole-stream digest proves (_wh_integrity_stored_digest_proves_row: the recorded digest without a window, the window digest with one, never a window of several comparisons). 881 (#2742): the stored-digest heal the re-check applies to a given-up row. A type lane never.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_record_bundle_answer_healing_archived: 855's, copied whole with the 978 delta (the whole window).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_bundle_answer_healing_archived');

-- Records a committed redelivery bundle's answer exactly as wh_integrity_record_bundle_answer_with_heals (798) does, with
-- the same arguments and result. Then, for each per-stream ledger row of a bucket the bundle carried a child of that the
-- receive refused because the stream is archived here (wh_inbox_state.error = __REPAIR_REFUSED_ARCHIVED__), it compares
-- this service's stored digest of the whole stream with the origin digest the row recorded, and removes the row as healed
-- when they are equal, whatever window the row carries. The rows are locked in primary key order and the equality is
-- checked again under the lock. healed on the bucket's result row says the row was removed: true when it was still open
-- (one close), false when a mark had already closed it. A bundle with no such child reads the bundle's inbox rows once
-- and writes nothing more.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfAStreamArchivedHere_IsNotDeadLettered_AndHealsTheWindowedRowWhoseStoredDigestMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfAStreamArchivedHere_WhoseStoredDigestDiffers_IsAnswered_NotHealedNorMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_APerStreamRowComparedOverTheWholeHistory_IsHealedWhenItsFoldMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ABundleWhoseEventsWereAllStoredAlready_MarksTheBucketAtCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:RecordBundleAnswer_AnArchivedRefusal_DoesNotHealARowWhoseWindowJoinsTwoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_healing_archived(
  p_origin_service_id UUID,
  p_event_ids         UUID[],
  p_commit_sequences  BIGINT[],
  p_now               TIMESTAMPTZ,
  p_answer_window_known BOOLEAN DEFAULT false,
  p_answer_from       BIGINT DEFAULT NULL,
  p_answer_to         BIGINT DEFAULT NULL,
  p_partial_streams   UUID[] DEFAULT NULL,
  p_answer_continues  BOOLEAN DEFAULT false,
  p_answer_id         UUID DEFAULT NULL,
  p_bundle_index      INTEGER DEFAULT NULL,
  p_bundle_count      INTEGER DEFAULT NULL,
  p_answers_whole_type BOOLEAN DEFAULT false
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, absent_count INTEGER,
                refused_truncated_count INTEGER, adoptable_count INTEGER, marked TEXT, healed BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_r_streams   UUID[];
  v_r_tenants   TEXT[];
  v_r_types     TEXT[];
  v_r_present   INTEGER[];
  v_r_absent    INTEGER[];
  v_r_refused   INTEGER[];
  v_r_adoptable INTEGER[];
  v_r_marked    TEXT[];
  v_r_healed    BOOLEAN[];
  v_a_tenants   TEXT[];
  v_a_types     TEXT[];
  v_a_streams   UUID[];
  v_c_tenants   TEXT[];
  v_c_types     TEXT[];
  v_c_streams   UUID[];
  v_c_open      BOOLEAN[];
BEGIN
  -- The answer, as 798 records it.
  SELECT array_agg(r.sid ORDER BY r.n), array_agg(r.tenant ORDER BY r.n), array_agg(r.etype ORDER BY r.n),
         array_agg(r.present ORDER BY r.n), array_agg(r.absent ORDER BY r.n), array_agg(r.refused ORDER BY r.n),
         array_agg(r.adoptable ORDER BY r.n), array_agg(r.mark ORDER BY r.n), array_agg(r.cured ORDER BY r.n)
  INTO v_r_streams, v_r_tenants, v_r_types, v_r_present, v_r_absent, v_r_refused, v_r_adoptable, v_r_marked, v_r_healed
  FROM __SCHEMA__.wh_integrity_record_bundle_answer_with_heals(
         p_origin_service_id, p_event_ids, p_commit_sequences, p_now, p_answer_window_known, p_answer_from, p_answer_to,
         p_partial_streams, p_answer_continues, p_answer_id, p_bundle_index, p_bundle_count, p_answers_whole_type)
       WITH ORDINALITY AS r(sid, tenant, etype, present, absent, refused, adoptable, mark, cured, n);

  -- The rows of the buckets whose child the archived stream refused, and whose stored whole-stream digest equals the
  -- origin digest the row recorded. Keyed as every digest fold keys the inbox row (798).
  SELECT array_agg(l.tenant_scope), array_agg(l.event_type), array_agg(l.stream_id)
  INTO v_a_tenants, v_a_types, v_a_streams
  FROM (SELECT DISTINCT COALESCE(i.scope ->> 't', '') AS tenant, __SCHEMA__.normalize_event_type(i.message_type) AS etype,
               i.stream_id AS sid
        FROM unnest(p_event_ids) AS e(eid)
        JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = e.eid
        JOIN __SCHEMA__.wh_inbox i ON i.message_id = e.eid
        WHERE ist.error = __REPAIR_REFUSED_ARCHIVED__
          AND i.stream_id IS NOT NULL AND i.stream_id <> __EMPTY_UUID__::uuid) b
  JOIN __SCHEMA__.wh_integrity_ledger l
    ON l.origin_service_id = p_origin_service_id
   AND l.tenant_scope = b.tenant AND l.event_type = b.etype AND l.stream_id = b.sid
  -- 978 (#2861): judged against the row's whole window.
  WHERE __SCHEMA__._wh_integrity_stored_digest_proves_row(
          p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
          l.window_lo, l.window_hi, l.origin_lo, l.origin_hi);

  IF v_a_streams IS NOT NULL THEN
    -- Locked in primary key order, as 798 locks the rows it writes, and checked again under the lock.
    PERFORM COUNT(*) FROM (
      SELECT 1
      FROM unnest(v_a_tenants, v_a_types, v_a_streams) AS h(tenant_scope, event_type, sid)
      JOIN __SCHEMA__.wh_integrity_ledger l
        ON l.origin_service_id = p_origin_service_id
       AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
      ORDER BY l.tenant_scope, l.event_type, l.stream_id
      FOR UPDATE OF l
    ) cured_locked;

    WITH cured AS (
      DELETE FROM __SCHEMA__.wh_integrity_ledger l
      USING unnest(v_a_tenants, v_a_types, v_a_streams) AS h(tenant_scope, event_type, sid)
      WHERE l.origin_service_id = p_origin_service_id
        AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
        AND __SCHEMA__._wh_integrity_stored_digest_proves_row(
              p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
              l.window_lo, l.window_hi, l.origin_lo, l.origin_hi)
      RETURNING l.tenant_scope AS tenant, l.event_type AS etype, l.stream_id AS sid, l.unhealable_at IS NULL AS was_open
    )
    SELECT array_agg(c.tenant), array_agg(c.etype), array_agg(c.sid), array_agg(c.was_open)
    INTO v_c_tenants, v_c_types, v_c_streams, v_c_open
    FROM cured c;
  END IF;

  RETURN QUERY
  SELECT r.sid, r.tenant, r.etype, r.present, r.absent, r.refused, r.adoptable, r.mark, COALESCE(c.was_open, r.cured)
  FROM unnest(v_r_streams, v_r_tenants, v_r_types, v_r_present, v_r_absent, v_r_refused, v_r_adoptable, v_r_marked, v_r_healed)
         WITH ORDINALITY AS r(sid, tenant, etype, present, absent, refused, adoptable, mark, cured, n)
  LEFT JOIN unnest(v_c_tenants, v_c_types, v_c_streams, v_c_open) AS c(tenant, etype, sid, was_open)
    ON c.sid = r.sid AND c.tenant = r.tenant AND c.etype = r.etype
  ORDER BY r.n;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_healing_archived(UUID, UUID[], BIGINT[], TIMESTAMPTZ, BOOLEAN, BIGINT, BIGINT, UUID[], BOOLEAN, UUID, INTEGER, INTEGER, BOOLEAN) IS
'978 (#2861): a row is healed only when the stored digest proves its whole window (_wh_integrity_stored_digest_proves_row), never from one window''s digest of several. 855 (#2722): records a redelivery bundle''s answer as wh_integrity_record_bundle_answer_with_heals (798) does, same arguments and result; then removes as healed each per-stream row of a bucket whose child the receive refused because the stream is archived here (the archived-stream refusal reason in wh_inbox_state.error) when this service''s stored digest of the whole stream equals the origin digest the row recorded, window or not (healed: true when the row was still open, false when a mark had already closed it).';

