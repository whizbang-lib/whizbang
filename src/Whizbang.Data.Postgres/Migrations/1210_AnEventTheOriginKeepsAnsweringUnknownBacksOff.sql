-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1210_AnEventTheOriginKeepsAnsweringUnknownBacksOff.sql
-- Date: 2026-12-10
-- Description: An event its origin keeps answering unknown is asked on an exponential backoff past the unknown-answer
--              bound, and escalated to an operator once (#3015).
--
--              Past UnknownAnswersBeforeResolution unknown answers, an event its stream held no origin copy of was
--              reported for an operator's exclusion and asked again every UnknownRecheckAfter, forever: each answer asked
--              the origin the same question, and each reported the same event to the operator again.
--
--                wh_origin_position_unknown  escalated_at (new): when the event was escalated to an operator, once. A
--                                 row deleted (its event positioned, excluded or gone) takes it along, so an event that
--                                 comes back is escalated afresh.
--                wh_origin_position_resolve_unknown: also answers whether this answer escalated the event (escalated):
--                                 true for the first answer at or past the bound that leaves it for an operator, and
--                                 never again for the same row. An instance of the previous release reads only event_id
--                                 and excluded, and is unaffected.
--                wh_origin_position_ask: two optional arguments, the bound and the backoff factor. With both, an event
--                                 answered unknown n times, n at or past the bound, waits UnknownRecheckAfter times
--                                 factor ^ (n - bound + 1) since it was last asked, instead of UnknownRecheckAfter. Without
--                                 them (the previous release's call) the wait is UnknownRecheckAfter, as before.
--                wh_origin_positions_awaiting_operator (new): per origin, the escalated events still held without a
--                                 position and not placed by verification: the gauge an operator reads.
--
--              Backfill: a row answered more than three times (the default bound) before this migration is counted as
--              answered three times, so it enters the backoff at its start (asked in two days, then four, eight, ...) and
--              is escalated once under the new rule, rather than jumping straight to a wait of years. A deployment with a
--              higher bound counts those rows up to it again before they resolve.
--
--              No hot path changes: the ask and the answer run in the maintenance cycle and the integrity delivery drain.
--
--              Number 1210: 1176 is the highest on develop; 1177 to 1209 are taken by changes in flight.
--
-- Reversal: reversible (1210_AnEventTheOriginKeepsAnsweringUnknownBacksOff.down.sql restores 910's resolution and 1176's
--           ask, and drops the column and the new function; the backfilled answer counts stay lowered)
-- Dependencies: 028 (wh_settings), 561 and 910 (wh_origin_position_unknown and its answers), 663 (wh_integrity_exclude,
--               wh_integrity_exclusions), 801 (wh_unplaced_carried_events), 1176 (wh_origin_position_ask,
--               wh_verified_placements)
-- Objects: wh_origin_position_unknown, wh_origin_position_resolve_unknown, wh_origin_position_ask,
--          wh_origin_positions_awaiting_operator, _wh_unknown_backoff

ALTER TABLE __SCHEMA__.wh_origin_position_unknown ADD COLUMN IF NOT EXISTS escalated_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_origin_position_unknown.escalated_at IS
'1210 (#3015): when the event, answered unknown at least the resolution bound''s number of times with no origin copy in its stream, was escalated to an operator; set once, so it is escalated once.';

-- The backfill, once (README rule 6: gated on a wh_settings marker, not on the file's hash): a row the previous release
-- counted past the default bound starts the backoff at its start. A re-run of this file (the ledger re-runs a file whose
-- hash changed) finds the marker and leaves the counts the new rule has made since.
WITH marked AS (
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('origin_position_unknown_backoff_backfilled', 'true', 'boolean',
          '1210 (#3015): unknown answer counts past the default bound were lowered to it once, so each such event enters the backoff at its start.',
          NOW(), 'migration 1210')
  ON CONFLICT (setting_key) DO NOTHING
  RETURNING 1
)
UPDATE __SCHEMA__.wh_origin_position_unknown SET answers = 3
WHERE answers > 3 AND EXISTS (SELECT 1 FROM marked);

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_origin_position_resolve_unknown: last word 910, copied whole; 1210 escalates an event once ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_resolve_unknown');

-- Counts a repeated unknown answer for each named event this service already recorded as unknown to p_origin, and
-- resolves each answered unknown at least p_bound times. Answers one row per resolved event: excluded true when it was
-- excluded by rule (its stream holds the origin's copy), false when it is left for an operator; escalated true when this
-- answer is the one that leaves it for an operator first (1210), never again for the same row. Primary-key probes of the
-- named events, and one probe of each one's stream.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:OnlyTheEventsThisAnswerNamed_AreCountedAndResolvedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Resolve_EscalatesAnEventLeftForAnOperatorOnce_AndAgainOnlyOnceItsRowIsGoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(
  p_origin       UUID,
  p_unknown_ids  UUID[],
  p_bound        INTEGER,
  p_service_name TEXT,
  p_now          TIMESTAMPTZ
) RETURNS TABLE (event_id UUID, excluded BOOLEAN, escalated BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_resolved  UUID[];
  v_has_copy  BOOLEAN[];
  v_copies    UUID[];
  v_escalated UUID[];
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

  -- 1210 (#3015): an event left for an operator is escalated once, by the first answer that leaves it there.
  WITH escalated AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET escalated_at = p_now
    FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
    WHERE u.event_id = t.event_id AND NOT t.has_copy AND u.escalated_at IS NULL
    RETURNING u.event_id
  )
  SELECT array_agg(e.event_id) INTO v_escalated FROM escalated e;

  RETURN QUERY
  SELECT t.event_id,
         t.has_copy AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.event_id = t.event_id),
         t.event_id = ANY(COALESCE(v_escalated, ARRAY[]::UUID[]))
  FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
  ORDER BY t.event_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(UUID, UUID[], INTEGER, TEXT, TIMESTAMPTZ) IS
'910 (#2818): counts one more unknown answer for each named event already recorded as unknown to the origin, and resolves each answered at least p_bound times: excluded through wh_integrity_exclude when its stream holds the origin''s positioned copy (same type, same body), otherwise left for an operator. Returns each resolved event and whether it was excluded. 1210 (#3015): and whether this answer escalated it to an operator, which happens once per row (escalated_at).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Per origin, the events escalated to an operator (1210) that are still unsettled: held without the origin's position (in
-- the store, or carried by a cut and not placed, 801), and not placed by verification. An excluded event's row is deleted
-- with the exclusion (663), and a positioned one's by the held set's trigger (561), so neither is counted. One pass over
-- the unknown rows, which are few, with primary-key probes.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:AwaitingOperator_CountsTheEscalatedEventsStillUnsettled_PerOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_awaiting_operator()
RETURNS TABLE(origin_service_id UUID, awaiting BIGINT) AS $$
  SELECT u.origin_service_id, count(*)::bigint
  FROM __SCHEMA__.wh_origin_position_unknown u
  WHERE u.escalated_at IS NOT NULL
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = u.event_id)
    AND (EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                 WHERE es.event_id = u.event_id AND es.origin_commit_sequence IS NULL)
         OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_unplaced_carried_events c
                    WHERE c.event_id = u.event_id AND c.placed_position IS NULL))
  GROUP BY u.origin_service_id
  ORDER BY u.origin_service_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_awaiting_operator() IS
