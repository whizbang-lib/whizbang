-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1400_LegacyCompositeChildrenAreIdentifiedAndTheirDuplicatesClearedNow.sql (#3184): the
-- identification, the legacy-child test and the shared predicate go, and the #2818 rule (1210) and the exclusion selection
-- (663) are restored, copied whole, with the predicate written inline again. Exclusions the cleanup made stay: each is an
-- ordinary integrity exclusion, reversed through its request id by an operator who wants it gone.
-- Objects: _wh_origin_copy_held, _wh_legacy_child_id, wh_origin_position_resolve_unknown, wh_integrity_exclusion_select,
--          wh_legacy_composite_children
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_children');

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_origin_position_resolve_unknown: last word 910, copied whole; 1210 escalates an event once ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_resolve_unknown');

-- Counts a repeated unknown answer for each named event this service already recorded as unknown to p_origin, and
-- resolves each answered unknown at least p_bound times. Answers one row per resolved event: excluded true when it was
-- excluded by rule (its stream holds the origin's copy), false when it is left for an operator; escalated true when this
-- answer is the one that leaves it for an operator first (1210), never again for the same row. Primary-key probes of the
-- named events, and one probe of each one's stream.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:OnlyTheEventsThisAnswerNamed_AreCountedAndResolvedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Resolve_EscalatesAnEventLeftForAnOperatorOnce_AndAgainOnlyOnceItsRowIsGoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(
  p_origin       UUID,
  p_unknown_ids  UUID[],
  p_bound        INTEGER,
  p_service_name TEXT,
  p_now          TIMESTAMPTZ
) RETURNS TABLE (event_id UUID, excluded BOOLEAN, escalated BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_resolved  UUID[];
  v_has_copy  BOOLEAN[];
  v_copies    UUID[];
  v_escalated UUID[];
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

  -- 1210 (#3015): an event left for an operator is escalated once, by the first answer that leaves it there.
  WITH escalated AS (
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET escalated_at = p_now
    FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
    WHERE u.event_id = t.event_id AND NOT t.has_copy AND u.escalated_at IS NULL
    RETURNING u.event_id
  )
  SELECT array_agg(e.event_id) INTO v_escalated FROM escalated e;

  RETURN QUERY
  SELECT t.event_id,
         t.has_copy AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.event_id = t.event_id),
         t.event_id = ANY(COALESCE(v_escalated, ARRAY[]::UUID[]))
  FROM unnest(COALESCE(v_resolved, ARRAY[]::UUID[]), COALESCE(v_has_copy, ARRAY[]::BOOLEAN[])) AS t(event_id, has_copy)
  ORDER BY t.event_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_resolve_unknown(UUID, UUID[], INTEGER, TEXT, TIMESTAMPTZ) IS
'910 (#2818): counts one more unknown answer for each named event already recorded as unknown to the origin, and resolves each answered at least p_bound times: excluded through wh_integrity_exclude when its stream holds the origin''s positioned copy (same type, same body), otherwise left for an operator. Returns each resolved event and whether it was excluded. 1210 (#3015): and whether this answer escalated it to an operator, which happens once per row (escalated_at).';


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The next batch of a selection's events, walked by event id after p_after. A selection names an origin, event types, a
-- created_at range (from inclusive, until exclusive) and, as a bit set, what is currently unresolved: 1 events the
-- origin answered unknown (wh_origin_position_unknown, recorded before until), 2 events held without a position, 4 the
-- stored events of repair-ledger stream buckets marked unhealable or exhausted (first seen before until). Without the
-- unresolved bits it reads at most p_scan rows of the store's primary key per call, so a sparse selection advances
-- without reading the whole store in one statement; with them it reads those sources' own indexes. Received history
-- only, never a row already excluded.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_select');
-- <docs>resilience/integrity-exclusions#selections</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Select_ByOriginTypeAndTime_WalksInBoundedBatches_AndNeverPicksOwnEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Select_Unresolved_PicksUnknownAnswersHeldRowsAndUnhealedBuckets_BeforeTheCutoffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_select(
  p_selection JSONB,
  p_after UUID,
  p_limit INTEGER,
  p_scan INTEGER
) RETURNS TABLE(event_ids UUID[], next_after UUID, done BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  c_unknown_answers CONSTANT INTEGER := 1;  -- IntegrityUnresolvedKinds.UnknownAnswers
  c_undecided CONSTANT INTEGER := 2;        -- IntegrityUnresolvedKinds.Undecided
  c_unhealed CONSTANT INTEGER := 4;         -- IntegrityUnresolvedKinds.Unhealed
  v_origin UUID := (p_selection ->> 'originServiceId')::uuid;
  v_types TEXT[] := CASE WHEN jsonb_typeof(p_selection -> 'eventTypes') = 'array'
                         THEN ARRAY(SELECT jsonb_array_elements_text(p_selection -> 'eventTypes')) END;
  v_from TIMESTAMPTZ := (p_selection ->> 'from')::timestamptz;
  v_until TIMESTAMPTZ := (p_selection ->> 'until')::timestamptz;
  v_unresolved INTEGER := COALESCE((p_selection ->> 'unresolved')::integer, 0);
  v_local UUID := (SELECT sc.service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1);
  v_after UUID := COALESCE(p_after, __EMPTY_UUID__::uuid);
  v_ids UUID[];
  v_last UUID;
  v_read INTEGER;
BEGIN
  IF v_unresolved = 0 THEN
    SELECT array_agg(w.event_id ORDER BY w.event_id) FILTER (WHERE w.picked),
           (array_agg(w.event_id ORDER BY w.event_id DESC))[1], count(*)::int
      INTO v_ids, v_last, v_read
    FROM (
      SELECT es.event_id,
             (es.origin_service_id IS NOT NULL AND es.origin_service_id <> __EMPTY_UUID__::uuid
              AND es.origin_service_id IS DISTINCT FROM v_local
              AND (v_origin IS NULL OR es.origin_service_id = v_origin)
              AND (v_types IS NULL OR es.event_type = ANY(v_types))
              AND (v_from IS NULL OR es.created_at >= v_from)
              AND (v_until IS NULL OR es.created_at < v_until)
              -- not the digest rule: a row already excluded is not picked again
              AND COALESCE(es.flags, 0) & 256 = 0) AS picked
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id > v_after
      ORDER BY es.event_id
      LIMIT GREATEST(p_scan, 1)
    ) w;
    RETURN QUERY SELECT COALESCE(v_ids, ARRAY[]::UUID[]), COALESCE(v_last, v_after), COALESCE(v_read, 0) < GREATEST(p_scan, 1);
    RETURN;
  END IF;

  SELECT array_agg(c.event_id ORDER BY c.event_id), (array_agg(c.event_id ORDER BY c.event_id DESC))[1], count(*)::int
    INTO v_ids, v_last, v_read
  FROM (
    SELECT DISTINCT s.event_id
    FROM (
      SELECT u.event_id FROM __SCHEMA__.wh_origin_position_unknown u
      WHERE v_unresolved & c_unknown_answers <> 0 AND u.event_id > v_after
        AND (v_origin IS NULL OR u.origin_service_id = v_origin) AND (v_until IS NULL OR u.recorded_at < v_until)
      UNION ALL
      SELECT es.event_id FROM __SCHEMA__.wh_event_store es
      WHERE v_unresolved & c_undecided <> 0 AND es.event_id > v_after
        AND es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
        AND (v_origin IS NULL OR es.origin_service_id = v_origin) AND (v_until IS NULL OR es.created_at < v_until)
      UNION ALL
      SELECT es.event_id
      FROM __SCHEMA__.wh_integrity_ledger l
      JOIN __SCHEMA__.wh_event_store es
        ON es.stream_id = l.stream_id AND es.origin_service_id = l.origin_service_id AND es.event_type = l.event_type
       AND COALESCE(es.scope ->> 't', '') = l.tenant_scope
      WHERE v_unresolved & c_unhealed <> 0 AND es.event_id > v_after
        AND l.stream_id <> __EMPTY_UUID__::uuid
        AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
        AND (v_origin IS NULL OR l.origin_service_id = v_origin) AND (v_until IS NULL OR l.first_seen_at < v_until)
    ) s
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = s.event_id
    WHERE es.origin_service_id IS NOT NULL AND es.origin_service_id <> __EMPTY_UUID__::uuid
      AND es.origin_service_id IS DISTINCT FROM v_local
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND (v_from IS NULL OR es.created_at >= v_from)
      -- not the digest rule: a row already excluded is not picked again
      AND COALESCE(es.flags, 0) & 256 = 0
    ORDER BY s.event_id
    LIMIT GREATEST(p_limit, 1)
  ) c;
  RETURN QUERY SELECT COALESCE(v_ids, ARRAY[]::UUID[]), COALESCE(v_last, v_after), COALESCE(v_read, 0) < GREATEST(p_limit, 1);
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_select(JSONB, UUID, INTEGER, INTEGER) IS
'663 (#2588): the next batch of received events a selection names, after p_after by event id: by origin, types and created_at range, or what is currently unresolved (1 unknown answers, 2 held rows, 4 unhealed ledger stream buckets) before the until time. Returns the ids, where the walk got to, and whether it is done.';

-- The predicate and the legacy-child test go last: nothing restored above calls them.
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_copy_held');
SELECT __SCHEMA__.drop_all_overloads('_wh_legacy_child_id');
