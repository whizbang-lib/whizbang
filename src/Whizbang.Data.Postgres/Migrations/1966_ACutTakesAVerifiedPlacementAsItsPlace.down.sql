-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1966_ACutTakesAVerifiedPlacementAsItsPlace.sql (#3416): restores 1506's _wh_cut_awaits_seal, 801's
-- _wh_cut_position_holder and 981's _wh_cut_seal_holder. A stream holding an event verification placed waits for the
-- event's position again.
-- Objects: _wh_cut_awaits_seal, _wh_cut_position_holder, _wh_cut_seal_holder
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── _wh_cut_awaits_seal: 1506's definition ──
-- Whether a cut of the streams (at or below p_through_version; NULL: whole streams) must wait for the seal. Only when
-- integrity_cut_waits_for_seal is on. An event the digest counts must sit below its lane's sealed frontier; a received
-- one also below this service's verified seal for its origin, when it audits that origin (560: known, with a request
-- address); a local one, with integrity_cut_waits_for_consumers on, also below the lowest seal a consumer reported in the
-- last 7 days. 801: a received event with no origin position waits for it while its origin is audited here; from an
-- origin nothing audits it does not (557, 560). 981: "below" means at every lane position the row has: its stored
-- sequence and, for a row counted at an inherited place, that place. 1506 (#3219): an epoch whose refold a contended
-- commit queued is not yet trusted, so a row in it waits as a row above the frontier does.
-- <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutAtTheLanePositionSqlTests.cs:Archive_OfAReceivedRowCountedAboveTheSeal_WaitsForTheSeal_ThoughItIsStoredBelowItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutAtTheLanePositionSqlTests.cs:Truncate_OfALocalRowCountedAboveAConsumersSeal_WaitsForIt_ThoughItIsStoredBelowItAsync</tests>
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Archive_OfAReceivedEventWithNoPosition_FromAnAuditedOrigin_WaitsForIt_AndTheClosedWindowAnswersTheSameAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Archive_OfAReceivedEventWithNoPosition_FromAnOriginNothingAudits_IsNotHeld_AsItsSealIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync</tests>
-- <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAnOriginThisServiceNeverAudits_IsNotHeldByItsSealAtZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAnAuditedOrigin_IsStillHeldByItsSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAKnownOriginWithNoRequestAddress_IsNotHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_FromAnUnauditedOrigin_StillWaitsForItsLanesSealedFrontierAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnpositionedReceivedHistorySqlTests.cs:Truncate_OfReceivedHistoryWithNoOriginSequence_IsNotHeld_EvenWithNothingSealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnpositionedReceivedHistorySqlTests.cs:Truncate_OfLocalHistoryTheStamperHasNotSequenced_IsStillHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_OfLocalHistory_WaitsForEveryConsumersReportedSeal_OnlyWhenThatSettingIsOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.Drain.cs:ACut_IntoASealedEpochWithADeferredRefold_WaitsUntilTheQueueDrainsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cut_awaits_seal(p_stream_ids UUID[], p_through_version BIGINT)
RETURNS BOOLEAN AS $$
DECLARE
  v_gate BOOLEAN;
  v_consumers BOOLEAN;
  v_lowest_consumer BIGINT;
BEGIN
  SELECT (s.setting_value = 'true') INTO v_gate
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_cut_waits_for_seal';
  IF NOT COALESCE(v_gate, FALSE) THEN
    RETURN FALSE;
  END IF;

  SELECT (s.setting_value = 'true') INTO v_consumers
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_cut_waits_for_consumers';
  IF COALESCE(v_consumers, FALSE) THEN
    SELECT MIN(c.sealed_through) INTO v_lowest_consumer
    FROM __SCHEMA__.wh_integrity_consumer_seals c
    WHERE c.reported_at >= NOW() - INTERVAL '7 days';
  END IF;

  RETURN EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_digest_epoch_frontiers f
      ON f.origin_service_id = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)
    LEFT JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = es.origin_service_id
    -- 560 (#2544): this service's seal for an origin counts only while this service audits that origin.
    LEFT JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = es.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
    WHERE es.stream_id = ANY(p_stream_ids)
      AND (p_through_version IS NULL OR es.version <= p_through_version)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (
        -- 801 (#2700): a received event with no origin position waits for it while its origin is audited here: the fill
        -- asks that origin, and a cut before the answer would leave every closed window the event belongs to short.
        (es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND k.origin_service_id IS NOT NULL)
        OR (
          -- 557 (#2529): otherwise it is never sealed, so the seal has nothing to wait for; its cut is carried and recorded.
          NOT (es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL)
          AND (
            f.origin_service_id IS NULL
            OR CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END IS NULL
            -- 981: at every lane position the row has, its stored sequence and the place it is counted at.
            OR GREATEST(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END,
                        es.supersede_slot_at)
                 >= __SCHEMA__.wh_epoch_start(f.closed_through_epoch + 1, f.epoch_width)
            -- 1506 (#3219): an epoch whose refold a contended commit deferred waits until the queue drains it.
            OR EXISTS (
              SELECT 1 FROM __SCHEMA__.wh_sealed_epoch_refold_queue rq
              WHERE rq.origin_service_id = f.origin_service_id
                AND rq.epoch_id IN (
                  __SCHEMA__.wh_epoch_of(
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END,
                    f.epoch_width),
                  __SCHEMA__.wh_epoch_of(es.supersede_slot_at, f.epoch_width)))
            OR (es.origin_service_id IS NOT NULL AND s.sealed_through IS NOT NULL AND k.origin_service_id IS NOT NULL
                AND GREATEST(es.origin_commit_sequence, es.supersede_slot_at) >= s.sealed_through)
            OR (es.origin_service_id IS NULL AND v_lowest_consumer IS NOT NULL
                AND GREATEST(es.commit_sequence, es.supersede_slot_at) >= v_lowest_consumer)))));
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_cut_awaits_seal(UUID[], BIGINT) IS
  '460 (#2363): whether a cut of the streams must wait: integrity_cut_waits_for_seal on and an event the digest counts at or above its lane''s sealed frontier, a received one at or above this service''s seal for its origin, or (integrity_cut_waits_for_consumers) a local one at or above the lowest seal a consumer reported in 7 days. 560 (#2544): the seal counts only for an origin this service audits. 801 (#2700): a received event with no origin position waits for it while its origin is audited here; from an origin nothing audits it never waits (557), and its cut is carried and recorded for placing. 981: a row is compared at its stored sequence and at the place it is counted at (supersede_slot_at), whichever is higher. 1506 (#3219): a row in an epoch whose refold is queued in wh_sealed_epoch_refold_queue waits until the queue drains it.';

-- ── _wh_cut_position_holder: 801's definition ──
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cut_position_holder(p_stream_id UUID, p_through_version BIGINT)
RETURNS UUID AS $$
  SELECT es.origin_service_id
  FROM __SCHEMA__.wh_event_store es
  JOIN __SCHEMA__.wh_integrity_known_origins k
    ON k.origin_service_id = es.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  WHERE es.stream_id = p_stream_id
    AND (p_through_version IS NULL OR es.version <= p_through_version)
    AND __DIGEST_ELIGIBLE_V2__(es)
    AND es.origin_service_id IS NOT NULL
    AND es.origin_commit_sequence IS NULL
  ORDER BY es.origin_service_id
  LIMIT 1;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_cut_position_holder(UUID, BIGINT) IS
  '801 (#2700): the audited origin whose position for an event of the stream a cut waits on (the lowest when several), or null. Reads only.';

-- ── _wh_cut_seal_holder: 981's definition ──
-- The audited origin whose seal holds a cut of p_stream_id (at or below p_through_version; NULL: the whole stream), and
-- the highest of its positions the cut would remove: the gate's origin rule (_wh_cut_awaits_seal, 662). When several
-- origins hold it, the one whose seal is lowest. No row when no origin's seal holds it.
-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutAtTheLanePositionSqlTests.cs:Archive_OfAReceivedRowCountedAboveTheSeal_WaitsForTheSeal_ThoughItIsStoredBelowItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_CountsEachRefusalInARow_NamesTheOriginWhoseSealHoldsIt_AndForgetsOnAnyOtherAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_OfAPrefix_NamesOnlyThePositionsTheCutWouldRemove_AndALaneHoldNamesNoOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cut_seal_holder(p_stream_id UUID, p_through_version BIGINT)
RETURNS TABLE(holder_origin_service_id UUID, holder_through BIGINT) AS $$
BEGIN
  RETURN QUERY
  -- 981: a row is at its stored position and at the place it is counted at, whichever is higher.
  SELECT es.origin_service_id, MAX(GREATEST(es.origin_commit_sequence, es.supersede_slot_at))
  FROM __SCHEMA__.wh_event_store es
  JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = es.origin_service_id
  JOIN __SCHEMA__.wh_integrity_known_origins k
    ON k.origin_service_id = es.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  WHERE es.stream_id = p_stream_id
    AND (p_through_version IS NULL OR es.version <= p_through_version)
    AND __DIGEST_ELIGIBLE_V2__(es)
    AND es.origin_commit_sequence IS NOT NULL
    AND GREATEST(es.origin_commit_sequence, es.supersede_slot_at) >= s.sealed_through
  GROUP BY es.origin_service_id, s.sealed_through
  ORDER BY s.sealed_through, es.origin_service_id
  LIMIT 1;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_cut_seal_holder(UUID, BIGINT) IS
  '795 (#2666): the audited origin whose seal holds a cut of the stream (the lowest seal when several do), and the highest '
  'of its positions the cut would remove. Reads only. 981: a row counted at an inherited place (supersede_slot_at) is at the higher of that place and its stored position.';
