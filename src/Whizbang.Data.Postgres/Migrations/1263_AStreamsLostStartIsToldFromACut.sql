-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1263_AStreamsLostStartIsToldFromACut.sql
-- Date: 2026-12-11
-- Description: A stream held from a version above 1 is told apart as cut or lost, once from local evidence at the upgrade,
--              then by its origin's answer, then by an operator, all through one function (#3044).
--
--              A repair of an event the consumer lost was refused for good on any stream whose lowest stored version is
--              above 1: the store read that as a prefix truncated here and a lost event could not be told from a cut one.
--              Since 460 every cut records its floor (wh_stream_lifecycle.truncated_through_version), so for a cut made
--              since, the floor says it; 1264 makes the store refuse a repair only when a recorded floor explains the
--              missing prefix. A cut before 460 recorded no floor, and this file settles those streams in three tiers.
--
--                wh_stream_starts          (new) one row per stream whose start this service could not settle alone, and
--                                          per decision taken for one: the origin to ask, the lowest version held when
--                                          it was marked, the last ask (asked_at, asked_request_id), why it is still open
--                                          (unsettled_reason) and when that was reported, and once settled the floor
--                                          (settled_through, 0 = not truncated), by whom and why. Bounded by the streams
--                                          an upgrade found with no recorded start and those an operator decided.
--                wh_settle_stream_start    the one path every decision takes: records the floor on the stream's
--                                          lifecycle row (never lower, but for an operator, whose floor is exact) and on
--                                          its start record, and closes the question. A start settled not truncated gives
--                                          the stream's given-up ledger rows a fresh ladder, as 881's re-arm does, so
--                                          repair asks for the lost events now. An origin's answer settles only a start
--                                          still open.
--                wh_classify_stream_starts tier 1, run once by this file: every stream with a lifecycle row, no recorded
--                                          floor, a received event integrity counts (the digest eligibility rule, version 2, so never one
--                                          only ephemeral, at most once, excluded or exempt events make up: none of those
--                                          is ever repaired) and its lowest stored version above 1, that
--                                          is neither archived whole nor purged. Its floor is the furthest a trace of a
--                                          cut reaches: the archive's highest version below what is held, an archive
--                                          manifest's last version below it, the uncarried cut record (1033), and the
--                                          version below what is held when a digest bucket was carried (a cut since 460)
--                                          or the engine recorded removing the first event (first_event_at, written by
--                                          the truncate and the superseding reaper since 358). With a floor it is
--                                          settled (local_evidence); without one its start is open (UNKNOWN), under the
--                                          origin of its lowest received counted event.
--                wh_integrity_stream_starts             tier 2, the origin's side: for each stream asked about, the lowest
--                                          version held live or archived and the floor of a cut it recorded.
--                wh_integrity_claim_stream_start_questions  the asker's side: the open starts of one origin due an ask
--                                          (never asked, or asked p_reask_after ago), stamped with the request.
--                wh_integrity_settle_stream_starts      records an answer: an origin that holds version 1 (live or
--                                          archived) says lost, settled not truncated; one that cut them says truncated
--                                          through its floor; one that has neither leaves the start open, reported once
--                                          (origin_lacks_it_too); an answer without the field (an origin that predates
--                                          it) leaves every start it was asked about open, reported once
--                                          (origin_cannot_answer). Never a guess.
--                wh_unsettled_stream_starts             tier 3: the open starts, for an operator, who settles each with
--                                          wh_settle_stream_start (whizbang streams settle-start).
--
--              Cost: the classification reads each lifecycle row's lowest version through the stream index, once, at the
--              upgrade; on the stores measured it found no stream to settle. The store's added read (1264) is one
--              primary-key probe of this table for a repair the store would otherwise have refused. The audit's question
--              and its answer are bounded by MAX_STREAM_START_QUESTIONS (500) streams an ask.
--
--              Number 1263: the fourth of the range reserved for #3044 and #3045 (1260 to 1269).
--
-- Reversal: reversible (the down file drops the functions, the table and the two settings; floors recorded stay on the
--           lifecycle rows, as any cut's do)
-- Dependencies: 028 (wh_settings), 090 (wh_integrity_ledger), 260 (wh_stream_lifecycle), 268 (wh_archive_manifest),
--               297 (truncated_through_version), 358 (first_event_at), 460 (carried_at), 980 (window_parts_unhealable_at),
--               1033 (wh_integrity_uncarried_cuts), 180 (wh_stream_purge_markers), 085 (wh_event_archive)
-- Objects: wh_stream_starts, wh_settle_stream_start, wh_classify_stream_starts, wh_integrity_stream_starts,
--          wh_integrity_claim_stream_start_questions, wh_integrity_settle_stream_starts, wh_unsettled_stream_starts
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_stream_starts (
  stream_id         UUID        NOT NULL PRIMARY KEY,
  origin_service_id UUID        NULL,
  lowest_version    BIGINT      NULL,
  marked_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  asked_at          TIMESTAMPTZ NULL,
  asked_request_id  UUID        NULL,
  unsettled_reason  TEXT        NULL,
  reported_at       TIMESTAMPTZ NULL,
  settled_through   BIGINT      NULL,
  settled_by        TEXT        NULL,
  settled_reason    TEXT        NULL,
  settled_at        TIMESTAMPTZ NULL,
  CONSTRAINT ck_stream_starts_unsettled_reason
    CHECK (unsettled_reason IS NULL OR unsettled_reason IN ('origin_lacks_it_too', 'origin_cannot_answer')),
  CONSTRAINT ck_stream_starts_settled_by
    CHECK (settled_by IS NULL OR settled_by IN ('local_evidence', 'origin', 'operator')),
  CONSTRAINT ck_stream_starts_settled
    CHECK ((settled_at IS NULL) = (settled_by IS NULL) AND (settled_at IS NULL) = (settled_through IS NULL))
);

-- The open starts of one origin, oldest ask first: what an audit asks about.
CREATE INDEX IF NOT EXISTS idx_stream_starts_open
  ON __SCHEMA__.wh_stream_starts (origin_service_id, asked_at NULLS FIRST, stream_id)
  WHERE settled_at IS NULL;

-- The starts one ask carried: what its answer judges.
CREATE INDEX IF NOT EXISTS idx_stream_starts_request
  ON __SCHEMA__.wh_stream_starts (asked_request_id)
  WHERE asked_request_id IS NOT NULL AND settled_at IS NULL;

COMMENT ON TABLE __SCHEMA__.wh_stream_starts IS
'1263 (#3044): the streams whose start (a lowest held version above 1 with no recorded cut) this service could not settle alone, and the decision taken for each: open (settled_at NULL) while the origin is asked and, failing it, an operator decides; settled with the floor recorded (settled_through, 0 = not truncated) by local_evidence, origin or operator. Written by wh_classify_stream_starts, wh_settle_stream_start and the question functions.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_settle_stream_start');

