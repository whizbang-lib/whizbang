-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1175_APurgedEventKeepsItsPosition.sql
-- Date: 2026-12-09
-- Description: A stream purge keeps the position of each event this service wrote that it removes, so the origin still
--              answers a consumer's position request for it (#2967).
--
--              A purge carries the stream's digest (460, #2363): the stream's bucket and the epochs its events sat in still
--              count the events, because the digest follows what should exist, not when it was deleted. It deleted the
--              events with their positions, though, and kept none: a consumer that had received them without this
--              service's position (published before the stamper reached them) asked for it and was answered "unknown",
--              the answer for an id this service never wrote. It could neither place them in the windows this service
--              counts them in nor exclude them (this service still counts them), so their windows stayed undecided and
--              waited for an operator.
--
--                the record    wh_purged_event_positions (new): the event, its stream, position, tenant and type, for each
--                              event written here (no origin service) with a commit sequence that a purge removed, from the
--                              event store or the database archive. An event archived to an object store keeps its
--                              position in wh_archived_event_positions already: a purge leaves the archive manifest, and
--                              that row, as they were.
--                the purge     wh_purge_streams: 463's, copied whole with the delta: its existing deletes of the stream's
--                              events (the event store and the database archive) return the rows they remove, and the
--                              positions of those written here are inserted in the same statement. No other read; a dry run
--                              keeps nothing. Every caller (an operator's purge, the stream disposition's end-of-life purge)
--                              keeps its call. The digest is carried exactly as before.
--                the answer    wh_origin_positions_of: 990's, copied whole with the delta: an asked id found nowhere else
--                              that a purge kept is answered "archived" with its position and bucket, as an event archived
--                              to an object store is, so a release still running during a rolling deploy reads it as placed.
--
--              Events purged before this migration have no position to keep; a consumer holding them is still answered
--              unknown, and settles them by an operator's exclusion (resilience/integrity-exclusions).
--
--              Cost: the purge's deletes return their rows and one insert per purged event written here; the answer adds one
--              primary-key probe per asked id. Neither is on the emit path. The table grows by one row per event a purge
--              removes, as the carried digests that still count those events are kept.
--
--              Number 1175: 1170 to 1189 are this change's.
--
-- Reversal: lossy (the down file restores 463's purge and 990's answer and drops the table; positions kept are lost)
-- Dependencies: 180 (wh_purge_streams), 460 (the carried cut), 463 (wh_purge_streams, copied with the delta above),
--               800 (wh_archived_event_positions), 990 (wh_origin_positions_of, copied with the delta above)
-- Objects: wh_purged_event_positions, wh_purge_streams, wh_origin_positions_of
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_purged_event_positions (
  event_id        UUID        NOT NULL PRIMARY KEY,
  stream_id       UUID        NOT NULL,
  commit_sequence BIGINT      NOT NULL,
  tenant_scope    TEXT,                   -- scope ->> 't', null when unscoped
  event_type      TEXT        NOT NULL,
  purged_at       TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_purged_event_positions IS
'1175 (#2967): the position of each event written here that a stream purge removed, so this service still answers a receiver''s position request for it (wh_origin_positions_of): the purge carried its digest, so receivers still count it.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_purge_streams: 463's, copied whole with the 1175 delta (the positions of the events written here).
SELECT __SCHEMA__.drop_all_overloads('wh_purge_streams');

-- 1175 (#2967): and keeps the position of each event this service wrote that it removes (wh_purged_event_positions).
-- <docs>operations/infrastructure/purging-streams</docs>
-- <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_KeepsNoPositionForAReceivedEvent_OrOneWithoutASequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_AsADryRun_KeepsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServicePurgedStreamPositionsTests.cs:AConsumerHoldingEventsOfAStreamTheOriginPurgedByPolicy_PlacesThemAtTheOriginsPositionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:Purge_RemovesEveryRowOfTheStreams_AndLeavesOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:DryRun_CountsWhatWouldGo_AndChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveStoreSqlTests.cs:Purge_AnArchivedStream_TakesItsArchiveParkedCursorsAndTombstoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_purge_streams(
  p_stream_ids UUID[],
  p_dry_run BOOLEAN,
  p_purge_id UUID,
  p_batch_index INTEGER,
  p_requested_by TEXT,
  p_reason TEXT
) RETURNS TABLE(purged_table TEXT, purged_rows BIGINT) AS $$
DECLARE
  v_ids UUID[];
  v_event_ids UUID[];
  v_message_ids UUID[];
  v_schema TEXT;
  v_table TEXT;
  v_n BIGINT;
  v_counts JSONB := '{}'::jsonb;
BEGIN
  -- The empty stream id is "no stream": purging it would reach every streamless row.
  IF __EMPTY_UUID__::uuid = ANY(p_stream_ids) THEN
    RAISE EXCEPTION 'wh_purge_streams: the empty stream id cannot be purged';
  END IF;

  SELECT COALESCE(array_agg(DISTINCT s), ARRAY[]::uuid[]) INTO v_ids FROM unnest(p_stream_ids) s;

  -- Ids the indirect tables are keyed by, read before anything is deleted.
  SELECT COALESCE(array_agg(es.event_id), ARRAY[]::uuid[]) INTO v_event_ids
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids);
  SELECT v_event_ids || COALESCE(array_agg(i.message_id), ARRAY[]::uuid[]) INTO v_message_ids
  FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);

  -- Work tables, in the canonical lock order.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_outbox o WHERE o.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_outbox'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Counted before the inbox delete that removes them by cascade.
  SELECT count(*) INTO v_n
  FROM __SCHEMA__.wh_inbox_state st
  JOIN __SCHEMA__.wh_inbox i ON i.message_id = st.message_id
  WHERE i.stream_id = ANY(v_ids);
  purged_table := 'wh_inbox_state'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_inbox i WHERE i.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_inbox'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_events pe WHERE pe.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_events pe WHERE pe.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_events'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_active_streams a WHERE a.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_active_streams a WHERE a.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_active_streams'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Deduplication entries of the stream's messages: its events and its inbox messages.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_message_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_message_deduplication d WHERE d.message_id = ANY(v_message_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_message_deduplication'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Before the events: fk_perspective_cursors_event is ON DELETE RESTRICT.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_cursors c WHERE c.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_cursors'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_snapshots'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_applied'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- Every perspective's row for the streams. The registry names the tables; one it names that does not
  -- exist yet is skipped. Going through regclass resolves this function's own schema whichever way the
  -- runner substituted it (see 105).
  SELECT n.nspname INTO v_schema
  FROM pg_catalog.pg_class c
  JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
  WHERE c.oid = '__SCHEMA__.wh_event_store'::regclass;

  FOR v_table IN
    SELECT DISTINCT r.table_name FROM __SCHEMA__.wh_perspective_registry r ORDER BY r.table_name
  LOOP
    CONTINUE WHEN to_regclass(format('%I.%I', v_schema, v_table)) IS NULL;
    IF p_dry_run THEN
      EXECUTE format('SELECT count(*) FROM %I.%I WHERE id = ANY($1)', v_schema, v_table) INTO v_n USING v_ids;
    ELSE
      EXECUTE format('DELETE FROM %I.%I WHERE id = ANY($1)', v_schema, v_table) USING v_ids;
      GET DIAGNOSTICS v_n = ROW_COUNT;
    END IF;
    purged_table := v_table; purged_rows := v_n; RETURN NEXT;
    v_counts := v_counts || jsonb_build_object(purged_table, v_n);
  END LOOP;

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_perspective_row_hold h WHERE h.row_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_perspective_row_hold h WHERE h.row_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_perspective_row_hold'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_row_eviction_journal j WHERE j.row_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_row_eviction_journal j WHERE j.row_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_row_eviction_journal'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 460 (#2363): the streams' counted events are carried, not removed from the digest: their buckets stay, carrying all
  -- of it, and the epochs record it as removed, so the service still answers what it received and the purge reads as
  -- nothing to another service. The buckets are the purged streams' tombstone, with their purge markers below; a
  -- redelivered event of a purged stream is refused at the inbox. A purge is the operator's decision, made in the
  -- operator's transaction, so it never waits for the seal. Before 460 the buckets were deleted, the covering epochs
  -- refolded and the generation bumped.
  IF NOT p_dry_run THEN
    PERFORM __SCHEMA__._wh_carry_cut(v_ids, NULL, NOW());
  END IF;
  purged_table := 'wh_stream_digests'; purged_rows := 0; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, 0);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_integrity_ledger il WHERE il.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_integrity_ledger il WHERE il.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_integrity_ledger'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_body'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_destruction_hold dh WHERE dh.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_destruction_hold dh WHERE dh.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_destruction_hold'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_event_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_event_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_lifecycle_completions'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = ANY(v_ids);
  ELSE
    -- 1175 (#2967): the delete keeps the position of each event written here that it removes.
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = ANY(v_ids)
      RETURNING ea.event_id, ea.stream_id, ea.commit_sequence, ea.scope, ea.event_type, ea.origin_service_id
    ),
    kept AS (
      INSERT INTO __SCHEMA__.wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      SELECT g.event_id, g.stream_id, g.commit_sequence, g.scope ->> 't', g.event_type::text, NOW()
      FROM gone g
      WHERE g.origin_service_id IS NULL AND g.commit_sequence IS NOT NULL
      ON CONFLICT (event_id) DO NOTHING
    )
    SELECT count(*) INTO v_n FROM gone;
  END IF;
  purged_table := 'wh_event_archive'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 262 (#1736): the cursors a whole-stream archive parked for its restore; a purged stream is never restored.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_archive_cursors ac WHERE ac.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_event_archive_cursors ac WHERE ac.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_event_archive_cursors'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_apply_fold_watermarks fw WHERE fw.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_apply_fold_watermarks fw WHERE fw.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_apply_fold_watermarks'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids);
  ELSE
    -- 1175 (#2967): the delete keeps the position of each event written here that it removes: the stream's digest stays
    -- carried (460), so its consumers still count these events, and one that holds them without this service's position
    -- asks for it (wh_origin_positions_of answers it from here).
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = ANY(v_ids)
      RETURNING es.event_id, es.stream_id, es.commit_sequence, es.scope, es.event_type, es.origin_service_id
    ),
    kept AS (
      INSERT INTO __SCHEMA__.wh_purged_event_positions (event_id, stream_id, commit_sequence, tenant_scope, event_type, purged_at)
      SELECT g.event_id, g.stream_id, g.commit_sequence, g.scope ->> 't', g.event_type, NOW()
      FROM gone g
      WHERE g.origin_service_id IS NULL AND g.commit_sequence IS NOT NULL
      ON CONFLICT (event_id) DO NOTHING
    )
    SELECT count(*) INTO v_n FROM gone;
  END IF;
  purged_table := 'wh_event_store'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- 260 (#1732): the stream's lifecycle row goes with its events, after them, in the order the emit chain writes the
  -- two tables. A purged stream is gone, not archived: no row is left for an end-of-life sweep to act on.
  IF p_dry_run THEN
    SELECT count(*) INTO v_n FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = ANY(v_ids);
    GET DIAGNOSTICS v_n = ROW_COUNT;
  END IF;
  purged_table := 'wh_stream_lifecycle'; purged_rows := v_n; RETURN NEXT;
  v_counts := v_counts || jsonb_build_object(purged_table, v_n);

  -- A purged stream stays purged: mark it for every perspective, so a later event is skipped, not applied.
  v_n := COALESCE(array_length(v_ids, 1), 0);
  IF NOT p_dry_run THEN
    INSERT INTO __SCHEMA__.wh_stream_purge_markers (stream_id, perspective_name, purged_at, purge_event_id, purge_id)
    SELECT s, '*', NOW(), NULL, p_purge_id FROM unnest(v_ids) s
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET purged_at = EXCLUDED.purged_at, purge_event_id = NULL, purge_id = EXCLUDED.purge_id;

    INSERT INTO __SCHEMA__.wh_stream_purge_audit (purge_id, batch_index, requested_by, reason, stream_ids, row_counts)
    VALUES (p_purge_id, p_batch_index, p_requested_by, p_reason, v_ids, v_counts || jsonb_build_object('wh_stream_purge_markers', v_n))
    ON CONFLICT (purge_id, batch_index) DO NOTHING;
  END IF;
  purged_table := 'wh_stream_purge_markers'; purged_rows := v_n; RETURN NEXT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_purge_streams IS
'Operator stream purge (#1030): removes every row of the listed streams from this service''s store in the caller''s transaction, marks them purged for every perspective, and audits the batch. p_dry_run counts the same rows and changes nothing. Returns one row per table. 214: the refolded epoch range leaves out at-most-once events (flags & 32), which no epoch holds. 260: and the streams'' wh_stream_lifecycle rows (#1732). 262: and the cursors a whole-stream archive parked (#1736). 460 (#2363): carries the streams'' digests and keeps their buckets (reported as 0 rows), refolding and bumping nothing; never waits for the seal. 463: wh_receptor_processing is gone, so nothing of it is purged.';

COMMENT ON FUNCTION __SCHEMA__.wh_purge_streams IS
'1175 (#2967): keeps the position of each event written here that it removes (wh_purged_event_positions). Operator stream purge (#1030): removes every row of the listed streams from this service''s store in the caller''s transaction, marks them purged for every perspective, and audits the batch. p_dry_run counts the same rows and changes nothing. Returns one row per table. 214: the refolded epoch range leaves out at-most-once events (flags & 32), which no epoch holds. 260: and the streams'' wh_stream_lifecycle rows (#1732). 262: and the cursors a whole-stream archive parked (#1736). 460 (#2363): carries the streams'' digests and keeps their buckets (reported as 0 rows), refolding and bumping nothing; never waits for the seal. 463: wh_receptor_processing is gone, so nothing of it is purged.';


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_origin_positions_of: 990's, copied whole with the 1175 delta (a purged event's kept position).
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_of');
SELECT __SCHEMA__.drop_all_overloads('wh_place_check_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_apply_origin_places');

-- The place a lane counts a superseding key at: the place a cut carried it at, or its anchor's inherited place or
-- position; null when the lane holds no copy and carried none.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lane_slot_place(p_lane UUID, p_stream_id UUID, p_group TEXT, p_key TEXT)
RETURNS BIGINT AS $$
  SELECT COALESCE(
    (SELECT cs.place FROM __SCHEMA__.wh_carried_slots cs
     WHERE cs.lane = COALESCE(p_lane, __EMPTY_UUID__::uuid) AND cs.stream_id = p_stream_id
       AND cs.slot_group = p_group AND cs.slot_key = p_key),
    (SELECT COALESCE(es.supersede_slot_at,
                     CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END)
     FROM __SCHEMA__.wh_event_store es
     WHERE es.stream_id = p_stream_id AND COALESCE(es.supersede_group, es.event_type) = p_group
       AND es.supersede_key = p_key AND es.origin_service_id IS NOT DISTINCT FROM p_lane
       AND __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, p_group, p_key, es.origin_service_id,
                                        es.origin_commit_sequence, es.version)
     LIMIT 1));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_lane_slot_place(UUID, UUID, TEXT, TEXT) IS
  '990 (#2865): where a lane (NULL: this service''s own) counts a superseding key: a carried place, else its anchor''s inherited place or position.';

-- ── wh_origin_positions_of: last word 800, copied whole; 990 answers a superseding key's place ──
-- 1175 (#2967): and an event written here that a purge removed, from the position the purge kept.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync</tests>
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_of(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, state TEXT, commit_sequence BIGINT, tenant_scope TEXT, event_type TEXT, stream_id UUID,
              slot_place BIGINT) AS $$
  SELECT u.eid,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL AND es.commit_sequence IS NOT NULL THEN 'positioned'
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN 'unstamped'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN 'archived'
           -- 800 (#2701): archived to an object store, its position kept by the archive.
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN 'archived'
           -- 1175 (#2967): purged by this service, its position kept by the purge; answered as an archived event is, so a
           -- release still running reads it as placed too.
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN 'archived'
           ELSE 'unknown'
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.commit_sequence
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.commit_sequence
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.commit_sequence
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.commit_sequence
         END,
         -- 663 (#2588): the bucket the event is counted in here, for an asker that excluded it.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.scope ->> 't'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.scope ->> 't'
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.tenant_scope
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.tenant_scope
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.event_type
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.event_type::text
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.event_type
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.event_type
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.stream_id
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.stream_id
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.stream_id
           WHEN es.event_id IS NULL AND pp.event_id IS NOT NULL THEN pp.stream_id
         END,
         -- 990 (#2865): for a superseding event this service wrote and holds, the place its key is counted at in this
         -- service's own lane, so an asker whose copy sits at another place takes this one.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL AND es.supersede_key IS NOT NULL
             THEN __SCHEMA__._wh_lane_slot_place(NULL, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key)
         END
  FROM (SELECT DISTINCT x.eid FROM unnest(p_event_ids) AS x(eid)) u
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_event_archive a ON a.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_archived_event_positions p ON p.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_purged_event_positions pp ON pp.event_id = u.eid
  ORDER BY u.eid;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_of(UUID[]) IS
  '1175 (#2967): also answers an event this service wrote that a stream purge removed, from the position the purge kept (wh_purged_event_positions), as archived. 990 (#2865): a superseding key''s place in this service''s own lane. 800 (#2701): an event archived to an object store. Every asked event: positioned, unstamped, archived or unknown.';
