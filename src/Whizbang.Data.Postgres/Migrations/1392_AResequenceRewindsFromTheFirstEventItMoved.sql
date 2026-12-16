-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1392_AResequenceRewindsFromTheFirstEventItMoved.sql
-- Date: 2026-12-16
-- Description: A received-stream re-sequence rewinds from the earliest event it moved and keeps the snapshots below it
--              (#3134).
--
--              The apply removed every snapshot of the stream and rewound every perspective on it from the stream's first
--              event, even when only its tail moved: a long stream replayed its whole history, and every side effect of
--              that replay, to fix its last few events. Every slot below the lowest slot the re-sequence moved holds the
--              event it held, so a fold below it is still the replay's fold, as a fill already reasons
--              (ReceivedStreamOrder.FirstSlotTheFillChanges, #2571).
--
--                wh_resequence_stream_by_rule   (last word 1352, copied whole) the delta: the rewind's trigger is the
--                                 event the re-sequence put at the lowest slot it moved (1352's change point), queued
--                                 at that version; only the snapshots at that version or above, or with no version, are
--                                 removed; a cursor already flagged from a lower version keeps its trigger, as
--                                 _wh_rewind_perspectives_from does; and a plan that moves no event removes and rewinds
--                                 nothing
--
--              Cost: unchanged; the snapshot delete gains a version bound.
--
--              Rolling deploys: the name and arguments are unchanged, so every instance applies through the one
--              definition.
--
--              Number 1392: reserved for this change (#3134).
--
-- Reversal: reversible (the down file restores 1352's definition)
-- Dependencies: 1352 (wh_resequence_stream_by_rule)
-- Objects: wh_resequence_stream_by_rule (last word 1352)
-- Constants: the double-underscore tokens in this file (for example __PRIORITY_BACKGROUND__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_resequence_stream_by_rule: 1352's, rewinding from the lowest slot it moved and keeping the snapshots below (1392).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/infrastructure/resequencing-received-streams#what-a-re-sequence-changes</docs>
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
  v_trigger UUID;
  v_trigger_version BIGINT;
  -- 1352 (#3028 I3): the event the re-sequence put at the lowest of the moved slots: where the history changed, and
  -- 1392 (#3134) where the rewind starts.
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
  SELECT p.event_id, p.to_version INTO v_changed, v_trigger_version
  FROM unnest(p_event_ids, p_from_versions, p_to_versions) AS p(event_id, from_version, to_version)
  WHERE p.from_version <> p.to_version
  ORDER BY p.to_version ASC
  LIMIT 1;

  -- 1392 (#3134): a plan that moves no event changed no fold: nothing is invalidated and nothing rewound.
  IF v_changed IS NULL THEN
    RETURN QUERY SELECT 'resequenced'::TEXT, 0, 0;
    RETURN;
  END IF;
  v_trigger := v_changed;

  -- 1392 (#3134): a snapshot at the first moved slot or above holds a fold in the old order; one that records no version
  -- cannot say, so it goes too. A snapshot below it folds what the replay still folds there, and is kept.
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn
  WHERE sn.stream_id = p_stream_id
    AND (sn.snapshot_version IS NULL OR sn.snapshot_version >= v_trigger_version);
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  WITH targets AS (
    -- 1392 (#3134): a cursor already flagged from a lower version replays this one too, so it keeps its trigger, read at
    -- the version the renumber left it (a trigger the re-sequence moved is at the first moved slot or above).
    SELECT c.stream_id, c.perspective_name,
           (c.status & 32) <> 0 AND held.version IS NOT NULL AND held.version < v_trigger_version AS keeps_held,
           held.event_id AS held_trigger, held.version AS held_version
    FROM __SCHEMA__.wh_perspective_cursors c
    LEFT JOIN __SCHEMA__.wh_event_store held
      ON held.event_id = c.rewind_trigger_event_id AND held.stream_id = c.stream_id
    WHERE c.stream_id = p_stream_id
      AND c.perspective_name <> '__collective__'
  ),
  flagged AS (
    UPDATE __SCHEMA__.wh_perspective_cursors c
    SET status = c.status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = CASE WHEN t.keeps_held THEN t.held_trigger ELSE v_trigger END,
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
      CASE WHEN t.keeps_held THEN t.held_version ELSE v_trigger_version END AS trigger_version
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
'#1629: stores each named event of p_stream_id at its new version (a permutation of the versions they hold, else 22023), under the stream''s lock, when every one is still at its planned old version (else ''changed'' and nothing written). 1392 (#3134): removes the stream''s snapshots at the lowest moved version or above (or with no version) and flags every cursor but the collective sink''s RewindRequired at the event now at that version, queuing that trigger, so its perspectives replay from the first event the re-sequence moved and keep the snapshots below it; a cursor already flagged from a lower version keeps its trigger; a plan that moves no event removes and rewinds nothing. 922 (#2800): the queued work of each moved event, and the trigger, carry their new versions. 1203 (#2994): a plan made by another stream order rule (p_rule) than the one in force is not applied: ''rule_changed'' and nothing written. 1352 (#3028 I3): the cursor records the lowest moved slot as where the history changed.';
