-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1309_AnOriginAnnouncesItNamesItsChildIds.sql
-- Date: 2026-12-12
-- Description: An origin announces in its addressed-delivery hello that it names its composite children's ids on request,
--              and the placed-child re-ask asks an origin that announced it (#3067).
--
--              The re-ask (1305, 1308) asked only an origin recorded in wh_origin_answers_ids, which a positions answer with
--              stream versions records. Under stream order rule 1 a consumer whose held events are all positioned sends its
--              origin no ask at all, so no answer ever came, the origin was never recorded, and the re-ask never opened.
--              The origin's hello (startup and maintainer assignment) and each reply to one now carry its integrity
--              capability, and the handshake records the latest one heard per service, in its own database.
--
--                wh_service_integrity_capabilities   (new) the latest integrity capability each service announced, under its
--                                 name as the handshake normalizes it (CommandInboxNaming.NormalizeServiceName).
--                _wh_normalized_service_name   that normalization, for a name recorded elsewhere (the known origins).
--                wh_record_service_integrity_level   records an announcement; the latest heard replaces the one before.
--                wh_origin_names_child_ids   whether an origin answered as a release naming ids does (1305), or announced
--                                 it (level 1 or more) under the name its checkpoints carry (wh_integrity_known_origins).
--                wh_placed_child_reask_ask   1308's, copied whole, asking each origin wh_origin_names_child_ids allows.
--
--              Cost: one row per service heard; the gate is two primary-key lookups per identity stream's origin.
--
--              Rolling deploys: an older origin's hello carries no capability, which records level 0, so it is never asked
--              (unless it answered as a release naming ids does). While a new copy announces and an old copy answers, each
--              child is asked at most p_max_asks times. An older consumer never reads the table.
--
-- Reversal: reversible (the down file restores 1308's function and drops the rest)
-- Dependencies: 1308 (wh_placed_child_reask_ask), 1305 (wh_origin_answers_ids), 339 (wh_integrity_known_origins)
-- Objects: wh_service_integrity_capabilities, _wh_normalized_service_name, wh_record_service_integrity_level,
--          wh_origin_names_child_ids, wh_placed_child_reask_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_service_integrity_capabilities (
  service_name TEXT PRIMARY KEY,
  integrity_level INTEGER NOT NULL,
  announced_at TIMESTAMPTZ NOT NULL
);
COMMENT ON TABLE __SCHEMA__.wh_service_integrity_capabilities IS
'1309 (#3067): the latest integrity capability each service announced in its addressed-delivery hello or a reply to one, under its normalized name. Level 1 or more: it names its composite children''s ids on request.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_normalized_service_name');
-- <docs>messaging/addressed-delivery#the-integrity-capability</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginWhoseHelloAnnouncedItNamesIds_IsAsked_BeforeAnyAnswerAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_normalized_service_name(p_name TEXT)
RETURNS TEXT AS $$
  -- CommandInboxNaming.NormalizeServiceName: trimmed, lowercase, every character but an ASCII letter, a digit, '.', '-'
  -- and '_' read as '-'.
  SELECT regexp_replace(lower(btrim(p_name)), '[^a-z0-9._-]', '-', 'g');
$$ LANGUAGE sql IMMUTABLE;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_service_integrity_level');
-- <docs>messaging/addressed-delivery#the-integrity-capability</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginThatAnnouncedNothing_IsNeverAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnAnnouncementRecordedByTheDirectoryStore_SurvivesARestartAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_service_integrity_level(p_service_name TEXT, p_level INTEGER, p_now TIMESTAMPTZ)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_service_integrity_capabilities (service_name, integrity_level, announced_at)
  VALUES (__SCHEMA__._wh_normalized_service_name(p_service_name), p_level, p_now)
  ON CONFLICT (service_name) DO UPDATE SET integrity_level = EXCLUDED.integrity_level, announced_at = EXCLUDED.announced_at;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_service_integrity_level(TEXT, INTEGER, TIMESTAMPTZ) IS
'1309 (#3067): records the integrity capability a service announced in its latest hello or reply; the latest heard replaces the one before.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_names_child_ids');
-- <docs>messaging/addressed-delivery#the-integrity-capability</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginWhoseHelloAnnouncedItNamesIds_IsAsked_BeforeAnyAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginThatAnnouncedNothing_IsNeverAskedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_names_child_ids(p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_answers_ids a WHERE a.origin_service_id = p_origin)
      OR EXISTS (SELECT 1
                 FROM __SCHEMA__.wh_integrity_known_origins k
                 JOIN __SCHEMA__.wh_service_integrity_capabilities c
                   ON c.service_name = __SCHEMA__._wh_normalized_service_name(k.origin_service_name)
                 WHERE k.origin_service_id = p_origin AND c.integrity_level >= 1);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_names_child_ids(UUID) IS
