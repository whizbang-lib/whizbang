-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1338_EachLiveInstanceIsCountedByTheIntegrityLevelItAnnounces.sql
-- Date: 2026-12-14
-- Description: Each instance's heartbeat says its integrity capability level, and the live instances of a service are
--              counted by it (#3087).
--
--              The integrity answers a service gives, and the asks a consumer sends it, depend on the level each
--              instance announces (IntegrityCapability): the addressed-delivery hello carries it, but nothing showed an
--              operator which instances of a fleet run which level during a rolling deploy.
--
--                the marker     each heartbeat writes integrity_level in the instance's registry metadata
--                               (HeartbeatRequest.INTEGRITY_LEVEL_KEY): the level its driver registered, as
--                               IntegrityCapability.LevelOf reads it. record_heartbeat stores the metadata as given, so it
--                               is unchanged. A release before it writes none. Reported, never gated on.
--                the count      wh_integrity_instances_by_level: the live instances (wh_live_instance_ids) by the level
--                               each announces, one row per level held; none announced, or a value that is not a whole
--                               number from 0, counts as level 0 (IntegrityCapability.NONE). The integrity-level-report
--                               maintenance step reads it each cycle for whizbang.stream_integrity.instances_by_level.
--
--              Cost: one read of the registry, bounded by the fleet, per maintenance cycle. Nothing on a write path.
--
--              Rolling deploys: an instance of an earlier release counts as level 0 until it is replaced.
--
-- Reversal: reversible (the down file drops the function)
-- Dependencies: 316 (wh_live_instance_ids)
-- Objects: wh_integrity_instances_by_level
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_instances_by_level');

-- The live instances of this service by the integrity capability level each one's heartbeat announces, one row per level
-- at least one live instance holds, lowest first. The level is read once per instance: a JSON number written as a whole
-- number from 0 is the level; anything else, or no marker (an earlier release), is level 0.
-- <docs>resilience/stream-integrity#integrity-instruments</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:InstancesByLevel_CountsLiveInstancesByTheLevelEachAnnounces_AnUnreadableOneAsNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:InstancesByLevel_NoLiveInstance_IsNoRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLevelHeartbeatSqlTests.cs:Step_PublishesTheCountsToTheGauge_EachCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_instances_by_level()
RETURNS TABLE(integrity_level INTEGER, instances BIGINT)
LANGUAGE sql
STABLE
AS $$
  WITH announced(is_number, level_text) AS (
    SELECT jsonb_typeof(si.metadata -> 'integrity_level') = 'number',
           si.metadata ->> 'integrity_level'
    FROM __SCHEMA__.wh_service_instances si
    WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
  )
  SELECT CASE WHEN a.is_number AND a.level_text ~ '^[0-9]{1,9}$' THEN a.level_text::INTEGER ELSE 0 END,
         count(*)
  FROM announced a
  GROUP BY 1
  ORDER BY 1
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_instances_by_level() IS
  'Issue #3087: the live instances by the integrity capability level each heartbeat announces (metadata integrity_level), '
  'one row per level held; none announced or unreadable counts as 0. Read by the integrity-level-report maintenance step.';
