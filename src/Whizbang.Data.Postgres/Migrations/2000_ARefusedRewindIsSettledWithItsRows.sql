-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2000_ARefusedRewindIsSettledWithItsRows.sql
-- Date: 2027-01-01
-- Description: A flagged rewind that was refused is finished: its flag cleared and the queued rows it ran for completed,
--              in one transaction (#3478).
--
--              A rewind is refused when the history below the late event is gone (an ephemeral stream that was reaped, a
--              stream whose archive was deleted): the runner drops the late event and applies nothing. For a row the
--              perspective reads, the worker retires the event. When the queued rows hold nothing the perspective applies,
--              nothing retired them: the flag and the rows stayed, and every lease asked for the same refused rewind.
--
--                wh_settle_refused_rewind  new: clears the flag, its trigger and its times, and completes the rows
--                                 (process_perspective_event_completions, as 1881 does for an empty rewind). The cursor's
--                                 position, marks and snapshots are left as they are. It writes nothing and returns FALSE
--                                 when the pair has no cursor, when the cursor's generation is not the one the rewind was
--                                 read under (902), or when the cursor is flagged from another event: a writer asked for
--                                 a rewind again, and that one is not refused yet.
--
--              It is not 1881: a refused rewind did not read the stream, so whether the store holds events the perspective
--              reads says nothing. It usually does, and the history a replay needs is gone all the same. What is kept is a
--              queued row, other than the dropped event's, whose event has a body and is of a type the perspective's
--              association rows name: in a rolling deploy a newer instance reads it, as its own row and not through this
--              flag, so the row stays queued and the flag still goes.
--
--              Locks: the pair's work rows in event_id order, then its cursor, the order 1710 gave every writer of both.
--
--              Cost: called only for a flagged rewind that was refused; no claim, drain or completion path changes.
--
--              Rolling deploys: an older instance does not call it, and leaves the rows for the next lease as before.
--
-- Reversal: reversible (the down file drops the function; a settled cursor stays settled)
-- Dependencies: 902 (the cursor's generation), 1710 (process_perspective_event_completions), 1881 (the empty rewind's settle)
-- Objects: wh_settle_refused_rewind
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_settle_refused_rewind');
-- <docs>fundamentals/perspectives/rewind#a-refused-rewind</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:SettleRefused_ARefusedRewind_ClearsTheFlag_CompletesItsRow_AndMovesNothingElse_WhateverElseTheStreamHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:SettleRefused_AfterANewerFlag_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:SettleRefused_WhileAWriterFlagsTheCursorAgain_WaitsForIt_AndChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:SettleRefused_WithNoGeneration_ACursorFlaggedFromAnotherEvent_IsLeftAsItIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:SettleRefused_AQueuedRowANewerInstanceReads_StaysQueued_AndTheFlagStillGoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:SettleRefused_InDebugMode_KeepsTheRowAsProcessedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.RefusedRewindLoop.cs:ARefusedRewindOfAReapedEphemeralStream_FromAnEventThePerspectiveDoesNotRead_IsFinishedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_settle_refused_rewind(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_dropped_event_id UUID,
  p_event_work_ids UUID[],
  p_generation BIGINT
) RETURNS BOOLEAN AS $$
DECLARE
  v_work_ids UUID[];
  v_generation BIGINT;
  v_flagged_from UUID;
BEGIN
  SELECT array_agg(locked.event_work_id) INTO v_work_ids
  FROM (
    SELECT pe.event_work_id
    FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.event_work_id = ANY(p_event_work_ids)
      AND pe.stream_id = p_stream_id
      AND pe.perspective_name = p_perspective_name
      AND pe.processed_at IS NULL
      -- A row a newer instance reads is its work: it is neither locked nor completed here. The dropped event's always is.
      AND (pe.event_id = p_dropped_event_id
           OR NOT EXISTS (
             SELECT 1
             FROM __SCHEMA__.wh_event_store es
             JOIN __SCHEMA__.wh_message_associations ma
               ON ma.target_name = p_perspective_name
              AND ma.association_type = __CATEGORY_PERSPECTIVE__
              AND ma.normalized_message_type = es.event_type
             WHERE es.event_id = pe.event_id
               AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body b WHERE b.event_id = es.event_id)))
    ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
    FOR UPDATE OF pe
  ) locked;

  SELECT COALESCE(c.generation, 0), CASE WHEN (c.status & 32) = 32 THEN c.rewind_trigger_event_id END
  INTO v_generation, v_flagged_from
  FROM __SCHEMA__.wh_perspective_cursors c
  WHERE c.stream_id = p_stream_id
    AND c.perspective_name = p_perspective_name
  FOR UPDATE OF c;
  IF NOT FOUND
     OR (p_generation IS NOT NULL AND v_generation <> p_generation)
     OR (v_flagged_from IS NOT NULL AND v_flagged_from <> p_dropped_event_id) THEN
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

COMMENT ON FUNCTION __SCHEMA__.wh_settle_refused_rewind(UUID, TEXT, UUID, UUID[], BIGINT) IS
'2000 (#3478): finishes a flagged rewind that was refused because the history it needs is gone: clears the cursor''s rewind flag, trigger and flag times and completes the pair''s rows named, in one transaction, leaving its position as it is. A named row other than the dropped event''s stays queued when its event has a body and is of a type the perspective''s association rows name. Writes nothing and returns FALSE when the pair has no cursor, when its generation is not p_generation (NULL names none), or when it is flagged from another event.';
