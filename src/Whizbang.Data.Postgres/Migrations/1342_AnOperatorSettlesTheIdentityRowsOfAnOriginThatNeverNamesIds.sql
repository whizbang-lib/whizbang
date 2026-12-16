-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1342_AnOperatorSettlesTheIdentityRowsOfAnOriginThatNeverNamesIds.sql
-- Date: 2026-12-12
-- Description: An operator settles the identity-unresolved rows of an origin that will never name its children's ids,
--              such as a retired service, through an explicit, audited, bounded command (#3070 follow-up, owner's
--              decision).
--
--              1341 keeps an identity difference unresolved, holding the seal, until the placed-child re-ask resolves it
--              or spends its asks; an origin that never announced that it names ids is never asked, so its rows stay
--              unresolved with no timeout, and the fill step names it to an operator (#3070). Nothing settles them
--              automatically, by design. For an origin that will never upgrade, the operator now can:
--
--                wh_integrity_ledger.lost_note   (new) the operator's note on a row an operator settled: who, and why.
--                wh_integrity_operator_settlements   (new) one audit record per call: the origin, the reason, who asked,
--                                 how many rows it settled, and when.
--                wh_integrity_settle_identity_unresolved   (new) settles at most p_limit identity_unresolved rows of the
--                                 named origin after the cursor, in (stream, tenant, type) order through 1341's partial
--                                 index: each becomes a recorded loss, lost_reason 'operator-settled', lost_at the call's
--                                 time, lost_note who asked and why; the call is audited in the same transaction. It
--                                 refuses a call with no origin, no reason, no one who asked, or no row to settle. Returns
--                                 how many it settled, the last one's key (the next call's cursor) and what is left.
--                wh_integrity_record_settled_identity_differences   1341's, copied whole: an operator-settled row is
--                                 named again as a recorded row is, never marked again.
--                wh_integrity_window_mismatch_is_uncomparable   1341's, copied whole: an operator-settled row explains its
--                                 window as the loss it records.
--                wh_integrity_release_identity_rows   1341's, copied whole: an operator-settled row is released too, should
--                                 the origin name the ids after all.
--
--              The unhealable gauge (1341) leaves out only unresolved rows, so a settled row counts as the loss it is;
--              wh_integrity_identity_unresolved_by_origin reads unresolved rows only, so a settled origin is no longer
--              named to an operator.
--
--              Cost: none on the emit, claim, inbox or apply path; a call reads at most p_limit rows by an index.
--
--              Rolling deploys: an earlier release reads 'operator-settled' as a loss of a reason it does not know: its
--              gauges count it as unhealable, as this release does; its window check does not explain the window by it, so
--              while it runs the type keeps drilling down, as it did while the row was unresolved.
--
-- Reversal: reversible (the down file restores 1341's functions and drops the command, the audit table and the note
--           column; settled rows become unresolved again)
-- Dependencies: 1341 (identity_unresolved, idx_integrity_ledger_identity_unresolved, the three functions)
-- Objects: wh_integrity_ledger.lost_note, wh_integrity_operator_settlements, wh_integrity_settle_identity_unresolved,
--          wh_integrity_record_settled_identity_differences, wh_integrity_window_mismatch_is_uncomparable,
--          wh_integrity_release_identity_rows
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger ADD COLUMN IF NOT EXISTS lost_note TEXT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.lost_note IS
  '1342 (#3070): on a row an operator settled (lost_reason operator-settled), who asked and why.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_operator_settlements (
  settlement_id     UUID        NOT NULL DEFAULT gen_random_uuid() PRIMARY KEY,
  origin_service_id UUID        NOT NULL,
  reason            TEXT        NOT NULL,
  requested_by      TEXT        NOT NULL,
  settled_rows      INTEGER     NOT NULL,
  settled_at        TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_integrity_operator_settlements_origin
  ON __SCHEMA__.wh_integrity_operator_settlements (origin_service_id, settled_at);

COMMENT ON TABLE __SCHEMA__.wh_integrity_operator_settlements IS
  '1342 (#3070): the audit of operator settlements of identity-unresolved rows: one row per call, with the origin, the reason, who asked, how many rows it settled and when.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_settle_identity_unresolved');