-- The one path a stream's start is settled by: the upgrade's local evidence, the origin's answer and an operator. Records
-- the floor on the stream's lifecycle row (only raised, but an operator's is exact) and on its start record, and closes
-- the question. Settled not truncated (0), the stream's ledger rows repair gave up on get a fresh ladder. The origin settles
-- only a start still open ('not_unknown' otherwise). Primary-key reads and writes only.
-- <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Settle_NotTruncated_RecordsFloorZero_ClosesTheQuestion_AndGivesTheStreamsGivenUpRepairAFreshLadderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Settle_ByAnOperator_SetsTheFloorExactly_AndRecordsAStreamTheUpgradeNeverMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Settle_ByTheOrigin_OfAStreamWhoseStartIsNotUnknown_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Settle_WithAnUnknownDecider_OrANegativeFloor_IsRefusedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_settle_stream_start(
  p_stream_id         UUID,
  p_truncated_through BIGINT,
  p_settled_by        TEXT,
  p_reason            TEXT,
  p_now               TIMESTAMPTZ DEFAULT NOW()
) RETURNS TEXT
LANGUAGE plpgsql
AS $$
BEGIN
  IF p_settled_by IS NULL OR p_settled_by NOT IN ('local_evidence', 'origin', 'operator') THEN
    RAISE EXCEPTION 'a stream start is settled by local_evidence, origin or operator, not %', p_settled_by;
  END IF;
  IF p_truncated_through IS NULL OR p_truncated_through < 0 THEN
    RAISE EXCEPTION 'a stream start is settled at floor 0 (not truncated) or above, not %', p_truncated_through;
  END IF;
  IF p_settled_by = 'origin' AND NOT EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_stream_starts s WHERE s.stream_id = p_stream_id AND s.settled_at IS NULL) THEN
    RETURN 'not_unknown';
  END IF;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET truncated_through_version = CASE WHEN p_settled_by = 'operator' THEN p_truncated_through
                                       ELSE GREATEST(COALESCE(l.truncated_through_version, 0), p_truncated_through) END
  WHERE l.stream_id = p_stream_id;

  INSERT INTO __SCHEMA__.wh_stream_starts AS s
    (stream_id, marked_at, settled_through, settled_by, settled_reason, settled_at)
  VALUES (p_stream_id, p_now, p_truncated_through, p_settled_by, p_reason, p_now)
  ON CONFLICT (stream_id) DO UPDATE
    SET settled_through = EXCLUDED.settled_through, settled_by = EXCLUDED.settled_by,
        settled_reason = EXCLUDED.settled_reason, settled_at = EXCLUDED.settled_at;

  IF p_truncated_through = 0 THEN
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET repair_attempts            = 0,
        last_repair_at             = NULL,
        unhealable_at              = NULL,
        exhausted_at               = NULL,
        answer_pending_until       = NULL,
        answered_at                = NULL,
        walk_after                 = NULL,
        walk_request_id            = NULL,
        window_parts_unhealable_at = NULL,
        given_up_rearms            = l.given_up_rearms + 1,
        last_touched               = p_now
    WHERE l.stream_id = p_stream_id
      AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL);
  END IF;
  RETURN 'settled';
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_settle_stream_start(UUID, BIGINT, TEXT, TEXT, TIMESTAMPTZ) IS
'1263 (#3044): settles a stream''s start (floor 0 = not truncated) by local_evidence, origin or operator: the floor on the lifecycle row (only raised, an operator''s exact) and on the start record, the question closed, and for floor 0 a fresh repair ladder for the stream''s given-up ledger rows. The origin settles only an open start (not_unknown otherwise).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_classify_stream_starts');

