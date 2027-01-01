-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1591_AMarkLivesAsLongAsTheDifferenceItRecords.sql
-- Date: 2026-12-23
-- Description: An integrity exclusion mark lives exactly as long as the difference it records (#3289, part 2).
--
--              A held mark is what keeps the two sides agreeing about an event the origin's sealed count keeps, so an
--              ordinary purge or reap of the event's stream leaves it in place (nothing here changes that: the purge and the
--              reap never touched the marks, and a test now locks it). A mark goes only when the difference ends:
--
--                wh_integrity_exclusion_forget_retired (new): the marks of events of a retired type (by the retired
--                               name, as wh_retired_event_type_names matches it) whose event the retired-type purge has
--                               removed. Neither side counts a retired type any more, so the mark has nothing left to
--                               remove from the origin's answer. A mark whose event is still stored stays. Each removal is
--                               logged per origin (action 'forget') and the per-origin counts are rewritten.
--                an operator's unexclude, as before.
--
--              _wh_integrity_exclusion_candidates: 663's, copied whole, refusing an ephemeral event ('ephemeral'): the
--                               eligibility rule leaves it out of every fold on both sides, so a mark on it would remove
--                               from the origin's answer an event the origin never counted.
--
--              Cost: the forget is one statement per retired-type purge cycle (a maintenance step that runs only while a
--              type is retired), by the marks' type; nothing on the store, receive, claim or comparison paths.
--
--              Number 1591: 1590 to 1594 are #3289's.
--
-- Reversal: reversible (the down file drops the forget function and restores 663's candidates)
-- Dependencies: 663 (wh_integrity_exclusions, wh_integrity_exclusion_log, _wh_integrity_exclusion_recount,
--               _wh_integrity_exclusion_candidates, copied with the delta)
-- Objects: _wh_integrity_exclusion_candidates, wh_integrity_exclusion_forget_retired
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── _wh_integrity_exclusion_candidates: last word 663, copied whole; 1591 refuses an ephemeral event ──
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_candidates');
-- <docs>resilience/integrity-exclusions#what-can-be-excluded</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionsApiTests.cs:Exclude_RefusesAnEphemeralEvent_WhichNeitherSideCountsAsync</tests>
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
      -- 1591 (#3289): neither side counts an ephemeral event (EventFlags.Ephemeral, 8), so a mark on it would remove from
      -- the origin's answer an event the origin never counted.
      WHEN COALESCE(es.flags, 0) & 8 <> 0 THEN 'ephemeral'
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
'663 (#2588): per asked event, whether it can be excluded (''mark'') or why not: not_stored (#2616), own_event (decision D1), already_excluded, superseding, ephemeral (1591, #3289: neither side counts it), or written_here (its first hop names this service: 599 returns it to the local lane). Primary-key probes only.';

-- ── wh_integrity_exclusion_forget_retired ─────────────────────────────────────────────────────────────────────
-- Removes the marks of events of the retired types (names without their assembly) whose event is no longer stored: the
-- retired-type purge removed it, and neither side counts the type any more. Logs each origin's removals and rewrites its
-- counts. Returns how many marks it removed.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_forget_retired');
-- <docs>resilience/integrity-exclusions#how-long-a-mark-lives</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionsApiTests.cs:AMarkOfARetiredType_GoesOnceThePurgeRemovedItsEvent_AndEveryOtherMarkStaysAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_forget_retired(p_names TEXT[], p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_origins UUID[];
  v_removed INTEGER := 0;
BEGIN
  WITH retired AS (
    SELECT DISTINCT btrim(u.name) AS name FROM unnest(COALESCE(p_names, ARRAY[]::TEXT[])) AS u(name) WHERE btrim(u.name) <> ''
  ), gone AS (
    DELETE FROM __SCHEMA__.wh_integrity_exclusions x
    USING retired r
    WHERE btrim(split_part(x.event_type, ',', 1)) = r.name
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = x.event_id)
    RETURNING x.origin_service_id
  ), logged AS (
    INSERT INTO __SCHEMA__.wh_integrity_exclusion_log
      (logged_at, action, origin_service_id, selection_id, event_count, reason, requested_by)
    SELECT p_now, 'forget', g.origin_service_id, NULL, count(*)::int, 'the event''s type is retired and its event purged',
           'retired-event-type-purge'
    FROM gone g
    GROUP BY g.origin_service_id
    RETURNING origin_service_id, event_count
  )
  SELECT array_agg(l.origin_service_id), COALESCE(sum(l.event_count), 0)::int INTO v_origins, v_removed FROM logged l;

  IF v_origins IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_integrity_exclusion_recount(v_origins, p_now);
  END IF;
  RETURN v_removed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_forget_retired(TEXT[], TIMESTAMPTZ) IS
'1591 (#3289): removes the integrity exclusion marks of events of the retired types whose event the retired-type purge removed (neither side counts the type any more), logs them per origin as ''forget'' and rewrites the per-origin counts. A mark whose event is still stored stays.';
