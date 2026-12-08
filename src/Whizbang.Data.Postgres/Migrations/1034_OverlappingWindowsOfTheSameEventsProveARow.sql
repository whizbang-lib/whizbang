-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1034_OverlappingWindowsOfTheSameEventsProveARow.sql
-- Date: 2026-12-08
-- Description: A per-stream ledger row whose windows overlap is proven by this service's stored digest of the whole stream
--              when the overlapping windows carry identical digests: they hold the same events, so each distinct set of
--              events is counted once (#2926, amending 1030).
--
--              1030 proves a row whose windows do not overlap. The rows a release before 1030 stamped (979) hold every
--              window a shifted comparison saw: [0, 500000) and [16, 500016) with the same digests, [500000, 1000000) and
--              [500016, 1000016) with the same digests. 1030's stamp collapses such a pair only when a later comparison
--              stamps it again, and its proof refused any overlap, so those rows stayed unprovable until two more audits
--              happened to drill into both shifted windows, and a row given up on waited on the re-check's back-off on top.
--
--                the rule       equal digests over overlapping windows mean each side holds the same events in both:
--                               the same set seen twice. The windows are grouped by their digests (origin and local, a
--                               local digest not stated counting as equal to another not stated), and one window of each
--                               group is chosen so that no chosen window overlaps another: the groups in order of their
--                               first window, each taking its earliest-ending window that starts at or after the end of the
--                               last one chosen. When such a choice exists, every event any window holds is in exactly one
--                               chosen window, and the row is proven when the stored digest equals the XOR of the chosen
--                               windows' origin digests. When it does not (windows of different digests that overlap
--                               whatever is chosen), they may share events, which would cancel, and the row is judged as
--                               before. A window whose origin digest was not stated still proves nothing.
--                the callers    _wh_integrity_stored_digest_proves_row keeps its name, arguments and result, so the re-check
--                               of a row given up on (_wh_integrity_archived_stream_heals) and the refused redelivery of a
--                               stream archived here (wh_integrity_record_bundle_answer_healing_archived) reach the rule
--                               through their unchanged calls, and so does a release still running.
--
--              Cost: one more function call per row the proof reads, over the row's few windows.
--
-- Reversal: reversible (the down file restores 1030's proof and drops the helper)
-- Dependencies: 1030 (_wh_integrity_stored_digest_proves_row, copied with the delta above), 979 (window_parts_origin_lo/hi,
--               window_parts_local_lo/hi), 798 (_wh_integrity_local_matches_origin)
-- Objects: _wh_integrity_disjoint_windows_digest, _wh_integrity_stored_digest_proves_row
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_disjoint_windows_digest: the combined origin digest of a row's windows, each distinct set of events once.
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_disjoint_windows_digest');

-- The XOR of the origin digests of one window per group of windows carrying identical digests, chosen so that no two chosen
-- windows overlap, as {lo, hi}; NULL when a window's origin digest is not stated or no such choice exists.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowRealShapeSqlTests.cs:Recheck_AnExhaustedRowHoldingFourOverlappingWindows_IsHealedWithoutANewStampAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowRealShapeSqlTests.cs:Recheck_TheRealRowAfterOnlyOneShiftedStamp_IsStillProvenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_disjoint_windows_digest(
  p_from      BIGINT[],
  p_until     BIGINT[],
  p_origin_lo BIGINT[],
  p_origin_hi BIGINT[],
  p_local_lo  BIGINT[],
  p_local_hi  BIGINT[]
) RETURNS BIGINT[]
LANGUAGE plpgsql IMMUTABLE
AS $$
DECLARE
  v_group RECORD;
  v_until BIGINT;
  v_end   BIGINT;
  v_lo    BIGINT := 0;
  v_hi    BIGINT := 0;
