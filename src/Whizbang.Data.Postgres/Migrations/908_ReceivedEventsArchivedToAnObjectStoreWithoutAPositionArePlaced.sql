-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 908_ReceivedEventsArchivedToAnObjectStoreWithoutAPositionArePlaced.sql
-- Date: 2026-12-04
-- Description: A received event a cut carried without its origin position, archived to an object store before cuts
--              recorded what they carry, is recorded from its object and placed into its window (#2727).
--
--              801 records each received event a cut carries without a position (wh_unplaced_carried_events), so the
--              position fill asks its origin and places it into the epoch its position falls in. Its one-time backfill
--              (_wh_backfill_unplaced_carried_events) read only the database archive (wh_event_archive). An archive
--              written to an object store moves the events into objects outside the database, so the events cut and
--              archived there before 801 were never recorded: they count only in the open window (the removed row at
--              epoch -1), and every closed window they belong to reads short by them for good.
--
--                the flag        wh_archive_manifest.carried_indexed: whether the object's carried events are recorded.
--                                False for every object listed before this migration (800 may already have read it for
--                                its positions); true for every object listed after, since a cut since 801 records what
--                                it carries before the archive moves the events into an object. Objects of a stream that
--                                no received bucket ever carried for are marked once now
--                                (_wh_mark_objects_without_carried_events), so they are never read for this.
--                the walk        idx_archive_manifest_unindexed (NOT positions_indexed OR NOT carried_indexed) replaces
--                                800's idx_archive_manifest_positions_unindexed: the read-back (800, #2708) walks both,
--                                reading each object once for whatever it still owes. 800's walk (an instance of the
--                                previous release) is implied by the new predicate and still uses the index.
--                the record      wh_record_archived_carried_events, under the stream's lock: the lines of one object
--                                that are received, without an origin position, digest-eligible and not superseding
--                                are staged (wh_archived_carried_candidates), and the object marked. Once every object
--                                of the stream is marked, the stream is decided as 801 decides it: per bucket, its
--                                events go into wh_unplaced_carried_events only when the bucket's carried_count covers
--                                every one of them (the staged ones and those recorded already), never an event the
--                                store holds again; the staged rows go either way. Deciding per stream rather than per
--                                object keeps 801's all-or-nothing rule for a stream archived in parts across 460, so
--                                no event a cut never carried is taken out of epoch -1.
--
--              The fill then asks the origin for them (801's walk) and places each into its window, exactly as for an
--              event a cut recorded itself.
--
--              Cost: the column adds a byte per manifest row; the marking reads wh_archive_manifest and the received
--              buckets of wh_stream_digests once. The record adds one call per object the read-back reads anyway (no
--              extra object read); its staged rows live only until the stream's last object is read, and are removed
--              with their object's manifest row. The walk's index is empty once both flags caught up.
--
-- Reversal: lossy (the flag, the staged rows and the function go; what was recorded into wh_unplaced_carried_events stays
--           and keeps being placed, which is correct)
-- Dependencies: 268 (wh_archive_manifest), 353 (location_id), 460 (carried_count), 662 (the eligibility rule, version
--               2), 800 (positions_indexed, the read-back), 801 (wh_unplaced_carried_events)
-- Objects: wh_archive_manifest.carried_indexed, idx_archive_manifest_unindexed, wh_archived_carried_candidates,
--          fk_archived_carried_candidates_manifest, idx_archived_carried_candidates_object,
--          _wh_mark_objects_without_carried_events, wh_record_archived_carried_events
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- Existing objects start unread for their carried events; an object listed from now on starts read (see the header).
ALTER TABLE __SCHEMA__.wh_archive_manifest ADD COLUMN IF NOT EXISTS carried_indexed BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE __SCHEMA__.wh_archive_manifest ALTER COLUMN carried_indexed SET DEFAULT true;

COMMENT ON COLUMN __SCHEMA__.wh_archive_manifest.carried_indexed IS
'908 (#2727): the received events this object holds that a cut carried without an origin position are recorded in wh_unplaced_carried_events (or need not be). False for an object listed before 908 of a stream a received bucket carried for; the archived-position-index maintenance step reads it and sets it.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_archived_carried_candidates (
  event_id          UUID        NOT NULL PRIMARY KEY,
  stream_id         UUID        NOT NULL,
  first_version     BIGINT      NOT NULL,   -- the manifest row (stream_id, first_version) of the object that holds it
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  created_at        TIMESTAMPTZ NOT NULL,   -- when it was received: the position walk's order
  CONSTRAINT fk_archived_carried_candidates_manifest FOREIGN KEY (stream_id, first_version)
    REFERENCES __SCHEMA__.wh_archive_manifest (stream_id, first_version) ON DELETE CASCADE
);

