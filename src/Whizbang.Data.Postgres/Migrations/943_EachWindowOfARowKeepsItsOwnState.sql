-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 943_EachWindowOfARowKeepsItsOwnState.sql
-- Date: 2026-12-06
-- Description: Each window a ledger row joins keeps its own digests and its own given-up mark, so a report for one
--              window is judged against that window's last state (#2861, after 942).
--
--              The row's digests (origin_lo/hi, local_lo/hi) are one pair, and a windowed audit reports a bucket short in
--              several windows once per window, each with that window's digests. Every report of the other window read
--              as a changed local digest: the repair ladder (attempts, the unhealable and exhausted marks, a pending
--              answer) was reset on every audit, and the divergence was reported again past every cooldown, so such a
--              bucket was never given up on whatever its repairs found.
--
--              Why the row's window arrays and not a child table keyed by row and window: 942 already keeps the windows
--              a row joins as parallel arrays on the row, written by the one stamp under the row's lock, and every ledger
--              function finds and locks the row by its key. A child table would split that state across two tables,
--              each read and lock path would have to take both, and a release still running during a rolling deploy
--              would not know the second one.
--
--              1. wh_integrity_ledger.window_parts_origin_lo/hi, window_parts_local_lo/hi, window_parts_unhealable_at
--                 (new): element i is window i's last reported digests and its given-up mark (NULL: not given up; a NULL
--                 array: none is).
--              2. _wh_integrity_parts_keep, _wh_integrity_parts_after, _wh_integrity_every_part_marked (new): the
--                 array helpers every writer of the windows uses.
--              3. wh_integrity_stamp_repair_window_digests: 942's, with the delta (new arity, so 942's form is dropped
--                 first): each key's local digest of the window too; the stamped window replaces the windows it
--                 contains with its digests and no mark.
--              4. wh_integrity_stamp_repair_windows: 097's signature, the stamp with nothing stated, as before.
--              5. wh_integrity_report_outcome: 405's, copied whole with the delta. A report whose digests equal the
--                 state the row holds for one of its windows is that window unchanged: no ladder reset, no report inside
--                 the cooldown, no change of kind. Any other report is judged against the row's last digests as before,
--                 which an older release keeps writing as its latest window's: a window's own local digest that moved,
--                 or a window the row did not hold, resets the ladder. The report keeps its name and arguments, so an
--                 older release's call is judged the same way.
--              6. wh_integrity_prove_recheck_window: 942's, with the delta: a moved row drops the proven windows' state
--                 with them, and a row every window of which it still holds is given up on is given up on.
--
--              Number 943: 931 to 941 are taken by changes in flight, and 942 is this branch's.
--
-- Reversal: lossy (the down file restores 942's stamp and proof and 405's report decision, drops the helpers and the
--           five columns; the windows' digests and marks are lost)
-- Dependencies: 405 (wh_integrity_report_outcome, copied with the delta above), 942 (window_parts_from, window_parts_until,
--               window_parts_deficit, wh_integrity_stamp_repair_window_digests and wh_integrity_prove_recheck_window,
--               copied with the delta above)
-- Objects: wh_integrity_ledger, _wh_integrity_parts_keep, _wh_integrity_parts_after, _wh_integrity_every_part_marked,
--          wh_integrity_stamp_repair_window_digests, wh_integrity_stamp_repair_windows, wh_integrity_report_outcome,
--          wh_integrity_prove_recheck_window
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger
  ADD COLUMN IF NOT EXISTS window_parts_origin_lo     BIGINT[],
  ADD COLUMN IF NOT EXISTS window_parts_origin_hi     BIGINT[],
  ADD COLUMN IF NOT EXISTS window_parts_local_lo      BIGINT[],
  ADD COLUMN IF NOT EXISTS window_parts_local_hi      BIGINT[],
  ADD COLUMN IF NOT EXISTS window_parts_unhealable_at TIMESTAMPTZ[];

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_origin_lo IS
'943 (#2861): element i is the origin digest (low half) the comparison of window i reported; window_parts_origin_hi the high half.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_origin_hi IS
'943 (#2861): the high half of window_parts_origin_lo.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_local_lo IS
'943 (#2861): element i is this service''s digest (low half) the comparison of window i reported; window_parts_local_hi the high half.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_local_hi IS
'943 (#2861): the high half of window_parts_local_lo.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.window_parts_unhealable_at IS
'943 (#2861): element i is when window i was given up on (an answer covering it brought nothing), NULL while it is not; the row is given up on when every window it holds is.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Helpers over a row's windows (the parallel window_parts_* arrays, element i of each describing window i).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_parts_keep');

-- The elements of p_values whose element in p_keep is true, in order. A NULL p_values (a state not recorded) keeps a
-- NULL for each kept element; nothing kept is NULL.
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_parts_keep(p_values anyarray, p_keep BOOLEAN[])
RETURNS anyarray
LANGUAGE sql IMMUTABLE
AS $$
  SELECT array_agg(x.v ORDER BY x.o)
  FROM unnest(p_values, p_keep) WITH ORDINALITY AS x(v, k, o)
  WHERE x.k;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_parts_keep(anyarray, BOOLEAN[]) IS
'943 (#2861): the elements of a row''s window array whose mask element is true, in order (NULL when none).';

SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_parts_after');

-- One flag per window: whether it ends after p_through (so a slice proven through p_through leaves it).
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_parts_after(p_untils BIGINT[], p_through BIGINT)
RETURNS BOOLEAN[]
LANGUAGE sql IMMUTABLE
AS $$
  SELECT array_agg(x.u > p_through ORDER BY x.o) FROM unnest(p_untils) WITH ORDINALITY AS x(u, o);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_parts_after(BIGINT[], BIGINT) IS
'943 (#2861): one flag per window of a row: whether it ends after p_through.';

SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_every_part_marked');

-- Whether a row holds at least one window and every window it holds is marked given up on.
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_every_part_marked(p_untils BIGINT[], p_marks TIMESTAMPTZ[])
RETURNS BOOLEAN
LANGUAGE sql IMMUTABLE
AS $$
  SELECT COALESCE(cardinality(p_untils), 0) > 0
     AND NOT EXISTS (SELECT 1 FROM unnest(p_untils, p_marks) AS x(u, m) WHERE x.m IS NULL);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_every_part_marked(BIGINT[], TIMESTAMPTZ[]) IS
'943 (#2861): whether a row holds a window and every window it holds is marked given up on.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_window_digests: 942's, copied with the 943 delta (each window's own digests and mark).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- Stamps the compared window [p_window_from, p_window_until) onto the keyed ledger rows (933: the union with the row's
-- window, the window digest when the stamped window is the whole window; 942: the windows the row joins with each one's
-- deficit, a whole-history row keeping its whole history). 943: each window also keeps the origin's and this service's
-- digests the comparison reported for it (p_origin_los/his, p_local_los/his) and whether it is given up on; the stamped
-- window replaces the windows it contains, with no mark.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:Stamp_AWindowThatJoinsTheRowsWindow_ClearsTheNamedEvent_AndAWindowThatContainsItKeepsItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_TheDeficitOfARowShortInTwoWindows_CountsBoth_AndAProvenWindowDropsItsShareAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.FollowUps.cs:Stamp_ARowAWholeHistoryComparisonRecorded_KeepsItsWholeHistory_AndAFreshRowTakesTheWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:Report_AlternatingWindowsOfABucketShortInTwo_NeitherResetTheLadderNorReportAgain_AndAWindowsOwnChangeDoesAsync</tests>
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
  p_reported_at       TIMESTAMPTZ,   -- 942: the comparison's report instant; NULL = not stated
  p_local_los         BIGINT[],      -- 943: this service's digest of the stamped window, per key; NULL = not stated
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
    SELECT c.*,
           -- The windows the stamped one does not contain (one flag per window the row holds).
           (SELECT array_agg(NOT (x.f >= p_window_from AND x.u <= p_window_until) ORDER BY x.o)
            FROM unnest(c.pf, c.pu) WITH ORDINALITY AS x(f, u, o)) AS keep,
           NOT c.whole AND c.deficit IS NOT NULL AND (c.fresh OR c.covers OR c.pf IS NOT NULL) AS parts_known
    FROM cur c
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET window_from          = CASE WHEN c.whole THEN NULL WHEN c.fresh THEN p_window_from
                                  ELSE LEAST(c.wf, p_window_from) END,
      window_until         = CASE WHEN c.whole THEN NULL WHEN c.fresh THEN p_window_until
                                  ELSE GREATEST(c.wu, p_window_until) END,
      window_lo            = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN c.lo END,
      window_hi            = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN c.hi END,
      missing_event_id     = CASE WHEN NOT c.whole AND (c.fresh OR c.covers) THEN l.missing_event_id END,
      window_parts_from    = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.pf, c.keep), ARRAY[]::bigint[]) || p_window_from END,
      window_parts_until   = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.pu, c.keep), ARRAY[]::bigint[]) || p_window_until END,
      window_parts_deficit = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.pd, c.keep), ARRAY[]::bigint[]) || c.deficit END,
      window_parts_origin_lo = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.polo, c.keep), ARRAY[]::bigint[]) || c.lo END,
      window_parts_origin_hi = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.pohi, c.keep), ARRAY[]::bigint[]) || c.hi END,
      window_parts_local_lo  = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.pllo, c.keep), ARRAY[]::bigint[]) || c.llo END,
      window_parts_local_hi  = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(c.plhi, c.keep), ARRAY[]::bigint[]) || c.lhi END,
      window_parts_unhealable_at = CASE WHEN c.parts_known
                                  THEN COALESCE(__SCHEMA__._wh_integrity_parts_keep(
                                         COALESCE(c.pm, array_fill(NULL::timestamptz, ARRAY[COALESCE(cardinality(c.pf), 0)])),
                                         c.keep), ARRAY[]::timestamptz[]) || NULL::timestamptz END,
      deficit_events       = CASE WHEN c.parts_known
                                  THEN COALESCE((SELECT sum(x)::bigint FROM unnest(__SCHEMA__._wh_integrity_parts_keep(c.pd, c.keep)) AS x), 0)
                                       + c.deficit
                                  ELSE l.deficit_events END
  FROM calc c
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = c.tenant_scope AND l.event_type = c.event_type AND l.stream_id = c.stream_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, BIGINT[], BIGINT[], BIGINT[], TIMESTAMPTZ, BIGINT[], BIGINT[]) IS
'943 (#2861): each window the row joins also keeps the digests its comparison reported (origin and local) and whether it is given up on; the stamped window replaces the windows it contains, unmarked. 942 (#2861): the windows the row joins with each one''s deficit (deficit_events their sum); a row an earlier whole-history comparison recorded keeps no window. 933 (#2861): the union with the row''s window, with the window digest when the stamped window is the whole window.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_windows: 097's signature, the stamp above with nothing stated (933, 942, 943).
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
    NULL, NULL, NULL, NULL, NULL, NULL);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT) IS