-- Tier 1: classifies every stream an upgrade finds held from above version 1 with no recorded start, from local evidence.
-- Reads each lifecycle row without a floor and its lowest stored version through the stream index; per candidate, its
-- lowest received counted event and the archive, manifest, uncarried cut and digest rows by their stream keys.
-- <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_AReceivedStreamWhosePrefixACutArchived_RecordsTheArchivedFloorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_AReceivedStreamWithAnArchiveManifest_RecordsTheManifestsFloorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_AStreamWhoseFirstEventTheEngineRemoved_RecordsTheFloorBelowWhatItHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_AStreamWithACarriedCutOrAnUncarriedCutRecord_IsTruncatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_AReceivedStreamWithNoTraceOfACut_IsMarkedUnknown_UnderItsOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_LeavesAloneEveryStreamItHasNoQuestionAboutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Classify_RunTwice_ClassifiesEachStreamOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceStreamStartTests.cs:ACutThatLeftItsArchive_StaysTruncated_FromLocalEvidenceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_classify_stream_starts()
RETURNS TABLE (truncated INTEGER, unknown INTEGER)
LANGUAGE plpgsql
AS $$
DECLARE
  v_row       RECORD;
  v_truncated INTEGER := 0;
  v_unknown   INTEGER := 0;
BEGIN
  FOR v_row IN
    WITH cand AS MATERIALIZED (
      SELECT sl.stream_id, sl.first_event_at,
             (SELECT min(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = sl.stream_id) AS lowest
      FROM __SCHEMA__.wh_stream_lifecycle sl
      WHERE sl.truncated_through_version IS NULL
        AND sl.state <> 'Archived'
    ),
    received AS MATERIALIZED (
      SELECT c.stream_id, c.first_event_at, c.lowest, r.origin_service_id
      FROM cand c
      CROSS JOIN LATERAL (
        SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
        WHERE es.stream_id = c.stream_id AND es.origin_service_id IS NOT NULL AND __DIGEST_ELIGIBLE_V2__(es)
        ORDER BY es.version
        LIMIT 1
      ) r
      WHERE c.lowest > 1
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_starts s WHERE s.stream_id = c.stream_id)
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers pm
                        WHERE pm.stream_id = c.stream_id AND pm.perspective_name = '*')
    )
    SELECT r.stream_id, r.lowest, r.origin_service_id,
           NULLIF(GREATEST(
             (SELECT max(ea.version) FROM __SCHEMA__.wh_event_archive ea
              WHERE ea.stream_id = r.stream_id AND ea.version < r.lowest),
             (SELECT max(am.last_version) FROM __SCHEMA__.wh_archive_manifest am
              WHERE am.stream_id = r.stream_id AND am.last_version < r.lowest),
             (SELECT u.through_version FROM __SCHEMA__.wh_integrity_uncarried_cuts u WHERE u.stream_id = r.stream_id),
             CASE WHEN r.first_event_at IS NOT NULL
                    OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_digests d
                               WHERE d.stream_id = r.stream_id AND d.carried_at IS NOT NULL)
                  THEN r.lowest - 1 END,
             0), 0) AS floor
    FROM received r
  LOOP
    IF v_row.floor IS NOT NULL THEN
      PERFORM __SCHEMA__.wh_settle_stream_start(v_row.stream_id, v_row.floor, 'local_evidence',
        'the upgrade found a trace of a cut that recorded no floor', NOW());
      UPDATE __SCHEMA__.wh_stream_starts s
      SET origin_service_id = v_row.origin_service_id, lowest_version = v_row.lowest
      WHERE s.stream_id = v_row.stream_id;
      v_truncated := v_truncated + 1;
    ELSE
      INSERT INTO __SCHEMA__.wh_stream_starts (stream_id, origin_service_id, lowest_version, marked_at)
      VALUES (v_row.stream_id, v_row.origin_service_id, v_row.lowest, NOW());
      v_unknown := v_unknown + 1;
    END IF;
  END LOOP;
  RETURN QUERY SELECT v_truncated, v_unknown;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_classify_stream_starts() IS
