-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 792_AnOriginsProofReturnsEventsWrittenHere.sql (#2657): the proof's functions and the shared move helper
-- go, and wh_restore_written_here_origins is restored as 662 defined it, with the move inline. 792 stored no data of its
-- own: rows it returned to the local lane stay local, which is correct.

SELECT __SCHEMA__.drop_all_overloads('wh_restore_proven_written_here');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_held_as_received_from');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_surplus_candidates');

-- ---------------------------------------------------------------------------------------------
-- wh_restore_written_here_origins: 662's definition, whole.
-- ---------------------------------------------------------------------------------------------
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
    -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
    PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
    FROM (SELECT DISTINCT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY 1) s;

    -- The store's triggers follow this update: the sealed epochs it left and joined are refolded at commit (592), the
    -- row's "unknown" answer is forgotten (561) and it leaves its origin's held set (452).
    UPDATE __SCHEMA__.wh_event_store es
    SET origin_service_id = NULL, origin_commit_sequence = NULL
    FROM unnest(v_ids) AS m(event_id)
    WHERE es.event_id = m.event_id;

    -- Digests: every lane leaves its origin's bucket and joins the local lane's, through the one fold helper.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(m.from_origin), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
      array_agg(m.event_id), 'unfold', now())
    FROM unnest(v_ids, v_streams, v_tenants, v_types, v_from, v_digested)
      AS m(event_id, stream_id, tenant_scope, event_type, from_origin, digested)
    WHERE m.digested;
    DELETE FROM __SCHEMA__.wh_stream_digests d
    USING (SELECT DISTINCT u.from_origin FROM unnest(v_from) AS u(from_origin)) f
    WHERE d.origin_service_id = f.from_origin
      AND d.event_count <= 0
      AND d.stream_id = ANY(v_streams);
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
      array_agg(m.event_id), 'fold', now())
    FROM unnest(v_ids, v_streams, v_tenants, v_types, v_digested)
      AS m(event_id, stream_id, tenant_scope, event_type, digested)
    WHERE m.digested;

    -- Both lanes' ledger buckets the moved rows touched changed on this side: their ladders start afresh.
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET unhealable_at = NULL, exhausted_at = NULL, answer_pending_until = NULL, answered_at = NULL, repair_attempts = 0
    FROM (
      SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
      FROM unnest(v_from, v_tenants, v_types, v_streams) AS m(lane, tenant_scope, event_type, stream_id)
      UNION
      SELECT __EMPTY_UUID__::uuid, m.tenant_scope, m.event_type, m.stream_id
      FROM unnest(v_tenants, v_types, v_streams) AS m(tenant_scope, event_type, stream_id)
      UNION
      SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
      FROM unnest(v_from, v_tenants, v_types) AS m(lane, tenant_scope, event_type)
      UNION
      SELECT __EMPTY_UUID__::uuid, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
      FROM unnest(v_tenants, v_types) AS m(tenant_scope, event_type)
    ) k(lane, tenant_scope, event_type, stream_id)
    WHERE l.origin_service_id = k.lane AND l.tenant_scope = k.tenant_scope
      AND l.event_type = k.event_type AND l.stream_id = k.stream_id;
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

SELECT __SCHEMA__.drop_all_overloads('_wh_return_to_local_lane');
