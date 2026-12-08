-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1036_AnArchivedStreamsLaneSplitIsReturnedByItsBucket.sql
-- Date: 2026-12-08
-- Description: Events an origin holds as received from a consumer go back to that consumer's own lane also when the
--              origin no longer stores them live: from its database archive by each event's recorded origin, and from
--              the digest bucket it keeps under the consumer's lane when the stream was archived to an object store
--              (#2943).
--
--              A release before #2032 answered a repair with every event it held of a stream, including those it had
--              received from the asker, all named as its own. The asker filed them under the origin, while the origin
--              keeps them under the asker's lane: the origin's answers fold only its own lane, so the asker reads them as
--              a surplus no repair resolves. 792's proof returns such events when the origin names them, but it read the
--              origin's live store only, and on the streams found split the origin had archived the stream whole: it named
--              nothing. #2032 keeps every repair to events the answering service wrote, so no repair splits a stream any
--              more; this heals the history an earlier release split.
--
--                the archive     wh_integrity_held_as_received_from, copied from 792 with the delta: an event the
--                                database archive (wh_event_archive) holds with the asker as its origin is named too.
--                the bucket      wh_integrity_requester_lane_digests (new): the origin's stored buckets under the asker's
--                                lane for the streams a re-check names. Every cut keeps its bucket (460), and an object
--                                store keeps no per-event record of a received event's lane (the position index holds
--                                only events written there), so the bucket is the one exact record of what the origin
--                                holds under that lane, whatever it archived. Reads the buckets by their key.
--                the own set     wh_integrity_own_event_ids (new): per such bucket, the ids of the origin's OWN events
--                                in it: stored with no origin, in its database archive with no origin, or recorded in the
--                                object-store position index (which records only events written there). Reads each
--                                source by its stream key.
--                the return      wh_integrity_restore_written_here_by_lane (new), at the asker: per bucket the origin
--                                reported, the events the asker holds under that origin in the bucket that are NOT among
--                                the origin's own, returned to its own lane through 792's wh_restore_proven_written_here
--                                only when they fold to the bucket exactly: both digest lanes, both id lanes and the count.
--                                The origin's own set only proposes the events; the origin's bucket decides them, so an
--                                event the origin never held under the asker's lane is never moved (a real surplus folds
--                                to something else), and a set the proposal does not reproduce moves nothing. An event's
--                                first hop is not used: the held copies of the history found split name no service.
--
--              Rolling deploy: the request field that asks for the buckets and the answer field that carries them are new
--              and optional. An origin on an earlier release answers no bucket, and an asker on one asks for none; both
--              behave as before.
--
-- Reversal: reversible (the down file restores 792's proof and drops the two functions)
-- Dependencies: 792 (wh_integrity_held_as_received_from, copied with the delta above; wh_restore_proven_written_here),
--               085 (wh_event_archive), 087 (wh_stream_digests, id lanes), 461 (_wh_slot_id, _wh_is_slot_anchor),
--               662 (the eligibility rule), 800 (wh_archived_event_positions)
-- Objects: wh_integrity_held_as_received_from, wh_integrity_requester_lane_digests, wh_integrity_own_event_ids,
--          wh_integrity_restore_written_here_by_lane
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The origin: which of the given event ids it holds as received from p_requester_service_id, stored or in its database
-- archive. Primary-key probes on both.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_held_as_received_from');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:HeldAsReceivedFrom_NamesOnlyTheEventsReceivedFromTheAsker_AmongThoseItAskedAboutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:HeldAsReceivedFrom_NamesAnEventItsDatabaseArchiveHoldsFromTheAskerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_held_as_received_from(
  p_requester_service_id UUID,
  p_event_ids UUID[]
) RETURNS TABLE(event_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT h.event_id
  FROM (
    SELECT es.event_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids)
      AND es.origin_service_id = p_requester_service_id
    UNION
    -- 1036 (#2943): what the database archive holds, with the origin it recorded.
    SELECT a.event_id
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.event_id = ANY(p_event_ids)
      AND a.origin_service_id = p_requester_service_id
  ) h
  WHERE p_requester_service_id <> __EMPTY_UUID__::uuid
  ORDER BY h.event_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_held_as_received_from(UUID, UUID[]) IS
  '1036 (#2943): also an event the database archive holds with p_requester_service_id as its origin. 792 (#2657): which '
  'of p_event_ids this store holds as received from p_requester_service_id (stored with that service as their origin). '
  'The proof an asker lacks that it wrote them: the answer it returns them to its local lane on.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The origin: its stored buckets under the asker's lane for the named streams (and types; NULL: every type), each
-- holding something. Reads wh_stream_digests by its key.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_requester_lane_digests');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:RequesterLaneDigests_AreTheBucketsUnderTheAskersLane_ForTheNamedStreamsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceLaneSplitRealShapeTests.cs:AStreamArchivedWholeAtTheOrigin_SplitAcrossItsLanes_ReturnsTheConsumersEventsAndHealsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_requester_lane_digests(
  p_requester_service_id UUID,
  p_event_types TEXT[],
  p_stream_ids UUID[]
) RETURNS TABLE(tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT d.scope_tenant, d.event_type, d.stream_id, d.digest_lo, d.digest_hi, d.event_count, d.id_lo, d.id_hi
  FROM __SCHEMA__.wh_stream_digests d
  WHERE d.origin_service_id = p_requester_service_id
    AND p_requester_service_id <> __EMPTY_UUID__::uuid
    AND d.stream_id = ANY(COALESCE(p_stream_ids, ARRAY[]::uuid[]))
    AND d.event_count > 0
    AND (p_event_types IS NULL
         OR d.event_type IN (SELECT __SCHEMA__.normalize_event_type(t) FROM unnest(p_event_types) AS t))
  ORDER BY d.stream_id, d.scope_tenant, d.event_type;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_requester_lane_digests(UUID, TEXT[], UUID[]) IS
  '1036 (#2943): the stored digest buckets this origin holds under p_requester_service_id''s lane for p_stream_ids (and '
  'p_event_types; NULL every type), each holding something. Kept by every cut, so exact for an archived stream too.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The origin: per bucket (tenant, type, stream), the ids of its own events in it, stored, in the database archive or in
-- the object-store position index. Reads each source by its stream key.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_own_event_ids');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:OwnEventIds_AreTheOriginsOwnEventsOfTheBuckets_StoredOrArchivedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceLaneSplitRealShapeTests.cs:AStreamArchivedWholeAtTheOrigin_SplitAcrossItsLanes_ReturnsTheConsumersEventsAndHealsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_own_event_ids(
  p_tenant_scopes TEXT[],
  p_event_types   TEXT[],
  p_stream_ids    UUID[]
) RETURNS TABLE(stream_id UUID, tenant TEXT, event_type TEXT, event_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT DISTINCT b.sid, COALESCE(b.tenant, ''), b.etype, o.event_id
  FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS b(tenant, etype, sid)
  CROSS JOIN LATERAL (
    SELECT es.event_id FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = b.sid AND es.origin_service_id IS NULL
      AND es.event_type = b.etype AND COALESCE(es.scope ->> 't', '') = COALESCE(b.tenant, '')
    UNION
    SELECT a.event_id FROM __SCHEMA__.wh_event_archive a
    WHERE a.stream_id = b.sid AND a.origin_service_id IS NULL
      AND a.event_type = b.etype AND COALESCE(a.scope ->> 't', '') = COALESCE(b.tenant, '')
    UNION
    SELECT p.event_id FROM __SCHEMA__.wh_archived_event_positions p
    WHERE p.stream_id = b.sid AND p.event_type = b.etype AND COALESCE(p.tenant_scope, '') = COALESCE(b.tenant, '')
  ) o
  ORDER BY 1, 2, 3, 4;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_own_event_ids(TEXT[], TEXT[], UUID[]) IS
  '1036 (#2943): per (tenant, type, stream) bucket, the ids of this service''s own events in it: stored with no origin, in '
  'the database archive with no origin, or in the object-store position index (events written here). The set an asker '
  'leaves out when it proposes which of its events the origin holds under its lane.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The asker: per bucket the origin holds under this service's lane, the events held here under that origin in the
-- bucket that are not the origin's own, returned to the local lane only when they fold to exactly that bucket. Returns
-- the rows moved.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_restore_written_here_by_lane');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneSplitProofSqlTests.cs:RestoreByLane_ReturnsTheEventsThatFoldToTheOriginsBucket_AndNoneWhenTheyDoNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceLaneSplitRealShapeTests.cs:ARealSurplus_EventsTheOriginNeverHeldUnderEitherLane_IsNotReattributedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_restore_written_here_by_lane(
  p_origin_service_id UUID,
  p_origin_own        UUID[],
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_digest_los        BIGINT[],
  p_digest_his        BIGINT[],
  p_id_los            BIGINT[],
  p_id_his            BIGINT[],
  p_counts            INTEGER[]
) RETURNS INTEGER AS $$
DECLARE
  v_ids UUID[];
