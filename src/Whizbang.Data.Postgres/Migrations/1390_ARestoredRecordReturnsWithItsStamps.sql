-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1390_ARestoredRecordReturnsWithItsStamps.sql
-- Date: 2026-12-15
-- Description: A restore puts back what the archive took from collectives (#3028 addendum A.7 and D4, phase 4 part 2).
--              The records an archive of a whole stream moved out of their tables return when the stream is restored, as
--              they already did at a new generation: each open absence returns at the event it left on and the record's
--              cursor is flagged, so the rewind catches up the applies that passed it while it was away. The stamps kept
--              beside the archive come back to the hot table with the history they are anchored in, at a restore or a new
--              generation.
--
--                _wh_commit_order_mark   (new) where commit order stands: the stamper's sequence, never below the
--                                 highest hot commit sequence, which an archive lowers by taking the newest rows out
--                _wh_collective_return   (last word 1353, copied whole) marks the return there (returned_mark)
--                _wh_return_archived_collective_stamps   (new) moves a record's archived stamps back to the hot table
--                _wh_collective_depart_unrecorded   (new) a returning record moved out before absences existed is
--                                 recorded as having left at the stamping floor, so every stamped apply is pending
--                _wh_collective_return_archived   (last word 1353, copied whole) marks the return where commit order
--                                 stands, and returns a dropped record (kind 3) too,
--                                 making the cursor the Drop policy deleted, flagged for the rewind that remakes the record
--                wh_restore_archived_stream   (last word 1321, copied whole) calls _wh_collective_depart_unrecorded before
--                                 the records go back, then _wh_collective_return_archived and
--                                 _wh_return_archived_collective_stamps once they are back
--                _wh_start_new_generations   (last word 1353, copied whole) calls _wh_collective_depart_unrecorded
--                                 before the records go back and _wh_return_archived_collective_stamps after the return it
--                                 already records
--
--              Cost: one keyed move of the record's archived stamps per restore or new generation, in its transaction.
--
-- Reversal: reversible (the down file puts wh_restore_archived_stream back to 1321, _wh_start_new_generations and
--           _wh_collective_return_archived and _wh_collective_return to 1353 and drops the helpers; stamps already moved back stay in the hot table,
--           which every read covers, and absences recorded stay, as 1353's absences do).
-- Dependencies: 1321 (wh_restore_archived_stream), 1353 (_wh_start_new_generations, _wh_collective_return_archived),
--               1361 (wh_collective_stamps_archive)
-- Objects: _wh_commit_order_mark, _wh_collective_return (last word 1353), _wh_return_archived_collective_stamps,
--          _wh_collective_depart_unrecorded,
--          _wh_collective_return_archived (last word 1353), wh_restore_archived_stream (last word 1321),
--          _wh_start_new_generations (last word 1353)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_commit_order_mark');

-- Where commit order stands (#3028 A.7, D12): the commit-order stamper's sequence, which hands out every commit sequence,
-- never lower than the highest a hot row holds. A return is marked here, not at the highest commit sequence the hot rows
-- still hold: an archive takes a stream's rows out of the hot store, the newest among them, so that maximum understates
-- where the store is, and a collective archived before the return would sit above it and be passed over. The sequence can
-- run ahead of what is committed (a stamp in flight); that only counts as before the return a collective whose apply must
-- still have passed the record, with no stamp on it, to be pending at all.
-- The marks err in opposite directions, and must not be unified: a return mark must err HIGH (this one), a departure mark
-- (left_mark, _wh_collective_depart) must err LOW and stays the hot maximum. A departure marked at the sequence would sit
-- above an apply committing just after the departure with a lower sequence, which would then never be caught up.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:AReturn_IsMarkedWhereCommitOrderStands_SoACollectiveArchivedBeforeItIsPendingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H47_APendingAppliesCollectiveStreamArchivedWhole_ReadThroughTheArchive_DeletionRefusedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_commit_order_mark()
RETURNS BIGINT AS $$
  SELECT GREATEST(
    (SELECT CASE WHEN s.is_called THEN s.last_value ELSE 0 END FROM __SCHEMA__.wh_commit_seq s),
    (SELECT COALESCE(max(e.commit_sequence), 0) FROM __SCHEMA__.wh_event_store e));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_commit_order_mark() IS
  'Issue #3028 (A.7): where commit order stands: the commit-order stamper''s sequence, never below the highest hot commit '
  'sequence. A return is marked here, so a collective archived before it is not passed over.';

-- _wh_collective_return: last word 1353, copied whole, marking the return where commit order stands.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:AReturn_IsMarkedWhereCommitOrderStands_SoACollectiveArchivedBeforeItIsPendingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_return(
  p_model TEXT, p_row UUID, p_return_event UUID, p_perspective TEXT
) RETURNS BIGINT AS $$
DECLARE
  v_id BIGINT;
  v_event UUID;
BEGIN
  -- A return event: the record came back in place (an undelete). None: the record was made again where it had been away
  -- from its table (archived, dropped or evicted, H38), and it comes back at the event it left on, before what woke it.
  UPDATE __SCHEMA__.wh_collective_absences a
  SET returned_mark = __SCHEMA__._wh_commit_order_mark(),  -- 1390: where commit order stands, archived rows included
      return_event_id = COALESCE(p_return_event, a.left_event_id)
  WHERE a.model_name = p_model AND a.row_id = p_row AND a.returned_mark IS NULL
    AND (p_return_event IS NOT NULL OR (a.kind <> 1 AND a.left_event_id IS NOT NULL))
  RETURNING a.absence_id, a.return_event_id INTO v_id, v_event;
  IF v_id IS NOT NULL AND p_perspective IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_collective_flag_return(p_row, p_perspective, v_event);
  END IF;
  RETURN v_id;
END;
$$ LANGUAGE plpgsql;

SELECT __SCHEMA__.drop_all_overloads('_wh_return_archived_collective_stamps');

-- Moves p_stream_id's stamps kept beside the archive (wh_collective_stamps_archive) back to the hot table, keyed as they
-- were, when its records come back: a restore, or a new generation of a stream archived whole (#3028 D4). A stamp the hot
-- table already holds under the same key wins. Reached by the stamps' primary key range of the record. Returns how many
-- moved.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:ARestore_ReturnsTheRecordsTheArchiveMovedOut_AndBringsTheirStampsBackHotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:ANewGeneration_BringsTheArchivedStampsBackHotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_return_archived_collective_stamps(p_stream_id UUID)
RETURNS BIGINT AS $$
DECLARE
  v_moved BIGINT;
BEGIN
  WITH moved AS (
    DELETE FROM __SCHEMA__.wh_collective_stamps_archive a
    USING __SCHEMA__.wh_collective_models m
    WHERE a.model_key = m.model_key AND a.row_id = p_stream_id
    RETURNING a.model_key, a.row_id, a.life_id, a.apply_id, a.seq, a.anchor_event_id, a.anchor_commit_sequence
  ), back AS (
    INSERT INTO __SCHEMA__.wh_collective_stamps
      (model_key, row_id, life_id, apply_id, seq, anchor_event_id, anchor_commit_sequence)
    SELECT mv.model_key, mv.row_id, mv.life_id, mv.apply_id, mv.seq, mv.anchor_event_id, mv.anchor_commit_sequence FROM moved mv
    ON CONFLICT (model_key, row_id, life_id, apply_id) DO NOTHING
  )
  SELECT count(*) INTO v_moved FROM moved;
  RETURN v_moved;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_return_archived_collective_stamps(UUID) IS
  'Issue #3028 D4: moves a record''s stamps kept beside the archive back to the hot table when its records come back.';

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_depart_unrecorded');

-- A record its archive moved out before absence records existed has none (#3028 addendum A.7): at its return it is
-- recorded as having left at the stamping floor (left_mark 0, before every stamped apply), so every stamped apply that ran
-- while it was away is pending at the return. Only a record of a registered, not retired, collective model, with no open
-- absence; its tenant and life are the archived stream's, as a departure at the archive records them. Called with the
-- stream's archived rows still in place, before they go back. Returns how many it recorded.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:ARestoredRecordWithNoAbsence_ReturnsAsHavingLeftAtTheStampingFloorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H49_RowArchivedBeforeTheUpgrade_RestoredAfterStampedApplies_LeftAtTheStampingFloorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_depart_unrecorded(p_stream_id UUID)
RETURNS INTEGER AS $$
DECLARE
  v_count INTEGER;
BEGIN
  INSERT INTO __SCHEMA__.wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark)
  SELECT DISTINCT r.clr_type_name, p_stream_id,
         COALESCE((SELECT a.event_id FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id ORDER BY a.version LIMIT 1),
                  p_stream_id),
         2::SMALLINT,
         (SELECT l.tenant FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = p_stream_id),
         0
  FROM __SCHEMA__.wh_event_archive_rows ar
  JOIN __SCHEMA__.wh_perspective_registry r ON r.table_name = ar.table_name
  JOIN __SCHEMA__.wh_collective_models m ON m.model_name = r.clr_type_name AND m.retired_at IS NULL
  WHERE ar.stream_id = p_stream_id
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_collective_absences x
      WHERE x.model_name = r.clr_type_name AND x.row_id = p_stream_id AND x.returned_mark IS NULL);
  GET DIAGNOSTICS v_count = ROW_COUNT;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_depart_unrecorded(UUID) IS
  'Issue #3028 (A.7): records, for a returning stream''s archived records that have no absence (moved out before absences '
  'existed), an absence that left at the stamping floor, so every stamped apply is pending at the return.';

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_return_archived');

-- _wh_collective_return_archived: last word 1353, copied whole; 1390 returns a dropped record (kind 3) too, making its
-- cursor again. The return of a stream's records whose archive moved them out of their tables and has put them back (#3028 addendum
-- A.7, kind 2): each open absence returns at the event it left on (else the stream's last event, archived or stored),
-- and the cursor of each of the record's perspectives is flagged for the catch-up. A live cursor is flagged as a return flags it; one the
-- archive parked is flagged where it is parked (it names an archived event, which a live cursor cannot), and a perspective
-- resuming from it (wh_perspective_resume_cursors) rewinds first. A record its table dropped (kind 3) is made again by
-- its perspective's run, which records its return then (_wh_collective_return). Returns how many records returned.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:ReturnArchived_ReturnsTheMovedRecords_AtTheLastArchivedEvent_WithTheParkedCursorFlaggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:ARestoreUnderDrop_ReturnsTheDroppedRecord_WithACursorFlaggedForItsCatchUpAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_return_archived(p_stream_id UUID)
RETURNS INTEGER AS $$
DECLARE
  v_event UUID;
  v_names TEXT[];
  v_absence RECORD;
  v_count INTEGER := 0;
BEGIN
  -- The stream's last event: still in the archive for a new generation, back in the hot store after a restore. A record
  -- returns at the event it left on, which is that event unless the absence recorded none.
  SELECT x.event_id INTO v_event FROM (
    (SELECT a.event_id, 0 AS pick FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id ORDER BY a.version DESC LIMIT 1)
    UNION ALL
    (SELECT e.event_id, 1 FROM __SCHEMA__.wh_event_store e WHERE e.stream_id = p_stream_id ORDER BY e.version DESC LIMIT 1)) x
  ORDER BY x.pick LIMIT 1;
  FOR v_absence IN
    UPDATE __SCHEMA__.wh_collective_absences a
    SET returned_mark = __SCHEMA__._wh_commit_order_mark(),  -- where commit order stands, archived rows included
        return_event_id = COALESCE(a.left_event_id, v_event)
    WHERE a.row_id = p_stream_id AND a.returned_mark IS NULL AND a.kind IN (2, 3)
      AND COALESCE(a.left_event_id, v_event) IS NOT NULL
    RETURNING a.model_name, a.return_event_id
  LOOP
    v_count := v_count + 1;
    SELECT array_agg(DISTINCT n.perspective_name) INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    WHERE r.clr_type_name = v_absence.model_name;
    -- 1390: every perspective of the model whose cursor is not parked is flagged where it is, and one whose cursor went
    -- with a dropped record (Drop deletes the parked cursors) is made again at the return point.
    PERFORM __SCHEMA__._wh_collective_flag_return(p_stream_id, n.perspective_name, v_absence.return_event_id)
    FROM unnest(v_names) AS n(perspective_name)
    WHERE NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_archive_cursors p
      WHERE p.stream_id = p_stream_id AND p.perspective_name = n.perspective_name);
    UPDATE __SCHEMA__.wh_event_archive_cursors p
    SET cursor_row = p.cursor_row || jsonb_build_object(
          'status', COALESCE((p.cursor_row ->> 'status')::INTEGER, 0) | 32,  -- RewindRequired flag (1 << 5)
          'rewind_trigger_event_id', CASE
            WHEN COALESCE((p.cursor_row ->> 'status')::INTEGER, 0) & 32 <> 0 AND p.cursor_row ->> 'rewind_trigger_event_id' IS NOT NULL
              THEN p.cursor_row -> 'rewind_trigger_event_id'
            ELSE to_jsonb(v_absence.return_event_id) END,
          'rewind_flagged_at', NOW(),
          'rewind_first_flagged_at', COALESCE(NULLIF(p.cursor_row -> 'rewind_first_flagged_at', 'null'::jsonb), to_jsonb(NOW())),
          'catch_up_pending', TRUE)
    WHERE p.stream_id = p_stream_id AND p.perspective_name = ANY(v_names)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = p.stream_id AND c.perspective_name = p.perspective_name);
  END LOOP;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

-- wh_restore_archived_stream: last word 1321, copied whole, returning the records and their stamps.
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs:ARestoredArchivedStream_NamesItsSubjectsAgain_SoTheCascadeReachesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:Restore_OfAStreamArchivedAcrossTheCarryBoundary_GivesBackTheBucketsThatCarried_AndFoldsBackOnlyTheShortOneAsync</tests>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionCategorySqlTests.cs:ARestoredEvent_IsComparedLikeAHotOneAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:ArchiveRestore_OfAStreamArchivedBeforeCutsCarried_RecordsOnlyItsTypes_AboveTheSealedEndTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRewriteTests.cs:RestoringAnArchivedStreamOfATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync</tests>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:ARestore_ReturnsTheRecordsTheArchiveMovedOut_AndBringsTheirStampsBackHotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingRetentionTests.cs:H27_RowArchivedAndRestored_UnderArchiveOrDrop_BothCatchUpAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_restore_archived_stream(p_stream_id UUID)
RETURNS TABLE(restore_status TEXT, events_restored BIGINT, origin_generation BIGINT) AS $$
DECLARE
  v_legacy BOOLEAN;   -- 460: restoring a stream archived before cuts carried
  v_folded UUID[];    -- 1321 (#3074): the restored events whose bucket carried nothing, folded back in
  v_generation BIGINT;
  v_ids UUID[];
  v_lanes UUID[];
  v_mins BIGINT[];
  v_maxs BIGINT[];
  v_i INTEGER;
  v_bytes BIGINT;
  v_hot_bytes BIGINT;
  v_type TEXT;
  v_tenant TEXT;
  v_first_at TIMESTAMPTZ;
  v_bucket TIMESTAMPTZ;
  v_last BIGINT;
  v_rewritten_types TEXT[];   -- 1253 (#3046): the types the restore folds back in
  c_flag_ephemeral CONSTANT INTEGER := 8;
  c_flag_at_most_once CONSTANT INTEGER := 32;
  c_flags_off_the_ledger CONSTANT INTEGER := 24;  -- ephemeral (8) or a compaction origin (16): no ledger row (260)
BEGIN
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id) THEN
    -- 271 (#1738): a stream that is not archived any more (a concurrent restore put it back first) completes its restore
    -- request too, so a second restore of one stream ends the same way as the first. A tombstone whose archive was
    -- deleted is still Archived: nothing completes, and the caller reports the request Failed.
    IF NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = p_stream_id AND l.state = 'Archived') THEN
      PERFORM __SCHEMA__._wh_complete_archive_restore(p_stream_id);
    END IF;
    RETURN QUERY SELECT 'nothing_archived'::TEXT, 0::BIGINT, v_generation;
    RETURN;
  END IF;

  -- Two events at one version would break every reader of the stream: refuse and move nothing.
  IF EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_archive a
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = a.stream_id AND es.version = a.version AND es.event_id <> a.event_id
    WHERE a.stream_id = p_stream_id) THEN
    RETURN QUERY SELECT 'version_conflict'::TEXT, 0::BIGINT, v_generation;
    RETURN;
  END IF;

  -- Active again before the events go back. 266 (#1733): Sealed instead
  -- when the stream was sealed, so a restore never reopens a stream that ended.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET state = CASE WHEN l.state = 'Archived' THEN (CASE WHEN l.sealed_at IS NOT NULL THEN 'Sealed' ELSE 'Active' END)
                   ELSE l.state END,
      archive_locator = NULL
  WHERE l.stream_id = p_stream_id;

  -- Each event at its original version and position: a restored row with its commit sequence is not stamped again,
  -- so it is not read as new by anything that follows the lanes.
  WITH restored AS (
    INSERT INTO __SCHEMA__.wh_event_store
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, created_at,
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint,
       subject_ids)
    SELECT a.event_id, a.stream_id, a.aggregate_id, a.aggregate_type, a.event_type, a.scope, a.version,
           COALESCE(a.created_at, a.archived_at), COALESCE(a.flags, 0), a.commit_sequence, a.origin_service_id,
           a.origin_commit_sequence, COALESCE(a.insert_order, nextval('__SCHEMA__.wh_event_insert_order_seq')),
           a.origin_stream_version, a.derivation_fingerprint,
           -- 1176 (#2980): the subjects the event's metadata names (ds), as the write path stores them (932).
           __SCHEMA__._wh_subject_ids(a.metadata)
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.stream_id = p_stream_id
    ORDER BY a.version
    ON CONFLICT DO NOTHING
    RETURNING event_id)
  SELECT COALESCE(array_agg(r.event_id), ARRAY[]::UUID[]) INTO v_ids FROM restored r;

  INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
  SELECT a.event_id, a.event_data, a.metadata
  FROM __SCHEMA__.wh_event_archive a
  WHERE a.stream_id = p_stream_id AND a.event_id = ANY(v_ids)
    AND a.event_data IS NOT NULL AND a.metadata IS NOT NULL
  ON CONFLICT DO NOTHING;

  -- 460 (#2363): the restored events are taken back out of what their archive carried, so every bucket's digest and every
  -- seal stays as it was. A stream archived before 460 carried nothing: its events fold back in, its covering epochs
  -- refold and the generation is bumped below, as before.
  -- 1321 (#3074): decided per bucket: every bucket that carried its events gives them back with their removal, and only a
  -- bucket that carried nothing (a stream archived before 460) folds its events back in.
  v_folded := __SCHEMA__._wh_uncarry_restored_by_bucket(v_ids, NOW());
  v_legacy := cardinality(v_folded) > 0;
  IF v_legacy THEN
    -- Fold the restored rows back in with the chain's own predicates.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(es.scope ->> 't', '')),
      array_agg(es.event_type), array_agg(es.stream_id), array_agg(es.event_id), 'fold', NOW())
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_folded)
      AND __DIGEST_ELIGIBLE_V2__(es);

    SELECT array_agg(t.lane), array_agg(t.mn), array_agg(t.mx)
    INTO v_lanes, v_mins, v_maxs
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
             MIN(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mn,
             MAX(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mx
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_folded)
        AND __DIGEST_ELIGIBLE_V2__(es)
      GROUP BY 1
    ) t
    WHERE t.mn IS NOT NULL;

    IF v_lanes IS NOT NULL THEN
      -- 1253 (#3046): the part above the local lane's sealed end is recorded for the types folded back in (and those
      -- sharing a superseding key with one of them, whose slot a restored copy can take), not for every type.
      SELECT __SCHEMA__._wh_rewritten_types_of(array_agg(es.event_id)) INTO v_rewritten_types
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_folded)
        AND __DIGEST_ELIGIBLE_V2__(es);
      FOR v_i IN 1 .. array_length(v_lanes, 1) LOOP
        PERFORM __SCHEMA__._wh_refold_epochs_covering_types(v_lanes[v_i], v_mins[v_i], v_maxs[v_i], v_rewritten_types);
      END LOOP;
    END IF;
  END IF;

  -- The parked cursors return as they were; a cursor a perspective has made since is kept.
  INSERT INTO __SCHEMA__.wh_perspective_cursors
  SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, p.cursor_row)).*
  FROM __SCHEMA__.wh_event_archive_cursors p
  WHERE p.stream_id = p_stream_id
  ON CONFLICT DO NOTHING;

  DELETE FROM __SCHEMA__.wh_event_archive_cursors p WHERE p.stream_id = p_stream_id;
  -- 1390 (#3028 A.7): a record moved out before absences existed is recorded as having left at the stamping floor.
  PERFORM __SCHEMA__._wh_collective_depart_unrecorded(p_stream_id);
  -- 299 (#1739): the perspective rows the archive moved out of their tables come back with the events.
  PERFORM __SCHEMA__._wh_restore_archived_stream_rows(p_stream_id);
  -- 1390 (#3028 A.7, D4): the records the archive moved out have returned, so what passed them while away is caught up
  -- (their cursors, back above, are flagged for it), and the stamps kept beside the archive come back with the history
  -- they are anchored in.
  PERFORM __SCHEMA__._wh_collective_return_archived(p_stream_id);
  PERFORM __SCHEMA__._wh_return_archived_collective_stamps(p_stream_id);
  DELETE FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id;

  IF v_legacy THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  -- The ledger row ends Active and counts the bytes that came back. A stream with no row gets one, by 260's rules.
  SELECT COALESCE(SUM(b.sz) FILTER (WHERE b.restored), 0), COALESCE(SUM(b.sz), 0) INTO v_bytes, v_hot_bytes
  FROM (
    SELECT es.event_id = ANY(v_ids) AS restored,
           COALESCE(pg_column_size(eb.event_data), 0) + COALESCE(pg_column_size(eb.metadata), 0) AS sz
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0
  ) b;
  SELECT es.aggregate_type, es.scope ->> 't', es.created_at INTO v_type, v_tenant, v_first_at
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY (COALESCE(es.flags, 0) & c_flags_off_the_ledger <> 0), es.version
  LIMIT 1;
  SELECT MAX(es.version), date_trunc('hour', MAX(es.created_at), 'UTC') INTO v_last, v_bucket
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;

  INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
    (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
     archive_locator, origin_generation)
  VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, v_hot_bytes, 'Active', NULL, v_generation)
  ON CONFLICT (stream_id) DO UPDATE SET
    state = CASE WHEN l.state = 'Archived' THEN (CASE WHEN l.sealed_at IS NOT NULL THEN 'Sealed' ELSE 'Active' END)
                 ELSE l.state END,
    last_version = GREATEST(l.last_version, EXCLUDED.last_version),
    last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
    approx_bytes = l.approx_bytes + v_bytes,

    archive_locator = NULL,
    origin_generation = EXCLUDED.origin_generation;

  -- 271 (#1738): whoever asked for this restore, the stream's restore request is Restored, its AwaitingRestore dead
  -- letters are due for the recovery worker, and its snapshots no longer read through an archive.
  PERFORM __SCHEMA__._wh_complete_archive_restore(p_stream_id);

  RETURN QUERY SELECT 'restored'::TEXT, cardinality(v_ids)::BIGINT, v_generation;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_restore_archived_stream(UUID) IS
'Puts a stream''s archived events back into the hot store at their original versions and commit positions, refolds their digests and sealed epochs, returns parked cursors, marks the stream Active (266: Sealed when it was sealed, #1733), deletes the archived copy and bumps the origin generation (#1736). Refuses with version_conflict when a hot event holds an archived version; nothing_archived when there is nothing to restore. 271: completes the stream''s restore request, makes its AwaitingRestore dead letters due and clears its snapshots'' archive marks, on a restore and on a nothing_archived of a stream no longer archived (#1738). 299: returns the perspective rows the archive moved out of their tables (#1739). 460 (#2363): takes the restored events back out of what their archive carried; only a stream archived before 460 folds them in, refolds and bumps. 1253 (#3046): that refold records the part above the sealed end for the types restored, not for every type. 1321 (#3074): decided per bucket: a bucket that carried its events gives them back, and only a short one folds its events back in, refolds and bumps.'
  ' 1390 (#3028): returns the records the archive moved out (_wh_collective_return_archived) and brings the stamps kept '
  'beside the archive back to the hot table (_wh_return_archived_collective_stamps).';

-- _wh_start_new_generations: last word 1353, copied whole, bringing the archived stamps back. 299's, recording the return of the records the archive moved out of their tables once they
-- are back (#3028 addendum A.7, H36): the applies that passed them while away fold before the new generation's first
-- event.
-- <docs>fundamentals/events/archive-store#new-generation</docs>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampArchiveTests.cs:ANewGeneration_BringsTheArchivedStampsBackHotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_start_new_generations(p_stream_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_started UUID[];
  v_stream_id UUID;
BEGIN
  WITH started AS (
    UPDATE __SCHEMA__.wh_stream_lifecycle l
    SET state = 'Active'
    WHERE l.stream_id IN (SELECT g.new_generation_stream_id FROM __SCHEMA__._wh_new_generation_streams(p_stream_ids) g)
    RETURNING l.stream_id)
  SELECT COALESCE(array_agg(s.stream_id), ARRAY[]::UUID[]) INTO v_started FROM started s;

  -- 299 (#1739): a new generation continues the stream from where its perspectives stopped, so the rows the archive moved
  -- out of their tables are live again.
  FOREACH v_stream_id IN ARRAY v_started LOOP
    -- 1390 (#3028 A.7): a record moved out before absences existed is recorded as having left at the stamping floor.
    PERFORM __SCHEMA__._wh_collective_depart_unrecorded(v_stream_id);
    PERFORM __SCHEMA__._wh_restore_archived_stream_rows(v_stream_id);
    -- 1353 (#3028 A.7): and they have returned, so what passed them while away is caught up.
    PERFORM __SCHEMA__._wh_collective_return_archived(v_stream_id);
    -- 1390 (#3028 D4): and their stamps kept beside the archive come back with them.
    PERFORM __SCHEMA__._wh_return_archived_collective_stamps(v_stream_id);
  END LOOP;
  RETURN cardinality(v_started);
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__._wh_start_new_generations(UUID[]) IS
  'Starts the new generation of each NewGeneration stream an append reaches (#1734): Active again, its archive kept as a '
  'prefix. 299: returns the perspective rows the archive moved out of their tables (#1739). Returns how many streams started one. '
  '1353 (#3028): records the return of those rows, so the collectives that passed them while away are caught up. '
  '1390 (#3028 D4): brings their stamps kept beside the archive back to the hot table.';
