-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 801_ACutWaitsForAReceivedEventsPosition.sql
-- Date: 2026-11-30
-- Description: A cut waits until a received event has its origin position, and an event a cut already removed without
--              one is placed into its window once the position is known (#2700).
--
--              A received event stored without its origin's commit sequence is counted only in its origin lane's open
--              window. 557 let a cut remove it, carrying it into the removed row at epoch -1 (_wh_carry_cut), which only
--              the open window adds back. That keeps the open answer, but not a closed one: every closed window the event
--              belongs to then read short by it for good, while the per-stream digests still matched, and repair could
--              not heal the gap because the origin had nothing more to send. The position fill (561, #2544) is meant to
--              give every such event its position, so the rule is now to wait for it.
--
--              1. The gate (_wh_cut_awaits_seal). A digest-eligible received event with no origin position holds a cut
--                 while its origin is audited here (known, with a request address, 560): that is the origin the fill
--                 asks. From an origin nothing audits, nothing would ask, so it does not hold, as that origin's seal does
--                 not (560); its cut is carried and recorded as below. An event the origin answered unknown still holds:
--                 an operator excluding it from integrity (663) is what lets the stream go, since an excluded event is
--                 counted by no digest.
--              2. The record. wh_integrity_cuts_awaiting_seal gains position_origin_service_id, the audited origin whose
--                 position a held stream waits on (_wh_cut_position_holder), written by the record the end-of-life step
--                 already makes on every refusal (wh_record_cut_awaiting_seal). The fill makes such a stream due at the
--                 time it was first held once it fills a position of one of its events, as a seal advance does (795).
--                 The events themselves stay counted by wh_origin_positions_unfilled (the waiting-positions gauge).
--              3. Placing what was already cut. _wh_carry_cut records each event it carries without a position in
--                 wh_unplaced_carried_events (its id, the id its digest counts, its bucket and when it was received). The
--                 walk (wh_origin_position_ask, both of 800's forms) asks for them with the held rows, by the same
--                 cursor, and asks an unknown answer again after 800's recheck interval; the gauge counts them. When the
--                 answer names a position, wh_fill_origin_positions places each
--                 (_wh_place_carried_events): its part moves from the removed row at epoch -1 to the removed row of the
--                 epoch the position falls in, and that epoch is refolded when sealed. The digest then is exactly what it
--                 would be had the event been positioned when it was cut: the closed window it belongs to answers in
--                 full, and the whole lane's answer never changes. An unknown answer is recorded, as for a held event, so
--                 it is not asked again and keeps counting where it did. A placed record stays: a restore of the event
--                 (_wh_uncarry_restored) takes it back out of the epoch it was placed in, refolds that epoch, and drops
--                 the record; the restored event is held again and asked for as any held one.
--              4. Events archived before this file. _wh_backfill_unplaced_carried_events records, once, the events the
--                 database archive store (wh_event_archive) holds without a position from a bucket a cut carried, so
--                 they are placed as well. An archive store outside the database keeps no such rows here; its events
--                 count where they did until they are restored.
--
--              Cost. The claim and store paths are unchanged. The gate reads the same events with one probe of
--              wh_integrity_known_origins it already made. A cut writes one record row per carried event without a
--              position, a set the gate now keeps to origins nothing audits and cuts made with the gate off. The record
--              of a held cut adds one read of the stream's events. The walk adds one bounded read of a partial index;
--              the fill one probe per answered event and one refold per sealed epoch a placement reaches. The backfill
--              reads wh_event_archive once.
--
--              Number 801: 798 to 800 are taken by changes in flight; 800 is the last word of wh_origin_position_ask.
--
-- Reversal: lossy (the record of carried events goes; a placed event's part stays in the epoch it was placed in, which
--           is correct, and an unplaced one keeps counting in the open window as before)
-- Dependencies: 452 (the held fold), 460 (wh_digest_epoch_removed, _wh_epoch_width), 494 and 795
--               (wh_integrity_cuts_awaiting_seal and its record), 560 (wh_integrity_known_origins request_topic), 561
--               (the position walk, wh_origin_position_unknown), 590 (wh_fill_origin_positions), 662 (_wh_cut_awaits_seal,
--               _wh_carry_cut, _wh_uncarry_restored, the eligibility rule, version 2), 800 (last word of wh_origin_position_ask)
-- Objects: wh_unplaced_carried_events, idx_unplaced_carried_events_walk, _wh_cut_awaits_seal, _wh_cut_position_holder,
--          wh_record_cut_awaiting_seal, _wh_carry_cut, _wh_uncarry_restored, _wh_place_carried_events,
--          wh_fill_origin_positions, wh_origin_position_ask, wh_origin_positions_unfilled,
--          _wh_backfill_unplaced_carried_events
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_cuts_awaiting_seal
  ADD COLUMN IF NOT EXISTS position_origin_service_id UUID NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_cuts_awaiting_seal.position_origin_service_id IS
  '801 (#2700): the audited origin whose position for an event of the stream the cut waits on; null when no position holds it.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_unplaced_carried_events (
  event_id          UUID        NOT NULL PRIMARY KEY,   -- the event, as its origin is asked for it
  digest_id         UUID        NOT NULL,               -- the id its digest counts (its key's slot for a superseding event)
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  stream_id         UUID        NOT NULL,
  created_at        TIMESTAMPTZ NOT NULL,               -- when it was received: the walk's order
  carried_at        TIMESTAMPTZ NOT NULL,
  placed_position   BIGINT      NULL,                   -- the origin's position, once placed
  placed_at         TIMESTAMPTZ NULL
);

COMMENT ON TABLE __SCHEMA__.wh_unplaced_carried_events IS
  '801 (#2700): each received event a cut removed without its origin position, carried into the removed row at epoch -1. '
  'Asked for with the held rows; once its position is known, its part moves into that position''s epoch (placed_position). '
  'A row goes when a restore brings its event back.';

CREATE INDEX IF NOT EXISTS idx_unplaced_carried_events_walk
  ON __SCHEMA__.wh_unplaced_carried_events (origin_service_id, created_at, event_id)
  WHERE placed_position IS NULL;

COMMENT ON INDEX __SCHEMA__.idx_unplaced_carried_events_walk IS
  '801 (#2700): the carried events of one origin still waiting for a position, in the walk''s order.';

-- ── _wh_cut_awaits_seal: last word 662, copied whole; 801 holds a cut for a received event's missing position ──
-- Whether a cut of the streams (at or below p_through_version; NULL: whole streams) must wait for the seal. Only when
-- integrity_cut_waits_for_seal is on. An event the digest counts must sit below its lane's sealed frontier; a received
-- one also below this service's verified seal for its origin, when it audits that origin (560: known, with a request
-- address); a local one, with integrity_cut_waits_for_consumers on, also below the lowest seal a consumer reported in the
-- last 7 days. 801: a received event with no origin position waits for it while its origin is audited here; from an
-- origin nothing audits it does not (557, 560).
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
            OR CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END
                 >= (f.closed_through_epoch + 1) * f.epoch_width
            OR (es.origin_service_id IS NOT NULL AND s.sealed_through IS NOT NULL AND k.origin_service_id IS NOT NULL
                AND es.origin_commit_sequence >= s.sealed_through)
            OR (es.origin_service_id IS NULL AND v_lowest_consumer IS NOT NULL
                AND es.commit_sequence >= v_lowest_consumer)))));
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_cut_awaits_seal(UUID[], BIGINT) IS
  '460 (#2363): whether a cut of the streams must wait: integrity_cut_waits_for_seal on and an event the digest counts at or above its lane''s sealed frontier, a received one at or above this service''s seal for its origin, or (integrity_cut_waits_for_consumers) a local one at or above the lowest seal a consumer reported in 7 days. 560 (#2544): the seal counts only for an origin this service audits. 801 (#2700): a received event with no origin position waits for it while its origin is audited here; from an origin nothing audits it never waits (557), and its cut is carried and recorded for placing.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The audited origin whose position a cut of p_stream_id (at or below p_through_version; NULL: the whole stream) waits on:
