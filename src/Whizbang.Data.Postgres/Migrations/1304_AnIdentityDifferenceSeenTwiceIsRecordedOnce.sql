-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1304_AnIdentityDifferenceSeenTwiceIsRecordedOnce.sql
-- Date: 2026-12-11
-- Description: A windowed stream that holds as many events as the origin's under other identities, seen the same way by
--              two audits, is recorded once as a difference no repair changes (#3010, #3054).
--
--              An equal-count, different-fold stream bucket is never repaired (a redelivery brings what the consumer
--              already holds as many of, and the inbox drops it). When nothing else changes it either, every audit
--              drilled its window down, warned, narrowed toward it and re-recorded its ledger row: the composite children
--              a consumer placed under their legacy ids while either side ran a release that kept no origin id for them.
--              A difference the engine is still resolving (a lane return, a fill) changes the digests by the next audit,
--              so only one seen identically twice is settled.
--
--                wh_integrity_record_settled_identity_differences   for each given (tenant, type, stream) bucket, marks its
--                                ledger row, when the row's last report (an earlier audit) holds exactly the given origin
--                                and local digests and is neither a deficit nor already a loss, as 1278 marks a stream the
--                                origin cannot compare: unhealable and lost (lost_reason identity, apart from 1278's
--                                uncomparable so 1305 can release it once resolved), with the window.
--                                The window's type-level difference is then learned (1278) and not drilled again, and the
--                                seal's narrowing stops below the unhealable row; the window is never sealed over. Returns
--                                the rows it marked (recorded_now) and the given rows an earlier call marked with the same
--                                digests, so each is left out of every report and warned about once.
--
--              Cost: one primary-key read and write of each given row, only for a windowed stream-level compare that found
--              an equal-count difference; nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: an earlier release never calls it and keeps drilling such a window, as before.
--
--              Number 1304: after every migration of the round.
--
-- Reversal: reversible (the down file drops the function; rows it marked stay unhealable and lost, as 1278's)
-- Dependencies: 1278 (wh_integrity_ledger.lost_reason, wh_integrity_uncomparable_windows), 1258 (lost_at)
-- Objects: wh_integrity_record_settled_identity_differences
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_settled_identity_differences');
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:Record_MarksOnlyARowReportedBeforeWithTheSameDigests_AsALossNoRepairChangesAsync</tests>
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
      unhealable_at = p_now, lost_at = p_now, lost_reason = 'identity'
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
  WHERE l.origin_service_id = p_origin_service_id AND l.lost_reason = 'identity' AND l.lost_at IS NOT NULL
    AND l.origin_lo = x.olo AND l.origin_hi = x.ohi AND l.local_lo = x.llo AND l.local_hi = x.lhi;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_settled_identity_differences(UUID, TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT, BIGINT, TIMESTAMPTZ) IS
'1304 (#3010, #3054): marks each given equal-count, different-fold stream bucket whose ledger row an earlier audit reported with exactly the same origin and local digests (neither a deficit nor a loss yet) as a difference no repair changes: unhealable and lost (lost_reason identity), with the window, as 1278 marks a stream the origin cannot compare. Returns the rows it marked (recorded_now) and the given rows an earlier call marked with the same digests.';
