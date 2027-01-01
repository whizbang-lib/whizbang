-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 800_EventsArchivedToAnObjectStoreKeepTheirPosition.sql
-- Date: 2026-11-30
-- Description: An origin answers a receiver's position request for events it archived to an object store (#2701).
--
--              wh_origin_positions_of (663) looked an event up in the store and in wh_event_archive only. An archive
--              written through the archive manifest (268) moves the events into objects outside the database and
--              removes their staged rows, so the origin answered 'unknown' for every event it archived that way, and
--              the receiver recorded the answer and never asked again: those events stayed received without a position.
--
--                the index       wh_archived_event_positions: one row per event written here (no origin service) with
--                                a commit sequence, archived into an object: its position, tenant, type and stream,
--                                and the manifest row of the object that holds it. The foreign key to that manifest
--                                row cascades, so a restore, an archive delete and a stream purge, which all remove
--                                manifest rows, forget the positions with them; no write path changes.
--                the write       _wh_index_archived_event_positions, called by the archive coordinator in the
--                                transaction that writes the manifest rows and before it removes the staged rows:
--                                indexes the staged rows each new object holds, and marks those objects indexed.
--                the backfill    wh_archive_manifest.positions_indexed: false for every object listed before this
--                                migration and for one an instance of the previous release writes during a rolling
--                                deploy. The maintenance step reads those objects and records their positions through
--                                wh_record_archived_event_positions, under the stream's lock, so a concurrent restore or
--                                delete never races it.
--                the answer      wh_origin_positions_of, copied whole from 663, answers 'archived' from the index when
--                                neither the store nor the archive table holds the event.
--                the recheck     wh_origin_position_ask, copied whole from 663, takes p_unknown_recheck: an unknown
--                                answer recorded at least that long ago is asked once more and its time restarted, so an
--                                origin that can place an event later (its backfill reached the object) still fills it,
--                                and a still-unknown event is asked once per interval, never every lap. The three
--                                argument form an instance of the previous release calls keeps the old rule (never).
--
--              Cost: the index adds one narrow row per archived event, a fraction of the body the archive removed. The
--              answer adds one primary-key probe per asked event. The backfill reads only objects not yet indexed,
--              through a partial index that is empty once it caught up.
--
-- Reversal: reversible (the index, the column and the functions go; 663's definitions come back)
-- Dependencies: 268 (wh_archive_manifest), 353 (location_id), 561 (wh_origin_position_unknown, wh_origin_position_walk),
--               663 (last word of wh_origin_positions_of and wh_origin_position_ask)
-- Objects: wh_archived_event_positions, fk_archived_event_positions_manifest, idx_archived_event_positions_object,
--          idx_archive_manifest_positions_unindexed, _wh_index_archived_event_positions,
--          wh_record_archived_event_positions, wh_origin_positions_of, wh_origin_position_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_archived_event_positions (
  event_id        UUID   NOT NULL PRIMARY KEY,
  stream_id       UUID   NOT NULL,
  first_version   BIGINT NOT NULL,    -- the manifest row (stream_id, first_version) of the object that holds it
  commit_sequence BIGINT NOT NULL,
  tenant_scope    TEXT,               -- scope ->> 't', null when unscoped
  event_type      TEXT   NOT NULL,
  CONSTRAINT fk_archived_event_positions_manifest FOREIGN KEY (stream_id, first_version)
    REFERENCES __SCHEMA__.wh_archive_manifest (stream_id, first_version) ON DELETE CASCADE
);

-- The cascade's probe when a manifest row goes.
CREATE INDEX IF NOT EXISTS idx_archived_event_positions_object
  ON __SCHEMA__.wh_archived_event_positions (stream_id, first_version);

COMMENT ON TABLE __SCHEMA__.wh_archived_event_positions IS
'800 (#2701): the position of each event written here that was archived into an object store, so this service still answers a receiver''s position request for it (wh_origin_positions_of). Removed with the manifest row of its object (restore, archive delete, purge).';

ALTER TABLE __SCHEMA__.wh_archive_manifest ADD COLUMN IF NOT EXISTS positions_indexed BOOLEAN NOT NULL DEFAULT false;

-- The backfill's walk: the objects whose positions are not recorded yet, empty once it caught up.
CREATE INDEX IF NOT EXISTS idx_archive_manifest_positions_unindexed
  ON __SCHEMA__.wh_archive_manifest (location_id, stream_id, first_version) WHERE NOT positions_indexed;

COMMENT ON COLUMN __SCHEMA__.wh_archive_manifest.positions_indexed IS
'800 (#2701): the positions of the events this object holds are recorded in wh_archived_event_positions. False for an object listed before 800 or written by an older release; the archived-position-index maintenance step reads it and sets it.';

SELECT __SCHEMA__.drop_all_overloads('_wh_index_archived_event_positions');

-- The write: in the archive coordinator's transaction, after it wrote the manifest rows of a stream's new objects and
-- before it removes the staged rows, records the position of each staged event written here that has one, against the
-- object that holds it, and marks those objects indexed. Returns the positions recorded.
-- <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_AnEventArchivedThroughTheManifest_AnswersItsPositionAndBucketAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_APrefixArchivedThroughTheManifest_AnswersTheArchivedAndTheHotEventsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_KeepsOnlyEventsWrittenHereWithAPosition_AndMarksTheObjectIndexedAnywayAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_index_archived_event_positions(p_stream_id UUID)
RETURNS INTEGER AS $$
DECLARE
  v_recorded INTEGER;
BEGIN
  INSERT INTO __SCHEMA__.wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
  SELECT a.event_id, a.stream_id, m.first_version, a.commit_sequence, a.scope ->> 't', a.event_type::text
  FROM __SCHEMA__.wh_event_archive a
  JOIN __SCHEMA__.wh_archive_manifest m
    ON m.stream_id = a.stream_id AND a.version BETWEEN m.first_version AND m.last_version
  WHERE a.stream_id = p_stream_id
    AND a.origin_service_id IS NULL
    AND a.commit_sequence IS NOT NULL
  ON CONFLICT (event_id) DO UPDATE
    SET stream_id = EXCLUDED.stream_id, first_version = EXCLUDED.first_version,
        commit_sequence = EXCLUDED.commit_sequence, tenant_scope = EXCLUDED.tenant_scope, event_type = EXCLUDED.event_type;
  GET DIAGNOSTICS v_recorded = ROW_COUNT;

  UPDATE __SCHEMA__.wh_archive_manifest m
  SET positions_indexed = true
  WHERE m.stream_id = p_stream_id
    AND NOT m.positions_indexed
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a
                WHERE a.stream_id = p_stream_id AND a.version BETWEEN m.first_version AND m.last_version);

  RETURN v_recorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_index_archived_event_positions(UUID) IS
