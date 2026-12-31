-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1882_RewindsWithNothingToReplayAreSettled.sql
-- Date: 2026-12-31
-- Description: The rewinds already flagged with nothing to replay are settled, once per database (#3464).
--
--              660 repaired such cursors once, and a re-sequence flagged more after it (before 1880). Each was replayed on
--              every lease without end.
--
--                _wh_settle_rewinds_with_nothing_to_replay  new, run once by this migration (gated on the
--                                 empty_rewinds_settled setting, which records what it did): every flagged cursor whose
--                                 perspective reads nothing at or after the trigger (wh_rewind_reap_floor, 660) is settled
--                                 with its pending rows by wh_settle_empty_rewind (1881), the rule the worker settles one
--                                 by. A cursor whose trigger the store does not hold is left to the worker, as 660 left
--                                 it; so is one with a pending row its perspective reads. It raises a NOTICE with the count.
--
--              Locks: every row, then every cursor, each in (stream, perspective, event) order, before any is settled: the
--              order of the completion flush of a worker running meanwhile (1710).
--
--              Cost: the flagged cursors are read by their partial index (916); each one's stream is walked from its
--              trigger.
--
--              Number 1882: reserved for this change (#3464).
--
-- Reversal: reversible (the function and its setting are dropped; what it settled is not restored, since each was a rewind
--           that could apply nothing)
-- Dependencies: 1881 (wh_settle_empty_rewind), 660 (wh_rewind_reap_floor)
-- Objects: _wh_settle_rewinds_with_nothing_to_replay
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_settle_rewinds_with_nothing_to_replay');
-- <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Repair_ClearsTheCursorsWithNothingToReplay_LeavesTheRest_AndRunsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.EmptyReplayLoop.cs:AnUpgrade_FinishesTheRewindsWithNothingToReplay_ThatTheEarlierRepairDidNotSeeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.cs:Repair_RanWithTheMigrations_AndLeftItsRecordAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_settle_rewinds_with_nothing_to_replay() RETURNS INTEGER AS $$
DECLARE
  v_streams UUID[];
  v_names TEXT[];
  v_triggers UUID[];
  v_settled INTEGER := 0;
  v_pair RECORD;
BEGIN
  -- Claimed first, in the migration's transaction: a failure rolls the claim back with the work.
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description)
  VALUES ('empty_rewinds_settled', 'true', 'boolean', '1882 (#3464): the rewinds already flagged with nothing to replay have been settled.')
  ON CONFLICT (setting_key) DO NOTHING;
  IF NOT FOUND THEN
    RETURN 0;
  END IF;

  SELECT array_agg(c.stream_id), array_agg(c.perspective_name::TEXT), array_agg(c.rewind_trigger_event_id)
  INTO v_streams, v_names, v_triggers
  FROM __SCHEMA__.wh_perspective_cursors c
  WHERE (c.status & 32) = 32  -- RewindRequired flag (1 << 5)
    AND c.rewind_trigger_event_id IS NOT NULL
    AND c.perspective_name <> '__collective__';

  SELECT array_agg(f.stream_id), array_agg(f.perspective_name), array_agg(f.asked_trigger_event_id)
  INTO v_streams, v_names, v_triggers
  FROM __SCHEMA__.wh_rewind_reap_floor(v_streams, v_names, v_triggers) f
  WHERE f.trigger_event_id IS NULL;

  PERFORM 1
  FROM __SCHEMA__.wh_perspective_events pe
  JOIN unnest(v_streams, v_names) AS r(sid, pname) ON r.sid = pe.stream_id AND r.pname = pe.perspective_name
  WHERE pe.processed_at IS NULL
  ORDER BY pe.stream_id, pe.perspective_name, pe.event_id
  FOR UPDATE OF pe;
  PERFORM 1
  FROM __SCHEMA__.wh_perspective_cursors c
  JOIN unnest(v_streams, v_names) AS r(sid, pname) ON r.sid = c.stream_id AND r.pname = c.perspective_name
  ORDER BY c.stream_id, c.perspective_name
  FOR UPDATE OF c;

  FOR v_pair IN
    SELECT r.sid, r.pname, r.tid,
      ARRAY(
        SELECT pe.event_work_id FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = r.sid AND pe.perspective_name = r.pname AND pe.processed_at IS NULL) AS work_ids
    FROM unnest(v_streams, v_names, v_triggers) AS r(sid, pname, tid)
    ORDER BY r.sid, r.pname
  LOOP
    IF __SCHEMA__.wh_settle_empty_rewind(v_pair.sid, v_pair.pname, v_pair.tid, v_pair.work_ids, NULL) THEN
      v_settled := v_settled + 1;
    END IF;
  END LOOP;

  UPDATE __SCHEMA__.wh_settings
  SET description = format('1882 (#3464): the rewinds already flagged with nothing to replay have been settled: %s cursor(s) cleared with their queued rows.', v_settled)
  WHERE setting_key = 'empty_rewinds_settled';
  RAISE NOTICE '1882 (#3464): % rewind(s) with nothing to replay settled with their queued rows', v_settled;
  RETURN v_settled;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_settle_rewinds_with_nothing_to_replay() IS
'1882 (#3464), once per database (the empty_rewinds_settled setting): every flagged perspective cursor whose perspective reads nothing at or after its trigger is settled with its pending rows (wh_settle_empty_rewind). Returns how many, and raises it as a NOTICE.';

SELECT __SCHEMA__._wh_settle_rewinds_with_nothing_to_replay();
