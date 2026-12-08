-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1034_OverlappingWindowsOfTheSameEventsProveARow.sql (#2926): restores 1030's stored-digest proof, which
-- proves a row only when none of its windows overlaps another, copied verbatim, and drops the helper 1034 added.
-- Objects: _wh_integrity_stored_digest_proves_row, _wh_integrity_disjoint_windows_digest
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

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

SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_disjoint_windows_digest');
