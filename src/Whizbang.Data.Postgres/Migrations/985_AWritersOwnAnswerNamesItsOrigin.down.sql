-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 985_AWritersOwnAnswerNamesItsOrigin.sql (#2867): the three functions go back to their definitions in 983,
-- and the move helper and the disowned return go. Rows already returned and their marks stay; the re-walk's marker is kept.
-- Objects: _wh_first_hop_known_origin, _wh_integrity_move_origins, wh_first_hop_origins, wh_integrity_correct_origins,
--          wh_integrity_return_disowned

DROP FUNCTION IF EXISTS __SCHEMA__.wh_integrity_return_disowned(UUID, UUID[]);

-- ── wh_integrity_correct_origins: back to its definition in 983 ──
-- <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_ARowUnderAnOriginThatDoesNotOwnItsType_TakesTheOwner_AndItsDigestMovesLanesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_correct_origins(
  p_after BIGINT,
  p_through BIGINT,
  p_event_types TEXT[],
  p_owner_ids UUID[]
) RETURNS TABLE(advanced BOOLEAN, event_type TEXT, from_origin UUID, to_owner UUID, corrected_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_local_service_id UUID;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_owners UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  r_epoch RECORD;
BEGIN
  IF cardinality(p_event_types) IS DISTINCT FROM cardinality(p_owner_ids) THEN
    RAISE EXCEPTION 'wh_integrity_correct_origins: % event types and % owner ids must pair by position',
      cardinality(p_event_types), cardinality(p_owner_ids);
  END IF;

  -- The cursor compare-and-swap first: it also serializes overlapping passes on the state row.
  UPDATE __SCHEMA__.wh_integrity_origin_correction c
  SET through_commit_sequence = p_through, updated_at = now()
  WHERE c.singleton AND c.through_commit_sequence = p_after AND p_through >= p_after;
  IF NOT FOUND THEN
    RETURN QUERY SELECT false, NULL::text, NULL::uuid, NULL::uuid, 0;
    RETURN;
  END IF;

  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  -- The batch's rows to move, held in parallel arrays rather than a temp table: no catalog churn per call.
  SELECT array_agg(c.event_id), array_agg(c.stream_id), array_agg(c.tenant_scope), array_agg(c.event_type),
         array_agg(c.from_origin), array_agg(c.owner_id), array_agg(c.origin_sequence), array_agg(c.digested)
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_owners, v_sequences, v_digested
  FROM (
    SELECT r.event_id, r.stream_id, r.tenant_scope, r.event_type, r.from_origin, r.owner_id, r.origin_sequence,
           r.digested, r.commit_sequence
    FROM (
      -- 983 (#2867): the first hop's known origin wins; the type's owner is only the fallback.
      SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type,
             es.origin_service_id AS from_origin,
             COALESCE(__SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags), t.owner_id) AS owner_id,
             es.origin_commit_sequence AS origin_sequence, __DIGEST_ELIGIBLE_V2__(es) AS digested, es.commit_sequence
      FROM __SCHEMA__.wh_event_store es
      JOIN unnest(p_event_types, p_owner_ids) AS t(event_type, owner_id) ON t.event_type = es.event_type
      LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.commit_sequence > p_after
        AND es.commit_sequence <= p_through
        AND es.origin_service_id IS NOT NULL
    ) r
    WHERE r.from_origin <> r.owner_id
      AND r.owner_id IS DISTINCT FROM v_local_service_id
    ORDER BY r.commit_sequence
  ) c;

  IF v_ids IS NULL THEN
    RETURN QUERY SELECT true, NULL::text, NULL::uuid, NULL::uuid, 0;
    RETURN;
  END IF;

  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (SELECT DISTINCT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY 1) s;

  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = m.owner_id, origin_commit_sequence = NULL
  FROM unnest(v_ids, v_owners) AS m(event_id, owner_id)
  WHERE es.event_id = m.event_id;

  -- Digests: every lane leaves the wrong origin's bucket and joins the owner's, through the one fold helper.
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
    array_agg(m.owner_id), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
    array_agg(m.event_id), 'fold', now())
  FROM unnest(v_ids, v_streams, v_tenants, v_types, v_owners, v_digested)
    AS m(event_id, stream_id, tenant_scope, event_type, owner_id, digested)
  WHERE m.digested;

  -- The wrong origin's sealed epochs that held a moved event, each once, by its old origin sequence. The owner's lane
  -- holds the moved events without a sequence, so none of its epochs changed.
  FOR r_epoch IN
    SELECT DISTINCT m.from_origin AS lane, m.origin_sequence / f.epoch_width AS epoch, f.epoch_width AS width
    FROM unnest(v_from, v_sequences, v_digested) AS m(from_origin, origin_sequence, digested)
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = m.from_origin
    WHERE m.digested AND m.origin_sequence IS NOT NULL AND m.origin_sequence >= 0
      AND m.origin_sequence / f.epoch_width <= f.closed_through_epoch
    ORDER BY 1, 2
  LOOP
    PERFORM __SCHEMA__._wh_fold_digest_epoch(r_epoch.lane, r_epoch.epoch, r_epoch.width, now());
  END LOOP;

  -- Both lanes' ledger buckets the moved rows touched changed on this side: their ladders start afresh.
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET unhealable_at = NULL, exhausted_at = NULL, answer_pending_until = NULL, answered_at = NULL, repair_attempts = 0
  FROM (
    SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(v_owners, v_tenants, v_types, v_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(v_from, v_tenants, v_types, v_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(v_owners, v_tenants, v_types) AS m(lane, tenant_scope, event_type)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(v_from, v_tenants, v_types) AS m(lane, tenant_scope, event_type)
  ) k(lane, tenant_scope, event_type, stream_id)
  WHERE l.origin_service_id = k.lane AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type AND l.stream_id = k.stream_id;

  RETURN QUERY
  SELECT true, m.event_type, m.from_origin, m.owner_id, COUNT(*)::int
  FROM unnest(v_types, v_from, v_owners) AS m(event_type, from_origin, owner_id)
  GROUP BY m.event_type, m.from_origin, m.owner_id
  ORDER BY m.event_type, m.from_origin, m.owner_id;
END;
$$ LANGUAGE plpgsql;

DROP FUNCTION IF EXISTS __SCHEMA__._wh_integrity_move_origins(UUID[], UUID[], TEXT[], TEXT[], UUID[], UUID[], BIGINT[], BOOLEAN[], BOOLEAN[]);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_first_hop_known_origin(UUID, JSONB, INTEGER, UUID);

-- ── _wh_first_hop_known_origin: back to its definition in 983 ──
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_first_hop_known_origin(p_event_id UUID, p_metadata JSONB, p_flags INTEGER)
RETURNS UUID AS $$
  SELECT CASE WHEN COUNT(DISTINCT k.id) = 1 THEN MIN(k.id::text)::uuid END
  FROM (SELECT __SCHEMA__._wh_first_hop_service(p_event_id, p_metadata) AS service,
               lower(COALESCE(h.hop ->> 'ca', h.hop ->> 'CausationId', '')) AS causation,
               p_event_id::text AS id
        FROM (SELECT COALESCE(p_metadata -> 'Hops', p_metadata -> 'hops') -> 0 AS hop) h) f
  JOIN (SELECT ko.origin_service_id AS id, ko.origin_service_name AS name FROM __SCHEMA__.wh_integrity_known_origins ko
        UNION ALL
        SELECT dc.owner_service_id, dc.owner_service_name FROM __SCHEMA__.wh_integrity_domain_claims dc) k
    ON lower(btrim(k.name)) = f.service
  WHERE COALESCE(p_flags, 0) & 4 = 0
     OR (left(f.id, 13) = left(f.causation, 13)
         AND substr(f.id, 16, 3) = substr(f.causation, 16, 3)
         AND substr(f.id, 21, 3) = substr(f.causation, 21, 3));
$$ LANGUAGE sql STABLE;

-- ── wh_first_hop_origins: back to its definition in 983 ──
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_first_hop_origins(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, origin_service_id UUID) AS $$
  SELECT x.event_id, x.origin_service_id
  FROM (
    SELECT es.event_id, __SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags) AS origin_service_id
    FROM (SELECT DISTINCT u.eid FROM unnest(p_event_ids) AS u(eid)) u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
  ) x
  WHERE x.origin_service_id IS NOT NULL
  ORDER BY x.event_id;
$$ LANGUAGE sql STABLE;