'1263 (#3044): settles, from local evidence, every stream held from above version 1 with a received event integrity counts and no recorded floor (not archived whole, not purged): truncated at the furthest a trace of a cut reaches (archive, manifest, uncarried cut record, a carried bucket or the engine''s first-event record), else left open under the origin of its lowest received counted event. Answers how many of each. Idempotent: a stream with a start record is never classified again.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The one-time classification, gated by its marker (README rule 6).
DO $$
DECLARE
  v_truncated INTEGER;
  v_unknown   INTEGER;
BEGIN
  IF COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
               WHERE setting_key = 'integrity_stream_starts_classified_version'), 0) >= 1 THEN
    RETURN;
  END IF;
  SELECT c.truncated, c.unknown INTO v_truncated, v_unknown FROM __SCHEMA__.wh_classify_stream_starts() c;
  IF v_unknown > 0 THEN
    RAISE NOTICE '1263: % stream(s) held from above version 1 have no recorded cut and no local trace of one; their origin is asked', v_unknown;
  END IF;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('integrity_stream_starts_unknown_at_upgrade', v_unknown::text, 'integer',
          'Streams the upgrade found held from above version 1 with no recorded cut and no local trace of one (#3044): their start is open until the origin or an operator settles it.',
          NOW(), 'migration:1263_AStreamsLostStartIsToldFromACut')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW(),
    updated_by = EXCLUDED.updated_by;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('integrity_stream_starts_classified_version', '1', 'integer',
          'Gates the one-time classification of streams whose start no cut recorded (migration 1263, #3044).',
          NOW(), 'migration:1263_AStreamsLostStartIsToldFromACut')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW(),
    updated_by = EXCLUDED.updated_by;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stream_starts');

