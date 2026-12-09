-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1173_AnArchivedRowIsProvenByTheEventsPlacedInItsWindows.sql
-- Date: 2026-12-09
-- Description: A per-stream ledger row on a stream archived here, whose window holds only part of the stream, is proven by
--              the events this service holds placed inside the window (#2969, the sibling of #2926).
--
--              A stream archived here keeps its received events only as carried events, each placed at its origin's
--              position once the origin answered it (wh_unplaced_carried_events.placed_position, 801). A windowed
--              comparison over a window that holds some of them records a deficit (this service's fold of the window reads
--              the store, which holds none of them), every redelivery is refused because the stream is archived here, and
--              the only heal is the stored-digest proof. That proof (978, 1030, 1034) compared this service's digest of the
--              WHOLE stream with the origin's digest of the row's window or windows: equal only when the windows together
--              hold every event of the stream. A row over a window holding three of a stream's five events was never
--              proven, exhausted with its window starting at 0, and pinned the seal there.
--
--                the fold        _wh_integrity_window_held_digest (new): this service's digest of one stream bucket over
--                                the origin's positions [from, until): the comparison's own fold of the stored events (924,
--                                no settle wait, as 974 reads it) XOR the carried events placed inside the window, each
--                                by the id its digest counts (digest_id).
--                the windows     _wh_integrity_windows_held (new): every window of the row (its windows, read by its
--                                primary key, or the one window given when it records none) has a stated, non-zero origin
--                                digest and this service's held digest of it equals that digest. Each window is judged on
--                                its own, so overlapping windows need no choice: every event the origin counts in any of
--                                them is held there. An origin digest not stated, or zero, proves nothing.
--                the proof       _wh_integrity_stored_digest_proves_row: 1034's, copied whole, OR the rule above for a row
--                                with a window. Same name, arguments and result, so the given-up re-check
--                                (_wh_integrity_archived_stream_heals) and the refused redelivery of a stream archived here
--                                (wh_integrity_record_bundle_answer_healing_archived) reach it through their unchanged
--                                calls, and so does a release still running.
--
--              Soundness: XOR folds count each held event once; equality with the origin's digest of a window means this
--              service holds exactly the origin's events of that window (the same collision assumption every digest
--              comparison makes). An event held but not placed (no position yet, or cut with its position before 801
--              recorded per event) is not counted, which can only make the fold differ: it never proves a row that is short.
--
--              Cost: per window of a row the proof judges (a row given up on, or refused because archived here), one fold
--              of the stream's stored events in the window and one indexed read of its placed carried events
--              (idx_unplaced_carried_events_placed, new: by stream and placed position, placed rows only). Neither is on
--              the emit path; the index is written when the position fill places a carried event.
--
--              Number 1173: 1170 to 1189 are this change's.
--
-- Reversal: reversible (the down file restores 1034's proof and drops the helpers and the index)
-- Dependencies: 801 (wh_unplaced_carried_events), 924 (wh_compute_stream_digests_window_streams), 1034
--               (_wh_integrity_stored_digest_proves_row, copied with the delta above)
-- Objects: idx_unplaced_carried_events_placed, _wh_integrity_window_held_digest, _wh_integrity_windows_held,
--          _wh_integrity_stored_digest_proves_row
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-the-events-placed-in-its-windows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_AGivenUpRowOverAWindowHoldingPartOfAnArchivedStream_IsProvenByTheEventsPlacedInItAsync</tests>
CREATE INDEX IF NOT EXISTS idx_unplaced_carried_events_placed
  ON __SCHEMA__.wh_unplaced_carried_events (stream_id, placed_position)
  WHERE placed_position IS NOT NULL;

COMMENT ON INDEX __SCHEMA__.idx_unplaced_carried_events_placed IS
'1173 (#2969): the carried events placed at their origin''s position, by stream and position: the stored-digest proof of a row over part of a stream archived here reads those inside its windows.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_window_held_digest: this service's digest of a stream bucket over a window of the origin's positions.
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_window_held_digest');

-- {lo, hi}: the comparison's fold of the stored events of the bucket in [p_window_from, p_window_until) (924, no settle
-- wait), XOR the carried events of the bucket placed in it. {0, 0} when it holds none.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-the-events-placed-in-its-windows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_AGivenUpRowOverAWindowHoldingPartOfAnArchivedStream_IsProvenByTheEventsPlacedInItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_ARowWhoseWindowHoldsAnEventThisServiceNeverPlacedThere_StaysAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_window_held_digest(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_window_from       BIGINT,
  p_window_until      BIGINT
) RETURNS BIGINT[]
LANGUAGE sql STABLE
AS $$
  SELECT ARRAY[COALESCE(s.lo, 0) # COALESCE(c.lo, 0), COALESCE(s.hi, 0) # COALESCE(c.hi, 0)]
  FROM (
    SELECT bit_xor(f.digest_lo) AS lo, bit_xor(f.digest_hi) AS hi
    FROM __SCHEMA__.wh_compute_stream_digests_window_streams(
           p_origin_service_id, ARRAY[p_event_type], p_window_from, p_window_until, ARRAY[p_stream_id],
           'infinity'::timestamptz, 0) f
    WHERE f.tenant = p_tenant_scope AND f.event_type = p_event_type
  ) s
  CROSS JOIN (
    SELECT bit_xor(__SCHEMA__._wh_digest_lane(u.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(u.digest_id, 1)) AS hi
    FROM __SCHEMA__.wh_unplaced_carried_events u
    WHERE u.stream_id = p_stream_id
      AND u.placed_position >= p_window_from AND u.placed_position < p_window_until
      AND u.origin_service_id = p_origin_service_id AND u.scope_tenant = p_tenant_scope AND u.event_type = p_event_type
  ) c;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_window_held_digest(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT) IS
'1173 (#2969): this service''s digest {lo, hi} of one stream bucket over the origin''s positions [from, until): the comparison''s fold of the stored events (924, no settle wait) XOR the carried events placed there. Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_windows_held: every window of a row holds exactly the origin's events of it.
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_windows_held');

-- True when every window of the row (its windows, read by its primary key; or the one window given when it records none)
-- has a stated, non-zero origin digest equal to this service's held digest of the window. False otherwise, and for a row
-- with no window.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-the-events-placed-in-its-windows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_ARowOverTwoWindowsHoldingPartOfTheStream_IsProvenWhenEachWindowsPlacedEventsFoldToItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_ARowWhoseWindowHoldsAnEventThisServiceNeverPlacedThere_StaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_AWindowWhoseOriginDigestIsZero_ProvesNothing_EvenWhereThisServiceHoldsNothingEitherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_windows_held(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_window_lo         BIGINT,
  p_window_hi         BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  WITH parts AS (
    SELECT p.wf, p.wu, p.olo, p.ohi
    FROM __SCHEMA__.wh_integrity_ledger l
    CROSS JOIN LATERAL unnest(l.window_parts_from, l.window_parts_until, l.window_parts_origin_lo, l.window_parts_origin_hi)
      AS p(wf, wu, olo, ohi)
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p_tenant_scope
      AND l.event_type = p_event_type AND l.stream_id = p_stream_id
  ),
  windows AS (
    SELECT w.wf, w.wu, w.olo, w.ohi FROM parts w
    UNION ALL
    SELECT p_window_from, p_window_until, p_window_lo, p_window_hi
    WHERE NOT EXISTS (SELECT 1 FROM parts)
  )
  SELECT p_window_from IS NOT NULL AND p_window_until IS NOT NULL
     AND COALESCE((
       SELECT bool_and(w.wf IS NOT NULL AND w.wu IS NOT NULL AND w.olo IS NOT NULL AND w.ohi IS NOT NULL
                       AND NOT (w.olo = 0 AND w.ohi = 0)
                       AND __SCHEMA__._wh_integrity_window_held_digest(
                             p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, w.wf, w.wu) = ARRAY[w.olo, w.ohi])
       FROM windows w), false);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_windows_held(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT) IS
'1173 (#2969): whether every window of the row (its recorded windows, or the one given) has a stated, non-zero origin digest equal to this service''s held digest of it (_wh_integrity_window_held_digest). Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_stored_digest_proves_row: 1034's, copied whole with the 1173 delta (each window's placed events).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_stored_digest_proves_row');

-- Whether this service's stored digest of the whole stream proves the ledger row described: with no window, equal to the
-- origin digest the row recorded (798's equality); with a window, equal to the row's window digest (973); and when the
-- window's digest is not known, equal to the combined origin digest of the windows the row joins (1030), each distinct set
-- of events counted once (1034: overlapping windows carrying identical digests are one set), the row's windows read by its
-- primary key. 1173 (#2969): or when, for every window of the row, the events this service holds inside it (stored, or
-- carried and placed there) fold to the origin's digest of that window. Never otherwise.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-the-events-placed-in-its-windows</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_AGivenUpRowOverAWindowHoldingPartOfAnArchivedStream_IsProvenByTheEventsPlacedInItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:RecordBundleAnswer_AnOpenRowOverPartOfAnArchivedStream_IsHealedByTheArchivedRefusalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_ARowWhoseWindowHoldsAnEventThisServiceNeverPlacedThere_StaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Recheck_ARowOverTwoWindowsHoldingPartOfTheStream_IsProvenWhenEachWindowsPlacedEventsFoldToItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedPartialWindowLedgerRowSqlTests.cs:Floor_TheRowPinsTheSealAtZero_UntilTheRecheckProvesItAsync</tests>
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
  END
  -- 1173 (#2969): or every window's held events fold to its origin digest.
  OR (p_window_from IS NOT NULL AND p_window_until IS NOT NULL
      AND __SCHEMA__._wh_integrity_windows_held(
            p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, p_window_from, p_window_until, p_window_lo,
            p_window_hi));
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_stored_digest_proves_row(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT) IS
'1173 (#2969): also proven when, for every window of the row, the events this service holds inside it (stored, or carried and placed there by the origin''s position) fold to the origin''s digest of that window, so a row over part of a stream archived here is provable. 1034 (#2926): a row whose windows overlap is proven when one window per group of identical digests can be chosen with none overlapping another, and the stored digest equals the XOR of the chosen windows'' origin digests. 1030 (#2926): a row whose window joins several comparisons is proven when its windows are known, none overlaps another, each one''s origin digest is stated, and the stored digest equals their XOR. 978 (#2861): equal to the recorded origin digest for a row with no window, equal to the window digest for a row with one. Reads only.';
