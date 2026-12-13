-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1316_AnOriginThatAnswersUnknownForNearlyEverythingIsNotCaughtUpWith.sql
-- Date: 2026-12-13
-- Description: The position fill keeps the share of unknown answers each origin gives, so an origin that answers unknown
--              for nearly everything is not caught up with and is named once (#3086, owner's decision).
--
--              The catch-up's only feedback was the rewinds its fills flagged. Unknown answers fill nothing and flag
--              nothing, so against an origin that rewrote its ids in bulk the catch-up asked its whole backlog at full rate,
--              every answer unknown, and two days later the third answer resolved the whole backlog in one wave.
--
--                wh_origin_position_answer_stats   (new) per origin: the recent answered and unknown counts (halved once
--                                 the sample passes four times the minimum, so it stays recent), since when the origin
--                                 is judged to answer unknown for nearly everything, and whether that was reported.
--                wh_origin_position_record_answers   (new) adds one answer's counts and judges the origin: at least
--                                 p_min_answers in the sample and an unknown share at or above p_ratio. Returns the
--                                 judgment; a judgment that clears resets the report, so a later one is reported again.
--                wh_origin_position_unknown_heavy   (new) the origins judged so, each with whether this call is the first
--                                 to read it (reported once, fleet-wide).
--
--              Cost: one primary-key upsert per positions answer, and one read of a small table per fill cycle. Nothing on
--              the emit, claim, inbox or apply path.
--
--              Rolling deploys: an instance of an earlier release neither records nor reads the counts, and catches up as
--              before; the counts start from the first answer this release receives.
--
-- Reversal: reversible (the down file drops the functions and the table)
-- Dependencies: 561 (the position fill)
-- Objects: wh_origin_position_answer_stats, wh_origin_position_record_answers, wh_origin_position_unknown_heavy
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_origin_position_answer_stats (
  origin_service_id UUID        NOT NULL PRIMARY KEY,
  answered          BIGINT      NOT NULL DEFAULT 0,
  unknown           BIGINT      NOT NULL DEFAULT 0,
  heavy_since       TIMESTAMPTZ NULL,               -- NULL = not judged to answer unknown for nearly everything
  reported          BOOLEAN     NOT NULL DEFAULT FALSE,
  updated_at        TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_origin_position_answer_stats IS
  '1316 (#3086): per origin, the recent answered and unknown counts of its positions answers, and since when it is judged to answer unknown for nearly everything (the catch-up keeps to the ordinary budget for it, and it is reported once).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_record_answers');
-- <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownHeavy.cs:UnknownShare_IsJudgedOnlyPastTheMinimum_AndOverARecentSampleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionUnknownSqlTests.cs:Resolution_IsBoundedPerCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_record_answers(
  p_origin      UUID,
  p_answered    INTEGER,
  p_unknown     INTEGER,
  p_min_answers INTEGER,
  p_ratio       DOUBLE PRECISION,
  p_now         TIMESTAMPTZ
) RETURNS BOOLEAN AS $$
DECLARE
  v_answered BIGINT;
  v_unknown  BIGINT;
  v_heavy    BOOLEAN;
BEGIN
  INSERT INTO __SCHEMA__.wh_origin_position_answer_stats AS s (origin_service_id, answered, unknown, updated_at)
  VALUES (p_origin, GREATEST(p_answered, 0), GREATEST(p_unknown, 0), p_now)
  ON CONFLICT (origin_service_id) DO UPDATE
  SET answered = s.answered + EXCLUDED.answered, unknown = s.unknown + EXCLUDED.unknown, updated_at = EXCLUDED.updated_at
  RETURNING s.answered, s.unknown INTO v_answered, v_unknown;

  -- The sample stays recent: past four times the minimum, both counts halve.
  IF v_answered > 4 * GREATEST(p_min_answers, 1)::bigint THEN
    v_answered := v_answered / 2;
    v_unknown := v_unknown / 2;
  END IF;
  v_heavy := v_answered >= GREATEST(p_min_answers, 1) AND v_unknown >= p_ratio * v_answered;

  UPDATE __SCHEMA__.wh_origin_position_answer_stats s
  SET answered = v_answered, unknown = v_unknown,
      heavy_since = CASE WHEN v_heavy THEN COALESCE(s.heavy_since, p_now) END,
      reported = CASE WHEN v_heavy THEN s.reported ELSE FALSE END
  WHERE s.origin_service_id = p_origin;
  RETURN v_heavy;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_record_answers(UUID, INTEGER, INTEGER, INTEGER, DOUBLE PRECISION, TIMESTAMPTZ) IS
  '1316 (#3086): adds one positions answer''s counts to the origin''s recent sample (halved past four times p_min_answers) and returns whether the origin answers unknown for nearly everything: at least p_min_answers answers and an unknown share at or above p_ratio. Keeps since when; a cleared judgment resets the report.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_unknown_heavy');
-- <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownHeavy.cs:CatchUp_AnOriginThatAnswersUnknownForNearlyEverything_DropsToTheOrdinaryRateAndIsReportedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_unknown_heavy()
RETURNS TABLE(origin_service_id UUID, answered BIGINT, unknown BIGINT, heavy_since TIMESTAMPTZ, first_report BOOLEAN) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH reported AS (
    UPDATE __SCHEMA__.wh_origin_position_answer_stats s
    SET reported = TRUE
    WHERE s.heavy_since IS NOT NULL AND NOT s.reported
    RETURNING s.origin_service_id
  )
  SELECT s.origin_service_id, s.answered, s.unknown, s.heavy_since,
         EXISTS (SELECT 1 FROM reported r WHERE r.origin_service_id = s.origin_service_id)
  FROM __SCHEMA__.wh_origin_position_answer_stats s
  WHERE s.heavy_since IS NOT NULL
  ORDER BY s.origin_service_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_unknown_heavy() IS
  '1316 (#3086): the origins judged to answer unknown for nearly everything, each with its recent counts, since when, and whether this call is the first to report it (it is marked reported).';
