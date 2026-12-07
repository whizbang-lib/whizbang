-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 993_ThePositionReadBackProbeReadsOnlyTheObjectsOwingPositions.sql
-- Date: 2026-12-06
-- Description: An index of the archived objects whose events' positions are not read back yet (#2893): the origin's
--              position answer asks whether any is left (#2863) on every answer that names an event it finds nowhere.
--
--              908 replaced 800's walk index with idx_archive_manifest_unindexed, which also holds the objects that owe
--              only their carried events. Asked about positions alone, that index (or the manifest's location index)
--              can make the probe pass every object owing carried events, or every object of the location, before it
--              finds one owing positions. This index holds only the objects owing positions, so the probe reads one
--              entry per configured location while any is left, and none once the read-back has caught up.
--
--              Cost: one entry per object still owing its positions, removed as the read-back marks each; empty once
--              it has caught up. Built inline: the table holds one row per archived chunk, not per event.
--
-- Reversal: reversible (the down file drops the index)
-- Dependencies: 800 (wh_archive_manifest.positions_indexed), 908 (idx_archive_manifest_unindexed)
-- Objects: idx_archive_manifest_positions_owed

-- <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveReplicaTests.ReadBackCost.cs:PositionReadBack_ItsWalkAndProbe_ReadTheObjectsStillToRead_NotTheWholeArchiveAsync</tests>
CREATE INDEX IF NOT EXISTS idx_archive_manifest_positions_owed
  ON __SCHEMA__.wh_archive_manifest (location_id) WHERE NOT positions_indexed;

COMMENT ON INDEX __SCHEMA__.idx_archive_manifest_positions_owed IS
'993 (#2893): the archived objects whose events'' positions are not read back yet, by location: the origin''s position answer probes it (#2863). Empty once the read-back has caught up.';
