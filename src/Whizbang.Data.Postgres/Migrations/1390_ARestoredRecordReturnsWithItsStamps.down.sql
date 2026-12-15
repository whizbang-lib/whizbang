-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1390_ARestoredRecordReturnsWithItsStamps.sql (#3028), reversible: wh_restore_archived_stream goes back
-- to 1321's definition and _wh_start_new_generations to 1353's, and the stamp helper goes. Stamps already moved back stay
-- in the hot table, which every read of a record's stamps covers.
-- Objects: _wh_commit_order_mark, _wh_collective_return, _wh_return_archived_collective_stamps,
--          _wh_collective_depart_unrecorded, _wh_collective_return_archived,
--          wh_restore_archived_stream, _wh_start_new_generations
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- wh_restore_archived_stream: back to its 1321 definition.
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
  -- 299 (#1739): the perspective rows the archive moved out of their tables come back with the events.
  PERFORM __SCHEMA__._wh_restore_archived_stream_rows(p_stream_id);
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
'Puts a stream''s archived events back into the hot store at their original versions and commit positions, refolds their digests and sealed epochs, returns parked cursors, marks the stream Active (266: Sealed when it was sealed, #1733), deletes the archived copy and bumps the origin generation (#1736). Refuses with version_conflict when a hot event holds an archived version; nothing_archived when there is nothing to restore. 271: completes the stream''s restore request, makes its AwaitingRestore dead letters due and clears its snapshots'' archive marks, on a restore and on a nothing_archived of a stream no longer archived (#1738). 299: returns the perspective rows the archive moved out of their tables (#1739). 460 (#2363): takes the restored events back out of what their archive carried; only a stream archived before 460 folds them in, refolds and bumps. 1253 (#3046): that refold records the part above the sealed end for the types restored, not for every type. 1321 (#3074): decided per bucket: a bucket that carried its events gives them back, and only a short one folds its events back in, refolds and bumps.';


-- _wh_start_new_generations: back to its 1353 definition.
-- _wh_start_new_generations: 299's, recording the return of the records the archive moved out of their tables once they
-- are back (#3028 addendum A.7, H36): the applies that passed them while away fold before the new generation's first
-- event.
-- <docs>fundamentals/events/archive-store#new-generation</docs>
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync</tests>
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
    PERFORM __SCHEMA__._wh_restore_archived_stream_rows(v_stream_id);
    -- 1353 (#3028 A.7): and they have returned, so what passed them while away is caught up.
    PERFORM __SCHEMA__._wh_collective_return_archived(v_stream_id);
  END LOOP;
  RETURN cardinality(v_started);
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__._wh_start_new_generations(UUID[]) IS
  'Starts the new generation of each NewGeneration stream an append reaches (#1734): Active again, its archive kept as a '
  'prefix. 299: returns the perspective rows the archive moved out of their tables (#1739). Returns how many streams started one. '
  '1353 (#3028): records the return of those rows, so the collectives that passed them while away are caught up.';

-- _wh_collective_return_archived: back to its 1353 definition.
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_return_archived');
-- The return of a stream's records whose archive moved them out of their tables and has put them back (#3028 addendum
-- A.7, kind 2): each open absence returns at the event it left on (else the stream's last event, archived or stored),
-- and the cursor of each of the record's perspectives is flagged for the catch-up. A live cursor is flagged as a return flags it; one the
-- archive parked is flagged where it is parked (it names an archived event, which a live cursor cannot), and a perspective
-- resuming from it (wh_perspective_resume_cursors) rewinds first. A record its table dropped (kind 3) is made again by
-- its perspective's run, which records its return then (_wh_collective_return). Returns how many records returned.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:ReturnArchived_ReturnsTheMovedRecords_AtTheLastArchivedEvent_WithTheParkedCursorFlaggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H36_NewGenerationAppend_PendingAppliesFoldBeforeTheNewEventAsync</tests>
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
    SET returned_mark = (SELECT COALESCE(max(e.commit_sequence), 0) FROM __SCHEMA__.wh_event_store e),
        return_event_id = COALESCE(a.left_event_id, v_event)
    WHERE a.row_id = p_stream_id AND a.returned_mark IS NULL AND a.kind = 2
      AND COALESCE(a.left_event_id, v_event) IS NOT NULL
    RETURNING a.model_name, a.return_event_id
  LOOP
    v_count := v_count + 1;
    SELECT array_agg(DISTINCT n.perspective_name) INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
    WHERE r.clr_type_name = v_absence.model_name;
    PERFORM __SCHEMA__._wh_collective_flag_return(p_stream_id, c.perspective_name, v_absence.return_event_id)
    FROM __SCHEMA__.wh_perspective_cursors c
    WHERE c.stream_id = p_stream_id AND c.perspective_name = ANY(v_names);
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

-- _wh_collective_return: back to its 1353 definition.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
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
  SET returned_mark = (SELECT COALESCE(max(e.commit_sequence), 0) FROM __SCHEMA__.wh_event_store e),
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

DROP FUNCTION IF EXISTS __SCHEMA__._wh_return_archived_collective_stamps(UUID);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_commit_order_mark();
DROP FUNCTION IF EXISTS __SCHEMA__._wh_collective_depart_unrecorded(UUID);