BEGIN
  SELECT array_agg(m.event_id) INTO v_ids
  FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids, p_digest_los, p_digest_his, p_id_los, p_id_his, p_counts)
    AS b(tenant, etype, sid, lo, hi, ilo, ihi, n)
  CROSS JOIN LATERAL (
    SELECT array_agg(c.event_id) AS ids, bit_xor(__SCHEMA__._wh_digest_lane(c.did, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(c.did, 1)) AS hi, bit_xor(__SCHEMA__._wh_digest_lane(c.did, 2)) AS ilo,
           bit_xor(__SCHEMA__._wh_digest_lane(c.did, 3)) AS ihi, COUNT(*)::int AS n
    FROM (
      SELECT es.event_id,
             CASE WHEN es.supersede_key IS NULL THEN es.event_id
                  ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS did
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = b.sid
        AND es.origin_service_id = p_origin_service_id
        AND COALESCE(es.scope ->> 't', '') = COALESCE(b.tenant, '')
        AND (CASE WHEN es.supersede_key IS NULL THEN es.event_type
                  ELSE COALESCE(es.supersede_slot_type, es.event_type) END) = b.etype
        AND __DIGEST_ELIGIBLE_V2__(es)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id,
               COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id,
               es.origin_commit_sequence, es.version))
        AND es.event_id <> ALL(COALESCE(p_origin_own, ARRAY[]::uuid[]))
    ) c
  ) f
  CROSS JOIN LATERAL unnest(f.ids) AS m(event_id)
  WHERE f.n = b.n AND f.lo = b.lo AND f.hi = b.hi
    AND f.ilo IS NOT DISTINCT FROM b.ilo AND f.ihi IS NOT DISTINCT FROM b.ihi;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;
  RETURN __SCHEMA__.wh_restore_proven_written_here(p_origin_service_id, v_ids);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_restore_written_here_by_lane(UUID, UUID[], TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], INTEGER[]) IS
  '1036 (#2943): per bucket p_origin_service_id holds under this service''s lane, returns to the local lane the events held '
  'here under that origin in the bucket that are not among p_origin_own (the origin''s own events), only when they fold to '
  'the bucket exactly (both digest lanes, both id lanes, the count), through wh_restore_proven_written_here. Returns the rows moved.';