'943 (#2861): wh_integrity_stamp_repair_window_digests with nothing stated: the stamped window joins the row''s window (a row with no window takes it); no window digest, part, count or state is recorded. 097: persists the compared [from, until) origin-sequence window onto the keyed ledger rows, the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_report_outcome: 405's, copied whole with the 943 delta (a window's own state decides the change).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_report_outcome');

-- 320's report decision, answering what it did: 0 not reported, 1 reported, 2 reported and recorded (opened), 3 reported
-- and the unhealable mark lifted by a changed local digest (reopened).
-- <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
-- <docs>resilience/stream-integrity#what-resets-the-repair-ladder</docs>
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:Report_AlternatingWindowsOfABucketShortInTwo_NeitherResetTheLadderNorReportAgain_AndAWindowsOwnChangeDoesAsync</tests>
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
  v_window_unchanged BOOLEAN;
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

  -- 943 (#2861): a row that joins several windows keeps each window's last digests. A report whose pair of digests is
  -- one the row holds for a window is that window's state, unchanged: comparisons of different windows taking turns
  -- neither reset the repair ladder nor report again. Any other pair (a window's own local digest moved, or a window
  -- the row did not hold) is compared with the row's last digests, as before; a row with no windows recorded (one an
  -- older release stamped) is compared with them always, its last report being its latest window's.
  v_window_unchanged := EXISTS (
    SELECT 1 FROM unnest(v_row.window_parts_origin_lo, v_row.window_parts_origin_hi,
                         v_row.window_parts_local_lo, v_row.window_parts_local_hi) AS w(olo, ohi, llo, lhi)
    WHERE w.olo = p_origin_lo AND w.ohi = p_origin_hi AND w.llo = p_local_lo AND w.lhi = p_local_hi);
  v_local_changed := NOT v_window_unchanged
                 AND (v_row.local_lo IS DISTINCT FROM p_local_lo
                      OR v_row.local_hi IS DISTINCT FROM p_local_hi);
  v_changed := NOT v_window_unchanged
           AND (v_local_changed
                OR v_row.origin_lo IS DISTINCT FROM p_origin_lo
                OR v_row.origin_hi IS DISTINCT FROM p_origin_hi);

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
'943 (#2861): a report whose digests are the state the row holds for one of its windows is that window unchanged (no ladder reset, no report inside the cooldown); any other is compared with the row''s last digests as before. 405 (#2256): whether a divergence should be reported now (first sighting, changed signature, or cooldown elapsed while repair can still change it), as an outcome: 0 not reported, 1 reported, 2 reported and the row recorded, 3 reported and the unhealable mark lifted. Row-locked so concurrent replicas cannot both report the same bucket. A changed LOCAL digest resets the repair ladder (attempts, the unhealable and exhausted marks, a pending answer); a change on the origin''s side alone does not (320). Any sighting clears the answered state, and a changed signature clears the recorded kind (251).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_prove_recheck_window: 942's, copied with the 943 delta (each window's own state).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_prove_recheck_window');

