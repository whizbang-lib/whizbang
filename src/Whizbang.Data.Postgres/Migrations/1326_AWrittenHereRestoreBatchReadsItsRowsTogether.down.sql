-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1326_AWrittenHereRestoreBatchReadsItsRowsTogether.sql (#3087): 792's restore comes back.
-- Objects: wh_restore_written_here_origins
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_restore_written_here_origins: last word 662, copied whole; the move is the helper's.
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
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      es.origin_service_id AS from_origin,
      es.origin_commit_sequence IS NOT NULL AS positioned,
      fh.service,
      COALESCE(fh.routed, false) AS routed,
      COALESCE(v_name IS NOT NULL AND fh.service = v_name, false) AS written_here,
      EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u WHERE u.event_id = es.event_id) AS disowned,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM __SCHEMA__.wh_event_store es
    -- The first hop's service wherever it is kept: a primary-key probe of the body, then at most one route probe and one
    -- staged-form probe (594).
    LEFT JOIN LATERAL (
      SELECT __SCHEMA__._wh_first_hop_service(eb.event_id, eb.metadata) AS service,
             eb.metadata ? c_field_route_id AS routed
      FROM __SCHEMA__.wh_event_body eb
      WHERE eb.event_id = es.event_id
    ) fh ON true
    WHERE es.commit_sequence > p_after
      AND es.commit_sequence <= p_through
      AND es.origin_service_id IS NOT NULL
      AND es.origin_service_id <> __EMPTY_UUID__::uuid
      AND es.origin_service_id IS DISTINCT FROM v_local_service_id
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
  'from p_after (compare-and-swap).';
