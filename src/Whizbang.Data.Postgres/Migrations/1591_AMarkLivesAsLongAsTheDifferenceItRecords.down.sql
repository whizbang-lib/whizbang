-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1591_AMarkLivesAsLongAsTheDifferenceItRecords.sql (#3289): drops the retired-type forget and restores
-- 663's _wh_integrity_exclusion_candidates, which marks an ephemeral event.
-- Objects: _wh_integrity_exclusion_candidates, wh_integrity_exclusion_forget_retired
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_forget_retired');

-- ── _wh_integrity_exclusion_candidates: 663's definition, restored whole ──
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_candidates');
-- <docs>resilience/integrity-exclusions#what-can-be-excluded</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Exclude_RefusesOwnEventsEventsWrittenHereMissingAndSupersedingOnes_AndMarksTheRestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_exclusion_candidates(p_event_ids UUID[], p_service_name TEXT)
RETURNS TABLE(event_id UUID, outcome TEXT, origin_service_id UUID, tenant_scope TEXT, event_type TEXT, stream_id UUID,
              origin_commit_sequence BIGINT, was_eligible BOOLEAN, disowned BOOLEAN) AS $$
  WITH asked AS (
    SELECT DISTINCT x.eid FROM unnest(COALESCE(p_event_ids, ARRAY[]::UUID[])) AS x(eid)
  ),
  local_id AS (
    SELECT sc.service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1
  )
  SELECT
    a.eid,
    CASE
      WHEN es.event_id IS NULL THEN 'not_stored'
      WHEN es.origin_service_id IS NULL OR es.origin_service_id = __EMPTY_UUID__::uuid
           OR es.origin_service_id = (SELECT l.service_id FROM local_id l) THEN 'own_event'
      WHEN x.event_id IS NOT NULL THEN 'already_excluded'
      WHEN es.supersede_key IS NOT NULL THEN 'superseding'
      WHEN NULLIF(lower(btrim(COALESCE(p_service_name, ''))), '') IS NOT NULL
           AND __SCHEMA__._wh_first_hop_service(es.event_id, eb.metadata) = lower(btrim(p_service_name)) THEN 'written_here'
      ELSE 'mark'
    END,
    es.origin_service_id,
    COALESCE(es.scope ->> 't', ''),
    es.event_type,
    es.stream_id,
    es.origin_commit_sequence,
    COALESCE(__DIGEST_ELIGIBLE_V2__(es), false),
    EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u WHERE u.event_id = a.eid)
  FROM asked a
  LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = a.eid
  LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = a.eid
  LEFT JOIN __SCHEMA__.wh_integrity_exclusions x ON x.event_id = a.eid
  ORDER BY a.eid;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_exclusion_candidates(UUID[], TEXT) IS
'663 (#2588): per asked event, whether it can be excluded (''mark'') or why not: not_stored (#2616), own_event (decision D1), already_excluded, superseding, or written_here (its first hop names this service: 599 returns it to the local lane). Primary-key probes only.';