-- The cascade's probe when a manifest row goes, and the stream's decision.
CREATE INDEX IF NOT EXISTS idx_archived_carried_candidates_object
  ON __SCHEMA__.wh_archived_carried_candidates (stream_id, first_version);

COMMENT ON TABLE __SCHEMA__.wh_archived_carried_candidates IS
'908 (#2727): received events without an origin position read from a stream''s archived objects, kept until every object of the stream is read and the stream is decided (wh_record_archived_carried_events). Removed with the manifest row of its object.';

-- The read-back's walk: the objects that still owe their positions or their carried events, empty once caught up.
CREATE INDEX IF NOT EXISTS idx_archive_manifest_unindexed
  ON __SCHEMA__.wh_archive_manifest (location_id, stream_id, first_version) WHERE NOT positions_indexed OR NOT carried_indexed;

DROP INDEX IF EXISTS __SCHEMA__.idx_archive_manifest_positions_unindexed;

SELECT __SCHEMA__.drop_all_overloads('_wh_mark_objects_without_carried_events');

-- Once: marks every object not read for its carried events whose stream no received bucket carried any event for, so
-- the read-back never reads it for this. Returns the objects marked.
-- <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Mark_LeavesToReadOnlyObjectsOfAStreamAReceivedBucketCarriedFor_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_mark_objects_without_carried_events()
RETURNS BIGINT AS $$
DECLARE
  v_marked BIGINT;
BEGIN
  UPDATE __SCHEMA__.wh_archive_manifest m
  SET carried_indexed = true
  WHERE NOT m.carried_indexed
    AND m.stream_id NOT IN (
      SELECT d.stream_id FROM __SCHEMA__.wh_stream_digests d
      WHERE d.origin_service_id <> __EMPTY_UUID__::uuid AND COALESCE(d.carried_count, 0) > 0);
  GET DIAGNOSTICS v_marked = ROW_COUNT;
  RETURN v_marked;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_mark_objects_without_carried_events() IS
'908 (#2727): once, on upgrade: marks read for their carried events the objects of a stream no received bucket carried for. Returns the objects marked.';

SELECT __SCHEMA__._wh_mark_objects_without_carried_events();

SELECT __SCHEMA__.drop_all_overloads('wh_record_archived_carried_events');

