-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 936_TheOriginPositionFillAsksOnlyAboutComparedEvents.sql
-- Date: 2026-12-05
-- Description: The origin position fill asks only about the events an integrity digest counts, and a batch reads past
--              the rows it does not ask about (#2862).
--
--              The walk (wh_origin_position_ask, 561 to 801) asked an origin for the position of every received event held
--              without one, whatever its kind. An event of an exempt type (the audit records), an ephemeral one and one
--              delivered at most once never enter an integrity comparison, so their positions decide nothing, yet they were
--              asked, answered unknown, recorded, and asked again once a day. Worse, a batch was a fixed number of held
--              rows: rows answered unknown within the recheck interval were read and not asked, so a batch of them sent
--              nothing and still spent one request of the cycle's budget, and a receiver whose held rows were mostly such
--              rows filled a few thousand positions a cycle.
--
--                the rule         an event is asked about only when the digest eligibility rule counts it
--                                 (__DIGEST_ELIGIBLE_V2__, version 2: not ephemeral, not at most once, not excluded,
--                                 not an exempt type). The rule is the one every digest path reads; nothing here
--                                 restates it. An excluded event was already left out (663); it still is, by the rule.
--                the walk         wh_origin_position_ask takes p_max_read: a batch reads up to that many held rows of
--                                 the origin, in the walk's order after its cursor, and takes the first p_batch_size it
--                                 asks about. It consumes every row up to and including the last one it takes (or every
--                                 row it read, when it took fewer), so the cursor passes the rows it does not ask about
--                                 and the next batch starts after them. The lap ends when the read reached the end of
--                                 the origin's held rows and consumed them all. It also returns what it passed:
--                                 passed_unknown (counted, answered unknown within the recheck interval) and
--                                 passed_ineligible (not counted by the rule), so the cycle can say why it asked nothing.
--                                 The four and three argument forms an instance of the previous release calls read
--                                 p_batch_size rows, as before, and return their three columns; they ask by the rule too.
--                the records      _wh_drop_ineligible_position_unknowns forgets the unknown answers recorded for events
--                                 the rule does not count; this file runs it once. They were asked only because the walk
--                                 asked about every held row, and are never asked again.
--
--              Cost: the walk reads the same held index (idx_event_store_unsequenced_received) by the same cursor, now up
--              to p_max_read entries per batch instead of p_batch_size, and evaluates the rule on each row it reads (the
--              flags and the type it already fetches). No write path changes. The delete probes the store by primary key
--              once per recorded unknown answer.
--
--              Number 936: 931 to 935 are taken by changes in flight.
--
-- Reversal: lossy (the walk goes back to 801's definition; the dropped unknown answers stay dropped, and an event they
--           named is asked once more by the restored walk)
-- Dependencies: 801 (last word of wh_origin_position_ask, wh_unplaced_carried_events), 800 (the recheck), 663 (the
--               exclusion flag), 662 (the eligibility rule, version 2), 561 (wh_origin_position_walk,
--               wh_origin_position_unknown, idx_event_store_unsequenced_received)
-- Objects: wh_origin_position_ask, _wh_drop_ineligible_position_unknowns
-- Constants: the double-underscore tokens in this file (for example __DIGEST_ELIGIBLE_V2__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── wh_origin_position_ask: last word 801, copied whole (every form); 936 asks by the rule and reads past what it skips ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksOnlyEventsADigestCounts_AndPassesTheRestUnaskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ABoundReachedBeforeAnyAskableRow_AdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL,
  p_max_read INTEGER
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, p_max_read, 1);
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_consumed INTEGER;
  v_unknown INTEGER;
  v_ineligible INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
  v_lap_ended BOOLEAN;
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

  -- 801 (#2700): and every origin with a carried event still waiting for a position, one probe of the partial index each.
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
     WHERE u.placed_position IS NULL ORDER BY u.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
            WHERE u.placed_position IS NULL AND u.origin_service_id > o.id
            ORDER BY u.origin_service_id LIMIT 1)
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

  -- 936 (#2862): up to v_bound rows in the walk's order, each marked counted (the rule) and askable (counted, and not
  -- answered unknown within the recheck interval); the batch consumes every row up to its v_batch-th askable one.
  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                     WHERE u.event_id = z.event_id
                                       -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                       AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck)) AS askable
    FROM (
      (SELECT es.event_id, es.created_at, __DIGEST_ELIGIBLE_V2__(es) AS counted
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT v_bound)
      UNION ALL
      (-- 801 (#2700): the carried events still waiting, after the same cursor; a cut carries only counted events
       SELECT u.event_id, u.created_at, TRUE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT v_bound)
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT v_bound
  ),
  n AS (
    SELECT r.*, count(*) FILTER (WHERE r.askable) OVER (ORDER BY r.created_at, r.event_id ROWS UNBOUNDED PRECEDING) AS taken
    FROM r
  ),
  b AS (
    SELECT n.* FROM n WHERE n.taken < v_batch OR (n.askable AND n.taken = v_batch)
  )
  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id) FILTER (WHERE b.askable), ARRAY[]::UUID[]),
         count(*)::int,
         (count(*) FILTER (WHERE b.counted AND NOT b.askable))::int,
         (count(*) FILTER (WHERE NOT b.counted))::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (SELECT count(*)::int FROM r)
    INTO v_ids, v_consumed, v_unknown, v_ineligible, v_last_at, v_last_id, v_read
  FROM b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  v_lap_ended := v_read < v_bound AND v_consumed = v_read;
  IF v_lap_ended THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL, INTEGER) IS