'1210 (#3015): per origin, the events escalated to an operator that are still held without a position and not placed by verification. The gauge behind whizbang.stream_integrity.origin_positions_awaiting_operator.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The multiple of the recheck interval an event answered unknown p_answers times waits before it is asked again (1210):
-- 1 below the bound, or without a bound or factor (the previous release's call); from the bound on, the factor to the
-- power of the answers at or past it, so the wait doubles with each answer at the default factor of 2. Capped at
-- 100,000 (about 270 years at a day's recheck), which keeps the interval arithmetic in range and is a wait no deployment
-- reaches.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Backoff_IsOneBelowTheBound_TheFactorToThePowerPastIt_AndCappedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_unknown_backoff(p_answers INTEGER, p_bound INTEGER, p_factor DOUBLE PRECISION)
RETURNS DOUBLE PRECISION AS $$
  SELECT CASE
           WHEN p_bound IS NULL OR p_factor IS NULL OR p_answers < GREATEST(p_bound, 1) THEN 1.0::double precision
           ELSE LEAST(power(GREATEST(p_factor, 1.0), LEAST(p_answers - GREATEST(p_bound, 1) + 1, 64)), 100000.0)
         END;
$$ LANGUAGE sql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_unknown_backoff(INTEGER, INTEGER, DOUBLE PRECISION) IS
'1210 (#3015): the multiple of the unknown recheck interval an event answered unknown p_answers times waits: 1 below p_bound (or without a bound or factor), p_factor ^ (p_answers - p_bound + 1) from it on, capped at 100,000.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- ── wh_origin_position_ask: last word 1176, copied whole; 1210 backs off past the unknown-answer bound ──
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Ask_PastTheBound_WaitsTheRecheckTimesTheFactorToThePowerOfTheAnswersPastIt_AndWithoutTheBoundAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownBackoffTests.cs:AnEventTheOriginKeepsAnsweringUnknown_IsAskedOnABackoff_AndEscalatedOnce_FromWhatTheStoreKeepsAsync</tests>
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
  p_max_read INTEGER DEFAULT NULL,
  p_unknown_bound INTEGER DEFAULT NULL,
  p_backoff_factor DOUBLE PRECISION DEFAULT NULL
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
                                       -- 1210 (#3015): past the bound, the wait grows by the factor with each answer.
                                       AND (p_unknown_recheck IS NULL
                                            OR u.recorded_at > p_now - p_unknown_recheck
                                                 * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))) AS askable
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

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL, INTEGER, INTEGER, DOUBLE PRECISION) IS
'561 (#2544): the next batch of one origin''s held rows without a position, after its walk''s cursor. 800 (#2701): an unknown answer older than p_unknown_recheck is asked again. 976 (#2862): only counted events are asked, reading up to p_max_read rows. 1176 (#2979): an event placed by verification is never asked. 1210 (#3015): with p_unknown_bound and p_backoff_factor, an event answered unknown n >= p_unknown_bound times waits p_unknown_recheck * p_backoff_factor ^ (n - p_unknown_bound + 1); without them, p_unknown_recheck as before.';
