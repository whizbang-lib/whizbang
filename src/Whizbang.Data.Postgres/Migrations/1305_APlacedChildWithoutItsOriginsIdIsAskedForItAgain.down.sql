-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1305_APlacedChildWithoutItsOriginsIdIsAskedForItAgain.sql (#3010): drops the re-ask, its two tables,
-- the held set, the release and the origin record, restores 1278's window function, and turns identity rows into 1278's
-- uncomparable rows,
-- which that function reads.
-- Objects: wh_placed_child_reasks, wh_origin_answers_ids, wh_integrity_window_mismatch_is_uncomparable,
--          wh_placed_child_reask_ask, wh_placed_child_held_set, wh_integrity_release_identity_rows,
--          wh_record_origin_answers_ids
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_reask_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_held_set');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_release_identity_rows');
SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
DROP TABLE IF EXISTS __SCHEMA__.wh_placed_child_reasks;
DROP TABLE IF EXISTS __SCHEMA__.wh_origin_answers_ids;
UPDATE __SCHEMA__.wh_integrity_ledger SET lost_reason = 'uncomparable' WHERE lost_reason = 'identity';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_window_mismatch_is_uncomparable');
-- ── wh_integrity_window_mismatch_is_uncomparable: back to its last word in 1278 (copied whole) ──
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:WindowMismatch_IsLearnedOnceTheDrillDownIsDone_AndForgottenWhenItChangesAsync</tests>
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
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.lost_reason = 'uncomparable' AND l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL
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

