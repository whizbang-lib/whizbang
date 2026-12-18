-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1450_AFanOutFollowsTheKeyByCommitOrderAlone.sql
-- Date: 2026-12-16
-- Description: Whether a fan-out follows the point a row took its key is decided by commit sequences alone, by one rule
--              shared with the replay (#3154, from the #3135 audit).
--
--              wh_rewind_row_fan_outs_missed (761) compared a fan-out with the key's event by commit sequence when both
--              carried one and by id otherwise. A derived id keeps its cause's timestamp (#2274), so a rename derived
--              from an older cause that commits after the key sorts before the key's event by id. While the key's event
--              was not stamped yet, the lookup read such a rename as "not after the key" and did not rewind the row; the
--              stamper then numbered the rename after the key's event, and a replay folded it, so the live row and its
--              replay differed. CollectiveReplayStart.Follows (C#) had the same id fallback.
--
--                wh_collective_follows_start   (new) the one SQL rule for "committed after a start", the same as
--                                 CollectiveReplayStart.FollowsStart in C# and held to it by a property test over every
--                                 case: every event follows a start that names no position; an unstamped event follows
--                                 every start (the stamper numbers it after every event it numbered before, 197); a
--                                 stamped event follows a stamped start when its sequence is higher, and never follows a
--                                 start that is not stamped yet. No id is compared.
--                wh_rewind_row_fan_outs_missed   (last word 761, copied whole) the delta: a fan-out follows the key by
--                                 wh_collective_follows_start, the start naming a position when it carries a sequence or
--                                 an event id; the CASE that fell back to ids is gone
--
--              Cost: the same single read as 761 (the event store's (stream_id, version) index on each key's stream and
--              the sink row's unique key); the rule is a STABLE SQL function the planner inlines (STABLE, not IMMUTABLE: an IMMUTABLE function called with constant arguments is evaluated at plan time instead of being inlined, as #3157 measured). No write unless a
--              fan-out was missed. Not on the claim or drain path.
--
--              Rolling deploys: the lookup's name and arguments are unchanged. An instance of an earlier release passes
--              the same arrays; the event ids now only say that a start is named.
--
--              Number 1450: reserved for this change (#3154).
--
-- Reversal: reversible (the down file restores 761's definition and drops wh_collective_follows_start)
-- Dependencies: 761 (wh_rewind_row_fan_outs_missed), 600 (_wh_rewind_perspectives_from), 197 (the stamper's numbering)
-- Objects: wh_collective_follows_start, wh_rewind_row_fan_outs_missed (last word 761)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_collective_follows_start: the one SQL rule for "committed after a start" (#3154).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFollowsStartAgreementTests.cs:FollowsStart_InCSharpAndInSql_AgreeOnEveryCaseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderOneImplementationGuardTests.cs:TheMissedFanOutLookup_ReadsTheOneFollowsRuleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_follows_start(
  p_start_named BOOLEAN,
  p_start_sequence BIGINT,
  p_commit_sequence BIGINT
) RETURNS BOOLEAN AS $$
  SELECT NOT p_start_named
    OR p_commit_sequence IS NULL
    OR COALESCE(p_commit_sequence > p_start_sequence, FALSE)
$$ LANGUAGE sql STABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__.wh_collective_follows_start(BOOLEAN, BIGINT, BIGINT) IS
'1450 (#3154): whether an event with commit sequence p_commit_sequence was committed after a start at p_start_sequence, by commit sequences alone: always when p_start_named is false; always for an unstamped event (numbered after every stamped one); for a stamped event, only past a stamped start. CollectiveReplayStart.FollowsStart is the same rule in C#.';

-- ---------------------------------------------------------------------------------------------
-- wh_rewind_row_fan_outs_missed: copied from its last word (761); "after the key" reads wh_collective_follows_start.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_rewind_row_fan_outs_missed');
-- <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_TheSinkCommitsARenameBetweenTheOrdersReadAndItsWrite_TheOrderIsRewound_AsReplayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_TheRaceWithTheKeyUnstamped_AndARenameDerivedFromAnOlderCause_ComesOutAsItsReplay_OnceStampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutMissedRewindSqlTests.cs:AMissedAppliedFanOut_RewindsTheRow_AndAnyOtherFanOutDoesNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutMissedRewindSqlTests.cs:AKeyWithNoStart_FollowsEveryEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutMissedRewindSqlTests.cs:AKeyTakenAtAnUnstampedEvent_IsFollowedByAnUnstampedFanOut_AndByNoStampedOne_WhateverTheirIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutMissedRewindSqlTests.cs:AStampedKey_IsFollowedByAnUnstampedFanOut_WhoseIdSortsBeforeItAsync</tests>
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
      -- 1450 (#3154): committed after the row took the key, by commit sequences alone (CollectiveReplayStart.FollowsStart).
      AND __SCHEMA__.wh_collective_follows_start(
            k.after_id IS NOT NULL OR k.after_sequence IS NOT NULL, k.after_sequence, es.commit_sequence)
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
'761 (#2622), 1450 (#3154): after a live write of row p_stream_id, rewinds it from p_trigger_event_id when an event of p_event_types on one of p_key_stream_ids, in p_tenant, committed after the matching start (wh_collective_follows_start over p_after_sequences; a start is named by its sequence or its entry in p_after_event_ids), not among p_folded_event_ids, has no pending __collective__ sink row: the sink applied it to no row while the write was in flight. Returns 0 and writes nothing otherwise.';
