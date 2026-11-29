-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 792_AnOriginsProofReturnsEventsWrittenHere.sql
-- Date: 2026-11-29
-- Description: Events this service wrote, stored here under another service's origin, are returned to the local lane on
--              that origin's proof (#2657).
--
--              599's walk returns a row to the local lane only when the row's own first hop, read here, names this
--              service. A slim row, or one whose route aged out, carries no such proof, so it stayed under the other
--              origin. That origin reports only what it wrote, so every bucket such a row lands in reads as a surplus of
--              exactly the rows misattributed, which repair (deficits only) never heals. The proof exists on the other
--              side: the origin stores the same events as received from this service (origin_service_id = this
--              service's id).
--
--              The exchange rides the idle ledger re-check (348, 404). For the surplus rows a re-check asks about, this
--              service names its own events stored under that origin in those buckets; the origin answers which of
--              them it holds as received from this service; this service returns exactly those to the local lane, and
--              the answer's comparison, run after the move, heals the bucket. Nothing moves without that answer, and an
--              origin that predates it names nothing, so nothing moves.
--
--              1. _wh_return_to_local_lane (new, internal): 599's move and its bookkeeping, unchanged, as one helper: the
--                 streams' append locks, the origin and origin position cleared (the store's triggers refold the sealed
--                 epochs left and joined, forget the "unknown" answer and leave the held set), the digest moved from the
--                 origin's bucket to the local lane's through the one fold helper (emptied buckets removed), and both
--                 lanes' ledger buckets re-armed.
--              2. wh_restore_written_here_origins: copied whole from 662, the move now a call to the helper.
--              3. wh_integrity_surplus_candidates (new, the asker): the event ids stored under an origin in the given
--                 buckets whose ledger row is a surplus (not a deficit, deficit_events below zero), at most p_limit.
--              4. wh_integrity_held_as_received_from (new, the origin): which of the given event ids this store holds
--                 as received from the given service. Primary-key probes only.
--              5. wh_restore_proven_written_here (new, the asker): returns to the local lane exactly the given event ids
--                 that are still stored under the given origin, through the helper. Returns the rows moved.
--
--              Number 792: 791 is taken by #2658 in the same change.
--
-- Reversal: reversible (the new functions go and 662's walk is restored; rows already returned stay local, which is
--           correct)
-- Dependencies: 087 (origin columns, wh_stream_digests), 090 (wh_integrity_ledger), 251 (is_deficit), 320
--               (deficit_events), 336 (_wh_fold_stream_digests), 452, 561, 592 (the store's triggers), 594
--               (_wh_first_hop_service), 599 (the walk), 662 (wh_restore_written_here_origins, copied with the delta
--               above)
-- Objects: _wh_return_to_local_lane, wh_restore_written_here_origins, wh_integrity_surplus_candidates,
--          wh_integrity_held_as_received_from, wh_restore_proven_written_here
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- 599's move, as one helper. The caller passes the rows to move, each with its stream, tenant, type, origin and whether
-- its digest is folded, and holds no conflicting lock.
SELECT __SCHEMA__.drop_all_overloads('_wh_return_to_local_lane');
-- <docs>resilience/stream-integrity#events-written-here-returned</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereOriginRestorationSqlTests.cs:Restore_CleansTheBookkeepingTheRowsPolluted_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ReturnsTheNamedRows_WithTheirBookkeeping_AndNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_return_to_local_lane(
  p_ids UUID[],
  p_streams UUID[],
  p_tenants TEXT[],
  p_types TEXT[],
  p_from UUID[],
  p_digested BOOLEAN[]
) RETURNS VOID AS $$
BEGIN
  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (SELECT DISTINCT u.sid FROM unnest(p_streams) AS u(sid) ORDER BY 1) s;

  -- The store's triggers follow this update: the sealed epochs it left and joined are refolded at commit (592), the
  -- row's "unknown" answer is forgotten (561) and it leaves its origin's held set (452).
  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = NULL, origin_commit_sequence = NULL
  FROM unnest(p_ids) AS m(event_id)
  WHERE es.event_id = m.event_id;

  -- Digests: every lane leaves its origin's bucket and joins the local lane's, through the one fold helper.
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(m.from_origin), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
    array_agg(m.event_id), 'unfold', now())
  FROM unnest(p_ids, p_streams, p_tenants, p_types, p_from, p_digested)
    AS m(event_id, stream_id, tenant_scope, event_type, from_origin, digested)
  WHERE m.digested;
  DELETE FROM __SCHEMA__.wh_stream_digests d
  USING (SELECT DISTINCT u.from_origin FROM unnest(p_from) AS u(from_origin)) f
  WHERE d.origin_service_id = f.from_origin
    AND d.event_count <= 0
    AND d.stream_id = ANY(p_streams);
  PERFORM __SCHEMA__._wh_fold_stream_digests(
    array_agg(__EMPTY_UUID__::uuid), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
    array_agg(m.event_id), 'fold', now())
  FROM unnest(p_ids, p_streams, p_tenants, p_types, p_digested)
    AS m(event_id, stream_id, tenant_scope, event_type, digested)
  WHERE m.digested;

  -- Both lanes' ledger buckets the moved rows touched changed on this side: their ladders start afresh.
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET unhealable_at = NULL, exhausted_at = NULL, answer_pending_until = NULL, answered_at = NULL, repair_attempts = 0
  FROM (
    SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(p_from, p_tenants, p_types, p_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT __EMPTY_UUID__::uuid, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(p_tenants, p_types, p_streams) AS m(tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(p_from, p_tenants, p_types) AS m(lane, tenant_scope, event_type)
    UNION
    SELECT __EMPTY_UUID__::uuid, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(p_tenants, p_types) AS m(tenant_scope, event_type)
  ) k(lane, tenant_scope, event_type, stream_id)
  WHERE l.origin_service_id = k.lane AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type AND l.stream_id = k.stream_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_return_to_local_lane(UUID[], UUID[], TEXT[], TEXT[], UUID[], BOOLEAN[]) IS
  '792 (#2657): 599''s move of rows written here back to the local lane, as one helper: the rows lose their origin and '
  'origin position (the store''s triggers refold the sealed epochs, forget the unknown answer and leave the held set), '
  'their digests move from the origin''s bucket to the local lane''s through the shared fold (emptied buckets removed), '
  'and both lanes'' ledger buckets are re-armed.';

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

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- The asker: its own candidates for an origin's proof. The events stored here under p_origin_service_id in the given
-- (tenant, type, stream) buckets whose ledger row against that origin is a surplus, at most p_limit, by event id.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_surplus_candidates');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:SurplusCandidates_AreTheEventsUnderTheOrigin_InItsSurplusBucketsOnly_BoundedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_surplus_candidates(
  p_origin_service_id UUID,
  p_tenant_scopes TEXT[],
  p_event_types TEXT[],
  p_stream_ids UUID[],
  p_limit INTEGER
) RETURNS TABLE(event_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT es.event_id
  FROM (
    SELECT DISTINCT COALESCE(k.tenant, '') AS tenant, k.etype, k.sid
    FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant, etype, sid)
  ) k
  JOIN __SCHEMA__.wh_integrity_ledger l
    ON l.origin_service_id = p_origin_service_id AND l.tenant_scope = k.tenant
   AND l.event_type = k.etype AND l.stream_id = k.sid
   AND NOT l.is_deficit AND l.deficit_events < 0
  JOIN __SCHEMA__.wh_event_store es
    ON es.stream_id = k.sid AND es.event_type = k.etype
   AND es.origin_service_id = p_origin_service_id
   AND COALESCE(es.scope ->> 't', '') = k.tenant
  ORDER BY es.event_id
  LIMIT GREATEST(p_limit, 0);
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_surplus_candidates(UUID, TEXT[], TEXT[], UUID[], INTEGER) IS
  '792 (#2657): the event ids stored under p_origin_service_id in the given (tenant, type, stream) buckets whose ledger '
  'row against that origin is a surplus (not a deficit, deficit_events below zero), at most p_limit. The ids an idle '
  're-check names to that origin, which answers which of them it holds as received from this service.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- The origin: which of the given event ids it holds as received from p_requester_service_id. Primary-key probes.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_held_as_received_from');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:HeldAsReceivedFrom_NamesOnlyTheEventsReceivedFromTheAsker_AmongThoseItAskedAboutAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_held_as_received_from(
  p_requester_service_id UUID,
  p_event_ids UUID[]
) RETURNS TABLE(event_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  SELECT es.event_id
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_requester_service_id
    AND p_requester_service_id <> __EMPTY_UUID__::uuid
  ORDER BY es.event_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_held_as_received_from(UUID, UUID[]) IS
  '792 (#2657): which of p_event_ids this store holds as received from p_requester_service_id (stored with that service '
  'as their origin). The proof an asker lacks that it wrote them: the answer it returns them to its local lane on.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- The asker: returns to the local lane exactly the given events still stored under p_origin_service_id, the origin that
-- named them as received from this service. Through the helper 599's walk moves with. Returns the rows moved.
SELECT __SCHEMA__.drop_all_overloads('wh_restore_proven_written_here');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ReturnsTheNamedRows_WithTheirBookkeeping_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ARowUnderAnotherOrigin_OrAlreadyLocal_IsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_restore_proven_written_here(
  p_origin_service_id UUID,
  p_event_ids UUID[]
) RETURNS INTEGER AS $$
DECLARE
  v_local_service_id UUID;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_digested BOOLEAN[];
BEGIN
  -- The emit chain's normalization (087): the local service and the empty id are already "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;
  IF p_origin_service_id IS NULL OR p_origin_service_id = __EMPTY_UUID__::uuid
     OR p_origin_service_id IS NOT DISTINCT FROM v_local_service_id THEN
    RETURN 0;
  END IF;

  SELECT array_agg(es.event_id), array_agg(es.stream_id), array_agg(COALESCE(es.scope ->> 't', '')),
         array_agg(es.event_type), array_agg(es.origin_service_id), array_agg(__DIGEST_ELIGIBLE_V2__(es))
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_digested
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_origin_service_id;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;
  PERFORM __SCHEMA__._wh_return_to_local_lane(v_ids, v_streams, v_tenants, v_types, v_from, v_digested);
  RETURN cardinality(v_ids);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_restore_proven_written_here(UUID, UUID[]) IS
  '792 (#2657): returns to the local lane exactly the p_event_ids still stored under p_origin_service_id, the origin '
  'that answered it holds them as received from this service, through _wh_return_to_local_lane (the move and '
  'bookkeeping 599''s walk uses). Nothing else moves. Returns the rows moved.';
