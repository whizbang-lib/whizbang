-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1640_AnAnswerInSeveralChunksIsAssembled.sql
-- Date: 2026-12-23
-- Description: A window whose type-level answer comes in several manifest chunks is certified once every chunk of that one
--              answer matched (#3293).
--
--              An origin shortens a type-level window until its answer fits one chunk, but on its epoch grid no further than
--              one sealed epoch. An epoch holding more (tenant, type) buckets than one chunk carries (MaxDigestsPerManifest)
--              was answered in several chunks, and the consumer certified a window only from a one-chunk answer, so its seal
--              stopped at that epoch for good. Each chunk of such an answer now names the answer (an id per answer, not per
--              request), its place in it and the count; the consumer records here each chunk that matched, and the call that
--              records the answer's last chunk to match is told so, once.
--
--                wh_integrity_answer_chunks (new): one row per answer in several chunks still coming in: its window, its
--                  chunk count, the places recorded so far, and when its first chunk was recorded. Removed when the answer
--                  completes (with every other answer for the same window, which the certification makes moot), and a day
--                  after its first chunk by the next call for the origin.
--                wh_integrity_record_answer_chunk (new): records one matched chunk under its answer's row, locked, so of two
--                  instances recording an answer's last two chunks at once exactly one completes it. A chunk recorded twice
--                  counts once; one whose count or window differs from its answer's first chunk is not counted. Also says
--                  whether another answer for the same window of the origin was recorded and has not completed, so the
--                  consumer records a seal stop for a window an earlier answer never certified.
--
--              The precedent is 530 (#2340): a repair answer in several bundles is judged once all of it is in, keyed by
--              (origin, answer), forgotten a day after.
--
--              Cost: nothing on the emit, claim, inbox or apply paths. One call per matched chunk of an answer that needs more
--              than one chunk (a type-rich origin's audit: a handful per audit cycle); each reads and writes the origin's few
--              rows by primary key and prunes that origin's day-old rows.
--
--              Rolling deploys: new objects only. An origin on an earlier release names no answer, and a consumer on an
--              earlier release never calls this: either way a window is certified from one chunk only, as before.
--
--              Number 1640: in the range reserved for #3293 (1640 to 1649).
--
-- Reversal: reversible (1640_AnAnswerInSeveralChunksIsAssembled.down.sql drops the table and the function, and clears the
--           epoch_answer_over_one_chunk seal stops, a reason an earlier release does not name)
-- Dependencies: 1420 (wh_integrity_seal_stops), 1481 (its nullable stop columns)
-- Objects: wh_integrity_answer_chunks, wh_integrity_record_answer_chunk
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_answer_chunks (
  origin_service_id UUID        NOT NULL,
  answer_id         UUID        NOT NULL,
  window_from       BIGINT      NOT NULL,
  window_until      BIGINT      NOT NULL,
  chunk_count       INTEGER     NOT NULL,
  matched_chunks    INTEGER[]   NOT NULL,
  first_recorded_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, answer_id)
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_answer_chunks IS
'1640 (#3293): one row per origin answer in several manifest chunks still coming in: its window, its chunk count, the chunk places that matched so far, and when its first chunk was recorded. wh_integrity_record_answer_chunk deletes the row when the answer completes and any row of the origin a day after its first chunk.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_answer_chunk');

-- Records that chunk p_index of the p_count chunks of answer p_answer, over [p_from, p_until), matched. completed is true for
-- exactly one call per answer: the one whose chunk was the answer's last distinct place to match. A place outside the count,
-- a count below 2 or an empty window records nothing. A chunk whose count or window differs from the answer's first is not
-- counted, nor is a chunk recorded again. earlier_incomplete says another answer for the same origin and window was recorded
-- and has not completed (read before the day-old rows are pruned, so a stuck window asked again a day later is still told).
-- An answer whose first chunk was recorded more than a day before p_at is forgotten and never completes. Completing deletes
-- the answer's row and every other row for the same window.
-- <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:AnAnswer_CompletesOnce_OnItsLastDistinctChunk_InAnyOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:AChunkThatDisagreesWithItsAnswersShape_IsNotCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:AChunkOutsideItsAnswer_IsRefused_AndRecordsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:ChunksOfTwoAnswersForOneWindow_NeverCompleteEachOther_AndTheLaterSaysAnEarlierIsIncompleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:AnAnswerWhoseFirstChunkIsADayOld_IsForgotten_AndNeverCompletesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:AnEarlierAnswerADayOld_IsStillReportedOnce_ThenPrunedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs:RecordingAChunk_HoldsItsAnswersRowUntilItsTransactionEnds_SoTwoLastChunksCannotBothCompleteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceChunkedEpochTests.cs:AnEpochHoldingMoreBucketsThanOneChunk_IsCertifiedFromItsChunks_AndTheSealPassesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_answer_chunk(
  p_origin UUID, p_answer UUID, p_index INTEGER, p_count INTEGER, p_from BIGINT, p_until BIGINT, p_at TIMESTAMPTZ)
RETURNS TABLE(completed BOOLEAN, earlier_incomplete BOOLEAN)
LANGUAGE plpgsql
VOLATILE
AS $$
DECLARE
  v_forgotten TIMESTAMPTZ := p_at - INTERVAL '1 day';
  v_earlier   BOOLEAN;
  v_row       __SCHEMA__.wh_integrity_answer_chunks%ROWTYPE;
BEGIN
  IF p_count < 2 OR p_index < 0 OR p_index >= p_count OR p_until <= p_from THEN
    RETURN QUERY SELECT FALSE, FALSE;
    RETURN;
  END IF;

  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_answer_chunks c
    WHERE c.origin_service_id = p_origin AND c.answer_id <> p_answer
      AND c.window_from = p_from AND c.window_until = p_until) INTO v_earlier;

  DELETE FROM __SCHEMA__.wh_integrity_answer_chunks c
  WHERE c.origin_service_id = p_origin AND c.answer_id <> p_answer AND c.first_recorded_at < v_forgotten;

  INSERT INTO __SCHEMA__.wh_integrity_answer_chunks
    (origin_service_id, answer_id, window_from, window_until, chunk_count, matched_chunks, first_recorded_at)
  VALUES (p_origin, p_answer, p_from, p_until, p_count, '{}'::INTEGER[], p_at)
  ON CONFLICT (origin_service_id, answer_id) DO NOTHING;

  SELECT * INTO v_row FROM __SCHEMA__.wh_integrity_answer_chunks c
  WHERE c.origin_service_id = p_origin AND c.answer_id = p_answer
  FOR UPDATE;

  IF v_row.first_recorded_at < v_forgotten THEN
    DELETE FROM __SCHEMA__.wh_integrity_answer_chunks c WHERE c.origin_service_id = p_origin AND c.answer_id = p_answer;
    RETURN QUERY SELECT FALSE, v_earlier;
    RETURN;
  END IF;

  IF v_row.chunk_count <> p_count OR v_row.window_from <> p_from OR v_row.window_until <> p_until
     OR p_index = ANY(v_row.matched_chunks) THEN
    RETURN QUERY SELECT FALSE, v_earlier;
    RETURN;
  END IF;

  IF cardinality(v_row.matched_chunks) + 1 >= p_count THEN
    DELETE FROM __SCHEMA__.wh_integrity_answer_chunks c
    WHERE c.origin_service_id = p_origin
      AND (c.answer_id = p_answer OR (c.window_from = p_from AND c.window_until = p_until));
    RETURN QUERY SELECT TRUE, FALSE;
    RETURN;
  END IF;

  UPDATE __SCHEMA__.wh_integrity_answer_chunks c SET matched_chunks = array_append(c.matched_chunks, p_index)
  WHERE c.origin_service_id = p_origin AND c.answer_id = p_answer;
  RETURN QUERY SELECT FALSE, v_earlier;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_answer_chunk(UUID, UUID, INTEGER, INTEGER, BIGINT, BIGINT, TIMESTAMPTZ) IS
'1640 (#3293): records one matched chunk of an origin answer in several chunks; completed is true for exactly one call per answer (its last distinct chunk to match), and earlier_incomplete says another answer for the same window was recorded and never completed. Answers are forgotten a day after their first chunk.';