'800 (#2701): records the position of each staged event of the stream written here with a commit sequence against the object (manifest row) that holds it, and marks those objects indexed. Called by the archive coordinator before it removes the staged rows.';

SELECT __SCHEMA__.drop_all_overloads('wh_record_archived_event_positions');

-- The backfill: the positions read from one object (p_stream_id, p_first_version) by the maintenance step, the events
-- written here with a commit sequence only (the caller filters), recorded under the stream's lock, and the object marked
-- indexed. An object a restore or delete removed meanwhile records nothing. Returns whether the object was indexed.
-- <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_ObjectsArchivedBeforeTheIndex_AreIndexedFromTheObjects_OnceAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_KeepsOnlyEventsWrittenHereWithAPosition_AndMarksTheObjectIndexedAnywayAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Index_AnObjectRemovedBeforeItIsRecorded_RecordsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_archived_event_positions(
  p_stream_id UUID,
  p_first_version BIGINT,
  p_event_ids UUID[],
  p_commit_sequences BIGINT[],
  p_scopes TEXT[],
  p_event_types TEXT[]
) RETURNS BOOLEAN AS $$
DECLARE
  v_indexed INTEGER;
BEGIN
  -- The emit chains', the archive coordinator's and the table store's per-stream key: no restore or delete interleaves.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  UPDATE __SCHEMA__.wh_archive_manifest m
  SET positions_indexed = true
  WHERE m.stream_id = p_stream_id AND m.first_version = p_first_version;
  GET DIAGNOSTICS v_indexed = ROW_COUNT;
  IF v_indexed = 0 THEN
    RETURN false;
  END IF;

  INSERT INTO __SCHEMA__.wh_archived_event_positions (event_id, stream_id, first_version, commit_sequence, tenant_scope, event_type)
  SELECT e.event_id, p_stream_id, p_first_version, e.commit_sequence, e.scope::jsonb ->> 't', e.event_type
  FROM unnest(p_event_ids, p_commit_sequences, p_scopes, p_event_types) AS e(event_id, commit_sequence, scope, event_type)
  ON CONFLICT (event_id) DO NOTHING;

  RETURN true;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_archived_event_positions(UUID, BIGINT, UUID[], BIGINT[], TEXT[], TEXT[]) IS
