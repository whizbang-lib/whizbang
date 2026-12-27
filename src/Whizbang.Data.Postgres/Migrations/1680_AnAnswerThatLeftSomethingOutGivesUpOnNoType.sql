-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1680_AnAnswerThatLeftSomethingOutGivesUpOnNoType.sql
-- Date: 2026-12-25
-- Description: An answer to a whole-type request that left something it was asked for behind never marks a type lane as
--              one repair cannot change (#2977).
--
--              A whole-type answer that brought nothing new marks the type lane that waited for it (530): repair stops
--              asking, and the lane pins the origin's seal until its given-up back-off re-arms it. That reads "everything
--              the origin has for the type was here already". It is not what an answer shows that stopped at the origin's
--              archive read budget or event cap, or skipped an archive object it could not read: the event the consumer
--              lacks may be in the part it left. The origin named partial only the streams the bundle at hand carried
--              events of, so a stream left out whole was named nowhere.
--
--              The answer's last bundle now says it left something behind (RedeliveryAnswerWindow.MoreRemains), and
--              wh_integrity_answer_left_something_out (new) is called for it before the bundle is recorded. It keeps the
--              fact in the answer's progress row (530) as a window that is not known, which 530 already reads as "marks no
--              type lane": the completed answer still settles the lanes it carried (answered, or healed when their fold
--              matches), and the per-stream buckets are judged by the bundle's own window, as before.
--
--              Cost: one primary key upsert of a transient row, only for the last bundle of an answer that says so. The
--              progress row is written by every bundle of a whole-type answer anyway. Nothing on the store, claim or drain
--              paths.
--
--              Rolling deploy: a consumer on an earlier release ignores the wire field and calls nothing new; an origin on
--              an earlier release never sets it.
--
-- Reversal: reversible (the down file drops the function)
-- Dependencies: 530 (wh_integrity_answer_progress), 995 (the last word of wh_integrity_record_bundle_answer_with_heals,
--               which reads it)
-- Objects: wh_integrity_answer_left_something_out
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_answer_left_something_out');
-- <docs>resilience/stream-integrity#an-answer-that-left-something-out</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneAnswerSqlTests.MoreRemains.cs:RecordBundleAnswer_AnAnswerThatLeftSomethingOut_SettlesTheTypeLane_AndNeverMarksItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ThreeServiceArchivedEdgeCaseTests.cs:AnAnswerTheArchiveBudgetCut_NeverGivesUpOnTheType_AndTheSealPassesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_answer_left_something_out(
  p_origin_service_id UUID,
  p_answer_id         UUID,
  p_answer_from       BIGINT,
  p_answer_to         BIGINT,
  p_now               TIMESTAMPTZ
) RETURNS VOID
LANGUAGE sql
AS $$
  -- No bundle of the answer is counted here: the bundle that says so records itself right after.
  INSERT INTO __SCHEMA__.wh_integrity_answer_progress AS p
    (origin_service_id, answer_id, bundle_count, bundles_in, window_known, answer_from, answer_to,
     lane_tenants, lane_types, lane_states, last_touched)
  VALUES (p_origin_service_id, p_answer_id, NULL, ARRAY[]::integer[], false, p_answer_from, p_answer_to,
          ARRAY[]::text[], ARRAY[]::text[], ARRAY[]::text[], p_now)
  ON CONFLICT (origin_service_id, answer_id) DO UPDATE SET window_known = false, last_touched = EXCLUDED.last_touched;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_answer_left_something_out(UUID, UUID, BIGINT, BIGINT, TIMESTAMPTZ) IS
'1680 (#2977): records that a whole-type redelivery answer left something it was asked for behind (it stopped at the origin''s event cap or archive read budget, or an event could not be read or sent), by making the window of its progress row unknown. The answer still settles the type lanes it carried once all of it is in, and marks none of them as one repair cannot change.';
