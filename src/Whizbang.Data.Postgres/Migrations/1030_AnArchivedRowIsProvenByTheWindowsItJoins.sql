-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1030_AnArchivedRowIsProvenByTheWindowsItJoins.sql
-- Date: 2026-12-07
-- Description: A per-stream ledger row whose window joins several comparisons is proven by this service's stored digest
--              of the whole stream when that digest is the combined origin digest of the row's windows, and a window that
--              shows the same events as a window the row already holds replaces it instead of counting its deficit again
--              (#2926, after 978 and 979).
--
--              A windowed audit compares overlapping windows (one starting at the seal, the next at a narrowed start),
--              so one bucket is reported short in [0, 500000) and again in [16, 500016) for the same three events. The
--              stamp kept both windows and summed their deficits (10 for a five-event stream), and once a row joined
--              several windows its window digest was unknown, so the stored-digest proof (978) never held: on a stream
--              archived here, where the receive refuses every redelivery, nothing else can heal the row, and once given
--              up on with a window starting at 0 it pinned the seal at 0.
--
--              1. wh_integrity_stamp_repair_window_digests: 979's, with the delta: a window the stamped one overlaps is
--                 also replaced when both carry the same origin digest and the same local digest (stated, not NULL).
--                 Equal digests over overlapping windows mean each side holds the same events in both, all of them in
--                 the overlap, so the two comparisons saw one divergence; overlapping windows whose digests differ are
--                 different evidence and both are kept.
--              2. _wh_integrity_stored_digest_proves_row: 978's, with the delta: a row whose window digest is not known
--                 is proven when the windows it joins are known, none overlaps another, each one's origin digest was
--                 stated, and this service's stored digest of the whole stream equals the XOR of those origin digests.
--                 The digests fold by XOR, so equality means this service holds exactly the origin's events of those
--                 windows: every event a window reported missing is held. Windows that overlap prove nothing (their
--                 shared events would cancel), and the row is then judged as before. The row's windows are read by its
--                 primary key, so both callers (_wh_integrity_archived_stream_heals and
--                 wh_integrity_record_bundle_answer_healing_archived) reach the rule through their unchanged calls.
--
--              Every caller keeps its name, arguments and result, so a release still running reaches the rules through
--              its calls.
--
-- Reversal: reversible (the down file restores 979's stamp and 978's proof; the windows already stamped keep their
--           state)
-- Dependencies: 978 (_wh_integrity_stored_digest_proves_row, copied with the delta above), 979
--               (wh_integrity_stamp_repair_window_digests, window_parts_origin_lo/hi and window_parts_local_lo/hi, copied
--               with the delta above), 798 (_wh_integrity_local_matches_origin)
-- Objects: wh_integrity_stamp_repair_window_digests, _wh_integrity_stored_digest_proves_row
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_window_digests: 979's, copied with the 1030 delta (a window showing the same events).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- Stamps the compared window [p_window_from, p_window_until) onto the keyed ledger rows (973: the union with the row's
-- window, the window digest when the stamped window is the whole window; 978: the windows the row joins with each one's
-- deficit, a whole-history row keeping its whole history; 979: each window's own digests and given-up mark). The stamped
-- window replaces the windows it contains or shares its start with, and (1030) a window it overlaps whose origin and local
-- digests are the ones it carries: the same events seen through a shifted window, one deficit. The windows are kept in
-- order of their first sequence.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:Stamp_AWindowThatJoinsTheRowsWindow_ClearsTheNamedEvent_AndAWindowThatContainsItKeepsItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_TheDeficitOfARowShortInTwoWindows_CountsBoth_AndAProvenWindowDropsItsShareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_ARowAWholeHistoryComparisonRecorded_KeepsItsWholeHistory_AndAFreshRowTakesTheWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:Report_AlternatingWindowsOfABucketShortInTwo_NeitherResetTheLadderNorReportAgain_AndAWindowsOwnChangeDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowSqlTests.cs:Stamp_OverlappingWindowsOfAFiveEventStream_CountTheDeficitOnceAsync</tests>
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
  p_reported_at       TIMESTAMPTZ,   -- 978: the comparison's report instant; NULL = not stated
  p_local_los         BIGINT[],      -- 979: this service's digest of the stamped window, per key; NULL = not stated
  p_local_his         BIGINT[]
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  WITH k AS (
    SELECT DISTINCT ON (COALESCE(u.scope, ''), u.event_type, u.stream_id)
           COALESCE(u.scope, '') AS tenant_scope, u.event_type, u.stream_id, u.lo, u.hi, u.deficit, u.llo, u.lhi
    FROM UNNEST(p_tenant_scopes, p_event_types, p_stream_ids,
                COALESCE(p_origin_los, ARRAY[]::bigint[]), COALESCE(p_origin_his, ARRAY[]::bigint[]),
                COALESCE(p_deficit_events, ARRAY[]::bigint[]),
                COALESCE(p_local_los, ARRAY[]::bigint[]), COALESCE(p_local_his, ARRAY[]::bigint[]))
      AS u(scope, event_type, stream_id, lo, hi, deficit, llo, lhi)
    WHERE u.stream_id IS NOT NULL
  ),
  -- Locked in primary key order and read as locked, so two comparisons stamping one row compute from each other's.
  cur AS MATERIALIZED (
    SELECT l.tenant_scope, l.event_type, l.stream_id, l.window_from AS wf, l.window_until AS wu,
           l.window_parts_from AS pf, l.window_parts_until AS pu, l.window_parts_deficit AS pd,
           l.window_parts_origin_lo AS polo, l.window_parts_origin_hi AS pohi,
           l.window_parts_local_lo AS pllo, l.window_parts_local_hi AS plhi, l.window_parts_unhealable_at AS pm,
           (l.window_from IS NULL OR l.window_until IS NULL) AS fresh,
           (l.window_from IS NULL OR l.window_until IS NULL) AND p_reported_at IS NOT NULL
             AND l.first_seen_at IS DISTINCT FROM p_reported_at AS whole,
           (l.window_from IS NOT NULL AND l.window_until IS NOT NULL
             AND p_window_from <= l.window_from AND p_window_until >= l.window_until) AS covers,
           k.lo, k.hi, k.deficit, k.llo, k.lhi
    FROM __SCHEMA__.wh_integrity_ledger l
    JOIN k ON l.origin_service_id = p_origin_service_id AND l.tenant_scope = k.tenant_scope
          AND l.event_type = k.event_type AND l.stream_id = k.stream_id
    ORDER BY l.tenant_scope, l.event_type, l.stream_id
    FOR UPDATE OF l
  ),
  calc AS (
    SELECT c.*, np.*,
           NOT c.whole AND c.deficit IS NOT NULL AND (c.fresh OR c.covers OR c.pf IS NOT NULL) AS parts_known
    FROM cur c
    -- The windows the row keeps (those the stamped one neither contains, starts with, nor shows the same events as) and
    -- the stamped window, in order of their first sequence, so every window array of the row is in that order and no two
    -- windows start alike.
    CROSS JOIN LATERAL (
      SELECT array_agg(w.f ORDER BY w.f) AS nf, array_agg(w.u ORDER BY w.f) AS nu, array_agg(w.d ORDER BY w.f) AS nd,
             array_agg(w.olo ORDER BY w.f) AS nolo, array_agg(w.ohi ORDER BY w.f) AS nohi,
             array_agg(w.llo ORDER BY w.f) AS nllo, array_agg(w.lhi ORDER BY w.f) AS nlhi,
             array_agg(w.m ORDER BY w.f) AS nm
      FROM (SELECT x.f, x.u, x.d, x.olo, x.ohi, x.llo, x.lhi, x.m
            FROM unnest(c.pf, c.pu, c.pd, c.polo, c.pohi, c.pllo, c.plhi, c.pm) AS x(f, u, d, olo, ohi, llo, lhi, m)
            WHERE x.f IS NOT NULL
              AND NOT (x.f >= p_window_from AND x.u <= p_window_until) AND x.f <> p_window_from
              -- 1030 (#2926): an overlapping window whose digests on both sides are the stamped window's holds the same
              -- events: the same divergence seen again, so it is replaced rather than counted twice.
              AND NOT COALESCE(x.f < p_window_until AND x.u > p_window_from
                               AND x.olo = c.lo AND x.ohi = c.hi AND x.llo = c.llo AND x.lhi = c.lhi, false)
            UNION ALL
            SELECT p_window_from, p_window_until, c.deficit, c.lo, c.hi, c.llo, c.lhi, NULL::timestamptz) w
    ) np
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET window_from          = CASE WHEN c.whole THEN NULL WHEN c.fresh THEN p_window_from
                                  ELSE LEAST(c.wf, p_window_from) END,
      window_until         = CASE WHEN c.whole THEN NULL WHEN c.fresh THEN p_window_until
                                  ELSE GREATEST(c.wu, p_window_until) END,
      window_lo            = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN c.lo END,
      window_hi            = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN c.hi END,
      missing_event_id     = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN l.missing_event_id END,
      window_parts_from          = CASE WHEN c.parts_known THEN c.nf END,
      window_parts_until         = CASE WHEN c.parts_known THEN c.nu END,
      window_parts_deficit       = CASE WHEN c.parts_known THEN c.nd END,
      window_parts_origin_lo     = CASE WHEN c.parts_known THEN c.nolo END,
      window_parts_origin_hi     = CASE WHEN c.parts_known THEN c.nohi END,
      window_parts_local_lo      = CASE WHEN c.parts_known THEN c.nllo END,
      window_parts_local_hi      = CASE WHEN c.parts_known THEN c.nlhi END,
      window_parts_unhealable_at = CASE WHEN c.parts_known THEN c.nm END,
      deficit_events       = CASE WHEN c.parts_known THEN (SELECT sum(x)::bigint FROM unnest(c.nd) AS x)
                                  ELSE l.deficit_events END
  FROM calc c
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = c.tenant_scope AND l.event_type = c.event_type AND l.stream_id = c.stream_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, BIGINT[], BIGINT[], BIGINT[], TIMESTAMPTZ, BIGINT[], BIGINT[]) IS
'1030 (#2926): the stamped window also replaces a window it overlaps whose origin and local digests are the ones it carries (the same events, one deficit); overlapping windows with different digests are both kept. 979 (#2861): each window the row joins also keeps the digests its comparison reported (origin and local) and whether it is given up on; the stamped window replaces the windows it contains, unmarked. 978 (#2861): the windows the row joins with each one''s deficit (deficit_events their sum); a row an earlier whole-history comparison recorded keeps no window. 973 (#2861): the union with the row''s window, with the window digest when the stamped window is the whole window.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_stored_digest_proves_row: 978's, copied with the 1030 delta (the combined digest of the row's windows).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_stored_digest_proves_row');

-- Whether this service's stored digest of the whole stream proves the ledger row described: with no window, equal to the
-- origin digest the row recorded (798's equality); with a window, equal to the row's window digest (973); and (1030) when
-- the window's digest is not known, equal to the XOR of the origin digests of the windows the row joins, when every one
-- is stated and no two overlap (the row's windows read by its primary key). Never otherwise.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:ClaimLedgerRecheck_AnArchivedRowWhoseWindowJoinsTwo_IsNotHealedByTheLatestWindowsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:RecordBundleAnswer_AnArchivedRefusal_DoesNotHealARowWhoseWindowJoinsTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowSqlTests.cs:Recheck_AGivenUpArchivedRowWhoseStoredDigestIsTheXorOfItsWindows_IsHealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowSqlTests.cs:RecordBundleAnswer_ARefusalBecauseTheStreamIsArchivedHere_ResolvesTheRowItsStoredDigestProvesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowSqlTests.cs:Floor_AnExhaustedArchivedRowStartingAtZero_ThatItsStoredDigestProves_DoesNotPinTheSealAsync</tests>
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
    -- 1030 (#2926): the windows the row joins, when every one's origin digest is known and none overlaps another.
    ELSE COALESCE((
      SELECT bool_and(w.olo IS NOT NULL AND w.ohi IS NOT NULL AND w.f >= COALESCE(w.prev_u, w.f))
             AND __SCHEMA__._wh_integrity_local_matches_origin(
                   p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, bit_xor(w.olo), bit_xor(w.ohi))
      FROM __SCHEMA__.wh_integrity_ledger l
      CROSS JOIN LATERAL (
        SELECT x.f, x.olo, x.ohi, lag(x.u) OVER (ORDER BY x.f) AS prev_u
        FROM unnest(l.window_parts_from, l.window_parts_until, l.window_parts_origin_lo, l.window_parts_origin_hi)
          AS x(f, u, olo, ohi)
      ) w
      WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p_tenant_scope
        AND l.event_type = p_event_type AND l.stream_id = p_stream_id), false)
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_stored_digest_proves_row(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT) IS
'1030 (#2926): a row whose window joins several comparisons is proven when its windows are known, none overlaps another, each one''s origin digest is stated, and the stored digest equals their XOR. 978 (#2861): whether this service''s stored digest of the whole stream proves a ledger row: equal to the recorded origin digest for a row with no window, equal to the window digest for a row with one, never when the window''s digest is not known. Reads only.';