-- What one windowed comparison's answer proves of the origin's per-stream ledger rows (#2815). Answers one row per row it
-- removed (healed true, with the row's age in seconds and whether it was still open) and one per row it moved on (healed
-- false). 933 (#2861): the removal and the move each judge the row's window again as they reach the row, so a row a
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync</tests>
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
      -- 933 (#2861): judged on the row as the removal finds it, which a comparison may have widened since it was read.
      AND l.window_from >= p_since AND l.window_until <= p_through
    RETURNING l.first_seen_at, l.unhealable_at
  ),
  moved AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_from      = p_through,
        -- 933 (#2861): both described the window before the move.
        window_lo        = NULL,
        window_hi        = NULL,
        missing_event_id = NULL,
        -- 942 (#2861): the windows the slice proved leave the row, and with them their share of the deficit. 943: and
        -- their own state; a row every window of which it still holds is given up on is given up on.
        window_parts_from       = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_from, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_until      = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_until, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_deficit    = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_deficit, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_origin_lo  = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_origin_lo, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_origin_hi  = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_origin_hi, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_local_lo   = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_local_lo, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_local_hi   = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_local_hi, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        window_parts_unhealable_at = __SCHEMA__._wh_integrity_parts_keep(l.window_parts_unhealable_at, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
        deficit_events          = COALESCE((SELECT sum(x.d)::bigint
                                            FROM unnest(l.window_parts_until, l.window_parts_deficit) AS x(u, d)
                                            WHERE x.u > p_through), l.deficit_events),
        unhealable_at           = CASE WHEN l.unhealable_at IS NULL
                                        AND __SCHEMA__._wh_integrity_every_part_marked(
                                              __SCHEMA__._wh_integrity_parts_keep(l.window_parts_until, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)),
                                              __SCHEMA__._wh_integrity_parts_keep(l.window_parts_unhealable_at, __SCHEMA__._wh_integrity_parts_after(l.window_parts_until, p_through)))
                                       THEN NOW() ELSE l.unhealable_at END
    FROM proven p
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
      -- 933 (#2861): as above; a row whose window now starts before the slice was not proven from its start.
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
'943 (#2861): a moved row also drops the proven windows'' own state, and is given up on when every window it still holds is. 942 (#2861): a moved row drops the windows the slice proved and their share of its deficit. 933 (#2861): the removal and the move judge each proven row''s window as they reach it, so a row widened after the proof read it keeps the gap the slice did not prove; a moved row loses its window digest and named missing event; matched buckets are found by primary key. 907 (#2815): of the origin''s per-stream ledger rows whose window starts inside a comparison answer''s slice, removes as healed the rows the slice proves over their whole window and moves the window start of the rest it proves to the slice''s end; a row is proven by a bucket that matched in the slice, or, inside a page with stated bounds, by not being named when it is a deficit or this service holds nothing of its stream.';