-- the gate's position rule (_wh_cut_awaits_seal, 801). The lowest such origin when several; null when none.
SELECT __SCHEMA__.drop_all_overloads('_wh_cut_position_holder');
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

-- ── wh_record_cut_awaiting_seal: last word 795, copied whole; 801 names the origin whose position a cut waits on ──
SELECT __SCHEMA__.drop_all_overloads('wh_record_cut_awaiting_seal');

-- Records how a cut of p_stream_id answered. A cut the seal gate held (p_task: truncate or archive) is upserted: its
-- refusals in a row grow by one, and the origin holding it is named again. Any other answer (p_task NULL) forgets the
-- stream. Returns the refusals in a row, 0 once forgotten. 801: the row also names the audited origin whose position
-- the cut waits on.
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Fill_OfThePositionAHeldStreamWaitsOn_MakesItDueAtOnce_AndLeavesAStreamTheSealHoldsAsync</tests>
-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_CountsEachRefusalInARow_NamesTheOriginWhoseSealHoldsIt_AndForgetsOnAnyOtherAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_OfAPrefix_NamesOnlyThePositionsTheCutWouldRemove_AndALaneHoldNamesNoOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsAwaitingSealSqlTests.cs:AStreamHeldByTheSeal_IsCountedPerTask_UntilItsCutAnswersOtherwiseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_cut_awaiting_seal(
  p_stream_id UUID, p_task TEXT, p_through_version BIGINT, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_origin UUID;
  v_through BIGINT;
  v_refusals INTEGER;
  v_position UUID;
BEGIN
  IF p_task IS NULL THEN
    DELETE FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c WHERE c.stream_id = p_stream_id;
    RETURN 0;
  END IF;

  SELECT h.holder_origin_service_id, h.holder_through INTO v_origin, v_through
  FROM __SCHEMA__._wh_cut_seal_holder(p_stream_id, p_through_version) h;
  v_position := __SCHEMA__._wh_cut_position_holder(p_stream_id, p_through_version);

  INSERT INTO __SCHEMA__.wh_integrity_cuts_awaiting_seal AS c
    (stream_id, task, since, refusals, origin_service_id, held_through, position_origin_service_id)
  VALUES (p_stream_id, p_task, p_now, 1, v_origin, v_through, v_position)
  ON CONFLICT (stream_id) DO UPDATE
    SET task = EXCLUDED.task,
        refusals = c.refusals + 1,
        origin_service_id = EXCLUDED.origin_service_id,
        held_through = EXCLUDED.held_through,
        position_origin_service_id = EXCLUDED.position_origin_service_id
  RETURNING c.refusals INTO v_refusals;
  RETURN v_refusals;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_cut_awaiting_seal(UUID, TEXT, BIGINT, TIMESTAMPTZ) IS
  '795 (#2666): records a cut the seal gate held (refusals + 1, the holding origin named) or forgets the stream (task '
  'null). Returns the refusals in a row, 0 once forgotten. 801 (#2700): and the audited origin whose position the cut waits on.';

-- ── _wh_carry_cut: last word 662, copied whole; 801 records what it carries without a position ──
-- Carries the events of the streams (at or below p_through_version; NULL: whole streams) that the digest counts, which
-- the caller is about to remove: their contribution moves into their buckets' carried part (the bucket's digest stays;
-- a missing bucket is written with the contribution as both) and into the removed row of the epoch each sat in.
-- Returns the buckets it carried into. Call it while the rows are still stored. 801: each received event carried without a
-- position is recorded in wh_unplaced_carried_events, to be placed once its position is known.
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Archive_OfAReceivedEventWithNoPosition_FromAnOriginNothingAudits_IsNotHeld_AsItsSealIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_CarriesWhatItRemoves_TheDigestStaysAndNothingIsRefoldedOrBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Purge_KeepsTheBucketCarried_AndARedeliveryOfThePurgedStreamIsRefusedAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_carry_cut(p_stream_ids UUID[], p_through_version BIGINT, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_rows INTEGER := 0;
  v_epochs INTEGER := 0;   -- the removed rows written; read so both inserts run before the function returns
  v_unplaced INTEGER := 0; -- 801: the carried events recorded as waiting for a position; read so the insert runs
BEGIN
  WITH ev AS (
    -- 461 (#2364): a superseding key counts as its slot, once, at its first copy's place. A cut carries it only when it
    -- removes every copy of the key; when a newer copy stays, the slot stays counted and its place is handed on below.
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos,
           es.event_id AS stored_id, es.created_at AS received_at
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = ANY(p_stream_ids)
      AND (p_through_version IS NULL OR es.version <= p_through_version)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND (es.supersede_key IS NULL OR p_through_version IS NULL OR NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store o
        WHERE o.stream_id = es.stream_id
          AND COALESCE(o.supersede_group, o.event_type) = COALESCE(es.supersede_group, es.event_type)
          AND o.supersede_key = es.supersede_key
          AND o.version > p_through_version))
  ),
  removed AS (
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT e.lane, e.tenant, e.ty,
           CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END,
           bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)),
           COUNT(*)::int, p_now
    FROM ev e
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
      updated_at = EXCLUDED.updated_at
    RETURNING 1
  ),
  carried AS (
    INSERT INTO __SCHEMA__.wh_stream_digests AS d
      (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at, id_lo, id_hi,
       carried_lo, carried_hi, carried_count, carried_id_lo, carried_id_hi, carried_at)
    SELECT b.lane, b.tenant, b.ty, b.s, b.lo, b.hi, b.n, p_now, b.ilo, b.ihi, b.lo, b.hi, b.n, b.ilo, b.ihi, p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e
      GROUP BY 1, 2, 3, 4
    ) b
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO UPDATE SET
      carried_lo = d.carried_lo # EXCLUDED.carried_lo,
      carried_hi = d.carried_hi # EXCLUDED.carried_hi,
      carried_count = d.carried_count + EXCLUDED.carried_count,
      carried_id_lo = d.carried_id_lo # EXCLUDED.carried_id_lo,
      carried_id_hi = d.carried_id_hi # EXCLUDED.carried_id_hi,
      carried_at = EXCLUDED.carried_at
    RETURNING 1
  ),
  unplaced AS (
    -- 801 (#2700): a received event carried without a position, recorded so the fill can place it in its epoch.
    INSERT INTO __SCHEMA__.wh_unplaced_carried_events
      (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
    SELECT e.stored_id, e.event_id, e.lane, e.tenant, e.ty, e.s, COALESCE(e.received_at, p_now), p_now
    FROM ev e
    WHERE e.pos IS NULL AND e.lane <> __EMPTY_UUID__::uuid
    ORDER BY e.stored_id
    ON CONFLICT (event_id) DO NOTHING
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM carried)::int, (SELECT COUNT(*) FROM removed)::int, (SELECT COUNT(*) FROM unplaced)::int
    INTO v_rows, v_epochs, v_unplaced;

  -- 461 (#2364): a prefix that removes a key's anchor while a newer copy stays hands the anchor's place on to it.
  IF p_through_version IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_hand_on_slots(ARRAY(
      SELECT es.event_id FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = ANY(p_stream_ids) AND es.version <= p_through_version AND es.supersede_key IS NOT NULL));
  END IF;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;


-- ── _wh_uncarry_restored: last word 662, copied whole; 801 takes a placed event out of the epoch it was placed in ──
-- Takes restored events back out of what was carried for them: out of their buckets' carried part and their epochs'
-- removed rows. Only when every bucket they belong to carries at least as many events as come back; otherwise (a stream
-- archived before 460, which carried nothing) it changes nothing and returns false, and the caller folds them in. 801: the
-- restored events' carried records go; one placed since its cut comes out of the epoch it was placed in, which is refolded.
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Restore_OfPlacedAndUnplacedCarriedEvents_LeavesTheAnswerAsBeforeTheArchive_AndForgetsTheirRecordsAsync</tests>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_uncarry_restored(p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
DECLARE
  v_short BOOLEAN;
  v_buckets INTEGER;   -- the buckets and removed rows updated; read so both updates run
  v_epochs INTEGER;
  v_placed_ids UUID[];    -- 801: the restored events placed since their cut, and where
  v_placed_at BIGINT[];
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN TRUE;
  END IF;

  -- 801 (#2700): a restored event is held again, and asked for as a held one; its carried record goes.
  WITH gone AS (
    DELETE FROM __SCHEMA__.wh_unplaced_carried_events u
    WHERE u.event_id = ANY(p_event_ids)
    RETURNING u.event_id, u.placed_position
  )
  SELECT COALESCE(array_agg(g.event_id ORDER BY g.event_id) FILTER (WHERE g.placed_position IS NOT NULL), ARRAY[]::UUID[]),
         COALESCE(array_agg(g.placed_position ORDER BY g.event_id) FILTER (WHERE g.placed_position IS NOT NULL), ARRAY[]::BIGINT[])
    INTO v_placed_ids, v_placed_at
  FROM gone g;

  SELECT EXISTS (
    SELECT 1
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
             CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, COUNT(*)::int AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      GROUP BY 1, 2, 3, 4
    ) b
    LEFT JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    WHERE d.carried_count IS NULL OR d.carried_count < b.n) INTO v_short;
  IF v_short THEN
    RETURN FALSE;
  END IF;

  WITH ev AS (
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END,
                    pl.pos) AS pos   -- 801: where a placed event's part now sits
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN unnest(v_placed_ids, v_placed_at) AS pl(eid, pos) ON pl.eid = es.event_id
    WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
  ),
  buckets AS (
    UPDATE __SCHEMA__.wh_stream_digests d
    SET carried_lo = d.carried_lo # b.lo, carried_hi = d.carried_hi # b.hi, carried_count = d.carried_count - b.n,
        carried_id_lo = d.carried_id_lo # b.ilo, carried_id_hi = d.carried_id_hi # b.ihi
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) b
    WHERE d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    RETURNING 1
  ),
  epochs AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty,
             CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END AS epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) x
    WHERE r.origin_service_id = x.lane AND r.scope_tenant = x.tenant AND r.event_type = x.ty AND r.epoch_id = x.epoch
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM buckets)::int, (SELECT COUNT(*) FROM epochs)::int INTO v_buckets, v_epochs;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

  -- 801 (#2700): a placed event is back in the store without its position, so the sealed epoch it was placed in no longer
  -- holds it: refolded once each.
  PERFORM __SCHEMA__.refold_digest_epochs(x.lane, x.epoch, x.epoch)
  FROM (
    SELECT DISTINCT es.origin_service_id AS lane, pl.pos / __SCHEMA__._wh_epoch_width(es.origin_service_id) AS epoch
    FROM unnest(v_placed_ids, v_placed_at) AS pl(eid, pos)
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.eid
  ) x;
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Places the events of p_origin a cut carried without a position whose positions the origin answered (p_event_ids paired
-- with p_sequences; a position of 0 or less is none): each one's part moves from the removed row at epoch -1 to the removed
-- row of the epoch its position falls in, and each sealed epoch that gains one is refolded once. An event placed already,
-- or not carried, is left alone. Returns the events placed.
SELECT __SCHEMA__.drop_all_overloads('_wh_place_carried_events');
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Restore_OfPlacedAndUnplacedCarriedEvents_LeavesTheAnswerAsBeforeTheArchive_AndForgetsTheirRecordsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_place_carried_events(
  p_origin UUID, p_event_ids UUID[], p_sequences BIGINT[], p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_placed INTEGER;
  v_taken INTEGER;     -- the epoch -1 rows updated; read so the update runs
  v_epochs BIGINT[];
BEGIN
  WITH placed AS (
    UPDATE __SCHEMA__.wh_unplaced_carried_events u
    SET placed_position = m.seq, placed_at = p_now
    FROM unnest(p_event_ids, p_sequences) AS m(eid, seq)
    WHERE u.event_id = m.eid AND u.origin_service_id = p_origin AND u.placed_position IS NULL AND m.seq > 0
    RETURNING u.scope_tenant AS te, u.event_type AS ty, u.digest_id AS did, m.seq / v_width AS epoch
  ),
  taken AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT p.te, p.ty, bit_xor(__SCHEMA__._wh_digest_lane(p.did, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(p.did, 1)) AS hi, COUNT(*)::int AS n
      FROM placed p GROUP BY 1, 2
    ) x
    WHERE r.origin_service_id = p_origin AND r.scope_tenant = x.te AND r.event_type = x.ty AND r.epoch_id = -1
    RETURNING 1
  ),
  given AS (
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT p_origin, p.te, p.ty, p.epoch,
           bit_xor(__SCHEMA__._wh_digest_lane(p.did, 0)), bit_xor(__SCHEMA__._wh_digest_lane(p.did, 1)), COUNT(*)::int, p_now
    FROM placed p
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
      updated_at = EXCLUDED.updated_at
    RETURNING r.epoch_id
  )
  SELECT (SELECT COUNT(*) FROM placed)::int, (SELECT COUNT(*) FROM taken)::int,
         (SELECT array_agg(DISTINCT g.epoch_id) FROM given g)
    INTO v_placed, v_taken, v_epochs;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.origin_service_id = p_origin AND r.epoch_id = -1
    AND r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

  PERFORM __SCHEMA__.refold_digest_epochs(p_origin, e.epoch, e.epoch)
  FROM unnest(v_epochs) AS e(epoch);
  RETURN v_placed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_place_carried_events(UUID, UUID[], BIGINT[], TIMESTAMPTZ) IS
  '801 (#2700): places the carried events of an origin whose positions it answered: their part moves from the removed row at epoch -1 to their position''s epoch, refolded when sealed. Returns the events placed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_fill_origin_positions: last word 590, copied whole; 801 places carried events and lets go of the streams waiting ──
SELECT __SCHEMA__.drop_all_overloads('wh_fill_origin_positions');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_FillsOnlyNullPositions_AndNeverOverwritesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_RefoldsTheSealedEpochAFilledEventFallsIn_AndTheHeldFoldLetsItGoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_RecordsUnknownAnswers_AndTheAskNeverReturnsThemAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_ThatChangesAStreamsOriginOrder_RewindsItsPerspectivesFromTheStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_ThatReordersTheStream_ButNotAPerspectivesOwnEvents_LeavesThatPerspectiveAndItsSnapshotAsync</tests>
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Fill_OfThePositionAHeldStreamWaitsOn_MakesItDueAtOnce_AndLeavesAStreamTheSealHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsNotAskedAgain_StaysWaiting_AndKeepsCountingInTheOpenWindowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_fill_origin_positions(
  p_origin UUID,
  p_event_ids UUID[],
  p_sequences BIGINT[],
  p_unknown_ids UUID[],
  p_rewind_streams UUID[],
  p_rewind_perspectives TEXT[],
  p_rewind_triggers UUID[],
  p_now TIMESTAMPTZ
) RETURNS TABLE(filled INTEGER, unknown_recorded INTEGER, perspectives_rewound INTEGER) AS $$
DECLARE
  v_ids UUID[];
  v_seqs BIGINT[];
  v_filled INTEGER := 0;
  v_unknown INTEGER := 0;
  v_rewound INTEGER;
  v_released INTEGER;   -- 801: the held streams made due; read so the update runs
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_sequences) THEN
    RAISE EXCEPTION 'wh_fill_origin_positions: % event ids and % sequences must pair by position',
      cardinality(p_event_ids), cardinality(p_sequences);
  END IF;

  -- Only events still held from this origin without a position, and only real positions: never an overwrite.
  SELECT array_agg(m.eid ORDER BY m.eid), array_agg(m.seq ORDER BY m.eid) INTO v_ids, v_seqs
  FROM unnest(p_event_ids, p_sequences) AS m(eid, seq)
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
  WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND m.seq > 0;

  IF v_ids IS NOT NULL THEN
    SELECT COALESCE(SUM(r.adopted_count), 0)::int INTO v_filled
    FROM __SCHEMA__.wh_reconcile_redelivered_bundles_counting_satisfied(
      ARRAY[p_origin], ARRAY[NULL::text], array_fill(1, ARRAY[cardinality(v_ids)]), v_ids, v_seqs) r;

    -- 801 (#2700): a stream held for a position of this origin is made due when it was first held, so the next run of
    -- the end-of-life step retries it instead of waiting out its backoff.
    UPDATE __SCHEMA__.wh_stream_lifecycle l
    SET disposition_due_at = c.since
    FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c
    WHERE c.position_origin_service_id = p_origin
      AND c.stream_id IN (SELECT es.stream_id FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(v_ids))
      AND l.stream_id = c.stream_id
      AND l.disposition_due_at > c.since;
    GET DIAGNOSTICS v_released = ROW_COUNT;
  END IF;

  -- 801 (#2700): the events a cut carried without a position are placed in their epochs.
  v_filled := v_filled + __SCHEMA__._wh_place_carried_events(p_origin, p_event_ids, p_sequences, p_now);

  WITH recorded AS (
    INSERT INTO __SCHEMA__.wh_origin_position_unknown (event_id, origin_service_id, recorded_at)
    SELECT es.event_id, p_origin, p_now
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(COALESCE(p_unknown_ids, ARRAY[]::UUID[]))
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
    UNION ALL
    -- 801 (#2700): and a carried event still waiting is not asked again either.
    SELECT u.event_id, p_origin, p_now
    FROM __SCHEMA__.wh_unplaced_carried_events u
    WHERE u.event_id = ANY(COALESCE(p_unknown_ids, ARRAY[]::UUID[]))
      AND u.origin_service_id = p_origin AND u.placed_position IS NULL
    ON CONFLICT (event_id) DO NOTHING
    RETURNING 1
  )
  SELECT count(*)::int INTO v_unknown FROM recorded;

  v_rewound := __SCHEMA__._wh_rewind_perspectives_from(p_rewind_streams, p_rewind_perspectives, p_rewind_triggers, p_now);

  RETURN QUERY SELECT v_filled, v_unknown, v_rewound;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_fill_origin_positions(UUID, UUID[], BIGINT[], UUID[], UUID[], TEXT[], UUID[], TIMESTAMPTZ) IS
'590 (#2571, from 561): applies an origin''s position answer: fills only NULL positions of events held from p_origin (through wh_reconcile_redelivered_bundles_counting_satisfied, which refolds each touched sealed epoch once), records the events it answered unknown so they are not asked again, and rewinds each named perspective cursor from the trigger the caller found, the first version its own replay order changed at. 801 (#2700): also places the events a cut carried without a position (_wh_place_carried_events), records those answered unknown, and makes due the held streams that waited on a filled position.';

-- ── wh_origin_position_ask: last word 800, copied whole (both forms); 801 asks for the carried events with the held rows ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsNotAskedAgain_StaysWaiting_AndKeepsCountingInTheOpenWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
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

  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id)
                    FILTER (WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                              WHERE u.event_id = b.event_id
                                                -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                                AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck))
                            -- 663 (#2588): an excluded row is not asked for; its mark is asked through wh_integrity_exclusion_ask.
                            AND NOT b.excluded),
                  ARRAY[]::UUID[]),
         count(*)::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1]
    INTO v_ids, v_read, v_last_at, v_last_id
  FROM (
    SELECT z.event_id, z.created_at, z.excluded
    FROM (
      (-- not the digest rule: an excluded held row is read (so the cursor passes it) but not asked for
       SELECT es.event_id, es.created_at, COALESCE(es.flags, 0) & 256 <> 0 AS excluded
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT GREATEST(p_batch_size, 1))
      UNION ALL
      (-- 801 (#2700): the carried events still waiting, after the same cursor
       SELECT u.event_id, u.created_at, FALSE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT GREATEST(p_batch_size, 1))
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT GREATEST(p_batch_size, 1)
  ) b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  IF v_read < GREATEST(p_batch_size, 1) THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_read < GREATEST(p_batch_size, 1);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL) IS
'561 (#2544), 663 (#2588), 800 (#2701): the next batch of received events held without a position to ask their origin for: at most p_batch_size held rows of the origin served least recently, after its cursor, without those an operator excluded or the origin answered unknown less than p_unknown_recheck ago (null: never asked again). A lap that reaches the end restarts after p_lap_pause. 801 (#2700): the events a cut carried without a position are asked for with the held rows, by the same cursor, and rechecked alike.';

-- The form an instance of the previous release calls during a rolling deploy: an unknown answer is never asked again.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
  SELECT * FROM __SCHEMA__.wh_origin_position_ask(p_batch_size, p_lap_pause, p_now, NULL::INTERVAL);
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ) IS
'800 (#2701): wh_origin_position_ask without a recheck (an unknown answer is never asked again), the form the previous release calls. 801 (#2700): asks for the carried events too, through the four argument form.';

