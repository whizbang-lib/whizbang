-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 943_EachWindowOfARowKeepsItsOwnState.down.sql
-- Restores the stamps and the proof to their last word before 943 (942) and the report decision to its (405), drops the
-- helpers 943 added and its five columns. The windows' digests and marks are lost.
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_window_digests: 934's, copied with the 942 delta (parts, a whole-history row, a lock order).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- Stamps the compared window [p_window_from, p_window_until) onto the keyed ledger rows (934: the union with the row's
-- window; the window digest when the stamped window is the whole window, else the digest and the named missing event
-- cleared). 942: element i of p_deficit_events is key i's deficit in the window; the stamp replaces the parts the window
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
  p_deficit_events    BIGINT[],      -- 942: each key's deficit in the window; NULL = not stated
  p_reported_at       TIMESTAMPTZ    -- 942: the comparison's report instant; NULL = not stated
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
'942 (#2861): also keeps the comparison windows the row joins with each one''s deficit (the window replaces the parts it contains), with deficit_events their sum; a row with no window that an earlier, whole-history comparison recorded (first sighting not p_reported_at) keeps no window and loses the named missing event. 934 (#2861): stamps the compared [from, until) window as the union with the row''s window, recording the origin''s digest of it when it is the row''s whole window and otherwise clearing the digest and the named missing event.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_windows: 097's signature, the stamp above with nothing stated (934, 942).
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
'942 (#2861): wh_integrity_stamp_repair_window_digests with nothing stated: the stamped window joins the row''s window (a row with no window takes it); no window digest, part or count is recorded. 097: persists the compared [from, until) origin-sequence window onto the keyed ledger rows, the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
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
        missing_event_id = NULL,
        -- 942 (#2861): the windows the slice proved leave the row, and with them their share of the deficit.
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
'942 (#2861): a moved row drops the windows the slice proved and their share of its deficit. 934 (#2861): the removal and the move judge each proven row''s window as they reach it, so a row widened after the proof read it keeps the gap the slice did not prove; a moved row loses its window digest and named missing event; matched buckets are found by primary key. 907 (#2815): of the origin''s per-stream ledger rows whose window starts inside a comparison answer''s slice, removes as healed the rows the slice proves over their whole window and moves the window start of the rest it proves to the slice''s end; a row is proven by a bucket that matched in the slice, or, inside a page with stated bounds, by not being named when it is a deficit or this service holds nothing of its stream.';


-- wh_integrity_report_outcome: its last word before 943 (405).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_report_outcome');

-- 320's report decision, answering what it did: 0 not reported, 1 reported, 2 reported and recorded (opened), 3 reported
-- and the unhealable mark lifted by a changed local digest (reopened).
-- <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
-- <docs>resilience/stream-integrity#what-resets-the-repair-ladder</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBacklogSqlTests.cs:TheSingleKeyPaths_CountTheRowsTheyOpenAndCloseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBacklogSqlTests.cs:AnUnhealableBucketWhoseLocalSideChanges_IsReopenedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Report_TheLocalDigestMoved_ResetsTheLadder_AndLiftsTheMarkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnhealableSqlTests.cs:TryBeginReport_ASignatureChange_LiftsTheMarkAndRepairResumesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_report_outcome(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT,
  p_local_lo          BIGINT,
  p_local_hi          BIGINT,
  p_now               TIMESTAMPTZ,
  p_cooldown_seconds  INTEGER
) RETURNS SMALLINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_scope         TEXT := COALESCE(p_tenant_scope, '');
  v_row           __SCHEMA__.wh_integrity_ledger%ROWTYPE;
  v_changed       BOOLEAN;
  v_local_changed BOOLEAN;
  v_report        BOOLEAN;
