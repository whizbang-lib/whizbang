-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1324_AnAnswerSettlesOnlyTheRequestItAnswers.sql
-- Date: 2026-12-14
-- Description: An origin positions answer settles a placed child's re-ask only when it answers the request the child was
--              asked under, and only when the answering instance's level can answer that question (#3087, owner's
--              decision).
--
--              In a rolling deploy the origin placed legacy composite children by correspondence while the consumer still
--              ran the earlier release, which keeps no origin id. Once the consumer upgraded, the stream-version walk asked
--              those children by the ids they are held under, without the held set; an instance that names ids answered
--              them unknown there, and that answer marked their re-ask answered before it was ever sent. The pair never
--              sealed. Every answer now carries the answering instance's integrity level (OriginPositionsAnswer
--              .IntegrityLevel), and a question is settled only by an answer to it from an instance whose level can answer
--              it.
--
--                wh_placed_child_reasks.asked_request_id   (new) the request a child's latest re-ask was sent under.
--                wh_placed_child_reask_ask   1310's definition copied whole, with p_request_id (default NULL) recorded on
--                                 each asked child in the update that schedules the ask: no write added.
--                wh_record_origin_answers_ids   1314's definition copied whole, with p_request_id (default NULL): called for an answer at
--                                 the level that names ids, it settles only the children asked under the answered request.
--                wh_placed_child_reask_give_back   (new) for an answer to a re-ask from an instance below that level: not
--                                 evidence, so the ask it answered is given back (asks less one) and the question stays
--                                 open, asked again at its interval. Returns the rows given back.
--
--              Cost: the ask's existing update sets one more column; an answer below the level updates the rows of its
--              own request, by the origin index and the request id. Nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: an instance of an earlier release calls both functions without the request (it defaults
--              to NULL): its asks record none and its answers settle none, so its re-asks stay open for a current
--              instance to ask and settle, bounded by the asks it spent.
--
-- Reversal: reversible (the down file restores 1310's ask and 1314's record, drops the give-back and the column)
-- Dependencies: 1305 (wh_placed_child_reasks), 1310 (wh_placed_child_reask_ask), 1314 (wh_record_origin_answers_ids)
-- Objects: wh_placed_child_reasks.asked_request_id, wh_placed_child_reask_ask, wh_record_origin_answers_ids,
--          wh_placed_child_reask_give_back
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_placed_child_reasks ADD COLUMN IF NOT EXISTS asked_request_id UUID NULL;

