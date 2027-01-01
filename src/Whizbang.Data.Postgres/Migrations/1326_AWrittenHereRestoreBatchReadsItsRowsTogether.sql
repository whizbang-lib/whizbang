-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1326_AWrittenHereRestoreBatchReadsItsRowsTogether.sql
-- Date: 2026-12-14
-- Description: A batch of the written-here restoration reads its rows once and what it needs for them together, so one
--              call costs its batch whatever the store's size (#3087).
--
--              792's wh_restore_written_here_origins probed each row of its batch on its own: its body (a lateral join
--              by primary key) and the "unknown" answers (an EXISTS in the select list, so asked of every row, though
--              only an unpositioned row can be ambiguous). On a consumer of 200,000 events one call of a 5,000-row batch
--              touched about 10,000 buffers, more than a pass over the event table, though the batch moved nothing.
--
--                wh_restore_written_here_origins  792's definition copied whole, with the delta: the batch's rows are
--                                 read first, a range of idx_event_store_commit_sequence planned on its own, then the
--                                 bodies of all of them in one read, and the "unknown" answers of its unpositioned rows
--                                 only, in one read. What a row proves and what counts as ambiguous are unchanged.
--
--              Cost: one range read of the batch, one read of its bodies, one of the unknown answers of its
--              unpositioned rows; _wh_first_hop_service for each row with a body, as before. No index is added.
--
--              Rolling deploys: one definition in the database for every instance.
--
-- Reversal: reversible (the down file restores 792's definition)
-- Dependencies: 561 (wh_origin_position_unknown), 594 (_wh_first_hop_service), 792 (wh_restore_written_here_origins,
--               _wh_return_to_local_lane)
-- Objects: wh_restore_written_here_origins
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_restore_written_here_origins: last word 792, copied whole; 1326 reads the batch once and what it needs together.
SELECT __SCHEMA__.drop_all_overloads('wh_restore_written_here_origins');
-- <docs>resilience/stream-integrity#events-written-here-returned</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_AReactionAndAReturn_GoBackToTheLocalLane_AndAReceivedEventStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_CleansTheBookkeepingTheRowsPolluted_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_ARowItCannotProve_IsLeftAndCountedAsAmbiguousAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_ReturnsTheSealedEpochItLeft_ToTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_RunTwice_ChangesNothingTheSecondTimeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_FromAStaleCursor_ChangesNothingAndReportsNotAdvancedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:WindowAndRestore_UnderAGenericPlan_RangeScanTheCommitSequenceIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.Volume.cs:Restore_OnALargeLane_ReadsItsBatch_NotALookupPerRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_restore_written_here_origins(
  p_after BIGINT,
  p_through BIGINT,
  p_service_name TEXT
) RETURNS TABLE(advanced BOOLEAN, from_origin UUID, restored_reactions INTEGER, restored_returns INTEGER,
                ambiguous_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_field_route_id CONSTANT TEXT := 'rid';       -- 285: the route id every route-stamping write path adds to the row
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_name TEXT := NULLIF(NULLIF(lower(btrim(COALESCE(p_service_name, ''))), ''), c_unknown_service);
  v_local_service_id UUID;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_positioned BOOLEAN[];
  v_digested BOOLEAN[];
  v_ambiguous_from UUID[];
BEGIN
  -- The cursor compare-and-swap first: it also serializes overlapping passes on the state row.
  UPDATE __SCHEMA__.wh_written_here_restoration r
  SET through_commit_sequence = p_through, updated_at = now()
  WHERE r.singleton AND r.through_commit_sequence = p_after AND p_through >= p_after;
  IF NOT FOUND THEN
    RETURN QUERY SELECT false, NULL::uuid, 0, 0, 0;
    RETURN;
  END IF;

  -- The emit chain's normalization (087): the local service and the empty id are already "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  -- The batch's candidates, held in parallel arrays rather than a temp table: no catalog churn per call. Only the rows
  -- that move are kept, and the origins of the ambiguous ones.
  -- 1326 (#3087): the batch's rows first, one range of idx_event_store_commit_sequence read on its own; then what the
  -- batch needs, each in one read: the bodies of all its rows, and the "unknown" answers of its unpositioned rows (only
  -- those can be ambiguous).
  WITH batch AS MATERIALIZED (
    SELECT
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      es.origin_service_id AS from_origin,
      es.origin_commit_sequence IS NOT NULL AS positioned,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence > p_after
      AND es.commit_sequence <= p_through
      AND es.origin_service_id IS NOT NULL
      AND es.origin_service_id <> __EMPTY_UUID__::uuid
      AND es.origin_service_id IS DISTINCT FROM v_local_service_id
  ),
  -- The first hop's service wherever it is kept: the body, then at most one route probe and one staged-form probe (594).
  first_hops AS MATERIALIZED (
    SELECT eb.event_id,
           __SCHEMA__._wh_first_hop_service(eb.event_id, eb.metadata) AS service,
           eb.metadata ? c_field_route_id AS routed
    FROM __SCHEMA__.wh_event_body eb
    WHERE eb.event_id = ANY(ARRAY(SELECT b.event_id FROM batch b))
  ),
  disowned AS MATERIALIZED (
    SELECT DISTINCT u.event_id
    FROM __SCHEMA__.wh_origin_position_unknown u
    WHERE u.event_id = ANY(ARRAY(SELECT b.event_id FROM batch b WHERE NOT b.positioned))
  )
  SELECT
    array_agg(c.event_id) FILTER (WHERE c.written_here),
    array_agg(c.stream_id) FILTER (WHERE c.written_here),
    array_agg(c.tenant_scope) FILTER (WHERE c.written_here),
    array_agg(c.event_type) FILTER (WHERE c.written_here),
    array_agg(c.from_origin) FILTER (WHERE c.written_here),
    array_agg(c.positioned) FILTER (WHERE c.written_here),
    array_agg(c.digested) FILTER (WHERE c.written_here),
    array_agg(c.from_origin) FILTER (WHERE NOT c.written_here AND NOT c.positioned
                                       AND (c.disowned OR (c.service IS NULL AND c.routed)))
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_positioned, v_digested, v_ambiguous_from
  FROM (
    SELECT
      b.event_id,
      b.stream_id,
      b.tenant_scope,
      b.event_type,
      b.from_origin,
      b.positioned,
      fh.service,
      COALESCE(fh.routed, false) AS routed,
      COALESCE(v_name IS NOT NULL AND fh.service = v_name, false) AS written_here,
      d.event_id IS NOT NULL AS disowned,
      b.digested
    FROM batch b
    LEFT JOIN first_hops fh ON fh.event_id = b.event_id
    LEFT JOIN disowned d ON d.event_id = b.event_id
  ) c;

  IF v_ids IS NOT NULL THEN
    -- 792 (#2657): the move and its bookkeeping, shared with the proof an origin supplies.
    PERFORM __SCHEMA__._wh_return_to_local_lane(v_ids, v_streams, v_tenants, v_types, v_from, v_digested);
  END IF;

  IF v_ids IS NULL AND v_ambiguous_from IS NULL THEN
    RETURN QUERY SELECT true, NULL::uuid, 0, 0, 0;
    RETURN;
  END IF;

  RETURN QUERY
  SELECT true, o.origin,
         COALESCE(SUM(o.reaction), 0)::int, COALESCE(SUM(o.ret), 0)::int, COALESCE(SUM(o.ambiguous), 0)::int
  FROM (
    SELECT m.from_origin AS origin, (NOT m.positioned)::int AS reaction, m.positioned::int AS ret, 0 AS ambiguous
    FROM unnest(v_from, v_positioned) AS m(from_origin, positioned)
    UNION ALL
    SELECT a.from_origin, 0, 0, 1
    FROM unnest(v_ambiguous_from) AS a(from_origin)
  ) o
  GROUP BY o.origin
  ORDER BY o.origin;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_restore_written_here_origins(BIGINT, BIGINT, TEXT) IS
  '599 (#2573), 792 (#2657): restores one walk batch. A row recorded under another origin whose first hop names this '
  'service (read from the row, its route or its staged form) is returned to the local lane through '
  '_wh_return_to_local_lane. Unproven unpositioned rows that are disowned or name no service are counted as ambiguous '
  'and left. Returns per origin the reactions (unpositioned) and returns (positioned) restored; the cursor moves only '
  'from p_after (compare-and-swap). 1326 (#3087): the batch is read once, a commit-sequence range, with its bodies and '
  'its unpositioned rows'' unknown answers each in one read.';
