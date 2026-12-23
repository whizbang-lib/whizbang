-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1590_AComparisonReadsOnlyTheExclusionMarksInItsWindow.sql
-- Date: 2026-12-23
-- Description: The comparison's exclusion adjustment reads the held marks inside its window by an index range, not every
--              held mark of the origin (#3289).
--
--              wh_integrity_exclusion_adjustment (663, 1241) selected the origin's marks in states 0 (pending) and 1
--              (held at the origin) by origin and type, and decided in a FILTER whether each held mark's origin commit
--              sequence fell inside the compared window [p_since, p_until). The window was not in the WHERE, so every
--              comparison of a window, every checkpoint and every seal pin's fingerprint at one position read all of the
--              origin's held marks, wherever they sat. The comparison names its types; the checkpoint and the fingerprint
--              name none, so 663's index (origin, state, type, position) cannot range over the window for them.
--
--                idx_integrity_exclusions_held_position (new): the held marks by (origin, origin commit sequence), so a
--                               window is one index range whether or not types are named.
--                wh_integrity_exclusion_adjustment: 1241's, copied whole, with the marks read in branches whose guards
--                               are on the parameters alone: the held marks of the whole history (no window), from the
--                               window's start (no end), or inside [p_since, p_until), each an index range; and the
--                               pending marks at any position, as before (they leave every window undecided). Under a
--                               custom plan the guards fold away; under a prepared statement's generic plan (auto-prepare
--                               is on by default) they are one-time filters, so only the branch that applies runs and the
--                               window's bounds stay index conditions. The rows answered are 1241's: a held mark outside
--                               the window only ever made a group the HAVING then dropped, so the HAVING goes with it.
--
--              Cost: one more index on wh_integrity_exclusions, which an operator's mark, an unmark and a settle write; a
--              comparison of a window reads the held marks inside it and the origin's pending marks. Not on the store,
--              receive, claim or drain path.
--
--              Number 1590: 1590 to 1594 are #3289's.
--
-- Reversal: reversible (the down file drops the index and restores 1241's definition)
-- Dependencies: 663 (wh_integrity_exclusions), 1241 (wh_integrity_exclusion_adjustment, copied with the delta)
-- Objects: idx_integrity_exclusions_held_position, wh_integrity_exclusion_adjustment
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- The held marks by origin and position: a window of the origin's commit sequences is one index range.
CREATE INDEX IF NOT EXISTS idx_integrity_exclusions_held_position
  ON __SCHEMA__.wh_integrity_exclusions (origin_service_id, origin_commit_sequence) WHERE origin_state = 1;

COMMENT ON INDEX __SCHEMA__.idx_integrity_exclusions_held_position IS
'1590 (#3289): the held marks (state 1) by origin and origin commit sequence, so the comparison''s adjustment reads the marks inside its window by one index range, whether or not it names types.';

-- ── wh_integrity_exclusion_adjustment: last word 1241, copied whole; 1590 reads the held marks by the window ──
-- What an origin's answer holds that this side excluded, per bucket: the XOR of the marks' lanes and their count, for
-- the marks the origin holds (state 1) inside the window [p_since, p_until) of its commit sequences (no window: all of
-- them), and how many marks of the bucket are still pending (any position, so they leave every window undecided). By
-- stream, or per (tenant, type) with the empty stream. A mark on a composite child placed by correspondence (1192) is
-- removed under the id the origin holds its copy under (1241). 1590 (#3289): the held marks are read by the window, each
-- branch guarded by the parameters alone, so only the one that applies runs; the pending marks are read at any position.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_adjustment');
-- <docs>resilience/integrity-exclusions#cross-service-agreement</docs>
-- <docs>resilience/stream-integrity#a-placed-child-excluded-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.Window.cs:Adjustment_AnswersTheSameRows_ForHeldMarksInsideBeforeAndAfterTheWindow_AndPendingOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.Window.cs:Adjustment_ReadsOnlyTheHeldMarksInsideTheWindow_AndThePendingOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Adjustment_IsTheXorAndCountOfTheHeldMarksInTheWindow_AndCountsPendingOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildExcludedAfterPlacement_LeavesTheOriginsAnswerUnderTheOriginsId_AndIsCorrectedNoMoreAsync</tests>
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
         COALESCE(bit_xor(g.l0) FILTER (WHERE g.held), 0), COALESCE(bit_xor(g.l1) FILTER (WHERE g.held), 0),
         COALESCE(bit_xor(g.l2) FILTER (WHERE g.held), 0), COALESCE(bit_xor(g.l3) FILTER (WHERE g.held), 0),
         (count(*) FILTER (WHERE g.held))::int, (count(*) FILTER (WHERE NOT g.held))::int
  FROM (
    SELECT m.tenant_scope, m.event_type,
           CASE WHEN p_by_stream THEN m.stream_id ELSE __EMPTY_UUID__::uuid END AS stream_id,
           m.origin_state = 1 AS held,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, m.event_id), 0) AS l0,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, m.event_id), 1) AS l1,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, m.event_id), 2) AS l2,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, m.event_id), 3) AS l3
    FROM (
      -- No window: every held mark of the origin.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 1
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- A window with no end: the held marks from its start.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NOT NULL AND p_until IS NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 1
        AND x.origin_commit_sequence >= p_since
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- A window: the held marks inside [p_since, p_until).
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NOT NULL AND p_until IS NOT NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 1
        AND x.origin_commit_sequence >= p_since AND x.origin_commit_sequence < p_until
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- The pending marks, at any position: they leave every window undecided.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE x.origin_service_id = p_origin AND x.origin_state = 0
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
    ) m
    -- 1241 (#3035): the origin's id of a placed child, recorded at the position the mark holds; a probe by primary key.
    LEFT JOIN __SCHEMA__.wh_placed_child_origin_ids p
      ON p.event_id = m.event_id AND p.origin_service_id = m.origin_service_id
     AND p.origin_commit_sequence = m.origin_commit_sequence
  ) g
  GROUP BY g.tenant_scope, g.event_type, g.stream_id
  ORDER BY g.tenant_scope, g.event_type, g.stream_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_adjustment(UUID, TEXT[], UUID[], BIGINT, BIGINT, BOOLEAN) IS
'1590 (#3289): the held marks are read by an index range over the window, the pending ones at any position. 1241 (#3035): a placed child''s mark is removed under the origin''s id. 663 (#2588): per bucket (by stream, or per tenant and type), what the origin''s answer counts that this side excluded: the XOR of the held marks'' four digest lanes and their count inside the window [p_since, p_until) of origin commit sequences (all of them without one), and the pending marks, which leave the bucket undecided.';
