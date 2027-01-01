-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1460_LegacyCompositeChildrenAreStatedInTheHealthReport.sql
-- Date: 2026-12-17
-- Description: The integrity health report states the legacy composite children an operator can clear (#3184, #3164).
--
--              The identification of a store's legacy composite children (wh_legacy_composite_children, 1400) said which
--              of them are duplicates an operator can clear now, but only to an operator who asked; the integrity health
--              report (1420), the gauge and the log did not mention them. Each maintenance cycle now records the
--              identification's own count of eligible duplicates per origin as a health fact, through the report's
--              extension point (wh_integrity_health_facts): legacy_child_eligible_duplicates. The report, the
--              health_facts gauge and the log pick it up with no change of their own. The waiting children are no fact:
--              waiting is their normal state between the origin's daily re-asks, with nothing for an operator to do; their
--              count stays available through wh_legacy_composite_children.
--
--              A per-origin count needs one thing the extension point's single upsert does not give: an origin the
--              finder no longer names has nothing to count, and its earlier count must not stand. So:
--
--                wh_integrity_replace_health_fact (new): records one fact for every origin a finder counted and, when
--                                   the finder's read was complete, records zero for every other origin still holding a
--                                   count of that fact above zero. A read that stopped at its bound leaves the other
--                                   origins' counts as they were: a stale count is safer than a false zero.
--
--              Cost: nothing on the emit, claim, inbox, outbox or apply paths. One call per maintenance cycle, by
--              the instance holding the maintainer duty: an upsert per counted origin, and an update over the fact's rows
--              of wh_integrity_health_facts, a table of one row per origin and fact. The count is the identification's,
--              read once per cycle under its bound (LegacyCompositeChildOptions.MaxRowsRead), through its own indexes.
--
--              Rolling deploys: an earlier release never calls the new function and never reads the fact name
--              differently from any other fact; a report it builds states it as the extension point always did.
--
--              Number 1460: reserved for this change (1460 to 1469).
--
-- Reversal: reversible (1460_LegacyCompositeChildrenAreStatedInTheHealthReport.down.sql drops the function; the facts it
--           recorded stay, and the next replacement or the operator's own upsert keeps them current)
-- Dependencies: 1400 (wh_legacy_composite_children), 1420 (wh_integrity_health_facts)
-- Objects: wh_integrity_replace_health_fact
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_replace_health_fact');

-- Records p_fact for each origin of p_origins (distinct) at the value of the same index in p_values, the later replacing
-- the earlier; when p_complete, records zero for every other origin whose count of p_fact is above zero (or below it), so
-- an origin the finder no longer counts is not left stating an earlier count. Each row recorded is stamped p_at.
-- <docs>resilience/stream-integrity#health-facts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs:HealthStep_RecordsEachOriginsEligibleDuplicates_AndTheHealthReportStatesThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs:HealthStep_OnceTheDuplicatesAreCleared_RecordsZero_AndAnOriginNoLongerCounted_IsRecordedZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildrenApiTests.HealthFacts.cs:HealthStep_AfterAReadThatStoppedAtItsBound_LeavesTheOriginsItDidNotReachAsTheyWereAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_replace_health_fact(
  p_fact     TEXT,
  p_origins  UUID[],
  p_values   BIGINT[],
  p_complete BOOLEAN,
  p_at       TIMESTAMPTZ
) RETURNS VOID AS $$
  WITH given AS (
    SELECT g.origin, g.value
    FROM unnest(COALESCE(p_origins, ARRAY[]::UUID[]), COALESCE(p_values, ARRAY[]::BIGINT[])) AS g(origin, value)
    WHERE g.origin IS NOT NULL
  ),
  recorded AS (
    INSERT INTO __SCHEMA__.wh_integrity_health_facts AS f (origin_service_id, fact, value, recorded_at)
    SELECT g.origin, p_fact, COALESCE(g.value, 0), p_at FROM given g
    ON CONFLICT (origin_service_id, fact) DO UPDATE SET value = EXCLUDED.value, recorded_at = EXCLUDED.recorded_at
    RETURNING f.origin_service_id
  )
  UPDATE __SCHEMA__.wh_integrity_health_facts f
  SET value = 0, recorded_at = p_at
  WHERE p_complete
    AND f.fact = p_fact
    AND f.value <> 0
    AND NOT EXISTS (SELECT 1 FROM given g WHERE g.origin = f.origin_service_id);
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_replace_health_fact(TEXT, UUID[], BIGINT[], BOOLEAN, TIMESTAMPTZ) IS
  '1460 (#3184, #3164): records a per-origin health fact for every origin a finder counted and, when its read was complete, zero for every other origin still stating a count of it; the legacy composite children''s eligible duplicates are recorded so each maintenance cycle.';
