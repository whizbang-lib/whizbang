-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1173_AnArchivedRowIsProvenByTheEventsPlacedInItsWindows.sql (#2969): restores 1034's proof and drops
-- the helpers and the index.
-- Objects: idx_unplaced_carried_events_placed, _wh_integrity_window_held_digest, _wh_integrity_windows_held,
--          _wh_integrity_stored_digest_proves_row
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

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

SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_windows_held');
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_window_held_digest');
DROP INDEX IF EXISTS __SCHEMA__.idx_unplaced_carried_events_placed;
