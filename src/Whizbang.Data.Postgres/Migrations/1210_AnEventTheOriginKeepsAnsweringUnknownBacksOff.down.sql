-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1210_AnEventTheOriginKeepsAnsweringUnknownBacksOff.sql (#3015): restores the last words of the two
-- redefined functions (910's wh_origin_position_resolve_unknown, 1176's wh_origin_position_ask), drops the backoff helper
-- and the operator view, and drops escalated_at. Lossy: the escalations recorded are lost, and the answer counts the
-- backfill lowered stay lowered.
-- Objects: wh_origin_position_unknown, wh_origin_position_resolve_unknown, wh_origin_position_ask,
--          wh_origin_positions_awaiting_operator, _wh_unknown_backoff
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_origin_position_ask: back to its last word in 1176 (copied whole) ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- ── wh_origin_position_ask: last word 976, copied whole; 1176 passes the events placed by verification ──
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:ThePositionAsk_PassesAPlacedEvent_SoItIsNotReportedForAnOperatorAgainAsync</tests>
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksEveryEventTheCheckpointCounts_EphemeralOnesToo_AndPassesTheRestUnaskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ABoundReachedBeforeAnyAskableRow_AdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/DuplicateOverloadSweepTests.cs:Initialize_OnACleanDatabase_DoesNotTriggerTheSweepAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL DEFAULT NULL,
  p_max_read INTEGER DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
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

  -- 976 (#2862): up to v_bound rows in the walk's order, each marked counted (the rule) and askable (counted, and not
  -- answered unknown within the recheck interval); the batch consumes every row up to its v_batch-th askable one.
  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted
           -- 1176 (#2979): an event placed by verification is settled, and never asked about again.
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = z.event_id)
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_origin_position_resolve_unknown: back to its last word in 910 (copied whole) ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_resolve_unknown');

-- Counts a repeated unknown answer for each named event this service already recorded as unknown to p_origin, and
-- resolves each answered unknown at least p_bound times. Answers one row per resolved event: excluded true when it was
-- excluded by rule (its stream holds the origin's copy), false when it is left for an operator. Primary-key probes of the
-- named events, and one probe of each one's stream.
-- <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:OnlyTheEventsThisAnswerNamed_AreCountedAndResolvedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(
  p_origin       UUID,
  p_unknown_ids  UUID[],
  p_bound        INTEGER,
  p_service_name TEXT,
  p_now          TIMESTAMPTZ
) RETURNS TABLE (event_id UUID, excluded BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_resolved UUID[];
  v_has_copy BOOLEAN[];
  v_copies   UUID[];
BEGIN
  -- Arrays, not a temporary table: a pooled connection is reset before each use, so a temporary table would be created
  -- again on almost every call (PerCallFunctionsCreateNoTemporaryTableTests).
  WITH counted AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET answers = u.answers + 1
    WHERE u.event_id = ANY(COALESCE(p_unknown_ids, ARRAY[]::UUID[])) AND u.origin_service_id = p_origin
    RETURNING u.event_id, u.answers
  ),
  judged AS (
    SELECT c.event_id,
           EXISTS (
             SELECT 1
             FROM __SCHEMA__.wh_event_store es
             JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
             JOIN __SCHEMA__.wh_event_store cp ON cp.stream_id = es.stream_id
             JOIN __SCHEMA__.wh_event_body cb ON cb.event_id = cp.event_id
             WHERE es.event_id = c.event_id
               AND cp.event_id <> es.event_id
               AND cp.origin_service_id = p_origin
               AND cp.origin_commit_sequence IS NOT NULL
               AND cp.event_type = es.event_type
               AND cb.event_data = eb.event_data) AS has_copy
    FROM counted c
    WHERE c.answers >= GREATEST(p_bound, 1)
  )
  SELECT array_agg(j.event_id ORDER BY j.event_id), array_agg(j.has_copy ORDER BY j.event_id)
    INTO v_resolved, v_has_copy
  FROM judged j;

  SELECT array_agg(t.event_id ORDER BY t.event_id) INTO v_copies
  FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
  WHERE t.has_copy;
  IF v_copies IS NOT NULL THEN
    PERFORM __SCHEMA__.wh_integrity_exclude(
      v_copies,
      'The origin answered this event unknown ' || GREATEST(p_bound, 1) || ' times, and its stream holds the origin''s copy of it (#2818)',
      'integrity (by rule)', NULL, p_service_name, p_now);
  END IF;

  RETURN QUERY
  SELECT t.event_id, t.has_copy AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.event_id = t.event_id)
  FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
  ORDER BY t.event_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(UUID, UUID[], INTEGER, TEXT, TIMESTAMPTZ) IS
'910 (#2818): counts one more unknown answer for each named event already recorded as unknown to the origin, and resolves each answered at least p_bound times: excluded through wh_integrity_exclude when its stream holds the origin''s positioned copy (same type, same body), otherwise left for an operator. Returns each resolved event and whether it was excluded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_awaiting_operator');
SELECT __SCHEMA__.drop_all_overloads('_wh_unknown_backoff');
-- RECLAIM: not required: wh_origin_position_unknown holds one narrow row per event an origin answered unknown, a few at
--          most, and escalated_at is a nullable timestamp set on few of them.
ALTER TABLE __SCHEMA__.wh_origin_position_unknown DROP COLUMN IF EXISTS escalated_at;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'origin_position_unknown_backoff_backfilled';
