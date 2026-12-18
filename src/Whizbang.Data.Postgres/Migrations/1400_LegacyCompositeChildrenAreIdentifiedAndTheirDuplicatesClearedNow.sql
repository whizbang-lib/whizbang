-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1400_LegacyCompositeChildrenAreIdentifiedAndTheirDuplicatesClearedNow.sql
-- Date: 2026-12-16
-- Description: An operator can identify a store's legacy composite children by state, and clear the duplicates among
--              them now instead of after days of re-asks (#3184).
--
--              A receiver that held composite children under the ids it derived before #2266 holds each in one of four
--              states, and nothing said which:
--                placed             placed by correspondence, the origin's id recorded (wh_placed_child_origin_ids,
--                                   1192): every fold corrects it, by design, and it is never re-keyed. Nothing to do.
--                excluded           excluded from integrity (by the #2818 rule or an operator): a duplicate the origin
--                                   never stored, already settled.
--                eligible_duplicate held without a position, and its stream holds the origin's copy: the #2818 rule will
--                                   exclude it once the origin has answered it unknown three times, asked once a day
--                                   with a backoff, so days from now. The operator's cleanup excludes it now.
--                waiting            held without a position and no copy beside it: waiting for the origin's answer.
--
--                _wh_origin_copy_held (new): the #2818 predicate, written once: the event's stream holds a positioned
--                                   event of the origin, other than it, of the same type and body. The rule, the
--                                   cleanup's selection and the identification each call it; a guard fails a second copy.
--                _wh_legacy_child_id (new): an id whose embedded time is before this store's legacy-child boundary
--                                   (wh_legacy_child_id_boundary, 984): one a receiver could have derived before #2266.
--                wh_origin_position_resolve_unknown: last word 1210, copied whole; judges the copy by the predicate.
--                wh_integrity_exclusion_select: last word 663, copied whole; a selection's unresolved bit 8 (legacy
--                                   duplicates) picks the eligible duplicates, so the cleanup goes through the existing
--                                   exclusion path: a queued request, bounded batches, the audit log, and the reversal
--                                   by its request id.
--                wh_legacy_composite_children (new): per origin, tenant, type and state, the count and a sample of ids.
--                                   Read-only, three bounded reads, each through its own index.
--
--              Cost: nothing on the emit, claim, inbox or apply paths. The rule's per-event probe is the same plan as
--              before (one primary-key probe and one stream-index probe), now behind a function call. The identification
--              reads at most p_max_rows (+1, to know it stopped) of each source: the placed record by its origin index, the
--              exclusion marks by their origin index, and the held rows by idx_event_store_unsequenced_received, with two
--              primary-key or stream-index probes per held legacy child. The new selection kind reads the held rows of
--              the selection's origin, as kind 2 does, and probes the predicate per legacy row.
--
--              Rolling deploys: no signature changes. An earlier release calls the rule with the same arguments and gets
--              the same answers; its selections name bits 1, 2 and 4, which pick as before; it never names bit 8 or calls
--              the identification.
--
--              Number 1400: reserved for this change (1400 to 1409).
--
-- Reversal: reversible (1400_LegacyCompositeChildrenAreIdentifiedAndTheirDuplicatesClearedNow.down.sql restores 1210's
--           rule and 663's selection and drops the new functions; exclusions the cleanup made stay, reversible through
--           their request id)
-- Dependencies: 663 (wh_integrity_exclusion_select, wh_integrity_exclusions), 984 (wh_legacy_child_id_boundary),
--               1192 (wh_placed_child_origin_ids), 1210 (wh_origin_position_resolve_unknown)
-- Objects: _wh_origin_copy_held, _wh_legacy_child_id, wh_origin_position_resolve_unknown, wh_integrity_exclusion_select,
--          wh_legacy_composite_children
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Whether p_event_id's stream holds the origin's copy of it: a positioned event of p_origin, other than it, of the same
-- type and with the same body (#2818). Written once; the rule, the cleanup's selection and the identification call it
-- (OriginCopyPredicateGuardTests). One primary-key probe of the event and one stream-index probe of its stream.
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_copy_held');
-- <docs>resilience/legacy-composite-children#one-predicate</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_AChildWhoseStreamHoldsTheOriginsCopy_IsEligible_AndAnyOtherWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:TheRule_ExcludesAtItsBound_ExactlyWhatTheCleanupSelectsNowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_copy_held(p_event_id UUID, p_origin UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    JOIN __SCHEMA__.wh_event_store cp ON cp.stream_id = es.stream_id
    JOIN __SCHEMA__.wh_event_body cb ON cb.event_id = cp.event_id
    WHERE es.event_id = p_event_id
      AND cp.event_id <> es.event_id
      AND cp.origin_service_id = p_origin
      AND cp.origin_commit_sequence IS NOT NULL
      AND cp.event_type = es.event_type
      AND cb.event_data = eb.event_data);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_copy_held(UUID, UUID) IS
