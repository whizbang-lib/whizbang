-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 906_AStrictPerspectiveHoldsItsCursorOnEveryWriteAndRebuild.sql
-- Date: 2026-12-04
-- Description: A perspective that never shows a stale order holds its cursor at the generation the worker read, in the
--              statement that writes each row, and a rebuild in place of it holds the streams it rewrites (#2788).
--
--              902 gave the cursor a generation, raised whenever a writer asks for a rewind, and the worker reads the
--              cursor again when a fetched row names a newer one. A rewind asked for after that read and before the row
--              write still lets the write land: the row shows its events in arrival order until the rewind repairs it
--              (PerspectiveOrderGuarantee.RepairsAfter, the default). A perspective that declares NeverShowsStaleOrder
--              carries the generation into each row write, which holds the cursor at it:
--
--                wh_hold_cursor_generation  the cursor row FOR SHARE (a declaration, which updates it, waits for the
--                                 write to commit) at the generation the worker read; raises WHF03 when it has moved on,
--                                 so the write lands nowhere and the worker redoes the stream through the rewind. A pair
--                                 with no cursor yet is at generation 0. TRUE for a write that names no generation.
--                                 A worker's write (no holder) is also refused while a rebuild's hold is live, and a
--                                 rebuild's write (its holder) lands only while its own hold is live.
--                wh_held_cursor   the same hold as an insert's id expression: returns the id it was given
--
--              A rebuild in place (every stream, named streams, or the integrity audit's rebuild of one) rewrote the same
--              rows with no fence, so a worker applying the stream at the same time could write between its writes. Now
--              the rebuild holds a batch of streams before it writes them, using the cursor's stream lock columns (the
--              rewind lock's, 033) with the reason 'rebuild':
--
--                wh_take_rebuild_holds            raises each cursor's generation and marks it held by the rebuild
--                                                 until a deadline; a stream with no cursor gets one at generation 1. A
--                                                 stream archived whole is not held: no worker writes its row.
--                wh_complete_held_rebuilt_cursors writes the rebuild's cursors as 556 writes them, a live cursor only
--                                                 while the rebuild's hold on it is live and at the generation the hold
--                                                 raised, and releases the hold in the same statement; returns the
--                                                 streams it could not write, which the rebuild fails.
--                wh_release_rebuild_holds         releases a rebuild's holds on streams it did not complete.
--
--              A taken hold overrides a rewind lock (the generation it raises fences the rewind's writes); a rewind
--              lock is not granted over a live hold, and the rewind's release does not clear it.
--
--              Rolling deploys: new functions only; a write that names no generation is the statement it always was, and
--              an instance before this version takes no holds and reads none.
--
--              Cost: only a strict perspective's rows pay it, one probe of the cursor's key per row (the hold is read
--              from the same tuple, so it adds no buffer); every other row's statement is unchanged. Only a rebuild in
--              place of a strict perspective takes holds: one upsert and one update per batch of streams.
--
--              Number 906: above develop's 903, with 904 and 905 taken by changes in flight.
--
-- Reversal: reversible (the down file drops the five functions; it holds no data, and a hold left on a cursor lapses)
-- Dependencies: 033 (the stream lock columns), 556 (wh_complete_rebuilt_cursors, whose writes the held form repeats),
--               902 (wh_perspective_cursors.generation)
-- Objects: wh_hold_cursor_generation, wh_held_cursor, wh_take_rebuild_holds, wh_complete_held_rebuilt_cursors,
--          wh_release_rebuild_holds
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderWriteFenceSqlTests.cs:TheSink_AStaleFence_LandsNowhere_ACurrentOne_AndAnUnfencedOne_AreWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderWriteFenceSqlTests.cs:TheSink_AnUpdateAndAPurge_WithAStaleFence_LeaveTheRowAsItWasAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderWriteFenceSqlTests.cs:TheEntityFrameworkWrite_AStaleFenceThrows_ACurrentOneWritesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_hold_cursor_generation(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_generation BIGINT,
  p_holder UUID DEFAULT NULL
) RETURNS BOOLEAN
LANGUAGE plpgsql
VOLATILE
AS $$
DECLARE
  v_generation BIGINT;
  v_holder UUID;
BEGIN
  IF p_generation IS NULL THEN
    RETURN TRUE;
  END IF;
  -- FOR SHARE: held until the write's transaction ends, so a writer asking for a rewind (an UPDATE of the row) waits for
  -- it; under READ COMMITTED a row such a writer changed after the snapshot is re-read, and its generation has moved.
  -- The holder is a rebuild's live hold (905), read on the statement's own clock so one that lapses mid-write is seen.
  SELECT COALESCE(c.generation, 0),
         CASE WHEN c.stream_lock_reason = 'rebuild' AND c.stream_lock_expiry > clock_timestamp()
              THEN c.stream_lock_instance_id END
    INTO v_generation, v_holder
  FROM __SCHEMA__.wh_perspective_cursors c
  WHERE c.stream_id = p_stream_id AND c.perspective_name = p_perspective_name
  FOR SHARE;
  IF COALESCE(v_generation, 0) <> p_generation OR v_holder IS DISTINCT FROM p_holder THEN
    RAISE EXCEPTION 'the cursor of % for stream % is at generation % held by %, not % held by %; the write is fenced',
      p_perspective_name, p_stream_id, COALESCE(v_generation, 0), COALESCE(v_holder::text, 'no rebuild'), p_generation,
      COALESCE(p_holder::text, 'no rebuild')
      USING ERRCODE = 'WHF03';
  END IF;
  RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_hold_cursor_generation(UUID, TEXT, BIGINT, UUID) IS
'906 (#2788): holds a perspective cursor at the generation a strict row write was prepared under, until the write '
'commits (FOR SHARE). TRUE for a write that names no generation; raises WHF03 when the generation moved on, or when '
'the live rebuild hold is not the one the write names (none for a worker''s write).';

-- <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderWriteFenceSqlTests.cs:ThePerPairUpsert_AStaleFenceThrows_ACurrentOneWrites_AndAPairWithNoCursorWritesAtZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderWriteFenceSqlTests.cs:AfterARewindIsAskedFor_RepairsAfterWritesTheArrivalOrderRow_NeverShowsStaleOrderWritesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_held_cursor(
  p_id UUID,
  p_perspective_name TEXT,
  p_generation BIGINT,
  p_holder UUID DEFAULT NULL
) RETURNS UUID
LANGUAGE plpgsql
VOLATILE
AS $$
BEGIN
  PERFORM __SCHEMA__.wh_hold_cursor_generation(p_id, p_perspective_name, p_generation, p_holder);
  RETURN p_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_held_cursor(UUID, TEXT, BIGINT, UUID) IS
'906 (#2788): wh_hold_cursor_generation as an insert''s id expression: the row''s id (its stream) once its cursor is held.';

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
'906 (#2788): holds the cursors of a strict perspective''s streams for a rebuild in place: raises each generation and '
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
'906 (#2788): writes a strict rebuild''s cursors as wh_complete_rebuilt_cursors (556) does, each live cursor only while '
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
'906 (#2788): releases p_holder''s rebuild holds on the streams, leaving their cursors and generations as they are. '
'Returns how many it released.';