-- ── wh_origin_positions_unfilled: last word 561, copied whole; 801 counts the carried events still waiting ──
-- Per origin, the eligible events still held without a position: the maintained totals (452) plus the changes not folded
-- yet. O(types + pending changes); never reads the held rows. 801: plus the carried events still waiting, by their index.
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_unfilled');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Unfilled_CountsTheEligibleHeldEventsPerOrigin_AndFallsAsTheyFillAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_unfilled()
RETURNS TABLE(origin_service_id UUID, unfilled BIGINT) AS $$
  SELECT x.origin, SUM(x.n)::bigint
  FROM (
    SELECT t.origin_service_id AS origin, t.event_count AS n FROM __SCHEMA__.wh_unsequenced_digest_totals t
    UNION ALL
    SELECT c.origin_service_id, c.event_count::bigint FROM __SCHEMA__.wh_unsequenced_digest_changes c
    UNION ALL
    -- 801 (#2700): the events a cut carried without a position, still waiting for it.
    SELECT u.origin_service_id, 1::bigint FROM __SCHEMA__.wh_unplaced_carried_events u WHERE u.placed_position IS NULL
  ) x
  GROUP BY x.origin
  HAVING SUM(x.n) > 0
  ORDER BY x.origin;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_unfilled() IS
'561 (#2544): per origin, the digest-eligible events this service holds from it without its commit sequence, from the maintained held totals and their pending changes (452). The gauge behind whizbang.stream_integrity.origin_positions_unfilled. 801 (#2700): plus the events a cut carried without a position, still waiting for it.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Once: records the events the database archive store holds from an origin without a position, which a cut carried
-- before this file recorded what it carries. Only from a bucket that carried at least as many events (a stream archived
-- before 460 carried nothing, and its events are not in the removed row), never an event the store holds again, and never
-- a superseding one (its digest counts its key's slot, which the archive cannot name). Returns the events recorded.
SELECT __SCHEMA__.drop_all_overloads('_wh_backfill_unplaced_carried_events');
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:Backfill_RecordsArchivedUnpositionedEventsACutCarried_NotABucketThatCarriedNothing_NorASupersedingOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_backfill_unplaced_carried_events()
RETURNS BIGINT AS $$
DECLARE
  c_flag_superseding CONSTANT INTEGER := 128;  -- EventFlags.Superseding (1 << 7), 295
  v_rows BIGINT;
BEGIN
  WITH candidates AS (
    SELECT a.event_id, a.origin_service_id AS lane, COALESCE(a.scope ->> 't', '') AS tenant, a.event_type::text AS ty,
           a.stream_id AS s, COALESCE(a.created_at, a.archived_at) AS received_at
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.origin_service_id IS NOT NULL
      AND a.origin_commit_sequence IS NULL
      AND __DIGEST_ELIGIBLE_V2__(a)
      AND COALESCE(a.flags, 0) & c_flag_superseding = 0
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = a.event_id)
  ),
  covered AS (
    SELECT c.*
    FROM candidates c
    JOIN (SELECT k.lane, k.tenant, k.ty, k.s, COUNT(*) AS n FROM candidates k GROUP BY 1, 2, 3, 4) b
      ON b.lane = c.lane AND b.tenant = c.tenant AND b.ty = c.ty AND b.s = c.s
    JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    WHERE d.carried_count >= b.n
  ),
  recorded AS (
    INSERT INTO __SCHEMA__.wh_unplaced_carried_events
      (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
    SELECT v.event_id, v.event_id, v.lane, v.tenant, v.ty, v.s, v.received_at, NOW()
    FROM covered v
    ORDER BY v.event_id
    ON CONFLICT (event_id) DO NOTHING
    RETURNING 1
  )
  SELECT COUNT(*) INTO v_rows FROM recorded;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_backfill_unplaced_carried_events() IS
  '801 (#2700): once, on upgrade: records the events the database archive store holds without a position from a bucket a cut carried, so the fill places them. Returns the events recorded.';

DO $once$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'unplaced_carried_events_backfilled') THEN
    PERFORM __SCHEMA__._wh_backfill_unplaced_carried_events();
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('unplaced_carried_events_backfilled', 'true', 'boolean',
            'Set when migration 801 recorded the archived events a cut carried without a position (#2700). Gates that one-time backfill.',
            NOW(), 'migration:801_ACutWaitsForAReceivedEventsPosition')
    ON CONFLICT (setting_key) DO NOTHING;
  END IF;
END
$once$;
