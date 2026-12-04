-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 904_AStrictPerspectivesRowWriteHoldsItsCursorGeneration.sql
-- Date: 2026-12-04
-- Description: A perspective that never shows a stale order holds its cursor at the generation the worker read, in the
--              statement that writes each row (#2788).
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
--                                 A rebuild in place of the perspective holds the cursor too (905): a worker's write
--                                 (no holder) is refused while that hold is live, and a rebuild's write (its holder) only
--                                 lands while its own hold is live, so neither writes between the other's.
--                wh_held_cursor   the same hold as an insert's id expression: returns the id it was given
--
--              Rolling deploys: new functions only; a write that names no generation is the statement it always was.
--
--              Cost: only a strict perspective's rows pay it, one probe of the cursor's key per row; every other row's
--              statement is unchanged.
--
--              Number 904: above #2788's 903.
--
-- Reversal: reversible (the down file drops the two functions; it holds no data)
-- Dependencies: 902 (wh_perspective_cursors.generation)
-- Objects: wh_hold_cursor_generation, wh_held_cursor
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
'904 (#2788): holds a perspective cursor at the generation a strict row write was prepared under, until the write '
'commits (FOR SHARE). TRUE for a write that names no generation; raises WHF03 when the generation moved on, or when '
'the live rebuild hold (905) is not the one the write names (none for a worker''s write).';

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
'904 (#2788): wh_hold_cursor_generation as an insert''s id expression: the row''s id (its stream) once its cursor is held.';
