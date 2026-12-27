-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1721_ASurplusTheOriginPurgedIsExcludedByRule.sql
-- Date: 2026-12-27
-- Description: The events of a sealed epoch's surplus that their origin proves it purged with their whole stream are excluded
--              from integrity by rule, so the epoch matches and the seal passes it with no operator step (#3345).
--
--              1578 asks the origin about a sealed epoch's surplus and leaves every event it does not hold to an operator,
--              because an event that vanished can be a real loss. One the origin removed on purpose is not: the origin says so
--              from its own records (1720), and the owner's decision is to exclude exactly those.
--
--                wh_origin_surplus_exclude_purged (new): excludes the named events that this origin answered it does not hold
--                  (a surplus check answered 2), through wh_integrity_exclude (the flag, the folds, the mark and the log), marked
--                  by 'integrity (by rule)'. Nothing is deleted.
--                origin_state 4    (new) the origin purged the event and does not count it. Like state 2 nothing is removed from
--                                  the origin's answer for it, since the origin's fold has no such event, so both folds agree;
--                                  unlike state 2 the held-subset search (1671) never reads it as an event a short epoch may
--                                  still count: the origin has said that it does not.
--                wh_origin_purge_exclusions (new): the events the rule has excluded, one row each, kept when an operator
--                                  unexcludes the event. The rule decides an event once: a repeated or late answer changes
--                                  nothing, and an unexcluded event stays counted and is reported for the operator again
--                                  (origin_lost_positioned_events).
--                _wh_integrity_exclusion_recount   1670's, copied whole: a state 4 mark is counted with those the origin does
--                                  not hold (unknown_count), not with those held there.
--
--              The bound: no more of a bucket is excluded than it holds over the origin's count. If the origin names more than
--              that, it still counts some of them and nothing says which, so none of the bucket is excluded. An exclusion
--              lowers the bucket's recorded count, so the bound holds across answers, and an audit that finds the lowered
--              count reads nothing again. The health fact is restated in the same call.
--
--              Cost: nothing on the emit, claim, inbox, drain or apply path. It runs once per answer that names a purged event,
--              reads the named checks by primary key and their buckets, and then costs what an exclusion costs.
--
--              Rolling deploys: an earlier release on this database never calls the rule and reads a state 4 mark as neither held
--              nor pending; its exclude and unexclude are the same functions.
--
--              Number 1721: 1720 to 1729 are #3345's.
--
-- Reversal: reversible (the down file restores 1670's _wh_integrity_exclusion_recount, turns the state 4 marks into state 2,
--           which compares the same, and drops the function and the table; the events stay excluded, and which ones an operator
--           put back is forgotten)
-- Dependencies: 1578 (the surplus checks and buckets, _wh_origin_lost_state), 1670 (wh_integrity_exclude,
--               _wh_integrity_exclusion_recount, copied with the delta)
-- Objects: wh_origin_purge_exclusions, wh_integrity_exclusions, _wh_integrity_exclusion_recount, wh_origin_surplus_exclude_purged
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_origin_purge_exclusions (
  event_id          UUID        PRIMARY KEY,
  origin_service_id UUID        NOT NULL,
  excluded_at       TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_origin_purge_exclusions IS
'1721 (#3345): the received events the rule excluded because their origin purged their whole stream, one row each. Kept when an operator unexcludes the event, so the rule never excludes it a second time.';

COMMENT ON TABLE __SCHEMA__.wh_integrity_exclusions IS
'663 (#2588), 1670 (#3321), 1721 (#3345): received events excluded from integrity checks, one row per event, with where the origin holds it: 0 pending its answer, 1 held at origin_commit_sequence, 2 unknown to the origin and nothing shows it counts the event, 3 unknown to the origin by id but proven, by digest, counted in its epoch [counted_from, counted_until), 4 purged by the origin with its whole stream and not counted there. The comparison removes state 1 and 3 marks from the origin''s answer and treats a bucket with a state 0 mark as undecided.';

-- ── _wh_integrity_exclusion_recount: last word 1670, copied whole; 1721 counts the state 4 marks as not held at the origin ──
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_recount');
-- <docs>resilience/integrity-exclusions#metrics</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Summary_CountsEachOriginsMarksByState_AndAnOriginWithNoneHasNoRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:ExcludePurged_ExcludesTheNamedLostOnes_ByRule_OnceAndNeverAgainAfterAnUnexcludeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_exclusion_recount(p_origins UUID[], p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_exclusion_origins AS o
    (origin_service_id, excluded_count, pending_count, unknown_count, counted_count, updated_at)
  SELECT x.origin_service_id, count(*), count(*) FILTER (WHERE x.origin_state = 0),
         count(*) FILTER (WHERE x.origin_state IN (2, 4)), count(*) FILTER (WHERE x.origin_state = 3), p_now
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Excludes by rule the events of p_purged that this service asked p_origin about as a sealed epoch's surplus and that it
-- answered it does not hold: each once ever, and none of a bucket of which p_purged names more than the bucket holds over the
-- origin's count. Returns the events it excluded.
SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_exclude_purged');
-- <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
-- <docs>resilience/integrity-exclusions#excluded-by-rule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:ExcludePurged_ExcludesTheNamedLostOnes_ByRule_OnceAndNeverAgainAfterAnUnexcludeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:ExcludePurged_MoreThanTheBucketsSurplus_ExcludesNoneOfThatBucketAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedSurplusTests.cs:AStreamTheOriginPurged_WhoseEventsItNoLongerCounts_IsExcludedByRule_AndTheSealReachesTheHeadAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_surplus_exclude_purged(
  p_origin       UUID,
  p_purged       UUID[],
  p_service_name TEXT,
  p_now          TIMESTAMPTZ
) RETURNS UUID[] AS $$
DECLARE
  v_ids    UUID[];
  v_marked UUID[];
BEGIN
  -- The buckets first, in key order: two answers of one origin never exclude from the same surplus at once.
  PERFORM 1
  FROM __SCHEMA__.wh_origin_surplus_buckets b
  WHERE b.origin_service_id = p_origin
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_surplus_checks c
                WHERE c.event_id = ANY(p_purged) AND c.origin_service_id = p_origin AND c.scope_tenant = b.scope_tenant
                  AND c.event_type = b.event_type AND c.epoch_id = b.epoch_id)
  ORDER BY b.scope_tenant, b.event_type, b.epoch_id
  FOR UPDATE;

  SELECT array_agg(n.event_id ORDER BY n.event_id) INTO v_ids
  FROM (
    SELECT c.event_id, b.held_count - b.origin_count AS surplus,
           count(*) OVER (PARTITION BY c.scope_tenant, c.event_type, c.epoch_id) AS named
    FROM __SCHEMA__.wh_origin_surplus_checks c
    JOIN __SCHEMA__.wh_origin_surplus_buckets b
      ON b.origin_service_id = c.origin_service_id AND b.scope_tenant = c.scope_tenant AND b.event_type = c.event_type
     AND b.epoch_id = c.epoch_id
    WHERE c.event_id = ANY(p_purged) AND c.origin_service_id = p_origin AND c.answer = 2
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_purge_exclusions x WHERE x.event_id = c.event_id)
  ) n
  WHERE n.named <= n.surplus;
  IF v_ids IS NULL THEN
    RETURN ARRAY[]::UUID[];
  END IF;

  SELECT COALESCE(array_agg(e.event_id ORDER BY e.event_id), ARRAY[]::UUID[]) INTO v_marked
  FROM __SCHEMA__.wh_integrity_exclude(
    v_ids, 'The origin purged this event''s whole stream and no longer counts the event (#3345)',
    'integrity (by rule)', NULL, p_service_name, p_now) e
  WHERE e.outcome = 'marked';

  UPDATE __SCHEMA__.wh_integrity_exclusions x SET origin_state = 4 WHERE x.event_id = ANY(v_marked);
  PERFORM __SCHEMA__._wh_integrity_exclusion_recount(ARRAY[p_origin], p_now);
  INSERT INTO __SCHEMA__.wh_origin_purge_exclusions (event_id, origin_service_id, excluded_at)
  SELECT m.id, p_origin, p_now FROM unnest(v_marked) AS m(id)
  ON CONFLICT (event_id) DO NOTHING;
  UPDATE __SCHEMA__.wh_origin_surplus_buckets b
  SET held_count = b.held_count - g.n
  FROM (
    SELECT c.scope_tenant, c.event_type, c.epoch_id, count(*)::int AS n
    FROM __SCHEMA__.wh_origin_surplus_checks c
    WHERE c.event_id = ANY(v_marked)
    GROUP BY c.scope_tenant, c.event_type, c.epoch_id
  ) g
  WHERE b.origin_service_id = p_origin AND b.scope_tenant = g.scope_tenant AND b.event_type = g.event_type AND b.epoch_id = g.epoch_id;
  PERFORM __SCHEMA__._wh_origin_lost_state(p_origin, p_now);
  RETURN v_marked;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_surplus_exclude_purged(UUID, UUID[], TEXT, TIMESTAMPTZ) IS
'1721 (#3345): excludes from integrity, by rule and through the reversible exclusion, the events of a sealed epoch''s surplus that the origin answered it does not hold and proved it purged with their whole stream: each once ever, and none of a bucket of which more are named than it holds over the origin''s count. Marks them state 4 and restates origin_lost_positioned_events; returns the events excluded.';
