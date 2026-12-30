-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1770_AVersionCapTakesTheSnapshotsItNeeds.sql
-- Date: 2026-12-27
-- Description: What a version-cap cut needs to know about the snapshots of the stream it cuts (#3357).
--
--              An archiving cut refuses a prefix that holds the newest snapshot of any perspective (snapshot_in_range, 271),
--              and a purging one removes it. A stream nobody writes to never gets a newer snapshot, so its cut was refused on
--              every cycle for good. The disposition step now takes the snapshot first, and asks two things here:
--
--                wh_prefix_cut_snapshots       new, read only. The perspectives on the stream with no snapshot above the cut,
--                                              whether the prefix holds their newest one, and the event a snapshot of the
--                                              row as it is now belongs to: the stream's newest event, for a perspective that
--                                              owes nothing of the stream; NULL for one that is behind.
--                wh_keep_prefix_cut_snapshot   new. Asked once the snapshot is written: a stream appended to since may have
--                                              had the new event folded into the row before the row was read, so the snapshot
--                                              cannot say what it holds. It is removed, and the cut waits.
--
--              Cost: one read of each capped stream's cursors, snapshots and owed work per cycle, by index; nothing on a write
--              path.
--
-- Reversal: reversible (the down file drops both functions; a release before this one calls neither)
-- Dependencies: 209 (snapshot_version), 271 (the refusal), 297 (the version cap)
-- Objects: wh_prefix_cut_snapshots, wh_keep_prefix_cut_snapshot
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_prefix_cut_snapshots');

-- A perspective is behind when it has unprocessed work on the stream, or when the stream holds an event of a type it reads
-- after its cursor in both of the stream's orders (an event that arrived late sits after the cursor in one of them only).
-- A perspective whose cursor names no event has no row to snapshot. The newest event of the stream, rather than the
-- cursor's, names the snapshot, because the snapshot's version says which events it holds: every one up to it (#2379).
-- <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs:ASnapshotAboveTheCut_IsEnough_AndOneAtOrBelowIt_IsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs:APerspectiveWithOwedWork_OrAnUnreadEventOfItsTypes_IsBehindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs:AnEventAfterTheCursorInOneOrderOnly_IsNotBehindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/VersionCapSnapshotIntegrationTests.cs:APerspectiveThatReadsNoneOfTheTail_IsCurrentThere_AndDoesNotHoldTheCutAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_prefix_cut_snapshots(p_stream_id UUID, p_through_version BIGINT)
RETURNS TABLE(cut_perspective_name TEXT, snapshot_at_event_id UUID, holds_the_cut BOOLEAN) AS $$
BEGIN
  RETURN QUERY
  SELECT c.perspective_name::TEXT,
         CASE WHEN EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
                WHERE pe.stream_id = p_stream_id AND pe.perspective_name = c.perspective_name AND pe.processed_at IS NULL)
              OR EXISTS (
                SELECT 1
                FROM __SCHEMA__.wh_event_store later
                JOIN __SCHEMA__.wh_message_associations ma
                  ON ma.normalized_message_type = later.event_type AND ma.association_type = __CATEGORY_PERSPECTIVE__
                 AND ma.target_name = c.perspective_name
                WHERE later.stream_id = p_stream_id
                  AND later.event_id > c.last_event_id
                  AND later.version > COALESCE(at_cursor.version, 0))
              THEN NULL
              ELSE tip.event_id
         END,
         newest.version IS NOT NULL
  FROM __SCHEMA__.wh_perspective_cursors c
  CROSS JOIN LATERAL (
    SELECT es.event_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = p_stream_id
    ORDER BY es.version DESC
    LIMIT 1
  ) tip
  CROSS JOIN LATERAL (
    SELECT MAX(sn.snapshot_version) AS version
    FROM __SCHEMA__.wh_perspective_snapshots sn
    WHERE sn.stream_id = p_stream_id AND sn.perspective_name = c.perspective_name
  ) newest
  LEFT JOIN __SCHEMA__.wh_event_store at_cursor ON at_cursor.event_id = c.last_event_id
  WHERE c.stream_id = p_stream_id
    AND c.last_event_id IS NOT NULL
    AND (newest.version IS NULL OR newest.version <= p_through_version)
  ORDER BY c.perspective_name;
END;
$$ LANGUAGE plpgsql STABLE;
COMMENT ON FUNCTION __SCHEMA__.wh_prefix_cut_snapshots(UUID, BIGINT) IS
  '1770 (#3357): the perspectives on a stream with no snapshot above a cut through p_through_version: the event a snapshot '
  'of the row as it is now belongs to (the stream''s newest; NULL when the perspective is behind), and whether the prefix '
  'holds its newest snapshot, which an archiving cut refuses (snapshot_in_range) and a purging one would remove. Reads only.';

SELECT __SCHEMA__.drop_all_overloads('wh_keep_prefix_cut_snapshot');

-- <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PrefixCutSnapshotSqlTests.cs:Keep_ASnapshotOfAStreamAppendedToSince_IsRemoved_AndOnlyThatOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_keep_prefix_cut_snapshot(
  p_stream_id UUID, p_perspective_name TEXT, p_snapshot_event_id UUID)
RETURNS BOOLEAN AS $$
BEGIN
  IF NOT EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store later
    WHERE later.stream_id = p_stream_id
      AND later.version > (SELECT es.version FROM __SCHEMA__.wh_event_store es WHERE es.event_id = p_snapshot_event_id)) THEN
    RETURN TRUE;
  END IF;
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn
  WHERE sn.stream_id = p_stream_id
    AND sn.perspective_name = p_perspective_name
    AND sn.snapshot_event_id = p_snapshot_event_id;
  RETURN FALSE;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_keep_prefix_cut_snapshot(UUID, TEXT, UUID) IS
  '1770 (#3357): whether the snapshot a version-cap cut just took at the stream''s newest event stands. An event appended '
  'since may have been folded into the row before it was read, so the snapshot is removed and FALSE returned.';