-- Tier 2, the origin's side: for each stream asked about, the lowest version this service holds of it, live or archived
-- (its event store, its archive, its archive manifest), and the floor of a cut it recorded (a truncation floor, an
-- uncarried cut, a stream archived whole). Reads each by its stream key.
-- <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Starts_AnswerWhereTheOriginHoldsEachStreamFrom_LiveOrArchived_AndItsCutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceStreamStartTests.cs:ACutTheOriginMadeToo_IsSettledByTheOriginsFloorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stream_starts(p_stream_ids UUID[])
RETURNS TABLE (stream_id UUID, held_from BIGINT, cut_through BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT s.id,
         LEAST((SELECT min(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = s.id),
               (SELECT min(ea.version) FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = s.id),
               (SELECT min(am.first_version) FROM __SCHEMA__.wh_archive_manifest am WHERE am.stream_id = s.id)),
         NULLIF(GREATEST(
           (SELECT GREATEST(COALESCE(sl.truncated_through_version, 0),
                            CASE WHEN sl.state = 'Archived' THEN sl.last_version ELSE 0 END)
            FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = s.id),
           (SELECT u.through_version FROM __SCHEMA__.wh_integrity_uncarried_cuts u WHERE u.stream_id = s.id),
           0), 0)
  FROM (SELECT DISTINCT unnest(p_stream_ids) AS id) s;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stream_starts(UUID[]) IS
'1263 (#3044): an origin''s answer about the start of each stream asked: the lowest version held live or archived (NULL when none) and the floor of a cut it recorded (NULL when none).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_stream_start_questions');

-- Tier 2, the asker's side: up to p_limit open starts of the origin due an ask (never asked, or last asked at least
-- p_reask_after before p_now), oldest ask first, stamped with the request that carries them. Reads idx_stream_starts_open.
-- <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Questions_ClaimTheOriginsUnsettledStartsDueAnAsk_AndStampThemWithTheRequestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_stream_start_questions(
  p_origin_service_id UUID,
  p_request_id        UUID,
  p_now               TIMESTAMPTZ,
  p_reask_after       INTERVAL,
  p_limit             INTEGER
) RETURNS TABLE (stream_id UUID)
LANGUAGE sql
AS $$
  WITH due AS (
    SELECT s.stream_id FROM __SCHEMA__.wh_stream_starts s
    WHERE s.origin_service_id = p_origin_service_id
      AND s.settled_at IS NULL
      AND (s.asked_at IS NULL OR s.asked_at <= p_now - p_reask_after)
    ORDER BY s.asked_at NULLS FIRST, s.stream_id
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_stream_starts s
  SET asked_at = p_now, asked_request_id = p_request_id
  FROM due WHERE s.stream_id = due.stream_id
  RETURNING s.stream_id;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_stream_start_questions(UUID, UUID, TIMESTAMPTZ, INTERVAL, INTEGER) IS
'1263 (#3044): claims up to p_limit open stream starts of an origin due an ask (never asked, or asked p_reask_after ago), stamping them with the request that carries the question.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_settle_stream_starts');

