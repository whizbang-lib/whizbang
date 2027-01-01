-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2003_ARewindOverDeclinedEventsIsSettled.sql
-- Date: 2027-01-01
-- Description: A flagged rewind whose events were all declined is finished (#2837).
--
--              A rewind that found nothing to apply is settled unless the store holds an event of a type the perspective's
--              association rows name (1881), which is then one stored meanwhile, or one only a newer instance reads. Those
--              rows also name what a converter turns into a type the perspective applies, and the converter can decline
--              every event there is. The rewind was then held open for events already judged, and its rows were leased again
--              without end. So was one over events another local type stands for.
--
--                wh_settle_empty_rewind  (last word 1881) takes the type names the asking instance reads as another type, and
--                                 the stream's version when its replay began. An event of such a type up to that version does
--                                 not hold the rewind open; one stored after it, or of any other type, does.
--
--              Cost: one more read of the stream from the trigger, only when the first one found an event and the instance
--              named what it judged.
--
--              Rolling deploys: an older instance passes neither, and the answer is 1881's. 1882's repair does not either.
--
-- Reversal: reversible (the down file restores 1881's function whole)
-- Dependencies: 1881 (the function, copied whole with the change above), 660 (wh_rewind_reap_floor)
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Settle_WhenTheReplayJudgedTheEventsItReadsAsAnother_IsDone_UnlessThereIsMoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_settle_empty_rewind(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_trigger_event_id UUID,
  p_event_work_ids UUID[],
  p_generation BIGINT,
  -- 2003 (#2837): the type names the asking instance reads as another type, and the version its replay read through.
  p_read_as_another TEXT[] DEFAULT NULL,
  p_read_through BIGINT DEFAULT NULL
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
  )
  -- 2003: unless all there is was judged by the replay: an event of a type it reads as another, which a converter declined
  -- or another local type took, stored before the replay began. The rule is the floor's (660), for what is left.
  AND (p_read_through IS NULL OR EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store f
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = f.stream_id AND es.version >= f.version
    WHERE f.event_id = v_from
      AND NOT (es.version <= p_read_through AND es.event_type = ANY(COALESCE(p_read_as_another, ARRAY[]::TEXT[])))
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body b WHERE b.event_id = es.event_id)
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_message_associations ma
        WHERE ma.target_name = p_perspective_name
          AND ma.association_type = __CATEGORY_PERSPECTIVE__
          AND ma.normalized_message_type = es.event_type)
  )) THEN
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

COMMENT ON FUNCTION __SCHEMA__.wh_settle_empty_rewind(UUID, TEXT, UUID, UUID[], BIGINT, TEXT[], BIGINT) IS
'1881 (#3464): finishes a flagged rewind whose replay found nothing to apply: clears the cursor''s rewind flag, trigger and flag times and completes the pair''s rows named, in one transaction, leaving its position as it is. Writes nothing and returns FALSE when the pair has no cursor, when its generation is not p_generation (NULL names none), or when the store holds an event at or after the trigger or a named row''s event that the perspective''s association rows name and that has a body. 2003 (#2837): events of p_read_as_another up to p_read_through were judged by the replay and do not hold it open.';
