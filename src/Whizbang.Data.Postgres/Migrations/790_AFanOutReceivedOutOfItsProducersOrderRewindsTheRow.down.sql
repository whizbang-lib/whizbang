-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 790_AFanOutReceivedOutOfItsProducersOrderRewindsTheRow.sql (#2651): 760's definition of
-- wh_rewind_fan_out_rows_applied_late, copied verbatim.

SELECT __SCHEMA__.drop_all_overloads('wh_rewind_fan_out_rows_applied_late');
-- <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:ARowPastTheFanOut_IsRewoundFromItsFirstEventAfterIt_AndNoOtherRowIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:AnUnstampedFanOut_RewindsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_TheSinkAppliesAnOlderRenameAfterTheOrdersNewerEvent_RewindsTheOrder_AsReplayAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rewind_fan_out_rows_applied_late(
  p_table TEXT,
  p_key_column TEXT,
  p_perspective_name TEXT,
  p_key_stream_id UUID,
  p_tenant TEXT,
  p_event_id UUID,
  p_now TIMESTAMPTZ
) RETURNS INTEGER AS $$
DECLARE
  v_sequence BIGINT;
  v_rows UUID[];
  v_triggers UUID[];
BEGIN
  SELECT es.commit_sequence INTO v_sequence
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = p_event_id;
  -- An event with no commit position cannot be compared with a row's own events; the sink stamps none it applies.
  IF v_sequence IS NULL THEN
    RETURN 0;
  END IF;

  EXECUTE format(
    'SELECT array_agg(r.id ORDER BY r.id), array_agg(t.event_id ORDER BY r.id)
     FROM __SCHEMA__.%I r
     CROSS JOIN LATERAL (
       SELECT es.event_id
       FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = r.id AND es.commit_sequence > $3
       ORDER BY es.version
       LIMIT 1
     ) t
     WHERE r.%I = $1 AND r.scope ->> ''t'' = $2 AND (r.metadata ->> ''CommitSequence'')::bigint > $3',
    p_table, p_key_column)
  INTO v_rows, v_triggers
  USING p_key_stream_id, p_tenant, v_sequence;
  IF v_rows IS NULL THEN
    RETURN 0;
  END IF;

  RETURN __SCHEMA__._wh_rewind_perspectives_from(
    v_rows, array_fill(p_perspective_name, ARRAY[cardinality(v_rows)]), v_triggers, p_now);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_rewind_fan_out_rows_applied_late(TEXT, TEXT, TEXT, UUID, TEXT, UUID, TIMESTAMPTZ) IS
'760 (#2622): after the collective sink applies a fan-out event to the rows of p_table whose p_key_column holds p_key_stream_id in p_tenant, rewinds each of them whose last folded own event (metadata CommitSequence) was committed after the event, from its first own event committed after it, through _wh_rewind_perspectives_from. Returns the rows newly flagged; 0 for an event with no commit sequence.';