-- The record: the lines of one object (p_stream_id, p_first_version) the read-back read, received and without an origin
-- position (the caller filters; the eligibility and superseding tests are made here), staged under the stream's lock,
-- and the object marked. Once no object of the stream is left unread, the stream is decided by 801's rule and its staged
-- rows go. An object a restore or delete removed meanwhile records nothing. Returns whether the object was marked and how
-- many events went into wh_unplaced_carried_events.
-- <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Index_AReceivedEventArchivedToAnObjectWithoutItsPosition_IsPlacedInItsClosedWindowOnceTheOriginAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Index_RecordsByTheBucketRule_NotABucketThatCarriedNothing_NorASupersedingOrIneligibleEvent_NorOneHeldAgainAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Index_AStreamSpreadOverObjects_IsDecidedOnlyOnceEveryObjectIsRead_EvenPastAnUnreadableOneAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Index_AnObjectRemovedBeforeItsCarriedEventsAreRecorded_RecordsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_archived_carried_events(
  p_stream_id UUID,
  p_first_version BIGINT,
  p_event_ids UUID[],
  p_origins UUID[],
  p_scopes TEXT[],
  p_event_types TEXT[],
  p_flags INTEGER[],
  p_created_ats TIMESTAMPTZ[]
) RETURNS TABLE(indexed BOOLEAN, recorded INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_superseding CONSTANT INTEGER := 128;  -- EventFlags.Superseding (1 << 7), 295
  v_marked INTEGER;
  v_recorded INTEGER := 0;
BEGIN
  -- The emit chains', the archive coordinator's and the table store's per-stream key: no restore or delete interleaves.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  UPDATE __SCHEMA__.wh_archive_manifest m
  SET carried_indexed = true
  WHERE m.stream_id = p_stream_id AND m.first_version = p_first_version;
  GET DIAGNOSTICS v_marked = ROW_COUNT;
  IF v_marked = 0 THEN
    RETURN QUERY SELECT false, 0;
    RETURN;
  END IF;

  INSERT INTO __SCHEMA__.wh_archived_carried_candidates
    (event_id, stream_id, first_version, origin_service_id, scope_tenant, event_type, created_at)
  SELECT e.event_id, p_stream_id, p_first_version, e.origin, COALESCE(e.scope::jsonb ->> 't', ''), e.event_type,
         COALESCE(e.created_at, NOW())
  FROM unnest(p_event_ids, p_origins, p_scopes, p_event_types, p_flags, p_created_ats)
    AS e(event_id, origin, scope, event_type, flags, created_at)
  WHERE e.origin IS NOT NULL
    AND __DIGEST_ELIGIBLE_V2__(e)
    AND COALESCE(e.flags, 0) & c_flag_superseding = 0
  ORDER BY e.event_id
  ON CONFLICT (event_id) DO NOTHING;

  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = p_stream_id AND NOT m.carried_indexed) THEN
    RETURN QUERY SELECT true, 0;
    RETURN;
  END IF;

  -- Every object of the stream is read: decide it as 801's backfill decides the database archive.
  WITH staged AS (
    SELECT c.event_id, c.origin_service_id AS lane, c.scope_tenant AS tenant, c.event_type AS ty, c.created_at
    FROM __SCHEMA__.wh_archived_carried_candidates c
    WHERE c.stream_id = p_stream_id
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = c.event_id)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_unplaced_carried_events u WHERE u.event_id = c.event_id)
  ),
  buckets AS (
    SELECT x.lane, x.tenant, x.ty, SUM(x.n) AS n
    FROM (
      SELECT s.lane, s.tenant, s.ty, COUNT(*) AS n FROM staged s GROUP BY 1, 2, 3
      UNION ALL
      -- the events of the stream recorded already (by a cut, or 801's backfill of its staged rows) are carried too
      SELECT u.origin_service_id, u.scope_tenant, u.event_type, COUNT(*)
      FROM __SCHEMA__.wh_unplaced_carried_events u WHERE u.stream_id = p_stream_id GROUP BY 1, 2, 3
    ) x
    GROUP BY 1, 2, 3
  ),
  inserted AS (
    INSERT INTO __SCHEMA__.wh_unplaced_carried_events
      (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
    SELECT s.event_id, s.event_id, s.lane, s.tenant, s.ty, p_stream_id, s.created_at, NOW()
    FROM staged s
    JOIN buckets b ON b.lane = s.lane AND b.tenant = s.tenant AND b.ty = s.ty
    JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = p_stream_id
    WHERE d.carried_count >= b.n
    ORDER BY s.event_id
    ON CONFLICT (event_id) DO NOTHING
    RETURNING 1
  )
  SELECT COUNT(*)::int INTO v_recorded FROM inserted;

  DELETE FROM __SCHEMA__.wh_archived_carried_candidates c WHERE c.stream_id = p_stream_id;

  RETURN QUERY SELECT true, v_recorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_archived_carried_events(UUID, BIGINT, UUID[], UUID[], TEXT[], TEXT[], INTEGER[], TIMESTAMPTZ[]) IS
'908 (#2727): stages the received events without an origin position the maintenance step read from one archived object and marks the object read, under the stream''s lock; once every object of the stream is read, records them in wh_unplaced_carried_events by 801''s rule (the bucket''s carried_count covers them all). Not indexed (false) when the object is no longer listed.';