'561 (#2544), 663 (#2588), 800 (#2701), 801 (#2700): the next batch of received events held without a position to ask their origin for, from the origin served least recently, after its cursor; a lap that reaches the end restarts after p_lap_pause. 936 (#2862): only events the digest eligibility rule counts are asked about, and not those the origin answered unknown less than p_unknown_recheck ago (null: never asked again); the batch reads up to p_max_read rows to take p_batch_size it asks about, passes the rest, and says how many it passed of each kind.';

-- The form an instance of the previous release (801) calls: a batch reads p_batch_size rows, as before, by the rule.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
  SELECT a.origin_service_id, a.event_ids, a.lap_ended
  FROM __SCHEMA__.wh_origin_position_ask(p_batch_size, p_lap_pause, p_now, p_unknown_recheck, p_batch_size) a;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL) IS
'800 (#2701): wh_origin_position_ask with a recheck. 936 (#2862): the form the previous release calls, reading p_batch_size rows per batch and asking by the eligibility rule, through the five argument form.';

-- The form an instance of the release before 800 calls: an unknown answer is never asked again.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksOnlyEventsADigestCounts_AndPassesTheRestUnaskedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
  SELECT a.origin_service_id, a.event_ids, a.lap_ended
  FROM __SCHEMA__.wh_origin_position_ask(p_batch_size, p_lap_pause, p_now, NULL::INTERVAL, p_batch_size) a;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ) IS
'800 (#2701): wh_origin_position_ask without a recheck (an unknown answer is never asked again). 936 (#2862): asks by the eligibility rule, through the five argument form.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Forgets the unknown answers recorded for events the eligibility rule does not count: no comparison reads their
-- position, so the answer decides nothing, and the walk never asks about them again. Returns the answers forgotten.
SELECT __SCHEMA__.drop_all_overloads('_wh_drop_ineligible_position_unknowns');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:DropIneligibleUnknowns_ForgetsTheAnswersForEventsNoDigestCounts_AndKeepsTheRestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_drop_ineligible_position_unknowns()
RETURNS BIGINT AS $$
DECLARE
  v_dropped BIGINT;
BEGIN
  DELETE FROM __SCHEMA__.wh_origin_position_unknown u
  USING __SCHEMA__.wh_event_store es
  WHERE es.event_id = u.event_id
    AND NOT __DIGEST_ELIGIBLE_V2__(es);
  GET DIAGNOSTICS v_dropped = ROW_COUNT;
  RETURN v_dropped;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_drop_ineligible_position_unknowns() IS
'936 (#2862): forgets the unknown answers recorded for events the digest eligibility rule does not count; the walk never asks about them again. Returns the answers forgotten.';

SELECT __SCHEMA__._wh_drop_ineligible_position_unknowns();
