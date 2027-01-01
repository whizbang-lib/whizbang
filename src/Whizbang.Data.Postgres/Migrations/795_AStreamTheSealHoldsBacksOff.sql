-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 795_AStreamTheSealHoldsBacksOff.sql
-- Date: 2026-11-29
-- Description: A stream the "cut waits for seal" gate holds backs off per stream, and is retried at once when the seal
--              it waits for passes it (#2666).
--
--              The end-of-life step picks idle streams oldest first, a batch per run. A stream the gate held
--              (awaiting_seal) was deferred for the base backoff; its retry read it as "not sealed, so done", cleared its
--              schedule, and the oldest-first pick took it first again. Held streams filled every batch, and the streams
--              behind them, the gate would have let through, were never reached.
--
--              1. wh_integrity_cuts_awaiting_seal (494) gains refusals (the cut's refusals in a row, counted by the
--                 upsert that already runs on every refusal), and origin_service_id with held_through: the audited
--                 origin whose seal holds the cut, and the highest of that origin's positions the cut would remove. The
--                 seal must pass held_through before that origin lets the cut through. A cut held only by its lane's
--                 open epoch, or by a consumer's seal, names no origin.
--              2. _wh_cut_seal_holder (new, internal): that origin and position, by the gate's origin rule (460, 557,
--                 560, 662): a digest-eligible, positioned received event at or above the seal of an origin this service
--                 audits. When several origins hold the cut, the one whose seal is lowest.
--              3. wh_record_cut_awaiting_seal (new): the record the truncator and the end-of-life step make after a
--                 cut answers. A held cut is upserted (refusals + 1, the holder named again); any other answer deletes
--                 the row. Returns the refusals in a row, 0 once forgotten. The step backs the stream off by them, so the
--                 count survives the retry's clear of the schedule.
--              4. wh_release_cuts_held_by_seal (new): called as an origin's seal advances. Every held stream that
--                 origin's seal now passes is made due at the time it was first held, so the next run retries it
--                 instead of waiting out its backoff.
--
--              Cost. The selection paths (wh_stream_policy_candidates, wh_due_stream_dispositions) are unchanged: a
--              backed-off stream is skipped by the disposition_due_at predicate they already have. The record stays
--              one upsert or delete by primary key per cut attempt, plus one read of the held stream's events (the same
--              rows the gate just read), and runs less often because held streams back off. The release runs only when
--              a seal advances, touching only the held streams of that origin the seal passed.
--
--              Index. idx_integrity_cuts_awaiting_seal_origin (origin_service_id, held_through), partial on a named
--              origin: the release reads the held streams of one origin below the new seal, and the per-origin count
--              of held streams (#2667) reads one origin's entries up to a cap. Without it both scan every held stream.
--              Its write cost is on the refusal upsert, which the backoff makes rarer; an update that changes only
--              refusals changes no indexed column.
--
--              Number 795: 793 and 794 are taken by changes in flight.
--
-- Reversal: reversible (the columns, the index and the functions go; held rows stay, as 494 kept them)
-- Dependencies: 260 (wh_stream_lifecycle), 280 (disposition_due_at), 460 (wh_integrity_seals, the gate), 494
--               (wh_integrity_cuts_awaiting_seal), 557, 560 (wh_integrity_known_origins request_topic), 662 (the
--               eligibility rule, version 2)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_cuts_awaiting_seal
  ADD COLUMN IF NOT EXISTS refusals INTEGER NOT NULL DEFAULT 1,
  ADD COLUMN IF NOT EXISTS origin_service_id UUID NULL,
  ADD COLUMN IF NOT EXISTS held_through BIGINT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_cuts_awaiting_seal.refusals IS
  '795 (#2666): the cut''s refusals in a row, this one included; the end-of-life step backs the stream off by them.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_cuts_awaiting_seal.origin_service_id IS
  '795 (#2666): the audited origin whose seal holds the cut (the lowest seal when several do); null when only a lane''s '
  'open epoch or a consumer''s seal holds it.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_cuts_awaiting_seal.held_through IS
  '795 (#2666): the highest position of origin_service_id the cut would remove; that origin''s seal must pass it.';

CREATE INDEX IF NOT EXISTS idx_integrity_cuts_awaiting_seal_origin
  ON __SCHEMA__.wh_integrity_cuts_awaiting_seal (origin_service_id, held_through)
  WHERE origin_service_id IS NOT NULL;

COMMENT ON INDEX __SCHEMA__.idx_integrity_cuts_awaiting_seal_origin IS
  '795 (#2666, #2667): the held streams of one origin, by the position its seal must pass: the release on a seal advance '
  'and the per-origin count.';

SELECT __SCHEMA__.drop_all_overloads('_wh_cut_seal_holder');

-- The audited origin whose seal holds a cut of p_stream_id (at or below p_through_version; NULL: the whole stream), and
-- the highest of its positions the cut would remove: the gate's origin rule (_wh_cut_awaits_seal, 662). When several
-- origins hold it, the one whose seal is lowest. No row when no origin's seal holds it.
-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_CountsEachRefusalInARow_NamesTheOriginWhoseSealHoldsIt_AndForgetsOnAnyOtherAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_OfAPrefix_NamesOnlyThePositionsTheCutWouldRemove_AndALaneHoldNamesNoOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cut_seal_holder(p_stream_id UUID, p_through_version BIGINT)
RETURNS TABLE(holder_origin_service_id UUID, holder_through BIGINT) AS $$
BEGIN
  RETURN QUERY
  SELECT es.origin_service_id, MAX(es.origin_commit_sequence)
  FROM __SCHEMA__.wh_event_store es
  JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = es.origin_service_id
  JOIN __SCHEMA__.wh_integrity_known_origins k
    ON k.origin_service_id = es.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  WHERE es.stream_id = p_stream_id
    AND (p_through_version IS NULL OR es.version <= p_through_version)
    AND __DIGEST_ELIGIBLE_V2__(es)
    AND es.origin_commit_sequence IS NOT NULL
    AND es.origin_commit_sequence >= s.sealed_through
  GROUP BY es.origin_service_id, s.sealed_through
  ORDER BY s.sealed_through, es.origin_service_id
  LIMIT 1;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_cut_seal_holder(UUID, BIGINT) IS
  '795 (#2666): the audited origin whose seal holds a cut of the stream (the lowest seal when several do), and the highest '
  'of its positions the cut would remove. Reads only.';

SELECT __SCHEMA__.drop_all_overloads('wh_record_cut_awaiting_seal');

-- Records how a cut of p_stream_id answered. A cut the seal gate held (p_task: truncate or archive) is upserted: its
-- refusals in a row grow by one, and the origin holding it is named again. Any other answer (p_task NULL) forgets the
-- stream. Returns the refusals in a row, 0 once forgotten.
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
BEGIN
  IF p_task IS NULL THEN
    DELETE FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c WHERE c.stream_id = p_stream_id;
    RETURN 0;
  END IF;

  SELECT h.holder_origin_service_id, h.holder_through INTO v_origin, v_through
  FROM __SCHEMA__._wh_cut_seal_holder(p_stream_id, p_through_version) h;

  INSERT INTO __SCHEMA__.wh_integrity_cuts_awaiting_seal AS c
    (stream_id, task, since, refusals, origin_service_id, held_through)
  VALUES (p_stream_id, p_task, p_now, 1, v_origin, v_through)
  ON CONFLICT (stream_id) DO UPDATE
    SET task = EXCLUDED.task,
        refusals = c.refusals + 1,
        origin_service_id = EXCLUDED.origin_service_id,
        held_through = EXCLUDED.held_through
  RETURNING c.refusals INTO v_refusals;
  RETURN v_refusals;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_cut_awaiting_seal(UUID, TEXT, BIGINT, TIMESTAMPTZ) IS
  '795 (#2666): records a cut the seal gate held (refusals + 1, the holding origin named) or forgets the stream (task '
  'null). Returns the refusals in a row, 0 once forgotten.';

SELECT __SCHEMA__.drop_all_overloads('wh_release_cuts_held_by_seal');

-- Called as the seal for p_origin advances to p_sealed_through: every held stream that origin's seal now passes (its
-- held_through below the seal) and whose disposition waits beyond when it was first held is made due then, so the next
-- run of the end-of-life step retries it. Returns the streams made due.
-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:AdvancingTheSeal_PastAHeldStream_MakesItDueAtOnce_AndTheNextRunArchivesIt_AndLeavesOneStillHeldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_cuts_held_by_seal(p_origin UUID, p_sealed_through BIGINT)
RETURNS INTEGER AS $$
DECLARE
  v_released INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET disposition_due_at = c.since
  FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c
  WHERE c.origin_service_id = p_origin
    AND c.held_through < p_sealed_through
    AND l.stream_id = c.stream_id
    AND l.disposition_due_at > c.since;
  GET DIAGNOSTICS v_released = ROW_COUNT;
  RETURN v_released;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_release_cuts_held_by_seal(UUID, BIGINT) IS
  '795 (#2666): on a seal advance, makes due every held stream of that origin the seal now passes, at the time it was '
  'first held. Returns the streams made due.';