'800 (#2701): records the positions the maintenance step read from one archived object and marks the object indexed, under the stream''s lock. False when the object is no longer listed (restored or deleted meanwhile).';

-- ── wh_origin_position_ask: last word 663, copied whole; 800 asks an unknown answer again after p_unknown_recheck ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
BEGIN
  -- Every origin holding a row without its position, one index probe per origin (a skip scan of the held index).
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id INTO v_origin, v_after_at, v_after_id
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE w.next_lap_at IS NULL OR w.next_lap_at <= p_now
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id)
                    FILTER (WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                              WHERE u.event_id = b.event_id
                                                -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                                AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck))
                            -- 663 (#2588): an excluded row is not asked for; its mark is asked through wh_integrity_exclusion_ask.
                            AND NOT b.excluded),
                  ARRAY[]::UUID[]),
         count(*)::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1]
    INTO v_ids, v_read, v_last_at, v_last_id
  FROM (
    -- not the digest rule: an excluded held row is read (so the cursor passes it) but not asked for
    SELECT es.event_id, es.created_at, COALESCE(es.flags, 0) & 256 <> 0 AS excluded
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = v_origin
      AND es.origin_commit_sequence IS NULL
      AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
    ORDER BY es.created_at, es.event_id
    LIMIT GREATEST(p_batch_size, 1)
  ) b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  IF v_read < GREATEST(p_batch_size, 1) THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_read < GREATEST(p_batch_size, 1);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL) IS
'561 (#2544), 663 (#2588), 800 (#2701): the next batch of received events held without a position to ask their origin for: at most p_batch_size held rows of the origin served least recently, after its cursor, without those an operator excluded or the origin answered unknown less than p_unknown_recheck ago (null: never asked again). A lap that reaches the end restarts after p_lap_pause.';

-- The form an instance of the previous release calls during a rolling deploy: an unknown answer is never asked again.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
  SELECT * FROM __SCHEMA__.wh_origin_position_ask(p_batch_size, p_lap_pause, p_now, NULL::INTERVAL);
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ) IS
'800 (#2701): wh_origin_position_ask without a recheck (an unknown answer is never asked again), the form the previous release calls.';

-- ── wh_origin_positions_of: last word 663, copied whole; 800 answers an event archived to an object store from its index ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_of');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:PositionsOf_AnswersStamped_Unstamped_Archived_AndUnknownAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:PositionsOf_AnEventArchivedThroughTheManifest_AnswersItsPositionAndBucketAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ArchivedEventPositionsTests.cs:Restore_AndDelete_ForgetTheArchivedPositions_WithTheirManifestRowsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_of(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, state TEXT, commit_sequence BIGINT, tenant_scope TEXT, event_type TEXT, stream_id UUID) AS $$
  SELECT u.eid,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL AND es.commit_sequence IS NOT NULL THEN 'positioned'
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN 'unstamped'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN 'archived'
           -- 800 (#2701): archived to an object store, its position kept by the archive.
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN 'archived'
           ELSE 'unknown'
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.commit_sequence
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.commit_sequence
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.commit_sequence
         END,
         -- 663 (#2588): the bucket the event is counted in here, for an asker that excluded it.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.scope ->> 't'
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.scope ->> 't'
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.tenant_scope
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.event_type
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.event_type::text
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.event_type
         END,
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.stream_id
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.stream_id
           WHEN es.event_id IS NULL AND p.event_id IS NOT NULL THEN p.stream_id
         END
  FROM (SELECT DISTINCT x.eid FROM unnest(p_event_ids) AS x(eid)) u
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_event_archive a ON a.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_archived_event_positions p ON p.event_id = u.eid
  ORDER BY u.eid;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_of(UUID[]) IS
'561 (#2544), 663 (#2588, with the bucket each event is counted in), 800 (#2701, events archived to an object store): per asked event id, this service''s commit sequence for an event it wrote: positioned (from the store), unstamped (held, not stamped yet: ask again), archived (from wh_event_archive, or from wh_archived_event_positions for an object store archive), or unknown (never written here, received from another service, or no longer held with a sequence).';
