-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 905_ARebuildOfAStrictPerspectiveHoldsTheStreamsItRewrites.sql
-- Date: 2026-12-04
-- Description: A rebuild in place of a perspective that never shows a stale order holds each stream it rewrites, so a
--              worker's row write never lands between the rebuild's (#2788).
--
--              904 fenced every strict row write by the cursor generation the worker read. A rebuild in place (every
--              stream, named streams, or the integrity audit's rebuild of one) rewrote the same rows with no fence, so
--              a worker applying the stream at the same time could write between the rebuild's writes. Now the
--              rebuild holds a batch of streams before it writes them, using the cursor's stream lock columns (the
--              rewind lock's, 033) with the reason 'rebuild':
--
--                wh_take_rebuild_holds            raises each cursor's generation and marks it held by the rebuild
--                                                 until a deadline; a stream with no cursor gets one at generation 1. A
--                                                 worker's write fenced at the old generation is refused (904), and one
--                                                 at the new generation too while the hold is live; the rebuild's own
--                                                 writes carry the hold and land only while it is live. A stream
--                                                 archived whole is not held: no worker writes its row.
--                wh_complete_held_rebuilt_cursors writes the rebuild's cursors as 556 writes them, a live cursor only
--                                                 while the rebuild's hold on it is live and at the generation the hold
--                                                 raised, and releases the hold in the same statement; returns the
--                                                 streams it could not write, which the rebuild fails.
--                wh_release_rebuild_holds         releases a rebuild's holds on streams it did not complete.
--
--              A taken hold overrides a rewind lock (the generation it raises fences the rewind's writes); a rewind
--              lock is not granted over a live hold, and the rewind's release does not clear it.
--
--              Rolling deploys: new functions only. An instance before this version takes no holds and reads no hold.
--
--              Cost: only a rebuild in place of a strict perspective calls these, one upsert and one update per batch
--              of streams; workers and every other perspective are unchanged.
--
--              Number 905: above #2788's 904.
--
-- Reversal: reversible (the down file drops the three functions; a hold left in place lapses at its deadline)
-- Dependencies: 033 (the stream lock columns), 556 (wh_complete_rebuilt_cursors, whose writes the held form repeats),
--               902 (wh_perspective_cursors.generation), 904 (wh_hold_cursor_generation reads the hold)
-- Objects: wh_take_rebuild_holds, wh_complete_held_rebuilt_cursors, wh_release_rebuild_holds
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs:TakingAHold_RaisesTheGeneration_AndGivesAStreamWithNoCursorOneAtGenerationOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs:ALapsedHold_OrAnotherRebuildsHold_RefusesTheRebuildsWrite_AndALapsedOneLetsTheWorkerWriteAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_take_rebuild_holds(
  p_perspective_name TEXT,
  p_stream_ids UUID[],
  p_holder UUID,
  p_hold_seconds DOUBLE PRECISION
) RETURNS TABLE(out_stream_id UUID, out_generation BIGINT)
LANGUAGE plpgsql
VOLATILE
AS $$
BEGIN
  RETURN QUERY
  INSERT INTO __SCHEMA__.wh_perspective_cursors AS c
    (stream_id, perspective_name, status, generation, stream_lock_instance_id, stream_lock_expiry, stream_lock_reason)
  SELECT s.stream_id, p_perspective_name, 0, 1, p_holder, clock_timestamp() + make_interval(secs => p_hold_seconds), 'rebuild'
  FROM (SELECT DISTINCT u.stream_id FROM unnest(p_stream_ids) AS u(stream_id)) s
  WHERE NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = s.stream_id AND l.state = 'Archived')
  -- One order for every rebuild, so two that hold overlapping streams take their row locks the same way round.
  ORDER BY s.stream_id
  ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
    generation = COALESCE(c.generation, 0) + 1,
    stream_lock_instance_id = EXCLUDED.stream_lock_instance_id,
    stream_lock_expiry = EXCLUDED.stream_lock_expiry,
    stream_lock_reason = EXCLUDED.stream_lock_reason
  RETURNING c.stream_id, c.generation;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_take_rebuild_holds(TEXT, UUID[], UUID, DOUBLE PRECISION) IS
'905 (#2788): holds the cursors of a strict perspective''s streams for a rebuild in place: raises each generation and '
'marks it held by p_holder for p_hold_seconds (a stream with no cursor gets one at generation 1). Returns each held '
'stream''s generation; a stream archived whole is not held.';

-- <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs:Completing_WritesEachCursorStillHeld_AndReleasesIt_ALapsedOneIsNotWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStrictRebuildHoldTests.cs:AHold_IsSeenByTheCursorReads_AndTheRebuildsCursorWriteReleasesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_held_rebuilt_cursors(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_last_event_ids UUID[],
  p_statuses SMALLINT[],
  p_generations BIGINT[],
  p_holder UUID
) RETURNS TABLE(out_stream_id UUID, out_perspective_name TEXT)
LANGUAGE plpgsql
VOLATILE
AS $$
BEGIN
  RETURN QUERY
  WITH given AS (
    -- One entry per pair: its last, as 556 takes it.
    SELECT DISTINCT ON (g.stream_id, g.perspective_name)
      g.stream_id, g.perspective_name, g.last_event_id, g.status, g.generation,
      EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l
        WHERE l.stream_id = g.stream_id AND l.state = 'Archived'
      ) AS archived
    FROM unnest(p_stream_ids, p_perspective_names, p_last_event_ids, p_statuses, p_generations) WITH ORDINALITY
      AS g(stream_id, perspective_name, last_event_id, status, generation, ord)
    ORDER BY g.stream_id, g.perspective_name, g.ord DESC
  ),
  parked AS (
    -- A stream archived whole holds nothing; its cursor is parked as 556 parks it.
    INSERT INTO __SCHEMA__.wh_event_archive_cursors AS p (stream_id, perspective_name, cursor_row)
    SELECT
      g.stream_id,
      g.perspective_name,
      to_jsonb(jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, jsonb_build_object(
        'stream_id', g.stream_id,
        'perspective_name', g.perspective_name,
        'last_event_id', g.last_event_id,
        'status', g.status,
        'processed_at', NOW())))
    FROM given g
    WHERE g.archived
    ORDER BY g.stream_id, g.perspective_name
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
      cursor_row = p.cursor_row || jsonb_build_object(
        'last_event_id', EXCLUDED.cursor_row -> 'last_event_id',
        'status', EXCLUDED.cursor_row -> 'status',
        'processed_at', EXCLUDED.cursor_row -> 'processed_at',
        'error', NULL,
        'rewind_trigger_event_id', NULL,
        'rewind_flagged_at', NULL,
        'rewind_first_flagged_at', NULL)
    RETURNING 1
  ),
  written AS (
    UPDATE __SCHEMA__.wh_perspective_cursors c SET
      last_event_id = g.last_event_id,
      status = g.status,
      processed_at = NOW(),
      error = NULL,
      rewind_trigger_event_id = NULL,
      rewind_flagged_at = NULL,
      rewind_first_flagged_at = NULL,
      stream_lock_instance_id = NULL,
      stream_lock_expiry = NULL,
      stream_lock_reason = NULL
    FROM given g
    WHERE NOT g.archived
      AND c.stream_id = g.stream_id AND c.perspective_name = g.perspective_name
      AND c.stream_lock_reason = 'rebuild' AND c.stream_lock_instance_id = p_holder
      AND c.stream_lock_expiry > clock_timestamp()
      AND COALESCE(c.generation, 0) = g.generation
    RETURNING c.stream_id, c.perspective_name
  )
  -- A data-modifying WITH runs to completion whether or not the query reads it, so the parked insert needs no reader.
  SELECT g.stream_id, g.perspective_name
  FROM given g
  WHERE NOT g.archived
    AND NOT EXISTS (SELECT 1 FROM written w WHERE w.stream_id = g.stream_id AND w.perspective_name = g.perspective_name);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_complete_held_rebuilt_cursors(UUID[], TEXT[], UUID[], SMALLINT[], BIGINT[], UUID) IS