'1309 (#3067): whether an origin names its composite children''s ids on request: it answered as such a release does (1305), or its addressed-delivery hello announced it under the name its checkpoints carry.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_reask_ask');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_TakesThePlacedChildrenOfAnIdentityStream_AtMostThreeTimes_WithADoublingWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AChildHeldAloneUnderItsCompositePrefix_IsAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ReadsAtMostItsBoundOfHeldEventsPerCall_AndGoesOnWhereItStoppedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AStreamReadToItsEnd_IsReadAgainOnlyOnceItsIdentityIsRecordedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_OnALargeOriginLane_ReadsTheIdentityStreamsByTheStreamIndex_NeverTheOriginLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginWhoseHelloAnnouncedItNamesIds_IsAsked_BeforeAnyAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ANewCopyAnnounces_WhileAnOldCopyAnswers_TheOldCopysAnswersSpendNothing_AndTheNewCopysSettlesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_reask_ask(
  p_batch INTEGER,
  p_recheck INTERVAL,
  p_now TIMESTAMPTZ,
  p_max_asks INTEGER DEFAULT 3,
  p_max_read INTEGER DEFAULT 2000
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_left INTEGER := GREATEST(p_max_read, 1);
  v_stream RECORD;
  v_read INTEGER;
  v_last INTEGER;
  v_more BOOLEAN;
  v_origin UUID;
  v_ids UUID[];
  v_present UUID[];
BEGIN
  -- 1308: the identity streams of origins that answer ids, in order, from where each was last read for the identity row
  -- it holds now; a stream read to its end for that row is passed.
  FOR v_stream IN
    SELECT d.origin_service_id AS origin, d.stream_id AS stream, d.lost_at AS lost_at,
           CASE WHEN m.lost_at = d.lost_at THEN m.read_through END AS after_version
    FROM (SELECT l.origin_service_id, l.stream_id, max(l.lost_at) AS lost_at
          FROM __SCHEMA__.wh_integrity_ledger l
          WHERE l.lost_reason = 'identity' AND l.lost_at IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
          GROUP BY l.origin_service_id, l.stream_id) d
    LEFT JOIN __SCHEMA__.wh_placed_child_reask_streams m
      ON m.origin_service_id = d.origin_service_id AND m.stream_id = d.stream_id
    -- 1309 (#3067): an origin that answered as a release naming ids does, or whose hello announced it.
    WHERE __SCHEMA__.wh_origin_names_child_ids(d.origin_service_id)
      AND (m.stream_id IS NULL OR m.lost_at <> d.lost_at OR NOT m.done)
    ORDER BY d.origin_service_id, d.stream_id
  LOOP
    EXIT WHEN v_left <= 0;
    -- One more row than the budget, through the stream index, says whether the stream goes on past it.
    WITH page AS MATERIALIZED (
      SELECT s.event_id, s.version, s.origin_service_id AS origin, s.origin_commit_sequence AS position,
             COALESCE(s.flags, 0) AS flags, row_number() OVER (ORDER BY s.version) AS rn
      FROM (SELECT es.event_id, es.version, es.origin_service_id, es.origin_commit_sequence, es.flags
            FROM __SCHEMA__.wh_event_store es
            WHERE es.stream_id = v_stream.stream
              AND es.version > COALESCE(v_stream.after_version, -2147483648)
            ORDER BY es.version
            LIMIT v_left + 1) s
    ), taken AS (
      INSERT INTO __SCHEMA__.wh_placed_child_reasks (event_id, origin_service_id)
      SELECT p.event_id, p.origin FROM page p
      WHERE p.rn <= v_left AND p.origin = v_stream.origin AND p.position IS NOT NULL
        AND p.flags & 4 <> 0 AND p.flags & 256 = 0
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_placed_child_origin_ids o WHERE o.event_id = p.event_id)
      ON CONFLICT (event_id) DO NOTHING
      RETURNING 1
    )
    SELECT count(*) FILTER (WHERE p.rn <= v_left), max(p.version) FILTER (WHERE p.rn <= v_left),
           COALESCE(bool_or(p.rn > v_left), false)
    INTO v_read, v_last, v_more
    FROM page p;

    INSERT INTO __SCHEMA__.wh_placed_child_reask_streams (origin_service_id, stream_id, lost_at, read_through, done)
    VALUES (v_stream.origin, v_stream.stream, v_stream.lost_at, COALESCE(v_last, v_stream.after_version), NOT v_more)
    ON CONFLICT (origin_service_id, stream_id) DO UPDATE SET
      lost_at = EXCLUDED.lost_at, read_through = EXCLUDED.read_through, done = EXCLUDED.done;
    -- A stream with nothing left still costs one, so the loop always ends.
    v_left := v_left - GREATEST(v_read, 1);
  END LOOP;

  -- 1308: a child whose origin id is recorded is forgotten (a join of two tables bounded by the legacy children). A due
  -- child gone from the store since (archived or purged) is forgotten when its batch is read, by the store's primary key:
  -- nothing here reads the store but the asked ids.
  DELETE FROM __SCHEMA__.wh_placed_child_reasks r
  USING __SCHEMA__.wh_placed_child_origin_ids p
  WHERE p.event_id = r.event_id;

  LOOP
    v_origin := NULL;
    SELECT r.origin_service_id INTO v_origin
    FROM __SCHEMA__.wh_placed_child_reasks r
    WHERE r.asks < GREATEST(p_max_asks, 0) AND (r.next_ask_at IS NULL OR r.next_ask_at <= p_now)
    ORDER BY r.origin_service_id
    LIMIT 1;
    IF v_origin IS NULL THEN
      RETURN;
    END IF;

    SELECT array_agg(x.event_id ORDER BY x.event_id) INTO v_ids
    FROM (
      SELECT r.event_id FROM __SCHEMA__.wh_placed_child_reasks r
      WHERE r.origin_service_id = v_origin AND r.asks < GREATEST(p_max_asks, 0)
        AND (r.next_ask_at IS NULL OR r.next_ask_at <= p_now)
      ORDER BY r.event_id
      LIMIT GREATEST(p_batch, 1)
    ) x;

    SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[]) INTO v_present
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids);
    IF cardinality(v_present) < cardinality(v_ids) THEN
      DELETE FROM __SCHEMA__.wh_placed_child_reasks r
      WHERE r.event_id = ANY(v_ids) AND NOT (r.event_id = ANY(v_present));
    END IF;

    IF cardinality(v_present) > 0 THEN
      UPDATE __SCHEMA__.wh_placed_child_reasks r
      SET asks = r.asks + 1, next_ask_at = p_now + p_recheck * power(2, r.asks)
      WHERE r.event_id = ANY(v_present);
      RETURN QUERY SELECT v_origin, v_present;
      RETURN;
    END IF;
    -- Every child of the batch was gone and is forgotten now: the next batch is read.
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_reask_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTEGER, INTEGER) IS
'1309 (#3067): the next batch of one origin''s composite children (EventFlags.NoRebroadcast) held placed without an origin id, in streams recorded as a settled identity difference, of an origin that answered as a release naming ids does, or whose addressed-delivery hello announced it; each asked at most p_max_asks times, waiting p_recheck * 2^asks between asks. Each call reads at most p_max_read held events of the identity streams, through the stream index, going on where the last call stopped.';
