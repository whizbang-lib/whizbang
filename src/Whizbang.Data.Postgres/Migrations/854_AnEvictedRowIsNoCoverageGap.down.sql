-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 854_AnEvictedRowIsNoCoverageGap.sql (#2726): _wh_evict_perspective_row_companions goes back to its
-- definition in 620, the journal recorder goes, and the eviction records go with their table, so an evicted row is
-- reported as a coverage gap again, as before 854.

SELECT __SCHEMA__.drop_all_overloads('_wh_record_journaled_evictions');

-- ── _wh_evict_perspective_row_companions: back to its definition in 620 ──
-- The companion cleanup every eviction path calls with the ids it actually deleted. For each
-- perspective of the table's model: the cursor of each evicted stream goes (the next event must not
-- continue a row that no longer exists), and every snapshot but the latest goes (the latest is the floor
-- the rebuild restores from). "Latest" is the one a rewind would restore: highest stream version, with a
-- versionless snapshot (written before 209) last, because a rewind cannot place it in the stream. Other
-- perspectives' cursors and snapshots on the same streams are never touched. Returns rows removed.
-- <docs>fundamentals/perspectives/row-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Cascade_RemovesTheEvictedRowsCursors_KeepsItsLatestSnapshot_LeavesTheRestAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Eviction_KeepsTheLatestFloor_AndTheTipAboveIt_NotTheTipAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Eviction_KeepsTheSnapshotARewindCanPlace_NotANewerVersionlessOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Eviction_ModelWithNoKnownPerspectives_RemovesOnlyTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Cascade_NoRowsDeleted_TouchesNoCompanionsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEvictionCompanionCleanupTests.cs:Cascade_OnADapperMigratedDatabase_RemovesCursor_KeepsLatestSnapshotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(
  p_table_name TEXT,
  p_row_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_names     TEXT[];
  v_cursors   INTEGER := 0;
  v_snapshots INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_row_ids), 0) = 0 THEN
    RETURN 0;
  END IF;

  SELECT array_agg(DISTINCT n.perspective_name)
    INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
   WHERE r.table_name = p_table_name;

  IF v_names IS NULL THEN
    RETURN 0;
  END IF;

  DELETE FROM __SCHEMA__.wh_perspective_cursors c
   WHERE c.stream_id = ANY(p_row_ids)
     AND c.perspective_name = ANY(v_names);
  GET DIAGNOSTICS v_cursors = ROW_COUNT;

  DELETE FROM __SCHEMA__.wh_perspective_snapshots s
   USING (
     SELECT sn.stream_id, sn.perspective_name, sn.snapshot_event_id,
            ROW_NUMBER() OVER (
              -- 620 (#2463): the latest floor and the latest tip are kept apart, so a tip never costs the row its floor.
              PARTITION BY sn.stream_id, sn.perspective_name, sn.is_tip
              ORDER BY sn.snapshot_version DESC NULLS LAST, sn.sequence_number DESC) AS rn
       FROM __SCHEMA__.wh_perspective_snapshots sn
      WHERE sn.stream_id = ANY(p_row_ids)
        AND sn.perspective_name = ANY(v_names)) ranked
   WHERE ranked.rn > 1
     AND s.stream_id = ranked.stream_id
     AND s.perspective_name = ranked.perspective_name
     AND s.snapshot_event_id = ranked.snapshot_event_id;
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  RETURN v_cursors + v_snapshots;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(TEXT, UUID[]) IS
  'Issue #1483: for rows just evicted from a perspective table, removes each folding perspective''s '
  'cursor and all but its latest snapshot for those streams. Called by every eviction path. 620 (#2463): the latest '
  'floor and the latest tip snapshot are each kept.';

DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_evictions;