-- <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:Settle_RecordsEachUnresolvedRowOfTheNamedOrigin_AsAnOperatorSettledLoss_WithTheNoteAndTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:Settle_IsBoundedPerCall_AndResumesFromItsCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:Settle_RefusesInTheStoreWhatItCannotAuditAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_settle_identity_unresolved(
  p_origin        UUID,
  p_reason        TEXT,
  p_requested_by  TEXT,
  p_limit         INTEGER,
  p_after_stream  UUID,
  p_after_tenant  TEXT,
  p_after_type    TEXT,
  p_now           TIMESTAMPTZ
) RETURNS TABLE(settled INTEGER, last_stream_id UUID, last_tenant_scope TEXT, last_event_type TEXT, remaining BIGINT) AS $$
#variable_conflict use_column
DECLARE
  v_settled INTEGER;
  v_streams UUID[];
  v_tenants TEXT[];
  v_types   TEXT[];
  v_remaining BIGINT;
BEGIN
  IF p_origin IS NULL OR COALESCE(btrim(p_reason), '') = '' OR COALESCE(btrim(p_requested_by), '') = ''
     OR COALESCE(p_limit, 0) < 1 THEN
    RAISE EXCEPTION 'An operator settlement names the origin, the reason and who asked, and settles at least one row'
      USING ERRCODE = '22023';
  END IF;

  WITH picked AS (
    SELECT l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin AND l.lost_reason = 'identity_unresolved'
      AND (p_after_stream IS NULL
           OR (l.stream_id, l.tenant_scope, l.event_type) > (p_after_stream, COALESCE(p_after_tenant, ''), COALESCE(p_after_type, '')))
    ORDER BY l.stream_id, l.tenant_scope, l.event_type
    LIMIT p_limit
    FOR UPDATE
  ),
  done AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET lost_reason = 'operator-settled', lost_at = p_now, lost_note = p_requested_by || ': ' || p_reason, last_touched = p_now
    FROM picked p
    WHERE l.origin_service_id = p_origin AND l.tenant_scope = p.tenant_scope AND l.event_type = p.event_type
      AND l.stream_id = p.stream_id
    RETURNING l.stream_id, l.tenant_scope, l.event_type
  )
  SELECT count(*)::int,
         array_agg(d.stream_id ORDER BY d.stream_id DESC, d.tenant_scope DESC, d.event_type DESC),
         array_agg(d.tenant_scope ORDER BY d.stream_id DESC, d.tenant_scope DESC, d.event_type DESC),
         array_agg(d.event_type ORDER BY d.stream_id DESC, d.tenant_scope DESC, d.event_type DESC)
    INTO v_settled, v_streams, v_tenants, v_types
  FROM done d;

  INSERT INTO __SCHEMA__.wh_integrity_operator_settlements (origin_service_id, reason, requested_by, settled_rows, settled_at)
  VALUES (p_origin, p_reason, p_requested_by, v_settled, p_now);

  SELECT count(*) INTO v_remaining
  FROM __SCHEMA__.wh_integrity_ledger l
  WHERE l.origin_service_id = p_origin AND l.lost_reason = 'identity_unresolved';

  RETURN QUERY SELECT v_settled, v_streams[1], v_tenants[1], v_types[1], v_remaining;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_settle_identity_unresolved(UUID, TEXT, TEXT, INTEGER, UUID, TEXT, TEXT, TIMESTAMPTZ) IS
  '1342 (#3070): an operator''s settlement: at most p_limit identity_unresolved rows of the origin after the cursor become recorded losses (operator-settled, lost_at p_now, lost_note who asked and why), audited in wh_integrity_operator_settlements. Refuses a call with no origin, reason or requester. Returns how many it settled, the last one''s key and what is left. Never called by the framework itself.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_settled_identity_differences');