'1400 (#3184): whether the event''s stream holds the origin''s copy of it: a positioned event of p_origin, other than it, of the same type and body. The #2818 predicate, written once: the rule (wh_origin_position_resolve_unknown), the cleanup''s selection (wh_integrity_exclusion_select bit 8) and the identification (wh_legacy_composite_children) call it.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Whether p_event_id embeds a time before this store's legacy-child boundary (984): an id a receiver could have derived for
-- a composite's child before #2266. Every id involved is a version 7 UUID, whose first 48 bits are its milliseconds.
SELECT __SCHEMA__.drop_all_overloads('_wh_legacy_child_id');
-- <docs>resilience/legacy-composite-children#which-events-are-legacy-children</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_NamesEachKind_PerOriginTenantAndType_WithACountAndASampleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Select_LegacyDuplicates_PicksExactlyTheEligibleDuplicates_InBoundedBatchesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_legacy_child_id(p_event_id UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_legacy_child_id_boundary b
    WHERE ('x' || left(replace(p_event_id::text, '-', ''), 12))::bit(48)::bigint
          < (extract(epoch FROM b.written_before) * 1000)::bigint);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_legacy_child_id(UUID) IS
'1400 (#3184): whether the id embeds a time before this store''s legacy-child boundary (wh_legacy_child_id_boundary, 984): one a receiver could have derived for a composite''s child before #2266.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_origin_position_resolve_unknown: last word 1210, copied whole; 1400 judges the copy by the one predicate ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_resolve_unknown');