BEGIN
  -- Lock the row for the duration so concurrent replicas serialize on this bucket and exactly one
  -- of them is told to report. This is the part in-memory state could never provide.
  SELECT * INTO v_row FROM __SCHEMA__.wh_integrity_ledger
  WHERE origin_service_id = p_origin_service_id AND tenant_scope = v_scope
    AND event_type = p_event_type AND stream_id = p_stream_id
  FOR UPDATE;

  IF NOT FOUND THEN
    INSERT INTO __SCHEMA__.wh_integrity_ledger (
      origin_service_id, tenant_scope, event_type, stream_id,
      origin_lo, origin_hi, local_lo, local_hi, last_reported_at, repair_attempts, last_touched,
      first_seen_at)
    VALUES (p_origin_service_id, v_scope, p_event_type, p_stream_id,
            p_origin_lo, p_origin_hi, p_local_lo, p_local_hi, p_now, 0, p_now,
            p_now)
    ON CONFLICT (origin_service_id, tenant_scope, event_type, stream_id) DO NOTHING;
    -- A racing replica may have inserted first; only the winner reports, and only the winner opened the bucket.
    IF FOUND THEN
      RETURN 2;
    END IF;
    RETURN 0;
  END IF;

  v_local_changed := v_row.local_lo IS DISTINCT FROM p_local_lo
                  OR v_row.local_hi IS DISTINCT FROM p_local_hi;
  v_changed := v_local_changed
            OR v_row.origin_lo IS DISTINCT FROM p_origin_lo
            OR v_row.origin_hi IS DISTINCT FROM p_origin_hi;

  -- 249: a bucket repair cannot change was reported once, when it was marked; the cooldown does not repeat it.
  v_report := v_row.last_reported_at IS NULL
           OR v_changed
           OR (v_row.unhealable_at IS NULL
               AND (p_now - v_row.last_reported_at) >= make_interval(secs => p_cooldown_seconds));

  UPDATE __SCHEMA__.wh_integrity_ledger
  SET origin_lo            = p_origin_lo,
      origin_hi            = p_origin_hi,
      local_lo             = p_local_lo,
      local_hi             = p_local_hi,
      -- 320 (#2030): only a change on this side is a fresh incident for repair. The origin's digest moves with every
      -- event it appends, and that alone tells nothing about what a redelivery can do here.
      repair_attempts      = CASE WHEN v_local_changed THEN 0 ELSE v_row.repair_attempts END,
      last_repair_at       = CASE WHEN v_local_changed THEN NULL ELSE v_row.last_repair_at END,
      unhealable_at        = CASE WHEN v_local_changed THEN NULL ELSE v_row.unhealable_at END,
      exhausted_at         = CASE WHEN v_local_changed THEN NULL ELSE v_row.exhausted_at END,
      answer_pending_until = CASE WHEN v_local_changed THEN NULL ELSE v_row.answer_pending_until END,
      -- 320 (#2029): a comparison re-sighted the bucket, so the answer it was waiting on has been judged.
      answered_at          = NULL,
      last_reported_at     = CASE WHEN v_report THEN p_now ELSE v_row.last_reported_at END,
      -- 251: the kind described the event sets the old signature digested; the caller that knows it states it.
      is_deficit           = CASE WHEN v_changed THEN NULL ELSE v_row.is_deficit END,
      last_touched         = p_now
  WHERE origin_service_id = p_origin_service_id AND tenant_scope = v_scope
    AND event_type = p_event_type AND stream_id = p_stream_id;

  -- 405 (#2256): a local change always reports (v_changed), so a lifted mark is always a reported outcome.
  IF v_local_changed AND v_row.unhealable_at IS NOT NULL THEN
    RETURN 3;
  END IF;
  RETURN CASE WHEN v_report THEN 1 ELSE 0 END;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_report_outcome(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT, TIMESTAMPTZ, INTEGER) IS
'405 (#2256): whether a divergence should be reported now (first sighting, changed signature, or cooldown elapsed while repair can still change it), as an outcome: 0 not reported, 1 reported, 2 reported and the row recorded, 3 reported and the unhealable mark lifted. Row-locked so concurrent replicas cannot both report the same bucket. A changed LOCAL digest resets the repair ladder (attempts, the unhealable and exhausted marks, a pending answer); a change on the origin''s side alone does not (320). Any sighting clears the answered state, and a changed signature clears the recorded kind (251).';

SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_parts_keep');
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_parts_after');
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_every_part_marked');

-- RECLAIM: not required: the five array columns hold a few elements per row stamped after 943, and the ledger is capped
--          (090), so the dropped bytes are bounded by the cap.
ALTER TABLE __SCHEMA__.wh_integrity_ledger
  DROP COLUMN IF EXISTS window_parts_origin_lo,
  DROP COLUMN IF EXISTS window_parts_origin_hi,
  DROP COLUMN IF EXISTS window_parts_local_lo,
  DROP COLUMN IF EXISTS window_parts_local_hi,
  DROP COLUMN IF EXISTS window_parts_unhealable_at;
