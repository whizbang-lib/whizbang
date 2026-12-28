-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1721_ASurplusTheOriginPurgedIsExcludedByRule.sql (#3345): the marks of purged events become marks of
-- events unknown to the origin (state 2), which compare the same; the rule, its record and its count go. The events stay
-- excluded, reversible through the exclusion path.
-- Objects: wh_origin_surplus_exclude_purged, wh_origin_purge_exclusions, wh_integrity_exclusions, _wh_integrity_exclusion_recount

SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_exclude_purged');
DROP TABLE IF EXISTS __SCHEMA__.wh_origin_purge_exclusions;
UPDATE __SCHEMA__.wh_integrity_exclusions SET origin_state = 2 WHERE origin_state = 4;
COMMENT ON TABLE __SCHEMA__.wh_integrity_exclusions IS
'663 (#2588), 1670 (#3321): received events an operator excluded from integrity checks, one row per event, with where the origin holds it: 0 pending its answer, 1 held at origin_commit_sequence, 2 unknown to the origin and nothing shows it counts the event, 3 unknown to the origin by id but proven, by digest, counted in its epoch [counted_from, counted_until). The comparison removes state 1 and 3 marks from the origin''s answer and treats a bucket with a state 0 mark as undecided.';

-- ── _wh_integrity_exclusion_recount: back to 1670 ──
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_recount');
-- <docs>resilience/integrity-exclusions#metrics</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Summary_CountsEachOriginsMarksByState_AndAnOriginWithNoneHasNoRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_exclusion_recount(p_origins UUID[], p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_exclusion_origins AS o
    (origin_service_id, excluded_count, pending_count, unknown_count, counted_count, updated_at)
  SELECT x.origin_service_id, count(*), count(*) FILTER (WHERE x.origin_state = 0),
         count(*) FILTER (WHERE x.origin_state = 2), count(*) FILTER (WHERE x.origin_state = 3), p_now
  FROM __SCHEMA__.wh_integrity_exclusions x
  WHERE x.origin_service_id = ANY(p_origins)
  GROUP BY x.origin_service_id
  ON CONFLICT (origin_service_id) DO UPDATE
    SET excluded_count = EXCLUDED.excluded_count, pending_count = EXCLUDED.pending_count,
        unknown_count = EXCLUDED.unknown_count, counted_count = EXCLUDED.counted_count, updated_at = EXCLUDED.updated_at;

  DELETE FROM __SCHEMA__.wh_integrity_exclusion_origins o
  WHERE o.origin_service_id = ANY(p_origins)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.origin_service_id = o.origin_service_id);
END;
$$ LANGUAGE plpgsql;
