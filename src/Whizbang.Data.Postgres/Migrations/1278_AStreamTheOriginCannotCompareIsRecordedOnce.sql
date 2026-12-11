-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1278_AStreamTheOriginCannotCompareIsRecordedOnce.sql
-- Date: 2026-12-11
-- Description: A stream whose archived history its origin cannot place is named by the origin's stream-level answer as
--              one that cannot be compared, and the consumer records it once and stops drilling into it (#3054).
--
--              A prefix truncate with archive before 1277 kept nothing of an archived event's place, and nothing else
--              holds it (1277's header). The origin's stream-level windows leave such a row out, while its sealed epochs
--              keep the event it removed, so a consumer that holds a copy reads the stream as a divergence every audit:
--              it warns, drills the window down again every cycle, and nothing repair can do changes it.
--
--                wh_integrity_unplaceable_archived_streams   the origin's side: of the given streams, those whose archive
--                                holds a row with neither an origin nor a commit sequence. The stream-level answer names
--                                them (IntegrityManifest.UncomparableStreamIds, optional on the wire).
--                wh_integrity_record_uncomparable_streams    the consumer's side: records each such stream of the answer
--                                once in its repair ledger, as a row no repair changes (unhealable_at and lost_at, the
--                                #3052 mark, with lost_reason 'uncomparable'), never a deficit, with no window parts, so
--                                the drain never asks for it, the re-check never re-checks or re-arms it (1258), and the
--                                recorded-loss rule (1258) never counts it. Returns the rows this call marked, so each
--                                is reported once.
--                wh_integrity_ledger.lost_reason   (new) why a row is a final loss: NULL for a stream the origin purged
--                                (#3052), 'uncomparable' for a stream the origin cannot compare (#3054).
--                wh_integrity_uncomparable_windows   (new) per (origin, tenant, type, window), the type-level difference
--                                the recorded uncomparable streams of that window explain, learned once the window's
--                                drill-down is done: no stream row of the (tenant, type) in it is still open and no
--                                drill-down cursor of it is kept.
--                wh_integrity_window_mismatch_is_uncomparable   the consumer's side: whether a window's type-level
--                                difference is the one its uncomparable streams were learned to explain. The audit then
--                                does not drill the window down again; the window stays unsealed. Any other difference
--                                forgets what was learned, so the window is drilled again and anything new is named.
--
--              Cost: nothing on the emit, claim, inbox or apply path. The origin's read runs once per stream-level answer,
--              by stream (idx_event_archive_stream, 085). The record runs only for an answer that names such a stream. The
--              window read runs once per mismatched (tenant, type) of a windowed type-level comparison that a recorded loss
--              did not explain, through the ledger's primary key prefix.
--
--              Rolling deploys: an origin on an earlier release names no such stream, and a consumer on an earlier release
--              ignores the field: both keep today's behavior, no worse.
--
--              Number 1278: 1277 to 1279 are reserved for #3054.
--
-- Reversal: reversible (the down file drops the four functions, the table and the column; rows recorded stay unhealable
--           and lost, and are judged as #3052's purged rows)
-- Dependencies: 085 (wh_event_archive, idx_event_archive_stream), 090 (wh_integrity_ledger), 097 (window_from,
--               window_until), 249 (unhealable_at), 978 (the window parts), 382 (wh_integrity_drill_cursors), 1174
--               (wh_integrity_drill_type_cursors), 1258 (lost_at)
-- Objects: wh_integrity_ledger.lost_reason, wh_integrity_uncomparable_windows, wh_integrity_unplaceable_archived_streams,
--          wh_integrity_record_uncomparable_streams, wh_integrity_window_mismatch_is_uncomparable
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger ADD COLUMN IF NOT EXISTS lost_reason TEXT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.lost_reason IS
  '1278 (#3054): why a row with lost_at is a final loss: NULL when the origin answered that it purged the stream (#3052), uncomparable when the origin''s stream-level answer named the stream as one it cannot compare.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_uncomparable_windows (
  origin_service_id UUID        NOT NULL,
  tenant_scope      TEXT        NOT NULL DEFAULT '',
  event_type        TEXT        NOT NULL,
  window_from       BIGINT      NOT NULL,
  window_until      BIGINT      NOT NULL,
  difference_lo     BIGINT      NOT NULL,
  difference_hi     BIGINT      NOT NULL,
  difference_count  BIGINT      NOT NULL,
  recorded_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  PRIMARY KEY (origin_service_id, tenant_scope, event_type, window_from, window_until)
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_uncomparable_windows IS
  '1278 (#3054): per (origin, tenant, type, window), the type-level difference the streams the origin cannot compare explain, learned once the window''s drill-down was done. Bounded by the uncomparable ledger rows: a row goes when its window''s difference changes or no uncomparable row of its (origin, tenant, type) is left.';

-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:UnplaceableArchivedStreams_NamesOnlyTheStreamsWhoseArchiveHoldsARowWithNeitherOriginNorPositionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_unplaceable_archived_streams(p_stream_ids UUID[])
RETURNS TABLE(stream_id UUID)
LANGUAGE sql STABLE
AS $$
  SELECT DISTINCT s.id
  FROM unnest(p_stream_ids) AS s(id)
  WHERE EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a
                WHERE a.stream_id = s.id AND a.origin_service_id IS NULL AND a.commit_sequence IS NULL)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_unplaceable_archived_streams(UUID[]) IS
'1278 (#3054): of the given streams, those whose archive holds a row with neither an origin nor a commit sequence (a prefix truncate''s archive before 1277): this service cannot place that history in a window, so no stream-level comparison of the stream can be right.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_uncomparable_streams');
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:RecordUncomparableStreams_RecordsEachStreamOnce_AsAFinalLossNoRepairAsksForAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_uncomparable_streams(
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
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  INSERT INTO __SCHEMA__.wh_integrity_ledger AS l
    (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
     last_reported_at, last_touched, first_seen_at, is_deficit, window_from, window_until, unhealable_at, lost_at, lost_reason)
  SELECT p_origin_service_id, COALESCE(x.t, ''), x.e, x.s, x.olo, x.ohi, x.llo, x.lhi,
         p_now, p_now, p_now, FALSE, p_window_from, p_window_until, p_now, p_now, 'uncomparable'
  FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids, p_origin_los, p_origin_his, p_local_los, p_local_his)
         AS x(t, e, s, olo, ohi, llo, lhi)
  WHERE x.s <> __EMPTY_UUID__::uuid
  ON CONFLICT (origin_service_id, tenant_scope, event_type, stream_id) DO UPDATE SET
    origin_lo = EXCLUDED.origin_lo, origin_hi = EXCLUDED.origin_hi,
    local_lo = EXCLUDED.local_lo, local_hi = EXCLUDED.local_hi,
    last_reported_at = EXCLUDED.last_reported_at, last_touched = EXCLUDED.last_touched,
    is_deficit = FALSE, window_from = EXCLUDED.window_from, window_until = EXCLUDED.window_until,
    window_parts_from = NULL, window_parts_until = NULL, window_parts_deficit = NULL,
    window_parts_origin_lo = NULL, window_parts_origin_hi = NULL, window_parts_local_lo = NULL,
    window_parts_local_hi = NULL, window_parts_unhealable_at = NULL,
    unhealable_at = EXCLUDED.unhealable_at, lost_at = EXCLUDED.lost_at, lost_reason = EXCLUDED.lost_reason
  WHERE l.lost_reason IS DISTINCT FROM 'uncomparable' OR l.lost_at IS NULL OR l.unhealable_at IS NULL
  RETURNING l.tenant_scope, l.event_type, l.stream_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_uncomparable_streams(UUID, TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT, BIGINT, TIMESTAMPTZ) IS
'1278 (#3054): records the given streams under the origin as ones its stream-level answer cannot compare: a ledger row each, never a deficit, with no window parts, marked unhealable and lost (lost_reason uncomparable), so no repair asks for it and the re-check leaves it alone. Returns the rows this call recorded or marked (a row already recorded so is not returned), so each is reported once.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_window_mismatch_is_uncomparable');
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:WindowMismatch_IsLearnedOnceTheDrillDownIsDone_AndForgottenWhenItChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceUncomparableStreamTests.cs:AStreamTheOriginCannotPlaceItsArchivedHistoryOf_IsRecordedOnce_AndNotDrilledIntoEveryCycleAsync</tests>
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

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_window_mismatch_is_uncomparable(UUID, TEXT, TEXT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT) IS
'1278 (#3054): whether a window''s type-level difference is the one the streams the origin cannot compare were learned to explain. With such a stream recorded in the window and none learned yet, it learns the difference once the window''s drill-down is done (no stream row of the type open in it, no drill-down cursor of it kept) and answers true; a learned difference that no longer matches is forgotten and answers false, so the window is drilled again. A window whose mismatch it explains is not drilled down again and stays unsealed.';
