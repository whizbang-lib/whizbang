-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1322_AnObjectsCarriedEventsAreRecordedAfterTheDetailRolledOff.sql
-- Date: 2026-12-13
-- Description: The read-back records the carried events of an archived object whose bucket's carried detail rolled off,
--              so they are placed into their epochs instead of staying at epoch -1 (#3074, #3073).
--
--              908 records an object's received events without a position into wh_unplaced_carried_events only when the
--              bucket's carried_count covers every one. Once the carried detail rolls off (wh_roll_off_carried_detail:
--              the detail NULL, carried_at kept) carried_count is NULL and nothing is recorded: the events stay counted in
--              the open window only, every closed window they belong to reads short by them, and a consumer asks its
--              origin for events it holds in its own archive.
--
--                wh_record_archived_carried_events   908's definition copied whole, with the delta: a bucket whose
--                                 detail rolled off, on a stream the store holds no event of, carried every event it
--                                 counts, so its event_count covering the events read back is the test, as 1255 accepts
--                                 such a bucket for a restore.
--
--              Cost: none added; one more probe of the stream's events for a rolled-off bucket only.
--
--              Rolling deploys: one definition in the database for every instance.
--
-- Reversal: reversible (the down file restores 908's definition)
-- Dependencies: 460 (the carried columns, the roll-off), 801 (wh_unplaced_carried_events), 908
--               (wh_record_archived_carried_events)
-- Objects: wh_record_archived_carried_events
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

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
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Index_ARolledOffBucketOfAWhollyArchivedStream_IsRecordedAsCarryingEveryEventItCountsAsync</tests>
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
       -- 1322 (#3074, #3073): a bucket whose carried detail rolled off (NULL detail, carried_at kept) on a stream the store
       -- holds no event of carried every event it counts: its count less nothing live covers what was read back, as 1255
       -- accepts it for a restore.
       OR (d.carried_lo IS NULL AND d.carried_at IS NOT NULL AND d.event_count >= b.n
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id))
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
'908 (#2727): stages the received events without an origin position the maintenance step read from one archived object and marks the object read, under the stream''s lock; once every object of the stream is read, records them in wh_unplaced_carried_events by 801''s rule (the bucket''s carried_count covers them all; 1322: or its detail rolled off on a stream the store holds nothing of, and its count covers them). Not indexed (false) when the object is no longer listed.';