-- Tier 2, the answer: judges the open starts the request asked about. With the field answered (p_answered), an origin
-- holding version 1 settles a start not truncated, one that cut it settles it truncated at its floor, and one with neither
-- leaves it open (origin_lacks_it_too). Without it (an origin that predates the question) every start asked stays open
-- (origin_cannot_answer). Returns each start settled, and each left open the first time it is reported. Reads the
-- request's starts through idx_stream_starts_request; settles through wh_settle_stream_start.
-- <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:SettleAnswers_RecordsEachOriginAnswer_AndReportsWhatNoneCanSettleOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:SettleAnswers_FromAnOriginThatCannotAnswer_LeavesTheStartsUnknown_AndReportsThemOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceStreamStartTests.cs:ALostFirstEvent_TheOriginHolds_IsSettledNotTruncated_AndRepairedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_settle_stream_starts(
  p_origin_service_id UUID,
  p_request_id        UUID,
  p_stream_ids        UUID[],
  p_held_from         BIGINT[],
  p_cut_through       BIGINT[],
  p_answered          BOOLEAN,
  p_now               TIMESTAMPTZ
) RETURNS TABLE (stream_id UUID, outcome TEXT, truncated_through BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
  v_row    RECORD;
  v_reason TEXT;
BEGIN
  FOR v_row IN
    SELECT s.stream_id AS id, s.reported_at, a.held_from, a.cut_through, (a.id IS NOT NULL) AS in_answer
    FROM __SCHEMA__.wh_stream_starts s
    LEFT JOIN (
      SELECT x.id, x.held_from, x.cut_through
      FROM unnest(p_stream_ids, p_held_from, p_cut_through) AS x(id, held_from, cut_through)
    ) a ON a.id = s.stream_id
    WHERE s.asked_request_id = p_request_id
      AND s.origin_service_id = p_origin_service_id
      AND s.settled_at IS NULL
    ORDER BY s.stream_id
  LOOP
    IF p_answered AND NOT v_row.in_answer THEN
      CONTINUE;   -- an answer that left the stream out says nothing of it; it is asked again
    END IF;
    IF p_answered AND v_row.held_from IS NOT NULL AND v_row.held_from <= 1 THEN
      PERFORM __SCHEMA__.wh_settle_stream_start(v_row.id, 0, 'origin',
        'the origin still holds the first version: lost here, not cut', p_now);
      RETURN QUERY SELECT v_row.id, 'not_truncated'::TEXT, 0::BIGINT;
      CONTINUE;
    END IF;
    IF p_answered AND COALESCE(v_row.cut_through, 0) > 0 THEN
      PERFORM __SCHEMA__.wh_settle_stream_start(v_row.id, v_row.cut_through, 'origin',
        'the origin cut the same prefix and recorded its floor', p_now);
      RETURN QUERY SELECT v_row.id, 'truncated'::TEXT, v_row.cut_through;
      CONTINUE;
    END IF;
    v_reason := CASE WHEN p_answered THEN 'origin_lacks_it_too' ELSE 'origin_cannot_answer' END;
    UPDATE __SCHEMA__.wh_stream_starts s
    SET unsettled_reason = v_reason, reported_at = COALESCE(s.reported_at, p_now)
    WHERE s.stream_id = v_row.id;
    IF v_row.reported_at IS NULL THEN
      RETURN QUERY SELECT v_row.id, v_reason, NULL::BIGINT;
    END IF;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_settle_stream_starts(UUID, UUID, UUID[], BIGINT[], BIGINT[], BOOLEAN, TIMESTAMPTZ) IS
'1263 (#3044): records an origin''s answer to the stream start questions a request carried: held from version 1 settles not truncated, a recorded cut settles truncated at its floor, neither leaves the start open (origin_lacks_it_too), and an answer without the field leaves every start asked open (origin_cannot_answer). Returns what it settled and what it left open the first time it is reported.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_unsettled_stream_starts');

-- Tier 3: the open starts an operator decides, oldest first, at most p_limit.
-- <docs>operations/infrastructure/settling-stream-starts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartSettlementSqlTests.cs:Unsettled_ListsEveryStartStillOpen_ForTheOperatorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unsettled_stream_starts(p_limit INTEGER)
RETURNS TABLE (stream_id UUID, origin_service_id UUID, lowest_version BIGINT, marked_at TIMESTAMPTZ, asked_at TIMESTAMPTZ,
               unsettled_reason TEXT, reported_at TIMESTAMPTZ)
LANGUAGE sql STABLE
AS $$
  SELECT s.stream_id, s.origin_service_id, s.lowest_version, s.marked_at, s.asked_at, s.unsettled_reason, s.reported_at
  FROM __SCHEMA__.wh_stream_starts s
  WHERE s.settled_at IS NULL
  ORDER BY s.marked_at, s.stream_id
  LIMIT GREATEST(p_limit, 0);
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_unsettled_stream_starts(INTEGER) IS
'1263 (#3044): the stream starts still open, oldest first, for an operator to settle with wh_settle_stream_start.';
