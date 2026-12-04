-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 916_AFlaggedRewindIsCarriedWithoutQueuedWork.sql
-- Date: 2026-12-04
-- Description: A cursor flagged RewindRequired is rewound whether or not work is queued for its stream: the flag is the
--              request (#2811).
--
--              A rewind runs from a drain pair, and a pair forms only from a queued perspective row, so a cursor flagged
--              while nothing was queued for its stream (an operator's or a maintenance declaration, or a flag left on a
--              settled stream after its row was dead-lettered) was never rewound until a new event happened to arrive.
--              The worker's startup scan found such cursors and said the consumer loops would rewind them; in Blocking
--              mode the read-model barrier waited on them to its cap.
--
--                idx_perspective_cursors_rewind_required  the flagged cursors, by key: a pass with nothing flagged reads
--                                 one index page, and the startup scan's read of the flag uses it too
--                wh_perspective_cursors.rewind_carried_at  when a pass last carried the cursor's flag; not indexed
--                wh_carry_flagged_rewinds  for at most p_max_cursors flagged cursors with no pending row (the collective
--                                 sink's excepted, and a trigger the store does not hold left as it is), not carried
--                                 within p_retry_after: the trigger is floored (wh_rewind_reap_floor, 600); a flag with
--                                 no floor can never replay and is cleared, as 600's repair cleared one; the rest are
--                                 declared again from the floor through _wh_rewind_perspectives_from (600), the one
--                                 declaration every writer uses, which drops the snapshots from the trigger, clears the
--                                 replay frontier (a frontier at or above the trigger would mark the queued trigger
--                                 covered, and the drain would complete it without rewinding) and queues the trigger.
--
--              Across instances: the cursors are taken FOR UPDATE SKIP LOCKED, so two passes never carry the same cursor
--              and neither waits on the other or on a completion writing the row; the queued row is then claimed under
--              the claim's own partition ownership, so one instance rewinds the pair. A pass that runs while a drain
--              holds the pair's row leased sees that row pending and leaves the cursor alone.
--
--              Rolling deploys: an older instance never calls the function; the row it queues is an ordinary pending
--              perspective row any instance drains, rewinding from the flag (#2366).
--
--              Cost: nothing on the drain or the claim path. The index changes no completion's write: a completion that
--              keeps the status it had (the common case) is still a HOT update. A pass with nothing flagged costs one
--              index probe.
--
--              Number 916: 906-915 are taken by changes in flight.
--
-- Reversal: reversible (the down file drops the function, the index and the column; a carried row stays queued and is
--           drained as any declared rewind's)
-- Dependencies: 600 (wh_rewind_reap_floor, _wh_rewind_perspectives_from), 455 (the replay frontier), 009 (the queue)
-- Objects: wh_perspective_cursors, idx_perspective_cursors_rewind_required, wh_carry_flagged_rewinds
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_perspective_cursors ADD COLUMN IF NOT EXISTS rewind_carried_at TIMESTAMPTZ;

COMMENT ON COLUMN __SCHEMA__.wh_perspective_cursors.rewind_carried_at IS
'916 (#2811): when wh_carry_flagged_rewinds last queued the work that carries this cursor''s rewind flag; a flag carried '
'within the retry interval is not carried again.';

CREATE INDEX IF NOT EXISTS idx_perspective_cursors_rewind_required
  ON __SCHEMA__.wh_perspective_cursors (stream_id, perspective_name)
  WHERE (status & 32) = 32;

COMMENT ON INDEX __SCHEMA__.idx_perspective_cursors_rewind_required IS
'916 (#2811): the cursors flagged RewindRequired, for the carry of flags no queued work carries and the startup scan.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_carry_flagged_rewinds');
-- <docs>fundamentals/perspectives/rewind#a-flag-with-no-queued-work</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs:Carry_AFlaggedCursorWithNoQueuedWork_QueuesItsTrigger_ClearsItsFrontier_AndDropsTheSnapshotsFromTheTriggerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs:Carry_LeavesACursorWithQueuedWork_AnUnflaggedOne_TheCollectiveSinks_AndOneWhoseTriggerTheStoreDoesNotHoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs:Carry_AFlagWithNothingReplayable_IsCleared_AndATriggerWithoutABody_IsMovedToItsFloorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs:Carry_TakesAtMostItsBound_TheNextPassTakesTheRest_AndACarriedFlagWaitsForItsRetryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FlaggedRewindCarrySqlTests.cs:Carry_SkipsACursorAnotherTransactionHolds_AndABoundOfZeroCarriesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.FlaggedWithNoQueuedWork.cs:AFlagOnASettledStream_FoundByABlockingStartup_IsRewound_AndTheBarrierOpensWithItClearedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_carry_flagged_rewinds(
  p_max_cursors INTEGER,
  p_retry_after INTERVAL,
  p_now TIMESTAMPTZ DEFAULT NULL
) RETURNS TABLE(carried INTEGER, cleared INTEGER) AS $$
DECLARE
  v_now TIMESTAMPTZ := COALESCE(p_now, NOW());
  v_streams UUID[];
  v_names TEXT[];
  v_triggers UUID[];
  v_floor_streams UUID[];
  v_floor_names TEXT[];
  v_floors UUID[];
  v_carry_streams UUID[];
  v_carry_names TEXT[];
  v_carry_floors UUID[];
  v_carried INTEGER := 0;
  v_cleared INTEGER := 0;
BEGIN
  IF COALESCE(p_max_cursors, 0) <= 0 THEN
    RETURN QUERY SELECT 0, 0;
    RETURN;
  END IF;

  -- The flagged cursors no pending row carries, by key (idx_perspective_cursors_rewind_required). Held to the end of the
  -- caller's transaction; one another transaction holds is skipped, never waited for.
  SELECT array_agg(f.stream_id ORDER BY f.stream_id, f.perspective_name),
         array_agg(f.perspective_name ORDER BY f.stream_id, f.perspective_name),
         array_agg(f.trigger_id ORDER BY f.stream_id, f.perspective_name)
  INTO v_streams, v_names, v_triggers
  FROM (
    SELECT c.stream_id, c.perspective_name::TEXT AS perspective_name, c.rewind_trigger_event_id AS trigger_id
    FROM __SCHEMA__.wh_perspective_cursors c
    WHERE (c.status & 32) = 32  -- RewindRequired flag (1 << 5)
      AND c.rewind_trigger_event_id IS NOT NULL
      AND c.perspective_name <> '__collective__'
      AND (c.rewind_carried_at IS NULL OR c.rewind_carried_at <= v_now - COALESCE(p_retry_after, INTERVAL '0 seconds'))
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = c.stream_id
          AND pe.perspective_name = c.perspective_name
          AND pe.processed_at IS NULL)
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store t
        WHERE t.event_id = c.rewind_trigger_event_id AND t.stream_id = c.stream_id)
    ORDER BY c.stream_id, c.perspective_name
    LIMIT p_max_cursors
    FOR UPDATE OF c SKIP LOCKED
  ) f;
  IF v_streams IS NULL THEN
    RETURN QUERY SELECT 0, 0;
    RETURN;
  END IF;

  -- Each trigger's floor: the first event at or after it with a body that the perspective reads; NULL when none.
  SELECT array_agg(fl.stream_id), array_agg(fl.perspective_name), array_agg(fl.trigger_event_id)
  INTO v_floor_streams, v_floor_names, v_floors
  FROM __SCHEMA__.wh_rewind_reap_floor(v_streams, v_names, v_triggers) fl;

  -- A flag with no floor can never replay anything: it is cleared, as 600's repair cleared one.
  UPDATE __SCHEMA__.wh_perspective_cursors c
  SET status = c.status & ~32,  -- RewindRequired flag (1 << 5) cleared
      rewind_trigger_event_id = NULL,
      rewind_flagged_at = NULL,
      rewind_first_flagged_at = NULL
  FROM unnest(v_floor_streams, v_floor_names, v_floors) AS r(sid, pname, floor_id)
  WHERE c.stream_id = r.sid AND c.perspective_name = r.pname AND r.floor_id IS NULL;
  GET DIAGNOSTICS v_cleared = ROW_COUNT;

  SELECT array_agg(r.sid), array_agg(r.pname), array_agg(r.floor_id)
  INTO v_carry_streams, v_carry_names, v_carry_floors
  FROM unnest(v_floor_streams, v_floor_names, v_floors) AS r(sid, pname, floor_id)
  WHERE r.floor_id IS NOT NULL;
  IF v_carry_streams IS NOT NULL THEN
    -- The trigger moves to its floor (the same event on a stream nothing was reaped from), so the declaration below keeps
    -- it: it keeps a held trigger lower than the one it is given.
    UPDATE __SCHEMA__.wh_perspective_cursors c
    SET rewind_trigger_event_id = r.floor_id,
        rewind_carried_at = v_now
    FROM unnest(v_carry_streams, v_carry_names, v_carry_floors) AS r(sid, pname, floor_id)
    WHERE c.stream_id = r.sid AND c.perspective_name = r.pname;
    GET DIAGNOSTICS v_carried = ROW_COUNT;

    PERFORM __SCHEMA__._wh_rewind_perspectives_from(v_carry_streams, v_carry_names, v_carry_floors, v_now);
  END IF;

  RETURN QUERY SELECT v_carried, v_cleared;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_carry_flagged_rewinds(INTEGER, INTERVAL, TIMESTAMPTZ) IS
'916 (#2811): for at most p_max_cursors cursors flagged RewindRequired with no pending row and not carried within '
'p_retry_after (taken FOR UPDATE SKIP LOCKED): clears a flag nothing at or after its trigger can replay, and declares the '
'rest again from their floored trigger (_wh_rewind_perspectives_from), which queues it. Returns how many it carried and '
'how many it cleared.';