-- ── wh_integrity_record_settled_identity_differences: 1341's, copied whole; 1342 names an operator-settled row again ──
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:Record_MarksOnlyARowReportedBeforeWithTheSameDigests_AsALossNoRepairChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:ASettledRow_IsNamedAgainAsARecordedRowIs_NotMarkedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:AStreamOfPlaceableLegacyChildren_IsRecordedAsIdentityUnresolved_NotLost_AndHoldsAsALossDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_settled_identity_differences(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_origin_los        BIGINT[],
  p_origin_his        BIGINT[],
  p_local_los         BIGINT[],
  p_local_his         BIGINT[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_now               TIMESTAMPTZ
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID, recorded_now BOOLEAN) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH given AS (
    SELECT COALESCE(x.t, '') AS t, x.e, x.s, x.olo, x.ohi, x.llo, x.lhi
    FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids, p_origin_los, p_origin_his, p_local_los, p_local_his)
           AS x(t, e, s, olo, ohi, llo, lhi)
    WHERE x.s <> __EMPTY_UUID__::uuid
  ),
  marked AS (
  UPDATE __SCHEMA__.wh_integrity_ledger AS l
  SET last_reported_at = p_now, last_touched = p_now, is_deficit = FALSE,
      window_from = p_window_from, window_until = p_window_until,
      window_parts_from = NULL, window_parts_until = NULL, window_parts_deficit = NULL,
      window_parts_origin_lo = NULL, window_parts_origin_hi = NULL, window_parts_local_lo = NULL,
      window_parts_local_hi = NULL, window_parts_unhealable_at = NULL,
      -- 1341 (#3070): unresolved, not lost: the origin can still name the children's ids. Held exactly as a loss is.
      unhealable_at = p_now, lost_at = p_now, lost_reason = 'identity_unresolved'
  FROM given x
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = x.t AND l.event_type = x.e AND l.stream_id = x.s
    AND l.origin_lo = x.olo AND l.origin_hi = x.ohi AND l.local_lo = x.llo AND l.local_hi = x.lhi
    AND NOT COALESCE(l.is_deficit, FALSE) AND l.lost_at IS NULL
    AND l.last_reported_at < p_now
  RETURNING l.tenant_scope, l.event_type, l.stream_id
  )
  SELECT m.tenant_scope, m.event_type, m.stream_id, TRUE FROM marked m
  UNION ALL
  -- Recorded by an earlier call with the same digests: named again, so the caller leaves it out of its report again,
  -- and warns only about the rows marked now. (The statement's snapshot reads the rows marked above as before the
  -- update, with no loss, so none is named twice.)
  SELECT l.tenant_scope, l.event_type, l.stream_id, FALSE
  FROM __SCHEMA__.wh_integrity_ledger l
  JOIN given x ON l.tenant_scope = x.t AND l.event_type = x.e AND l.stream_id = x.s
  WHERE l.origin_service_id = p_origin_service_id AND l.lost_reason IN ('identity_unresolved', 'identity', 'operator-settled') AND l.lost_at IS NOT NULL
    AND l.origin_lo = x.olo AND l.origin_hi = x.ohi AND l.local_lo = x.llo AND l.local_hi = x.lhi;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_settled_identity_differences(UUID, TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT, BIGINT, TIMESTAMPTZ) IS
'1342 (#3070): an operator-settled row is named again as a recorded one is. 1341 (#3070): as 1304 (#3010, #3054), recording identity_unresolved. Marks each given equal-count, different-fold stream bucket whose ledger row an earlier audit reported with exactly the same origin and local digests (neither a deficit nor a loss yet) as a difference no repair changes: unhealable and lost (lost_reason identity_unresolved, a loss once the re-ask spends its asks), with the window, as 1278 marks a stream the origin cannot compare. Returns the rows it marked (recorded_now) and the given rows an earlier call marked with the same digests.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_window_mismatch_is_uncomparable');
-- ── wh_integrity_window_mismatch_is_uncomparable: 1341's, copied whole; 1342 reads operator-settled rows too ──
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:ASettledRow_ExplainsItsWindowAsALossDoes_AndIsReleasedIfTheOriginNamesTheIdsAfterAllAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:WindowMismatch_IsLearnedOnceTheDrillDownIsDone_AndForgottenWhenItChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:AnIdentityRow_ExplainsItsWindow_AsAnUncomparableRowDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:AStreamOfPlaceableLegacyChildren_IsRecordedAsIdentityUnresolved_NotLost_AndHoldsAsALossDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_window_mismatch_is_uncomparable(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_since             BIGINT,
  p_until             BIGINT,
  p_difference_lo     BIGINT,
  p_difference_hi     BIGINT,
  p_difference_count  BIGINT
) RETURNS BOOLEAN AS $$
DECLARE
  v_tenant TEXT := COALESCE(p_tenant_scope, '');
  v_learned __SCHEMA__.wh_integrity_uncomparable_windows%ROWTYPE;
