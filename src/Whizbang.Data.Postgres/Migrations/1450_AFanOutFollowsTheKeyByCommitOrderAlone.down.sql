-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1450_AFanOutFollowsTheKeyByCommitOrderAlone.sql (#3154), reversible: wh_rewind_row_fan_outs_missed
-- goes back to 761's definition, which places a fan-out by id when either side carries no commit sequence, and
-- wh_collective_follows_start is dropped. An instance of this release decides the replay's side in C#, so roll the
-- release back with the schema.
-- Objects: wh_collective_follows_start, wh_rewind_row_fan_outs_missed
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- wh_rewind_row_fan_outs_missed: back to its 761 definition (dropped first, as 761 does), before the rule it reads goes.
SELECT __SCHEMA__.drop_all_overloads('wh_rewind_row_fan_outs_missed');
-- <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_TheSinkCommitsARenameBetweenTheOrdersReadAndItsWrite_TheOrderIsRewound_AsReplayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutMissedRewindSqlTests.cs:AMissedAppliedFanOut_RewindsTheRow_AndAnyOtherFanOutDoesNotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rewind_row_fan_outs_missed(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_trigger_event_id UUID,
  p_tenant TEXT,
  p_event_types TEXT[],
  p_key_stream_ids UUID[],
  p_after_sequences BIGINT[],
  p_after_event_ids UUID[],
  p_folded_event_ids UUID[],
  p_now TIMESTAMPTZ
) RETURNS INTEGER AS $$
BEGIN
  IF NOT EXISTS (
    SELECT 1
    FROM unnest(p_key_stream_ids, p_after_sequences, p_after_event_ids) AS k(sid, after_sequence, after_id)
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = k.sid
    WHERE es.event_type = ANY(p_event_types)
      AND es.scope ->> 't' = p_tenant
      -- Committed after the row took the key: by commit sequence when both carry one, else by id (CollectiveReplayStart).
      AND CASE
            WHEN k.after_sequence IS NOT NULL AND es.commit_sequence IS NOT NULL THEN es.commit_sequence > k.after_sequence
            WHEN k.after_id IS NOT NULL THEN es.event_id > k.after_id
            ELSE TRUE
          END
      AND es.event_id <> ALL(p_folded_event_ids)
      -- Applied by the sink: its sink row is no longer pending. A pending one the sink applies after this write.
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = es.stream_id
          AND pe.perspective_name = '__collective__'
          AND pe.event_id = es.event_id
          AND pe.processed_at IS NULL)
  ) THEN
    RETURN 0;
  END IF;

  -- The race is a row's first write: it runs before the batch's completion creates the row's cursor, and the rewind
  -- flags a cursor. The completion that follows moves the cursor and keeps its flag, as it does for any rewind.
  INSERT INTO __SCHEMA__.wh_perspective_cursors (stream_id, perspective_name, status)
  VALUES (p_stream_id, p_perspective_name, 0)
  ON CONFLICT (stream_id, perspective_name) DO NOTHING;

  RETURN __SCHEMA__._wh_rewind_perspectives_from(
    ARRAY[p_stream_id], ARRAY[p_perspective_name], ARRAY[p_trigger_event_id], p_now);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_rewind_row_fan_outs_missed(UUID, TEXT, UUID, TEXT, TEXT[], UUID[], BIGINT[], UUID[], UUID[], TIMESTAMPTZ) IS
'761 (#2622): after a live write of row p_stream_id, rewinds it from p_trigger_event_id when an event of p_event_types on one of p_key_stream_ids, in p_tenant, committed after the matching start (p_after_sequences, else p_after_event_ids), not among p_folded_event_ids, has no pending __collective__ sink row: the sink applied it to no row while the write was in flight. Returns 0 and writes nothing otherwise.';

DROP FUNCTION IF EXISTS __SCHEMA__.wh_collective_follows_start(BOOLEAN, BIGINT, BIGINT);