-- Counts a repeated unknown answer for each named event this service already recorded as unknown to p_origin, and
-- resolves each answered unknown at least p_bound times. Answers one row per resolved event: excluded true when it was
-- excluded by rule (its stream holds the origin's copy, _wh_origin_copy_held), false when it is left for an operator;
-- escalated true when this answer is the one that leaves it for an operator first (1210), never again for the same row.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WhoseStreamHoldsTheOriginsCopy_IsExcludedByRuleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:AnEventAnsweredUnknownPastTheBound_WithNoOriginCopyInItsStream_WaitsForAnOperatorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownResolution.cs:OnlyTheEventsThisAnswerNamed_AreCountedAndResolvedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Resolve_EscalatesAnEventLeftForAnOperatorOnce_AndAgainOnlyOnceItsRowIsGoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:TheRule_ExcludesAtItsBound_ExactlyWhatTheCleanupSelectsNowAsync</tests>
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
           -- 1400 (#3184): the one predicate, shared with the operator's cleanup and the identification.
           __SCHEMA__._wh_origin_copy_held(c.event_id, p_origin) AS has_copy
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
'910 (#2818): counts one more unknown answer for each named event already recorded as unknown to the origin, and resolves each answered at least p_bound times: excluded through wh_integrity_exclude when its stream holds the origin''s positioned copy (same type, same body), otherwise left for an operator. Returns each resolved event and whether it was excluded. 1210 (#3015): and whether this answer escalated it to an operator, which happens once per row (escalated_at). 1400 (#3184): the copy is judged by _wh_origin_copy_held, the predicate the operator''s cleanup shares.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_integrity_exclusion_select: last word 663, copied whole; 1400 adds bit 8, legacy duplicates ──
-- The next batch of a selection's events, walked by event id after p_after. A selection names an origin, event types, a
-- created_at range (from inclusive, until exclusive) and, as a bit set, what is currently unresolved: 1 events the
-- origin answered unknown (wh_origin_position_unknown, recorded before until), 2 events held without a position, 4 the
-- stored events of repair-ledger stream buckets marked unhealable or exhausted (first seen before until), 8 (1400) legacy
-- composite children held without a position whose stream holds the origin's copy. Without the unresolved bits it reads
-- at most p_scan rows of the store's primary key per call; with them it reads those sources' own indexes. Received history
-- only, never a row already excluded. A bit it does not know picks nothing.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_select');
-- <docs>resilience/integrity-exclusions#selections</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Select_ByOriginTypeAndTime_WalksInBoundedBatches_AndNeverPicksOwnEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Select_Unresolved_PicksUnknownAnswersHeldRowsAndUnhealedBuckets_BeforeTheCutoffAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Select_LegacyDuplicates_PicksExactlyTheEligibleDuplicates_InBoundedBatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Select_AnEarlierReleasesKinds_PickAsBefore_AndABitItDoesNotKnowPicksNothingAsync</tests>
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
  c_legacy_duplicates CONSTANT INTEGER := 8; -- IntegrityUnresolvedKinds.LegacyDuplicates (1400, #3184)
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
      UNION ALL
      -- 1400 (#3184): a legacy composite child held without a position whose stream holds the origin's copy: what the
      -- #2818 rule excludes after its re-asks, by the same predicate.
      SELECT es.event_id FROM __SCHEMA__.wh_event_store es
      WHERE v_unresolved & c_legacy_duplicates <> 0 AND es.event_id > v_after
        AND es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
        AND (v_origin IS NULL OR es.origin_service_id = v_origin) AND (v_until IS NULL OR es.created_at < v_until)
        AND __SCHEMA__._wh_legacy_child_id(es.event_id)
        AND __SCHEMA__._wh_origin_copy_held(es.event_id, es.origin_service_id)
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
'663 (#2588): the next batch of received events a selection names, after p_after by event id: by origin, types and created_at range, or what is currently unresolved (1 unknown answers, 2 held rows, 4 unhealed ledger stream buckets) before the until time. Returns the ids, where the walk got to, and whether it is done. 1400 (#3184): 8, legacy composite children held without a position whose stream holds the origin''s copy (_wh_origin_copy_held); a bit it does not know picks nothing.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- A store's legacy composite children by state (#3184): per origin, tenant, type and state (placed, excluded,
-- eligible_duplicate, waiting), how many and the first p_sample ids. Read-only and bounded: each of its three sources is
-- read through its own index, at most p_max_rows rows (and one more, to know it stopped there):
--   placed    wh_placed_child_origin_ids by idx_placed_child_origin_ids_position (an excluded one counts as excluded);
--   excluded  wh_integrity_exclusions by idx_integrity_exclusions_origin, legacy ids only;
--   held      the origin's rows held without a position by idx_event_store_unsequenced_received, legacy ids only, not
--             excluded and received: eligible_duplicate when _wh_origin_copy_held, waiting otherwise.
-- truncated on every row says a read stopped at its bound, so the counts are floors; when a read stopped there and nothing
-- was classified, one row with no origin, tenant, type or state says so alone, so an empty answer is complete.
SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_children');
-- <docs>resilience/legacy-composite-children#identifying-them</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_NamesEachKind_PerOriginTenantAndType_WithACountAndASampleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_CountsEveryChildOfAGroup_AndSamplesTheFirstIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_APlacedChildExcludedAfterItsPlacement_IsCountedOnce_AsExcludedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_ReadsEachSourceUpToItsBound_AndSaysWhenItStoppedThereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyCompositeChildSqlTests.cs:Identify_OnALargeStore_ReadsItsBoundThroughTheIndexes_NeverTheStoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_legacy_composite_children(
  p_origin UUID DEFAULT NULL,
  p_max_rows INTEGER DEFAULT 10000,
  p_sample INTEGER DEFAULT 5
) RETURNS TABLE(origin_service_id UUID, tenant_scope TEXT, event_type TEXT, state TEXT, event_count BIGINT,
                sample_event_ids UUID[], truncated BOOLEAN) AS $$
  WITH local AS (
    SELECT (SELECT sc.service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1) AS id
  ),
  placed_read AS (
    SELECT r.event_id, r.origin_service_id,
           row_number() OVER (ORDER BY r.origin_service_id, r.origin_commit_sequence, r.event_id) AS rn
    FROM (SELECT p.event_id, p.origin_service_id, p.origin_commit_sequence
          FROM __SCHEMA__.wh_placed_child_origin_ids p
          WHERE p_origin IS NULL OR p.origin_service_id = p_origin
          ORDER BY p.origin_service_id, p.origin_commit_sequence
          LIMIT GREATEST(p_max_rows, 1) + 1) r
  ),
  excluded_read AS (
    SELECT r.event_id, r.origin_service_id, r.tenant_scope, r.event_type,
           row_number() OVER (ORDER BY r.origin_service_id, r.origin_state, r.event_type, r.origin_commit_sequence, r.event_id) AS rn
    FROM (SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.origin_state, x.origin_commit_sequence
          FROM __SCHEMA__.wh_integrity_exclusions x
          WHERE p_origin IS NULL OR x.origin_service_id = p_origin
          ORDER BY x.origin_service_id, x.origin_state, x.event_type, x.origin_commit_sequence
          LIMIT GREATEST(p_max_rows, 1) + 1) r
  ),
  held_read AS (
    SELECT r.*, row_number() OVER (ORDER BY r.origin_service_id, r.created_at, r.event_id) AS rn
    FROM (SELECT es.event_id, es.origin_service_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type::text AS event_type,
                 es.created_at, COALESCE(es.flags, 0) AS flags
          FROM __SCHEMA__.wh_event_store es
          WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
            AND (p_origin IS NULL OR es.origin_service_id = p_origin)
          ORDER BY es.origin_service_id, es.created_at
          LIMIT GREATEST(p_max_rows, 1) + 1) r
  ),
  status AS (
    SELECT (SELECT count(*) FROM placed_read) > GREATEST(p_max_rows, 1)
        OR (SELECT count(*) FROM excluded_read) > GREATEST(p_max_rows, 1)
        OR (SELECT count(*) FROM held_read) > GREATEST(p_max_rows, 1) AS truncated
  ),
  classified AS (
    SELECT pl.origin_service_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type::text AS event_type,
           'placed'::text AS state, pl.event_id
    FROM placed_read pl
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = pl.event_id
    WHERE pl.rn <= GREATEST(p_max_rows, 1) AND COALESCE(es.flags, 0) & 256 = 0
    UNION ALL
    SELECT x.origin_service_id, x.tenant_scope, x.event_type, 'excluded', x.event_id
    FROM excluded_read x
    WHERE x.rn <= GREATEST(p_max_rows, 1) AND __SCHEMA__._wh_legacy_child_id(x.event_id)
    UNION ALL
    SELECT h.origin_service_id, h.tenant_scope, h.event_type,
           CASE WHEN __SCHEMA__._wh_origin_copy_held(h.event_id, h.origin_service_id) THEN 'eligible_duplicate' ELSE 'waiting' END,
           h.event_id
    FROM held_read h CROSS JOIN local l
    WHERE h.rn <= GREATEST(p_max_rows, 1)
      AND h.origin_service_id <> __EMPTY_UUID__::uuid AND h.origin_service_id IS DISTINCT FROM l.id
      AND h.flags & 256 = 0
      AND __SCHEMA__._wh_legacy_child_id(h.event_id)
  ),
  grouped AS (
    SELECT c.origin_service_id, c.tenant_scope, c.event_type, c.state, count(*)::bigint AS event_count,
           (array_agg(c.event_id ORDER BY c.event_id))[1:GREATEST(p_sample, 0)] AS sample_event_ids
    FROM classified c
    GROUP BY c.origin_service_id, c.tenant_scope, c.event_type, c.state
  )
  SELECT g.origin_service_id, g.tenant_scope, g.event_type, g.state, COALESCE(g.event_count, 0),
         COALESCE(g.sample_event_ids, ARRAY[]::UUID[]), s.truncated
  FROM status s
  LEFT JOIN grouped g ON true
  WHERE g.state IS NOT NULL OR s.truncated
  ORDER BY g.origin_service_id ASC, g.tenant_scope ASC, g.event_type ASC, g.state ASC;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_legacy_composite_children(UUID, INTEGER, INTEGER) IS
'1400 (#3184): a store''s legacy composite children by state, per origin, tenant and type: placed (by correspondence, corrected by design, never re-keyed), excluded (settled), eligible_duplicate (its stream holds the origin''s copy, so the cleanup may exclude it now) and waiting (on the origin''s answer), each with its count and the first p_sample ids. Read-only; each of three sources is read through its own index, at most p_max_rows rows; truncated says a read stopped at its bound.';