BEGIN
  -- 1305 (#3010): a stream recorded as a settled identity difference (1304) explains a window as one the origin cannot
  -- compare does; 1341 (#3070): unresolved or lost; 1342: or settled by an operator.
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.lost_reason IN ('uncomparable', 'identity', 'identity_unresolved', 'operator-settled') AND l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL
      AND COALESCE(l.window_from, p_since) < p_until AND COALESCE(l.window_until, p_until) > p_since) THEN
    -- Nothing here the origin cannot compare: whatever was learned of the type is stale.
    DELETE FROM __SCHEMA__.wh_integrity_uncomparable_windows w
    WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type;
    RETURN FALSE;
  END IF;

  SELECT * INTO v_learned FROM __SCHEMA__.wh_integrity_uncomparable_windows w
  WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type
    AND w.window_from = p_since AND w.window_until = p_until;
  IF FOUND THEN
    IF v_learned.difference_lo = p_difference_lo AND v_learned.difference_hi = p_difference_hi
       AND v_learned.difference_count = p_difference_count THEN
      RETURN TRUE;
    END IF;
    -- The window moved: drill it again, and learn its difference afresh once that drill-down is done.
    DELETE FROM __SCHEMA__.wh_integrity_uncomparable_windows w
    WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type
      AND w.window_from = p_since AND w.window_until = p_until;
    RETURN FALSE;
  END IF;

  -- Learned only once the window's drill-down is done: no stream row of the (tenant, type) in it still open, and no walk
  -- of it stopped part way.
  IF EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
       WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
         AND l.stream_id <> __EMPTY_UUID__::uuid AND l.unhealable_at IS NULL
         AND COALESCE(l.window_from, p_since) < p_until AND COALESCE(l.window_until, p_until) > p_since)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_drill_cursors c
                WHERE c.origin_service_id = p_origin_service_id AND c.window_since = p_since)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_drill_type_cursors c
                WHERE c.origin_service_id = p_origin_service_id AND c.window_since = p_since
                  AND c.event_type = p_event_type) THEN
    RETURN FALSE;
  END IF;

  INSERT INTO __SCHEMA__.wh_integrity_uncomparable_windows
    (origin_service_id, tenant_scope, event_type, window_from, window_until, difference_lo, difference_hi, difference_count)
  VALUES (p_origin_service_id, v_tenant, p_event_type, p_since, p_until, p_difference_lo, p_difference_hi, p_difference_count)
  ON CONFLICT (origin_service_id, tenant_scope, event_type, window_from, window_until) DO UPDATE SET
    difference_lo = EXCLUDED.difference_lo, difference_hi = EXCLUDED.difference_hi,
    difference_count = EXCLUDED.difference_count, recorded_at = NOW();
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_release_identity_rows');
-- ── wh_integrity_release_identity_rows: 1341's, copied whole; 1342 releases operator-settled rows too ──
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:ASettledRow_ExplainsItsWindowAsALossDoes_AndIsReleasedIfTheOriginNamesTheIdsAfterAllAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Release_RemovesOnlyTheIdentityRowsOfTheGivenEventsStreamsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_release_identity_rows(p_origin UUID, p_event_ids UUID[])
RETURNS INTEGER AS $$
  WITH released AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING (SELECT DISTINCT es.stream_id FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(p_event_ids)) s
    WHERE l.origin_service_id = p_origin AND l.stream_id = s.stream_id AND l.lost_reason IN ('identity_unresolved', 'identity', 'operator-settled')
    RETURNING 1
  )
  SELECT count(*)::int FROM released;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_release_identity_rows(UUID, UUID[]) IS
'1342 (#3070): and operator-settled rows. 1341 (#3070): as 1305 (#3010), removes the settled identity rows (lost_reason identity_unresolved, or identity) of the streams of the given events, once the fill recorded their origin ids: the audit compares those streams again.';
