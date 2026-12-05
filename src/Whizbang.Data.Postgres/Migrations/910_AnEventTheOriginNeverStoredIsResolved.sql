-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 910_AnEventTheOriginNeverStoredIsResolved.sql
-- Date: 2026-12-04
-- Description: An event its origin answers unknown, again and again, is resolved instead of keeping its window
--              undecided for good (#2818).
--
--              A received event held without its origin's position is asked of the origin; an origin that holds no event
--              with that id answers unknown, and the answer was asked again once per UnknownRecheckAfter forever. An
--              event the origin never stored (one stored here under another id than the origin's, whose real copy later
--              arrived through repair) therefore kept its window undecided and held the seal below it.
--
--                wh_origin_position_unknown  answers (new): how many times the origin answered the event unknown. A row
--                                 recorded before this migration starts at 1.
--                wh_origin_position_resolve_unknown (new): counts one more unknown answer for each named event already
--                                 recorded, and resolves each answered at least p_bound times: when its stream holds the
--                                 origin's copy of it (a positioned event of the same origin and type, other than it, with
--                                 the same body), it is excluded from integrity through wh_integrity_exclude (663), as an
--                                 operator would; otherwise it is left for an operator, and reported.
--
--              The eligibility rule is unchanged (version 2 already leaves an excluded event out); only which events are
--              marked changes, through the existing mark.
--
--              Number 910: 904 is the highest on develop; 905 to 909 are taken by changes in flight, and 907 by #2815.
--
-- Reversal: reversible (the function and the column go; marks it made stay, and are reversed like any other mark)
-- Dependencies: 561 (wh_origin_position_unknown), 663 (wh_integrity_exclude, wh_integrity_exclusions),
--               078 (wh_event_body holds the bodies)
-- Objects: wh_origin_position_unknown, wh_origin_position_resolve_unknown

ALTER TABLE __SCHEMA__.wh_origin_position_unknown ADD COLUMN IF NOT EXISTS answers INTEGER NOT NULL DEFAULT 1;

COMMENT ON COLUMN __SCHEMA__.wh_origin_position_unknown.answers IS
'910 (#2818): how many times the origin answered the event unknown; at the resolution bound the event is excluded by rule or reported for an operator.';

SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_resolve_unknown');

-- Counts a repeated unknown answer for each named event this service already recorded as unknown to p_origin, and
-- resolves each answered unknown at least p_bound times. Answers one row per resolved event: excluded true when it was
-- excluded by rule (its stream holds the origin's copy), false when it is left for an operator. Primary-key probes of the
-- named events, and one probe of each one's stream.
-- <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:OnlyTheEventsThisAnswerNamed_AreCountedAndResolvedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(
  p_origin       UUID,
  p_unknown_ids  UUID[],
  p_bound        INTEGER,
  p_service_name TEXT,
  p_now          TIMESTAMPTZ
) RETURNS TABLE (event_id UUID, excluded BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_resolved UUID[];
  v_has_copy BOOLEAN[];
  v_copies   UUID[];
BEGIN
  -- Arrays, not a temporary table: a pooled connection is reset before each use, so a temporary table would be created
  -- again on almost every call (PerCallFunctionsCreateNoTemporaryTableTests).
  WITH counted AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET answers = u.answers + 1
    WHERE u.event_id = ANY(COALESCE(p_unknown_ids, ARRAY[]::UUID[])) AND u.origin_service_id = p_origin
    RETURNING u.event_id, u.answers
  ),
  judged AS (
    SELECT c.event_id,
           EXISTS (
             SELECT 1
             FROM __SCHEMA__.wh_event_store es
             JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
             JOIN __SCHEMA__.wh_event_store cp ON cp.stream_id = es.stream_id
             JOIN __SCHEMA__.wh_event_body cb ON cb.event_id = cp.event_id
             WHERE es.event_id = c.event_id
               AND cp.event_id <> es.event_id
               AND cp.origin_service_id = p_origin
               AND cp.origin_commit_sequence IS NOT NULL
               AND cp.event_type = es.event_type
               AND cb.event_data = eb.event_data) AS has_copy
    FROM counted c
    WHERE c.answers >= GREATEST(p_bound, 1)
  )
  SELECT array_agg(j.event_id ORDER BY j.event_id), array_agg(j.has_copy ORDER BY j.event_id)
    INTO v_resolved, v_has_copy
  FROM judged j;

  SELECT array_agg(t.event_id ORDER BY t.event_id) INTO v_copies
  FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
  WHERE t.has_copy;
  IF v_copies IS NOT NULL THEN
    PERFORM __SCHEMA__.wh_integrity_exclude(
      v_copies,
      'The origin answered this event unknown ' || GREATEST(p_bound, 1) || ' times, and its stream holds the origin''s copy of it (#2818)',
      'integrity (by rule)', NULL, p_service_name, p_now);
  END IF;

  RETURN QUERY
  SELECT t.event_id, t.has_copy AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.event_id = t.event_id)
  FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
  ORDER BY t.event_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(UUID, UUID[], INTEGER, TEXT, TIMESTAMPTZ) IS
'910 (#2818): counts one more unknown answer for each named event already recorded as unknown to the origin, and resolves each answered at least p_bound times: excluded through wh_integrity_exclude when its stream holds the origin''s positioned copy (same type, same body), otherwise left for an operator. Returns each resolved event and whether it was excluded.';
