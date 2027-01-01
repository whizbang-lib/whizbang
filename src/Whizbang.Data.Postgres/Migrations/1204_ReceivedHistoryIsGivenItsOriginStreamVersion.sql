-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1204_ReceivedHistoryIsGivenItsOriginStreamVersion.sql
-- Date: 2026-12-09
-- Description: Received history stored before events carried their origin stream version is given it, through the
--              origin-position fill (#2994).
--
--              Since #2800 every event travels with the version its origin appended it at. Events received before that
--              hold none, and they are the ones whose commit sequences can be inverted within a stream (stamped before
--              migration 197). Stream order rule 2 (1200) orders two events by their versions only when both carry one,
--              so this history has to be given its versions before the rule can repair it.
--
--                the answer     wh_origin_positions_of: 1175's definition copied, one column appended (stream_version):
--                               the version this service appended the event at, for an event it wrote and holds in the
--                               store or the database archive. The position answer carries it (OriginPosition
--                               .StreamVersion); an origin of an earlier release answers none.
--                the walk       wh_origin_version_walk, one row per origin: how far its received events have been asked
--                               about (after_sequence), in the order of the origin's commit sequence
--                the ask        wh_origin_version_ask: the next batch of one origin's received events that hold a commit
--                               sequence and no origin stream version, after its walk's position; advances the walk past
--                               every row it read. Nothing is asked while rule 1 is in force: a version would decide
--                               nothing, and nothing changes before every instance has reached rule 2. The walk follows
--                               the origin's lane as it grows and never starts over on its own: an event an origin of
--                               this release answers without a version (it no longer holds the event) is not asked
--                               again. An operator who wants it asked again sets the origin's after_sequence back to 0.
--                the wait       wh_origin_version_ask_again: an origin of an earlier release answers no versions at all
--                               (its answer does not say it answers them). Its walk is then set back to the first event
--                               it was asked about and held until a later time, so its history is asked again, at the
--                               fill's lap pause, until the origin is upgraded. Either service can be upgraded first.
--                the fill       wh_fill_origin_stream_versions: writes each answered version on the event it names,
--                               where the event is held from that origin and holds none. Never an overwrite, and nothing
--                               while rule 1 is in force. It declares no rewind: the scheduled received-stream re-sequence
--                               then finds each stream whose stored order differs from its version order, stores it and
--                               rewinds its perspectives, at most so many per pass (ReceivedStreamResequenceOptions).
--
--              Not changed: origin commit sequences are never renumbered, and the fill of a missing commit sequence (561,
--              590, 801) is as it was; its answer now also fills the version of the events it positions.
--
--              Cost: the ask reads the origin's lane index (idx_event_store_origin_lane) from the walk's position, at
--              most its read bound per call, and the heap rows of what it reads; the fill is one update per answered
--              event of a column no index holds and no trigger watches. Both run in the maintenance cycle and on the
--              idle-gated integrity drain, never on the receive, claim or drain path.
--
--              Number 1204: the fifth of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: lossy (the down file restores 1175's answer and drops the walk; versions already filled stay, and are read
--           by rule 1 as any received event's version is)
-- Dependencies: 1175 (wh_origin_positions_of), 912 (wh_event_store.origin_stream_version), 155
--               (idx_event_store_origin_lane), 1200 (the switch)
-- Objects: wh_origin_positions_of, wh_origin_version_walk, wh_origin_version_ask, wh_fill_origin_stream_versions,
--          wh_origin_version_ask_again
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_of');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_fill_origin_stream_versions');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_ask_again');

-- ── wh_origin_positions_of: last word 1175, copied whole, with the event's stream version (1204) ──
-- ── wh_origin_positions_of: last word 800, copied whole; 990 answers a superseding key's place ──
-- 1175 (#2967): and an event written here that a purge removed, from the position the purge kept.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <docs>resilience/stream-integrity#a-purged-event-keeps-its-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedEventPositionsSqlTests.cs:Purge_ByPolicy_KeepsEachOwnEventsPosition_SoTheOriginStillPlacesItAsync</tests>
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPlaceCheckSqlTests.cs:TheOrigin_AnswersTheKeysPlaceInItsOwnLane_ForEveryCopyItHoldsAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Answer_CarriesTheVersionTheOriginAppendedTheEventAt_ForAnEventItWroteAndHoldsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_of(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, state TEXT, commit_sequence BIGINT, tenant_scope TEXT, event_type TEXT, stream_id UUID,
              slot_place BIGINT,
              -- 1204 (#2994): appended, so a caller that reads the columns it names reads what it read before.
              stream_version BIGINT) AS $$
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
         END,
         -- 1204 (#2994): the version this service appended the event at in its stream, for an event it wrote and still
         -- holds, in the store or the database archive. An event kept only as a position (archived to an object store,
         -- or purged) is answered without one.
         CASE
           WHEN es.event_id IS NOT NULL AND es.origin_service_id IS NULL THEN es.version::BIGINT
           WHEN es.event_id IS NULL AND a.origin_service_id IS NULL AND a.commit_sequence IS NOT NULL THEN a.version::BIGINT
         END
  FROM (SELECT DISTINCT x.eid FROM unnest(p_event_ids) AS x(eid)) u
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_event_archive a ON a.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_archived_event_positions p ON p.event_id = u.eid
  LEFT JOIN __SCHEMA__.wh_purged_event_positions pp ON pp.event_id = u.eid
  ORDER BY u.eid;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_of(UUID[]) IS
  '1175 (#2967): also answers an event this service wrote that a stream purge removed, from the position the purge kept (wh_purged_event_positions), as archived. 990 (#2865): a superseding key''s place in this service''s own lane. 800 (#2701): an event archived to an object store. Every asked event: positioned, unstamped, archived or unknown. 1204 (#2994): and the stream version it appended the event at (stream_version), for an event it wrote and holds.';

-- ── the walk ──
CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_origin_version_walk (
  origin_service_id UUID PRIMARY KEY,
  after_sequence BIGINT NOT NULL DEFAULT 0,
  asked BIGINT NOT NULL DEFAULT 0,
  filled BIGINT NOT NULL DEFAULT 0,
  updated_at TIMESTAMPTZ,
  next_ask_at TIMESTAMPTZ
);

COMMENT ON TABLE __SCHEMA__.wh_origin_version_walk IS
  'Issue #2994: one row per origin: how far (after_sequence, the origin''s commit sequence) its received events have been '
  'asked about for their origin stream version, how many were asked and how many versions were filled. next_ask_at '
  'holds the walk back while the origin runs a release that answers no versions. Setting after_sequence back to 0 asks '
  'the origin''s history again.';

-- ── wh_origin_version_ask: the next batch of one origin's received events that hold no origin stream version ──
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_NamesTheReceivedEventsThatHoldASequenceAndNoVersion_InTheOriginsOrder_AndAdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_WhileRuleOneIsInForce_AsksNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_TakesTheOriginAskedLongestAgo_AndReadsNoMoreThanItsBoundAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_version_ask(
  p_batch_size INTEGER,
  p_max_read INTEGER,
  p_now TIMESTAMPTZ
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], rows_read INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after BIGINT;
  v_ids UUID[];
  v_read INTEGER;
  v_last BIGINT;
BEGIN
  -- Rule 1 orders nothing by a filled version, and nothing changes before every instance has reached rule 2.
  IF NOT __SCHEMA__._wh_stream_order_version_first() THEN
    RETURN;
  END IF;

  -- Every origin events are held from, one probe of the lane index per origin (a skip scan).
  INSERT INTO __SCHEMA__.wh_origin_version_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_sequence INTO v_origin, v_after
  FROM __SCHEMA__.wh_origin_version_walk w
  -- An origin that answered no versions (an earlier release) is asked again only once its wait has passed.
  WHERE w.next_ask_at IS NULL OR w.next_ask_at <= p_now
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  -- Up to v_bound rows after the walk's position, in the origin's order; the batch consumes every row up to its
  -- v_batch-th one without a version, so a run of versioned rows never spends a request.
  WITH r AS (
    SELECT es.event_id, es.origin_commit_sequence AS seq, es.origin_stream_version IS NULL AS unversioned
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = v_origin
      AND es.origin_commit_sequence > v_after
    ORDER BY es.origin_commit_sequence
    LIMIT v_bound
  ),
  numbered AS (
    SELECT r.*, count(*) FILTER (WHERE r.unversioned) OVER (ORDER BY r.seq) AS asked_so_far
    FROM r
  )
  SELECT array_agg(n.event_id ORDER BY n.seq) FILTER (WHERE n.unversioned), count(*)::int, max(n.seq)
    INTO v_ids, v_read, v_last
  FROM numbered n
  WHERE n.asked_so_far < v_batch OR (n.asked_so_far = v_batch AND n.unversioned);

  UPDATE __SCHEMA__.wh_origin_version_walk w
  SET after_sequence = COALESCE(v_last, w.after_sequence),
      asked = w.asked + COALESCE(cardinality(v_ids), 0),
      updated_at = p_now
  WHERE w.origin_service_id = v_origin;

  RETURN QUERY SELECT v_origin, COALESCE(v_ids, ARRAY[]::UUID[]), COALESCE(v_read, 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_version_ask(INTEGER, INTEGER, TIMESTAMPTZ) IS
  'Issue #2994: takes the origin asked longest ago and returns the next p_batch_size of its received events that hold a '
  'commit sequence and no origin stream version, after its walk''s position, reading at most p_max_read rows; advances '
  'the walk past every row it consumed. Nothing while stream order rule 1 is in force. Called by the origin-position-fill '
  'maintenance step.';

-- ── wh_origin_version_ask_again: an origin of an earlier release answered no versions; its walk goes back and waits ──
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:AnAnswerFromAnOriginOfAnEarlierRelease_SetsTheWalkBack_AndWaits_SoItsHistoryIsAskedAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_version_ask_again(
  p_origin UUID,
  p_event_ids UUID[],
  p_not_before TIMESTAMPTZ
) RETURNS BIGINT AS $$
DECLARE
  v_first BIGINT;
BEGIN
  -- The first of the named events the walk asked this origin about and that still holds no version.
  SELECT min(es.origin_commit_sequence) INTO v_first
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_origin
    AND es.origin_commit_sequence IS NOT NULL
    AND es.origin_stream_version IS NULL;
  IF v_first IS NULL THEN
    RETURN NULL;
  END IF;

  -- Only an origin the walk has asked: a position answer that arrives before any version ask changes nothing.
  UPDATE __SCHEMA__.wh_origin_version_walk w
  SET after_sequence = LEAST(w.after_sequence, v_first - 1),
      next_ask_at = GREATEST(w.next_ask_at, p_not_before)
  WHERE w.origin_service_id = p_origin;
  IF NOT FOUND THEN
    RETURN NULL;
  END IF;
  RETURN v_first;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_version_ask_again(UUID, UUID[], TIMESTAMPTZ) IS
  'Issue #2994: an origin that runs an earlier release answered a version ask without versions. Sets its walk back to '
  'just before the first named event still held from it with a commit sequence and no origin stream version, and holds '
  'the walk until p_not_before, so the history is asked again once the origin is upgraded. Returns that event''s commit '
  'sequence, or NULL when no named event qualifies or the walk has not asked the origin yet, and nothing changes.';

-- ── wh_fill_origin_stream_versions: writes the answered versions, where the event holds none ──
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Fill_WritesTheAnsweredVersion_OnlyWhereTheEventIsHeldFromThatOriginAndHoldsNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Fill_WhileRuleOneIsInForce_WritesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Fill_DeclaresNoRewind_TheResequenceDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_fill_origin_stream_versions(
  p_origin UUID,
  p_event_ids UUID[],
  p_versions BIGINT[]
) RETURNS INTEGER AS $$
DECLARE
  v_filled INTEGER := 0;
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_versions) THEN
    RAISE EXCEPTION 'wh_fill_origin_stream_versions: % event ids and % versions must pair by position',
      cardinality(p_event_ids), cardinality(p_versions);
  END IF;
  IF NOT __SCHEMA__._wh_stream_order_version_first() THEN
    RETURN 0;
  END IF;

  -- In stream then version order, so two fills of overlapping events take their row locks in one order.
  WITH named AS (
    SELECT es.event_id, m.ver
    FROM unnest(p_event_ids, p_versions) AS m(eid, ver)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
    WHERE es.origin_service_id = p_origin AND es.origin_stream_version IS NULL AND m.ver > 0
    ORDER BY es.stream_id, es.version
    FOR UPDATE OF es
  ),
  written AS (
    UPDATE __SCHEMA__.wh_event_store es
    SET origin_stream_version = n.ver
    FROM named n
    WHERE es.event_id = n.event_id
    RETURNING 1
  )
  SELECT count(*)::int INTO v_filled FROM written;

  IF v_filled > 0 THEN
    UPDATE __SCHEMA__.wh_origin_version_walk w
    SET filled = w.filled + v_filled
    WHERE w.origin_service_id = p_origin;
  END IF;
  RETURN v_filled;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_fill_origin_stream_versions(UUID, UUID[], BIGINT[]) IS
  'Issue #2994: writes each answered origin stream version on the event it names, where the event is held from p_origin '
  'and holds none (never an overwrite), and counts them on the origin''s walk. Nothing while stream order rule 1 is in '
  'force. Declares no rewind: the received-stream re-sequence stores each stream whose order the versions change.';