COMMENT ON COLUMN __SCHEMA__.wh_placed_child_reasks.asked_request_id IS
'1324 (#3087): the request the child''s latest re-ask was sent under. Only an answer to it, from an instance at the level that names composite child ids, settles the row.';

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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnUnresolvedRow_BecomesARecordedLoss_OnceItsChildrenWereAskedTheBoundedTimes_AndTheLastAnswerHadItsWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginThatNeverAnnounces_KeepsItsRowsUnresolved_WithNoTimeoutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnUnresolvedStreamWithNoChildToAsk_IsARecordedLossOnceItWasReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerToAnotherRequest_LeavesAPlacedChildsReaskOpen_AndTheAnswerToItSettlesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_reask_ask(
  p_batch INTEGER,
  p_recheck INTERVAL,
  p_now TIMESTAMPTZ,
  p_max_asks INTEGER DEFAULT 3,
  p_max_read INTEGER DEFAULT 2000,
  p_request_id UUID DEFAULT NULL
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
          -- 1310 (#3070): only what is still unresolved; a recorded loss is asked no more.
          WHERE l.lost_reason = 'identity_unresolved' AND l.lost_at IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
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

  -- 1310 (#3070): an unresolved stream whose asks are spent becomes a recorded loss, with its reason: read to its end for
  -- the identity row it holds, of an origin that names ids, and no child of it from that origin with an ask to come or an
  -- answer still awaited (the last ask's wait not passed). An origin that never named ids is never asked, so nothing is
  -- spent: its rows stay unresolved, holding the seal. At most p_max_read streams a call, through their markers.
  WITH spent AS (
    SELECT m.origin_service_id, m.stream_id
    FROM __SCHEMA__.wh_placed_child_reask_streams m
    WHERE m.done
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
                  WHERE l.origin_service_id = m.origin_service_id AND l.stream_id = m.stream_id
                    AND l.lost_reason = 'identity_unresolved' AND l.lost_at <= m.lost_at)
      AND __SCHEMA__.wh_origin_names_child_ids(m.origin_service_id)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es
        JOIN __SCHEMA__.wh_placed_child_reasks r ON r.event_id = es.event_id
        WHERE es.stream_id = m.stream_id AND es.origin_service_id = m.origin_service_id
          AND (r.asks < GREATEST(p_max_asks, 0) OR (r.next_ask_at > p_now AND r.next_ask_at <> 'infinity'::timestamptz)))
    ORDER BY m.origin_service_id, m.stream_id
    LIMIT GREATEST(p_max_read, 1)
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET lost_reason = 'identity'
  FROM spent x
  WHERE l.origin_service_id = x.origin_service_id AND l.stream_id = x.stream_id AND l.lost_reason = 'identity_unresolved';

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
      -- 1324 (#3087): the request the batch is asked under, folded into the update that schedules the ask; only an answer
      -- to it settles these rows.
      SET asks = r.asks + 1, next_ask_at = p_now + p_recheck * power(2, r.asks), asked_request_id = p_request_id
      WHERE r.event_id = ANY(v_present);
      RETURN QUERY SELECT v_origin, v_present;
      RETURN;
    END IF;
    -- Every child of the batch was gone and is forgotten now: the next batch is read.
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_reask_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTEGER, INTEGER, UUID) IS
'1324 (#3087): records on each asked child the request it is asked under (p_request_id). 1310 (#3070): as 1309 (#3067), of unresolved identity rows only, recording a stream lost once its asks are spent. The next batch of one origin''s composite children (EventFlags.NoRebroadcast) held placed without an origin id, in streams recorded as a settled identity difference, of an origin that answered as a release naming ids does, or whose addressed-delivery hello announced it; each asked at most p_max_asks times, waiting p_recheck * 2^asks between asks. Each call reads at most p_max_read held events of the identity streams, through the stream index, going on where the last call stopped.';


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- ── wh_record_origin_answers_ids: 1314's, copied whole; 1324 settles only the rows asked under the answered request ──
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:AnOriginFirstAnsweringAsANewRelease_MakesItsChildrenAnsweredByTheEarlierOneDueAtOnce_AndWakesItsWalkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerToAnotherRequest_LeavesAPlacedChildsReaskOpen_AndTheAnswerToItSettlesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[], p_request_id UUID DEFAULT NULL)
RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_origin_answers_ids (origin_service_id, recorded_at)
  VALUES (p_origin, p_now)
  ON CONFLICT (origin_service_id) DO NOTHING;
  -- 1314 (#3076): the first answer as such a release: the children only an earlier release answered unknown are asked
  -- again at once, under the walk's batch, and the walk parked over them wakes.
  IF FOUND THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = '-infinity'
    WHERE u.origin_service_id = p_origin AND u.unable_answers > 0;
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET parked_lo = NULL, parked_hi = NULL, parked_count = NULL, next_lap_at = NULL
    WHERE w.origin_service_id = p_origin;
  END IF;
  -- A placed child such an origin answered is not asked again: it named the id when it could place the child, and a
  -- child it could not place is not placed by asking again. Only one whose answer was lost is asked again. 1324 (#3087):
  -- only an answer to the request the child was asked under settles it; an answer to another question (the stream-version
  -- walk asks a placed child by the id it is held under, without the held set) leaves its re-ask open.
  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET next_ask_at = 'infinity'
  WHERE r.event_id = ANY(p_answered) AND r.origin_service_id = p_origin AND r.asked_request_id = p_request_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[], UUID) IS
'1324 (#3087): called for an answer from an instance at the level that names composite child ids, and settles only the re-asks asked under the answered request (p_request_id). 1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered. 1314 (#3076): the first time, its children only an earlier release answered unknown are due at once, and its position walk wakes.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_reask_give_back');
-- <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ANewCopyAnnounces_WhileAnOldCopyAnswers_TheOldCopysAnswersSpendNothing_AndTheNewCopysSettlesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_reask_give_back(p_origin UUID, p_request_id UUID)
RETURNS INTEGER AS $$
  WITH given AS (
    UPDATE __SCHEMA__.wh_placed_child_reasks r
    SET asks = GREATEST(r.asks - 1, 0), asked_request_id = NULL
    WHERE r.origin_service_id = p_origin AND r.asked_request_id = p_request_id
    RETURNING 1
  )
  SELECT count(*)::int FROM given;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_reask_give_back(UUID, UUID) IS
'1324 (#3087): an answer to a placed-child re-ask from an instance below the level that names composite child ids is not evidence: the ask it answered is given back on each child asked under that request (asks less one), so it spends none of the bound, and the question stays open, asked again at its interval. Returns the rows given back.';
