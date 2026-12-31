-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1880_AResequenceRewindsOnlyWhatReadsAMovedEvent.sql
-- Date: 2026-12-31
-- Description: A received-stream re-sequence rewinds a perspective only from an event it reads, at or after the first event
--              it moved, and leaves a perspective that reads none of them as it is (#3464).
--
--              The apply flagged every cursor of the stream from the first moved event, whatever its type. A perspective
--              that reads nothing from there on (it once read the stream's types and was changed to read others, so its
--              cursor remained) was flagged for a replay with nothing to replay, which nothing then ended. Every other
--              declaration has floored its trigger since 660 (wh_rewind_reap_floor); this one did not.
--
--                _wh_resequence_rewinds  new: the perspectives of each stream, by its cursors and its snapshots, that read
--                                 an event at or after the stream's first moved version, each with the first it reads
--                                 (660's floor). The apply and the dry run (PostgresReceivedStreamResequencer) both read
--                                 it, so a dry run counts what a run rewinds. A re-sequence only permutes the events from
--                                 the first moved version on, so the answer is the same before and after the renumber but
--                                 for which event comes first.
--                wh_resequence_stream_by_rule   (last word 1392, copied whole) the delta: the cursors and snapshots it
--                                 touches are those perspectives', and each trigger is that perspective's floor, queued at
--                                 its own version. The snapshots of a perspective it skips stay: no event it reads moved.
--
--              Cost: one floor walk per perspective of a stream that is re-sequenced, as every declaration makes.
--
--              Rolling deploys: the name and arguments are unchanged, so every instance applies through the one definition;
--              an older instance's dry run counts every cursor, as before.
--
--              Number 1880: reserved for this change (#3464).
--
-- Reversal: reversible (the down file restores 1392's definition and drops the helper)
-- Dependencies: 1392 (wh_resequence_stream_by_rule), 660 (wh_rewind_reap_floor)
-- Objects: _wh_resequence_rewinds, wh_resequence_stream_by_rule (last word 1392)
-- Constants: the double-underscore tokens in this file (for example __PRIORITY_BACKGROUND__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_resequence_rewinds');
-- <docs>operations/infrastructure/resequencing-received-streams#what-a-re-sequence-changes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.ReadFloor.cs:Resequence_APerspectiveThatReadsNothingFromTheFirstMovedEvent_IsLeftAsItIs_WithItsSnapshotsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.ReadFloor.cs:Resequence_APerspectiveThatReadsOnlyALaterEvent_RewindsFromItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_resequence_rewinds(
  p_stream_ids UUID[],
  p_first_moved_versions BIGINT[]
) RETURNS TABLE(stream_id UUID, perspective_name TEXT, trigger_event_id UUID, trigger_version BIGINT) AS $$
  WITH moved AS (
    SELECT m.sid, es.event_id
    FROM unnest(p_stream_ids, p_first_moved_versions) AS m(sid, first_moved)
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = m.sid AND es.version = m.first_moved
  ),
  pairs AS (
    SELECT m.sid, c.perspective_name::TEXT AS pname, m.event_id
    FROM moved m
    JOIN __SCHEMA__.wh_perspective_cursors c ON c.stream_id = m.sid
    UNION
    SELECT m.sid, sn.perspective_name::TEXT, m.event_id
    FROM moved m
    JOIN __SCHEMA__.wh_perspective_snapshots sn ON sn.stream_id = m.sid
  ),
  asked AS (
    SELECT array_agg(p.sid ORDER BY p.sid, p.pname) AS sids,
           array_agg(p.pname ORDER BY p.sid, p.pname) AS pnames,
           array_agg(p.event_id ORDER BY p.sid, p.pname) AS events
    FROM pairs p
    WHERE p.pname <> '__collective__'
  )
  SELECT f.stream_id, f.perspective_name, f.trigger_event_id, es.version::BIGINT
  FROM asked a
  CROSS JOIN LATERAL __SCHEMA__.wh_rewind_reap_floor(a.sids, a.pnames, a.events) f
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = f.trigger_event_id AND es.stream_id = f.stream_id
  ORDER BY f.stream_id, f.perspective_name;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_resequence_rewinds(UUID[], BIGINT[]) IS
'1880 (#3464): for each stream and the lowest version a re-sequence moves on it, the perspectives (by the stream''s cursors and snapshots, the collective sink''s excepted) that read an event with a body at or after that version, each with the first it reads and its version. A perspective not returned has nothing to replay there.';

-- ---------------------------------------------------------------------------------------------
-- wh_resequence_stream_by_rule: 1392's, for the perspectives that read a moved or later event, each from the first (1880).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/infrastructure/resequencing-received-streams#what-a-re-sequence-changes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReapedBodyBatchIsolationTests.EmptyReplayLoop.cs:AResequence_OfAStreamAPerspectiveReadsNothingOf_LeavesItsCursor_AndRewindsAPerspectiveThatReadsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.ReadFloor.cs:Resequence_APerspectiveThatReadsNothingFromTheFirstMovedEvent_IsLeftAsItIs_WithItsSnapshotsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.ReadFloor.cs:Resequence_APerspectiveThatReadsOnlyALaterEvent_RewindsFromItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.ReadFloor.cs:Resequence_AStreamNoPerspectiveReadsAnyMore_IsReordered_AndRewindsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.RewindScope.cs:Resequence_ATailOnlyMove_KeepsTheSnapshotsBelowTheFirstMovedEvent_AndRewindsFromItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.RewindScope.cs:Resequence_AMoveAtTheStreamsStart_StillRewindsFromTheStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.RewindScope.cs:Resequence_ACursorFlaggedBelowTheFirstMovedEvent_KeepsItsTrigger_AndOneFlaggedAboveItTakesTheNewOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.RewindScope.cs:Apply_APlanThatMovesNoEvent_RemovesNoSnapshot_AndRewindsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_RewindsEveryPerspectiveOfTheStreamFromItsStart_AndLeavesTheCollectiveSinkAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_APlanTheStreamNoLongerMatches_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_APlanThatIsNotAPermutationOfItsVersions_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_ACompletionThatRacesTheFlag_LeavesTheRewindAskedForAsync</tests>
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:AReSequence_RecordsTheLowestSlotItMoved_AsWhereTheHistoryChangedAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkStreamVersionSqlTests.cs:TheResequence_MovesTheQueuedCopies_WithTheVersionsItRenumbersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/QueuedPerspectiveWorkCarriesItsStreamVersionGuardTests.cs:EveryFunctionThatQueuesPerspectiveWork_WritesItsEventsStreamVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/QueuedPerspectiveWorkCarriesItsStreamVersionGuardTests.cs:EveryFunctionThatRenumbersEvents_KeepsTheQueuedCopiesOfTheirVersionsAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.VersionFirst.cs:Apply_APlanMadeByAnotherRuleThanTheOneInForce_ChangesNothing_SoAMixedFleetStoresOneOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_resequence_stream_by_rule(
  p_stream_id UUID,
  p_event_ids UUID[],
  p_from_versions INTEGER[],
  p_to_versions INTEGER[],
  p_now TIMESTAMPTZ,
  -- 1203 (#2994): the stream order rule the caller planned by.
  p_rule INTEGER
) RETURNS TABLE(outcome TEXT, perspectives_rewound INTEGER, snapshots_removed INTEGER) AS $$
DECLARE
  v_count INTEGER := COALESCE(array_length(p_event_ids, 1), 0);
  v_matched INTEGER;
  v_snapshots INTEGER;
  v_rewound INTEGER;
  v_first_moved BIGINT;
  -- 1880 (#3464): the perspectives that read an event at or after the first moved one, each with the first it reads.
  v_names TEXT[];
  v_floors UUID[];
  v_floor_versions BIGINT[];
  -- 1352 (#3028 I3): the event the re-sequence put at the lowest of the moved slots: where the history changed.
  v_changed UUID;
BEGIN
  IF v_count = 0
     OR COALESCE(array_length(p_from_versions, 1), 0) <> v_count
     OR COALESCE(array_length(p_to_versions, 1), 0) <> v_count
     OR (SELECT count(DISTINCT e) FROM unnest(p_event_ids) AS e) <> v_count
     OR (SELECT array_agg(v ORDER BY v ASC) FROM unnest(p_from_versions) AS v)
        IS DISTINCT FROM (SELECT array_agg(v ORDER BY v ASC) FROM unnest(p_to_versions) AS v) THEN
    RAISE EXCEPTION 'wh_resequence_stream: the plan for stream % is not a permutation of the versions its events hold', p_stream_id
      USING ERRCODE = '22023';
  END IF;

  -- The emit chains' lock (re-entrant when the caller already took it), so no append numbers the stream meanwhile.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  -- 1203 (#2994): a plan made by another rule than the one in force is not applied. An instance of an earlier release
  -- plans by rule 1 (wh_resequence_stream below); once rule 2 is in force its plan would store the stream back in the
  -- order rule 2 repaired, and the two would rewind each other's streams for good. Read under the stream's lock, so the
  -- rule cannot change between the check and the renumber for this stream.
  IF p_rule IS DISTINCT FROM __SCHEMA__.wh_stream_order_rule() THEN
    RETURN QUERY SELECT 'rule_changed'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- Every named event must still be where the plan read it; the rows are locked for the renumber.
  SELECT count(*) INTO v_matched
  FROM (
    SELECT es.event_id
    FROM __SCHEMA__.wh_event_store es
    JOIN unnest(p_event_ids, p_from_versions) AS p(event_id, from_version)
      ON p.event_id = es.event_id AND es.version = p.from_version
    WHERE es.stream_id = p_stream_id
    FOR UPDATE OF es
  ) AS held;
  IF v_matched <> v_count THEN
    RETURN QUERY SELECT 'changed'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- Through negatives below zero (a stream may start at version 0), so no intermediate row meets another's version.
  UPDATE __SCHEMA__.wh_event_store es
  SET version = -(es.version + 1)
  WHERE es.stream_id = p_stream_id AND es.event_id = ANY(p_event_ids);

  UPDATE __SCHEMA__.wh_event_store es
  SET version = p.to_version
  FROM unnest(p_event_ids, p_to_versions) AS p(event_id, to_version)
  WHERE es.stream_id = p_stream_id AND es.event_id = p.event_id;

  -- 922 (#2800): the queued work of each moved event follows it, or the claim orders the stream by the old versions.
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET stream_version = p.to_version
  FROM unnest(p_event_ids, p_to_versions) AS p(event_id, to_version)
  WHERE pe.stream_id = p_stream_id AND pe.event_id = p.event_id;

  -- 1392 (#3134): the lowest slot the re-sequence moved, and the event it put there. Every slot below it holds the event
  -- it held, so a fold below it is still the replay's fold: the rewind starts there, as a fill's does (#2571), and the
  -- snapshots below it stay. It is also where the history changed (1352, #3028 I3).
  SELECT p.event_id, p.to_version INTO v_changed, v_first_moved
  FROM unnest(p_event_ids, p_from_versions, p_to_versions) AS p(event_id, from_version, to_version)
  WHERE p.from_version <> p.to_version
  ORDER BY p.to_version ASC
  LIMIT 1;

  -- 1392 (#3134): a plan that moves no event changed no fold: nothing is invalidated and nothing rewound.
  IF v_changed IS NULL THEN
    RETURN QUERY SELECT 'resequenced'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- 1880 (#3464): each perspective's rewind starts at the first event it reads there; one that reads none has nothing to
  -- replay, so its cursor is not flagged, its snapshots stay and nothing is queued for it.
  SELECT array_agg(r.perspective_name), array_agg(r.trigger_event_id), array_agg(r.trigger_version)
  INTO v_names, v_floors, v_floor_versions
  FROM __SCHEMA__._wh_resequence_rewinds(ARRAY[p_stream_id], ARRAY[v_first_moved]) r;
  IF v_names IS NULL THEN
    RETURN QUERY SELECT 'resequenced'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- 1392 (#3134): a snapshot at the first moved slot or above holds a fold in the old order; one that records no version
  -- cannot say, so it goes too. A snapshot below it folds what the replay still folds there, and is kept.
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn
  WHERE sn.stream_id = p_stream_id
    AND sn.perspective_name = ANY(v_names)
    AND (sn.snapshot_version IS NULL OR sn.snapshot_version >= v_first_moved);
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  WITH targets AS (
    -- 1392 (#3134): a cursor already flagged from a lower version replays this one too, so it keeps its trigger, read at
    -- the version the renumber left it (a trigger the re-sequence moved is at the first moved slot or above).
    SELECT c.stream_id, c.perspective_name, r.floor_id, r.floor_version,
           (c.status & 32) <> 0 AND held.version IS NOT NULL AND held.version < v_first_moved AS keeps_held,
           held.event_id AS held_trigger, held.version AS held_version
    FROM unnest(v_names, v_floors, v_floor_versions) AS r(pname, floor_id, floor_version)
    JOIN __SCHEMA__.wh_perspective_cursors c ON c.stream_id = p_stream_id AND c.perspective_name = r.pname
    LEFT JOIN __SCHEMA__.wh_event_store held
      ON held.event_id = c.rewind_trigger_event_id AND held.stream_id = c.stream_id
  ),
  flagged AS (
    UPDATE __SCHEMA__.wh_perspective_cursors c
    SET status = c.status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = CASE WHEN t.keeps_held THEN t.held_trigger ELSE t.floor_id END,
        -- 1352 (#3028 I3): the history changed at the lowest moved slot, or earlier where a flag still set says so.
        history_changed_at = CASE
          WHEN (c.status & 32) = 0 OR c.history_changed_at IS NULL THEN v_changed
          WHEN (SELECT h.version FROM __SCHEMA__.wh_event_store h WHERE h.event_id = v_changed) < COALESCE(
                 (SELECT h.version FROM __SCHEMA__.wh_event_store h WHERE h.event_id = c.history_changed_at),
                 9223372036854775807)
            THEN v_changed
          ELSE c.history_changed_at
        END,
        rewind_flagged_at = p_now,
        rewind_first_flagged_at = COALESCE(c.rewind_first_flagged_at, p_now),
        replayed_through_commit_sequence = NULL
    FROM targets t
    WHERE c.stream_id = t.stream_id
      AND c.perspective_name = t.perspective_name
    RETURNING c.perspective_name, c.rewind_trigger_event_id AS trigger_id,
      CASE WHEN t.keeps_held THEN t.held_version ELSE t.floor_version END AS trigger_version
  ),
  queued AS (
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority,
      stream_version)
    SELECT gen_random_uuid(), p_stream_id, f.perspective_name, f.trigger_id,
      __SCHEMA__.compute_partition(p_stream_id, 10000), 1, 0, p_now, __PRIORITY_BACKGROUND__, f.trigger_version
    FROM flagged f
    -- A processed row of the trigger (debug mode keeps it) is made pending again; a pending one is left as it is.
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO UPDATE
      SET processed_at = NULL, status = EXCLUDED.status, attempts = 0, error = NULL, failure_reason = NULL,
          instance_id = NULL, lease_expiry = NULL, claimed_at = NULL, scheduled_for = NULL,
          stream_version = EXCLUDED.stream_version
      WHERE __SCHEMA__.wh_perspective_events.processed_at IS NOT NULL
    RETURNING 1
  )
  SELECT count(*) INTO v_rewound FROM flagged;

  RETURN QUERY SELECT 'resequenced'::TEXT, v_rewound, v_snapshots;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_resequence_stream_by_rule(UUID, UUID[], INTEGER[], INTEGER[], TIMESTAMPTZ, INTEGER) IS
'#1629: stores each named event of p_stream_id at its new version (a permutation of the versions they hold, else 22023), under the stream''s lock, when every one is still at its planned old version (else ''changed'' and nothing written). 1880 (#3464): each perspective that reads an event at or after the first moved one (_wh_resequence_rewinds) is flagged RewindRequired from the first it reads, which is queued, and its snapshots at the first moved version or above (or with no version) are removed; one that reads none is left as it is. 1392 (#3134): a rewind starts at the first event the re-sequence moved and keeps the snapshots below it; a cursor already flagged from a lower version keeps its trigger; a plan that moves no event removes and rewinds nothing. 922 (#2800): the queued work of each moved event, and the trigger, carry their new versions. 1203 (#2994): a plan made by another stream order rule (p_rule) than the one in force is not applied: ''rule_changed'' and nothing written. 1352 (#3028 I3): the cursor records the lowest moved slot as where the history changed.';
