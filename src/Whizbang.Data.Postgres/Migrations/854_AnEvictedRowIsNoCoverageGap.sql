-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 854_AnEvictedRowIsNoCoverageGap.sql
-- Date: 2026-12-01
-- Description: A row that retention evicted is not a coverage gap (#2726).
--
--              Every eviction path (the TTL and cap sweeps, the stamped-expiry reap, the stream-group cascade) calls
--              _wh_evict_perspective_row_companions, which removes each folding perspective's cursor for the evicted
--              stream (#1483). Nothing durable said the row had been evicted, so the local coverage audit read "events,
--              no cursor" as a perspective that never folded the stream, reported every evicted row on every audit,
--              and auto-repair would have rebuilt it, undoing retention.
--
--              1. The record (wh_perspective_evictions): one row per evicted (stream, perspective), holding the commit
--                 sequence the evicted row had folded through (the commit sequence of its cursor's last event). The
--                 companion cleanup writes it from the cursors it removes, in the same statement, and a later eviction
--                 of the same pair moves it to the new position. The coverage-gap query treats the pair as covered while
--                 no event it would fold lies past that position; a later event makes it owed again, and the runner
--                 rebuilds the row from it as before (#1483). A cursor with no stored last event writes no record: the
--                 pair stays a gap, as before this file.
--              2. The journal. wh_row_eviction_journal is drained only by the stream-group cascade, and a service with no
--                 group never drained it. The drain now records each drained eviction it can still place
--                 (_wh_record_journaled_evictions: covered through the events stored before it was evicted, for each
--                 perspective of the table that has no cursor on the stream), and maintenance drains the journal in
--                 bounded batches when no group is registered. The backlog an existing service holds is left to that
--                 maintenance drain, so this file does no work proportional to it.
--
--              The record is not removed when the cursor is written again: a pair with a cursor is never a gap, and a
--              later eviction overwrites the position, so the claim and completion paths are unchanged.
--
--              Number 854: 853 is the highest on develop (840 and 850 to 853 landed after this was written as 802).
--
-- Reversal: lossy (the records go; an evicted row is reported as a coverage gap again, as before this file)
-- Dependencies: 112 (wh_row_eviction_journal), 211 and 620 (_wh_evict_perspective_row_companions)
-- Objects: wh_perspective_evictions, _wh_evict_perspective_row_companions, _wh_record_journaled_evictions

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_evictions (
  stream_id        UUID        NOT NULL,
  perspective_name TEXT        NOT NULL,
  folded_through   BIGINT      NOT NULL,
  evicted_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  PRIMARY KEY (stream_id, perspective_name)
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_evictions IS
  'Issue #2726: one row per (stream, perspective) whose row retention evicted, with the commit sequence the row had '
  'folded through. The coverage-gap query treats the pair as covered while no event it folds lies past that position.';

-- ===========================================================================================
-- _wh_evict_perspective_row_companions: 620's body copied whole, recording each eviction it cleans up after
-- ===========================================================================================
-- The companion cleanup every eviction path calls with the ids it actually deleted. For each
-- perspective of the table's model: the cursor of each evicted stream goes (the next event must not
-- continue a row that no longer exists), and every snapshot but the latest goes (the latest is the floor
-- the rebuild restores from). "Latest" is the one a rewind would restore: highest stream version, with a
-- versionless snapshot (written before 209) last, because a rewind cannot place it in the stream. Other
-- perspectives' cursors and snapshots on the same streams are never touched. 854 (#2726): each removed cursor
-- leaves a record of the commit sequence its row had folded through, so the coverage audit does not read the
-- eviction as a gap. Returns rows removed.
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Cascade_RemovesTheEvictedRowsCursors_KeepsItsLatestSnapshot_LeavesTheRestAsync</tests>
-- <docs>fundamentals/events/ephemeral-events#the-tip-snapshot</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Eviction_KeepsTheLatestFloor_AndTheTipAboveIt_NotTheTipAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Eviction_KeepsTheSnapshotARewindCanPlace_NotANewerVersionlessOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Eviction_ModelWithNoKnownPerspectives_RemovesOnlyTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictionCompanionCleanupSqlTests.cs:Cascade_NoRowsDeleted_TouchesNoCompanionsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEvictionCompanionCleanupTests.cs:Cascade_OnADapperMigratedDatabase_RemovesCursor_KeepsLatestSnapshotAsync</tests>
-- <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs:ATtlEvictedRow_IsNoCoverageGap_UntilAnEventPastTheEvictionArrivesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs:ARowEvictedAgain_IsCoveredThroughThePositionOfItsLatestEvictionAsync</tests>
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

  -- 854 (#2726): the removed cursors' positions become the eviction record, in the same statement.
  WITH removed AS (
    DELETE FROM __SCHEMA__.wh_perspective_cursors c
     WHERE c.stream_id = ANY(p_row_ids)
       AND c.perspective_name = ANY(v_names)
    RETURNING c.stream_id, c.perspective_name, c.last_event_id
  ), recorded AS (
    INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
    SELECT r.stream_id, r.perspective_name, es.commit_sequence, NOW()
      FROM removed r
      JOIN __SCHEMA__.wh_event_store es ON es.event_id = r.last_event_id
     WHERE es.commit_sequence IS NOT NULL
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET folded_through = EXCLUDED.folded_through, evicted_at = EXCLUDED.evicted_at
  )
  SELECT count(*) INTO v_cursors FROM removed;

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
  'floor and the latest tip snapshot are each kept. 854 (#2726): each removed cursor leaves an eviction record.';

-- ===========================================================================================
-- _wh_record_journaled_evictions: the eviction record for journal rows a drain takes
-- ===========================================================================================
-- For each drained journal row (table, row id, when it was evicted): a record for every perspective of the table that
-- has no cursor on the stream, covered through the highest commit sequence of the events stored on the stream before
-- the eviction. An eviction the companion cleanup already recorded keeps its exact position. A stream with no stamped
-- event before the eviction gets no record. Returns the records written.
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs:AnEvictionOnlyTheJournalRemembers_IsRecordedWhenTheJournalIsDrainedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_journaled_evictions(
  p_table_names TEXT[],
  p_row_ids UUID[],
  p_evicted_at TIMESTAMPTZ[])
RETURNS INTEGER AS $$
DECLARE
  v_recorded INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_row_ids), 0) = 0 THEN
    RETURN 0;
  END IF;

  INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
  SELECT DISTINCT ON (j.row_id, n.perspective_name) j.row_id, n.perspective_name, f.folded_through, j.evicted_at
    FROM unnest(p_table_names, p_row_ids, p_evicted_at) AS j(table_name, row_id, evicted_at)
    JOIN __SCHEMA__.wh_perspective_registry r ON r.table_name = j.table_name
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    CROSS JOIN LATERAL (
      SELECT MAX(es.commit_sequence) AS folded_through
        FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = j.row_id
         AND es.commit_sequence IS NOT NULL
         AND es.created_at <= j.evicted_at) f
   WHERE f.folded_through IS NOT NULL
     AND NOT EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = j.row_id AND c.perspective_name = n.perspective_name)
   ORDER BY j.row_id, n.perspective_name, j.evicted_at DESC
  ON CONFLICT (stream_id, perspective_name) DO NOTHING;
  GET DIAGNOSTICS v_recorded = ROW_COUNT;

  RETURN v_recorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_record_journaled_evictions(TEXT[], UUID[], TIMESTAMPTZ[]) IS
  'Issue #2726: records the evictions a journal drain takes, for each perspective of the table with no cursor on the '
  'stream, covered through the events stored before the eviction.';
