-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1241_AChildExcludedAfterPlacementLeavesTheOriginsAnswerUnderTheOriginsId.sql
-- Date: 2026-12-10
-- Description: A composite child placed by correspondence (1192, #2991) and later excluded from integrity is removed from
--              its origin's answer under the id the origin holds its copy under (#3035).
--
--              An exclusion (663, #2588) takes the event out of this side's folds, and the comparison removes the same event
--              from the origin's answer by its digest lanes (wh_integrity_exclusion_adjustment). The lanes were the mark's
--              own id. For a placed child that is its legacy id, while the origin counts its copy under its own: the
--              adjusted answer kept the origin's copy and lost a legacy id it never held, so every window holding the child
--              differed from the origin's and was reported, and the seal stopped there for good.
--
--                wh_integrity_exclusion_adjustment: a mark joins the placed child record (1192) by its event, origin and
--                               position, and its lanes are the recorded origin's id; a mark with no record, or held at
--                               another position, keeps its own id. Everything else is 663's.
--
--              Cost: one primary-key probe of the record per mark the comparison reads; the comparison reads marks only for
--              an origin that has any. Not on the store, receive, claim or drain path.
--
--              Number 1241: 1240 to 1244 are #3035's.
--
-- Reversal: reversible (the down file restores 663's definition)
-- Dependencies: 663 (wh_integrity_exclusion_adjustment, copied with the delta), 1192 (wh_placed_child_origin_ids)
-- Objects: wh_integrity_exclusion_adjustment
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── wh_integrity_exclusion_adjustment: last word 663, copied whole; 1241 removes a placed child under the origin's id ──
-- What an origin's answer holds that this side excluded, per bucket: the XOR of the marks' lanes and their count, for
-- the marks the origin holds (state 1) inside the window [p_since, p_until) of its commit sequences (no window: all of
-- them), and how many marks of the bucket are still pending (any position, so they leave every window undecided). By
-- stream, or per (tenant, type) with the empty stream. An origin without marks answers no rows from one index probe.
-- 1241 (#3035): a mark on a composite child placed by correspondence (1192) is removed under the id the origin holds its
-- copy under, which the record names for the position the mark holds; any other mark under its own id, as before.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_adjustment');
-- <docs>resilience/integrity-exclusions#cross-service-agreement</docs>
-- <docs>resilience/stream-integrity#a-placed-child-excluded-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildExcludedAfterPlacement_LeavesTheOriginsAnswerUnderTheOriginsId_AndIsCorrectedNoMoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Adjustment_IsTheXorAndCountOfTheHeldMarksInTheWindow_AndCountsPendingOnesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_adjustment(
  p_origin UUID,
  p_event_types TEXT[],
  p_stream_ids UUID[],
  p_since BIGINT,
  p_until BIGINT,
  p_by_stream BOOLEAN
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, id_lo BIGINT,
                id_hi BIGINT, event_count INTEGER, pending_count INTEGER) AS $$
  SELECT g.tenant_scope, g.event_type, g.stream_id,
         COALESCE(bit_xor(g.l0) FILTER (WHERE g.counted), 0), COALESCE(bit_xor(g.l1) FILTER (WHERE g.counted), 0),
         COALESCE(bit_xor(g.l2) FILTER (WHERE g.counted), 0), COALESCE(bit_xor(g.l3) FILTER (WHERE g.counted), 0),
         (count(*) FILTER (WHERE g.counted))::int, (count(*) FILTER (WHERE g.origin_state = 0))::int
  FROM (
    SELECT x.tenant_scope, x.event_type,
           CASE WHEN p_by_stream THEN x.stream_id ELSE __EMPTY_UUID__::uuid END AS stream_id,
           x.origin_state,
           x.origin_state = 1 AND (p_since IS NULL OR (x.origin_commit_sequence >= p_since
                                                     AND (p_until IS NULL OR x.origin_commit_sequence < p_until))) AS counted,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 0) AS l0,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 1) AS l1,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 2) AS l2,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 3) AS l3
    FROM __SCHEMA__.wh_integrity_exclusions x
    -- 1241 (#3035): the origin's id of a placed child, recorded at the position the mark holds; a probe by primary key.
    LEFT JOIN __SCHEMA__.wh_placed_child_origin_ids p
      ON p.event_id = x.event_id AND p.origin_service_id = x.origin_service_id
     AND p.origin_commit_sequence = x.origin_commit_sequence
    WHERE x.origin_service_id = p_origin
      AND x.origin_state IN (0, 1)
      AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
      AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
  ) g
  GROUP BY g.tenant_scope, g.event_type, g.stream_id
  HAVING count(*) FILTER (WHERE g.counted) > 0 OR count(*) FILTER (WHERE g.origin_state = 0) > 0
  ORDER BY g.tenant_scope, g.event_type, g.stream_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_adjustment(UUID, TEXT[], UUID[], BIGINT, BIGINT, BOOLEAN) IS
'1241 (#3035): a placed child''s mark is removed under the origin''s id. 663 (#2588): per bucket (by stream, or per tenant and type), what the origin''s answer counts that this side excluded: the XOR of the held marks'' four digest lanes and their count inside the window [p_since, p_until) of origin commit sequences (all of them without one), and the pending marks, which leave the bucket undecided.';
