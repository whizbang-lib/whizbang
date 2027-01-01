-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 2003_ARewindOverDeclinedEventsIsSettled.sql (#2837): wh_settle_empty_rewind goes back to its last word (1881).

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