BEGIN
  IF COALESCE(cardinality(p_from), 0) = 0
     OR EXISTS (SELECT 1 FROM unnest(p_from, p_origin_lo, p_origin_hi) AS x(f, lo, hi)
                WHERE x.f IS NULL OR x.lo IS NULL OR x.hi IS NULL) THEN
    RETURN NULL;
  END IF;
  FOR v_group IN
    SELECT x.olo, x.ohi, x.llo, x.lhi
    FROM unnest(p_from, p_origin_lo, p_origin_hi, p_local_lo, p_local_hi) AS x(f, olo, ohi, llo, lhi)
    GROUP BY x.olo, x.ohi, x.llo, x.lhi
    ORDER BY min(x.f)
  LOOP
    SELECT x.u INTO v_until
    FROM unnest(p_from, p_until, p_origin_lo, p_origin_hi, p_local_lo, p_local_hi) AS x(f, u, olo, ohi, llo, lhi)
    WHERE x.olo = v_group.olo AND x.ohi = v_group.ohi
      AND x.llo IS NOT DISTINCT FROM v_group.llo AND x.lhi IS NOT DISTINCT FROM v_group.lhi
      AND (v_end IS NULL OR x.f >= v_end)
    ORDER BY x.u, x.f
    LIMIT 1;
    IF NOT FOUND THEN
      RETURN NULL;   -- every window of this group overlaps one already chosen: they may share events.
    END IF;
    v_end := v_until;
    v_lo := v_lo # v_group.olo;
    v_hi := v_hi # v_group.ohi;
  END LOOP;
  RETURN ARRAY[v_lo, v_hi];
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_disjoint_windows_digest(BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[]) IS
'1034 (#2926): the XOR of the origin digests of one window per group of identical digests (origin and local), chosen so no two overlap, as {lo, hi}; NULL when a window''s origin digest is not stated or no such choice exists. Pure.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_stored_digest_proves_row: 1030's, copied with the 1034 delta (overlapping windows of identical digests).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_stored_digest_proves_row');

-- Whether this service's stored digest of the whole stream proves the ledger row described: with no window, equal to the
-- origin digest the row recorded (798's equality); with a window, equal to the row's window digest (973); and when the
-- window's digest is not known, equal to the combined origin digest of the windows the row joins (1030), each distinct set
-- of events counted once (1034: overlapping windows carrying identical digests are one set), the row's windows read by its
-- primary key. Never otherwise.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:ClaimLedgerRecheck_AnArchivedRowWhoseWindowJoinsTwo_IsNotHealedByTheLatestWindowsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:RecordBundleAnswer_AnArchivedRefusal_DoesNotHealARowWhoseWindowJoinsTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowSqlTests.cs:Recheck_AGivenUpArchivedRowWhoseStoredDigestIsTheXorOfItsWindows_IsHealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowRealShapeSqlTests.cs:Recheck_AnExhaustedRowHoldingFourOverlappingWindows_IsHealedWithoutANewStampAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedMultiWindowLedgerRowRealShapeSqlTests.cs:RecordBundleAnswer_AnOpenRowHoldingFourOverlappingWindows_IsHealedByTheArchivedRefusalAsync</tests>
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
    -- 1034 (#2926): one window per distinct set of events, none overlapping another.
    ELSE COALESCE((
      SELECT __SCHEMA__._wh_integrity_local_matches_origin(
               p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, w.d[1], w.d[2])
      FROM __SCHEMA__.wh_integrity_ledger l
      CROSS JOIN LATERAL (
        SELECT __SCHEMA__._wh_integrity_disjoint_windows_digest(
                 l.window_parts_from, l.window_parts_until, l.window_parts_origin_lo, l.window_parts_origin_hi,
                 l.window_parts_local_lo, l.window_parts_local_hi) AS d
      ) w
      WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p_tenant_scope
        AND l.event_type = p_event_type AND l.stream_id = p_stream_id
        AND w.d IS NOT NULL), false)
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_stored_digest_proves_row(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT) IS
'1034 (#2926): a row whose windows overlap is proven when one window per group of identical digests can be chosen with none overlapping another, and the stored digest equals the XOR of the chosen windows'' origin digests. 1030 (#2926): a row whose window joins several comparisons is proven when its windows are known, none overlaps another, each one''s origin digest is stated, and the stored digest equals their XOR. 978 (#2861): equal to the recorded origin digest for a row with no window, equal to the window digest for a row with one. Reads only.';