'905 (#2788): writes a strict rebuild''s cursors as wh_complete_rebuilt_cursors (556) does, each live cursor only while '
'p_holder''s hold on it is live and at the generation the hold raised, and releases those holds. Returns the pairs it '
'did not write: their hold lapsed, was taken over, or a rewind was asked for meanwhile.';

-- <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs:Releasing_ClearsOnlyItsOwnHold_AndLeavesTheGenerationAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_rebuild_holds(
  p_perspective_name TEXT,
  p_stream_ids UUID[],
  p_holder UUID
) RETURNS INTEGER
LANGUAGE plpgsql
VOLATILE
AS $$
DECLARE
  v_released INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_perspective_cursors c SET
    stream_lock_instance_id = NULL,
    stream_lock_expiry = NULL,
    stream_lock_reason = NULL
  WHERE c.perspective_name = p_perspective_name
    AND c.stream_id = ANY(p_stream_ids)
    AND c.stream_lock_reason = 'rebuild'
    AND c.stream_lock_instance_id = p_holder;
  GET DIAGNOSTICS v_released = ROW_COUNT;
  RETURN v_released;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_release_rebuild_holds(TEXT, UUID[], UUID) IS
'905 (#2788): releases p_holder''s rebuild holds on the streams, leaving their cursors and generations as they are. '
'Returns how many it released.';
