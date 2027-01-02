-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1971_TheLegacyChildrenHealthStepReadsOneOriginAtATime.sql
-- Date: 2027-01-01
-- Description: The legacy composite child health step reads and records one origin at a time (#3388).
--
--              The step asked wh_legacy_composite_children (1577) for every origin in one statement. Its rows are bounded per
--              origin, its pages and its time are not, so on a large store whose pages were not cached it timed out and
--              recorded nothing.
--
--                wh_legacy_composite_child_origins   (new) names the origins that statement would read, so the step asks for
--                       each on its own. They follow on from the wh_settings row legacy_child_health_position, the last
--                       origin of a cycle that ran out of its time, so each has its turn however slow another is.
--
--              wh_legacy_composite_children is unchanged.
--
--              Cost: one index probe per origin in each of three sources, as 1577 does. Nothing on the emit, claim, inbox or
--              apply path.
--
--              Rolling deploys: an instance of an earlier release goes on reading every origin at once.
--
-- Reversal: reversible (the down file drops the function and the position)
-- Dependencies: 1577 (wh_legacy_composite_children, whose origins these are), 028 (wh_settings)
-- Objects: wh_legacy_composite_child_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_child_origins');
-- The origins wh_legacy_composite_children reads when none is named, found as it finds them: one probe of each source's origin
-- index per origin (a skip scan). In id order, from the one after the kept position and then around from the first.
-- <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs:HealthStep_AReadThatTimesOutForOneOrigin_StillRecordsTheOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs:Origins_AreTheOnesTheIdentificationReads_InEachSourceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs:HealthStep_OutOfTime_GoesOnWithTheNextOriginInTheNextCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_composite_child_origins()
RETURNS SETOF UUID AS $$
  WITH RECURSIVE
  held_origins(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM held_origins o WHERE o.id IS NOT NULL
  ),
  placed_origins(id) AS (
    (SELECT p.origin_service_id FROM __SCHEMA__.wh_placed_child_origin_ids p ORDER BY p.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT p.origin_service_id FROM __SCHEMA__.wh_placed_child_origin_ids p
            WHERE p.origin_service_id > o.id ORDER BY p.origin_service_id LIMIT 1)
    FROM placed_origins o WHERE o.id IS NOT NULL
  ),
  excluded_origins(id) AS (
    (SELECT x.origin_service_id FROM __SCHEMA__.wh_integrity_exclusions x ORDER BY x.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT x.origin_service_id FROM __SCHEMA__.wh_integrity_exclusions x
            WHERE x.origin_service_id > o.id ORDER BY x.origin_service_id LIMIT 1)
    FROM excluded_origins o WHERE o.id IS NOT NULL
  ),
  origins AS (
    SELECT h.id FROM held_origins h
    UNION SELECT pl.id FROM placed_origins pl
    UNION SELECT ex.id FROM excluded_origins ex
  )
  SELECT o.id
  FROM origins o
  WHERE o.id IS NOT NULL AND o.id <> __EMPTY_UUID__::uuid
    AND o.id IS DISTINCT FROM (SELECT sc.service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1)
  ORDER BY o.id <= COALESCE((SELECT s.setting_value::uuid FROM __SCHEMA__.wh_settings s
                             WHERE s.setting_key = 'legacy_child_health_position'), __EMPTY_UUID__::uuid) ASC, o.id ASC;
$$ LANGUAGE sql STABLE
SET enable_seqscan = off
SET enable_bitmapscan = off;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_composite_child_origins() IS
  '1971 (#3388): the origins wh_legacy_composite_children reads when none is named, for the health step to read one at a time, '
  'starting after the wh_settings row legacy_child_health_position.';
