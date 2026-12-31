-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1881_AnEmptyRewindIsSettledWithItsRows.sql
-- Date: 2026-12-31
-- Description: A flagged rewind whose replay found nothing to apply is finished: its flag cleared and the queued rows it
--              ran for completed, in one transaction (#3464).
--
--              The runner reported that no event was applied, the completion skipped a report that names no event, and the
--              worker completed the rows only of a rewind that applied something. The flag and the rows stayed, so the
--              stream was leased and replayed again without end, with no failure for the dead-letter bound to count.
--
--                wh_settle_empty_rewind  new: clears the flag, its trigger and its times, and completes the rows
--                                 (process_perspective_event_completions, so debug retention and a recovered dead letter
--                                 are handled as for any completed row). The cursor's position, marks and snapshots are
--                                 left as they are. It writes nothing and returns FALSE when
--                                   the cursor's generation is not the one the replay was read under: a writer asked for
--                                   a rewind again (902). A newer flag from the same trigger queues no row of its own (its
--                                   row is pending already), so completing the row on its own would lose that rewind:
--                                   the flag and the rows go together or not at all; or
--                                   an event at or after the trigger or a queued row has a body and is of a type the
--                                   perspective's association rows name (wh_rewind_reap_floor, 660): one stored while the
--                                   replay ran, or, in a rolling deploy, one a newer instance reads and the instance that
--                                   replayed does not. The association rows are the fleet's answer, the replay only one
--                                   instance's.
--
--              Locks: the pair's work rows in event_id order, then its cursor, the order 1710 gave every writer of both.
--
--              Cost: called only for a flagged rewind that applied nothing; no claim, drain or completion path changes.
--
--              Rolling deploys: an older instance does not call it, and leaves the rows for the next lease as before.
--
--              Number 1881: reserved for this change (#3464).
--
-- Reversal: reversible (the down file drops the function; a settled cursor stays settled)
-- Dependencies: 660 (wh_rewind_reap_floor), 902 (the cursor's generation), 1710 (process_perspective_event_completions)
-- Objects: wh_settle_empty_rewind
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_settle_empty_rewind');
-- <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_ARewindWithNothingToApply_ClearsTheFlag_CompletesItsRow_AndMovesNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_AfterANewerFlag_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_WhileAWriterFlagsTheCursorAgain_WaitsForIt_AndChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_WhenTheStoreHoldsAnEventThePerspectiveReadsAfterTheTrigger_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_WhenAQueuedRowBelowTheTriggerIsOneThePerspectiveReads_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_InDebugMode_KeepsTheRowAsProcessedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.EmptyReplayLoop.cs:AFlaggedStreamAPerspectiveReadsNothingOf_IsReplayedAtMostOnce_AndIsFinishedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_settle_empty_rewind(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_trigger_event_id UUID,
  p_event_work_ids UUID[],
  p_generation BIGINT
) RETURNS BOOLEAN AS $$
DECLARE
  v_work_ids UUID[];
  v_event_ids UUID[];
  v_generation BIGINT;
  v_from UUID;
BEGIN
  SELECT array_agg(locked.event_work_id), array_agg(locked.event_id) INTO v_work_ids, v_event_ids
  FROM (
    SELECT pe.event_work_id, pe.event_id
    FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.event_work_id = ANY(p_event_work_ids)
      AND pe.stream_id = p_stream_id
      AND pe.perspective_name = p_perspective_name
      AND pe.processed_at IS NULL
    ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
    FOR UPDATE OF pe
  ) locked;

  SELECT COALESCE(c.generation, 0) INTO v_generation
  FROM __SCHEMA__.wh_perspective_cursors c
  WHERE c.stream_id = p_stream_id
    AND c.perspective_name = p_perspective_name
  FOR UPDATE OF c;
  IF NOT FOUND OR (p_generation IS NOT NULL AND v_generation <> p_generation) THEN
    RETURN FALSE;
  END IF;

  -- The earliest of the trigger and the rows' events; read after the locks, so an event committed meanwhile is seen. With
  -- none of them stored any more there is nothing to replay from, and the floor below finds nothing.
  SELECT es.event_id INTO v_from
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
    AND es.event_id = ANY(p_trigger_event_id || COALESCE(v_event_ids, ARRAY[]::UUID[]))
  ORDER BY es.version
  LIMIT 1;
  IF EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_rewind_reap_floor(ARRAY[p_stream_id], ARRAY[p_perspective_name], ARRAY[v_from]) f
    WHERE f.trigger_event_id IS NOT NULL
  ) THEN
    RETURN FALSE;
  END IF;

  UPDATE __SCHEMA__.wh_perspective_cursors c
  SET status = c.status & ~32,  -- RewindRequired flag (1 << 5) cleared
      rewind_trigger_event_id = NULL,
      rewind_flagged_at = NULL,
      rewind_first_flagged_at = NULL
  WHERE c.stream_id = p_stream_id
    AND c.perspective_name = p_perspective_name;

  PERFORM __SCHEMA__.process_perspective_event_completions(
    COALESCE((SELECT jsonb_agg(jsonb_build_object('EventWorkId', w.id, 'StatusFlags', 1)) FROM unnest(v_work_ids) AS w(id)), '[]'::JSONB),
    NOW(),
    COALESCE((SELECT s.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode'), FALSE));
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_settle_empty_rewind(UUID, TEXT, UUID, UUID[], BIGINT) IS
'1881 (#3464): finishes a flagged rewind whose replay found nothing to apply: clears the cursor''s rewind flag, trigger and flag times and completes the pair''s rows named, in one transaction, leaving its position as it is. Writes nothing and returns FALSE when the pair has no cursor, when its generation is not p_generation (NULL names none), or when the store holds an event at or after the trigger or a named row''s event that the perspective''s association rows name and that has a body.';
