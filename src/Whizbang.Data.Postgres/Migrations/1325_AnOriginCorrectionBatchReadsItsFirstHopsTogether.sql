-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1325_AnOriginCorrectionBatchReadsItsFirstHopsTogether.sql
-- Date: 2026-12-14
-- Description: A batch of the misattributed-origin correction reads its rows once and their first hops together, so one
--              call costs its batch whatever the store's size (#3087).
--
--              985's wh_integrity_correct_origins evaluated _wh_first_hop_known_origin row by row: each row probed its
--              body, read both name tables (wh_integrity_known_origins, wh_integrity_domain_claims) and, when its own
--              form named no service, probed its staged form. On a consumer of 200,000 events one call of a 5,000-row
--              batch touched about 60,000 buffers, ten passes over the event table, though the batch moved nothing.
--
--                _wh_first_hop_known_origins  (new) the rule of _wh_first_hop_known_origin for many rows at once: the
--                                 name tables are read once for all of them, the staged forms of the rows whose own
--                                 form names no service in one read, and _wh_first_hop_service is asked only for a row
--                                 that can name one (its own hop or route id names a service, or it has a staged
--                                 form). Every other row names none, as the one-row rule answers for it. The one-row
--                                 rule stays as 985 wrote it for its per-row callers (a call of this function per row
--                                 costs each of them a plan per row); a test holds the two to the same answer for every
--                                 shape of row (FirstHopKnownOrigins_AnswerAsTheOneRowRuleDoes_ForEveryShapeOfRowAsync).
--                wh_integrity_correct_origins  985's definition copied whole, with the delta: the batch's rows are read
--                                 first, a range of idx_event_store_commit_sequence planned on its own (the listed
--                                 types are joined to it afterwards, so no plan can read a type's whole history), their
--                                 bodies in one read, and their first hops through _wh_first_hop_known_origins.
--
--              Cost: one range read of the batch, one read of its bodies, one of the name tables and one of the staged
--              forms per call; _wh_first_hop_service's route and staged-form probes only for the rows that can name a
--              service. No index is added.
--
--              Rolling deploys: one definition in the database for every instance.
--
-- Reversal: reversible (the down file restores 985's correction and drops the new function)
-- Dependencies: 594 (_wh_first_hop_service), 985 (_wh_first_hop_known_origin's rule, wh_integrity_correct_origins,
--               _wh_integrity_move_origins)
-- Objects: _wh_first_hop_known_origins, wh_integrity_correct_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The known origin each given row's first hop names (p_event_ids, p_metadata, p_flags and p_origins pair by position: a
-- row's id, stored metadata, flags and current origin), for the rows whose first hop names exactly one; the others are
-- left out. 985's rule, unchanged: a fan-out child (flag 4) counts only when its writer answered it (512), when its id
-- is its causation's, or when its current origin answered it unknown.
SELECT __SCHEMA__.drop_all_overloads('_wh_first_hop_known_origins');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.Many.cs:FirstHopKnownOrigins_AnswerAsTheOneRowRuleDoes_ForEveryShapeOfRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.Volume.cs:Correct_OnALargeLane_ReadsItsBatch_NotALookupPerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ACarriedFanOutChild_FollowsTheOwner_ADerivedOneItsFirstHopAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ANameTwoKnownOriginsShare_FallsBackToTheOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:Correct_AChildAWriterAnsweredAbout_KeepsTheWriterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:Correct_AChildItsOwnerDisowned_GoesToTheServiceThatAnsweredIt_MarkedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_first_hop_known_origins(
  p_event_ids UUID[],
  p_metadata JSONB[],
  p_flags INTEGER[],
  p_origins UUID[]
) RETURNS TABLE(event_id UUID, origin_service_id UUID) AS $$
#variable_conflict use_column
BEGIN
  -- PL/pgSQL, not SQL: its plan is kept for the session.
  RETURN QUERY
  WITH r AS MATERIALIZED (
    SELECT f.ord, f.eid, f.meta, f.flags, f.origin, h.hop,
           -- The row's own form can name a service: its first hop does, or its route id names a route.
           (h.hop -> 'si' ->> 'sn' IS NOT NULL
            OR h.hop -> 'ServiceInstance' ->> 'ServiceName' IS NOT NULL
            OR f.meta ->> 'rid' IS NOT NULL) AS self_named
    FROM unnest(p_event_ids, p_metadata, p_flags, p_origins) WITH ORDINALITY AS f(eid, meta, flags, origin, ord)
    CROSS JOIN LATERAL (SELECT COALESCE(f.meta -> 'Hops', f.meta -> 'hops') -> 0 AS hop) h
  ),
  -- The staged forms of the rows whose own form names no service, in one read: only those can name one there.
  staged AS MATERIALIZED (
    SELECT DISTINCT st.event_id
    FROM __SCHEMA__.wh_event_metadata_staging st
    WHERE st.event_id = ANY(ARRAY(SELECT r.eid FROM r WHERE NOT r.self_named))
  ),
  named AS MATERIALIZED (
    SELECT r.ord, r.eid, r.flags, r.origin,
           lower(COALESCE(r.hop ->> 'ca', r.hop ->> 'CausationId', '')) AS causation,
           __SCHEMA__._wh_first_hop_service(r.eid, r.meta) AS service
    FROM r
    WHERE r.self_named OR r.eid IN (SELECT s.event_id FROM staged s)
  ),
  -- The name tables, once for every row.
  known AS MATERIALIZED (
    SELECT lower(btrim(ko.origin_service_name)) AS name, ko.origin_service_id AS id
    FROM __SCHEMA__.wh_integrity_known_origins ko
    UNION ALL
    SELECT lower(btrim(dc.owner_service_name)), dc.owner_service_id
    FROM __SCHEMA__.wh_integrity_domain_claims dc
  )
  SELECT n.eid, MIN(k.id::text)::uuid
  FROM named n
  JOIN known k ON k.name = n.service
  WHERE COALESCE(n.flags, 0) & 4 = 0
     -- 985: a writer's own answer (or a row already moved on its first hop's word)
     OR COALESCE(n.flags, 0) & 512 <> 0
     OR (left(n.eid::text, 13) = left(n.causation, 13)
         AND substr(n.eid::text, 16, 3) = substr(n.causation, 16, 3)
         AND substr(n.eid::text, 21, 3) = substr(n.causation, 21, 3))
     -- 985: its current origin disowned it
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                WHERE u.event_id = n.eid AND u.origin_service_id = n.origin)
  GROUP BY n.ord, n.eid
  HAVING COUNT(DISTINCT k.id) = 1
  ORDER BY n.ord;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_first_hop_known_origins(UUID[], JSONB[], INTEGER[], UUID[]) IS
  '1325 (#3087): 985''s first-hop rule for many rows at once (ids, metadata, flags and current origins pair by position): '
  'the known origin each row''s first hop names, for the rows whose hop names exactly one. The name tables and the '
  'staged forms are read once for all the rows; _wh_first_hop_service is asked only for a row that can name a service.';

-- ── wh_integrity_correct_origins: last word 985, copied whole; 1325 reads the batch once and its first hops together ──
-- <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_ARowUnderAnOriginThatDoesNotOwnItsType_TakesTheOwner_AndItsDigestMovesLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_RefoldsTheWrongOriginsSealedEpoch_AndReArmsBothLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_FromAStaleCursor_ChangesNothingAndReportsNotAdvancedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:WindowAndCorrection_UnderAGenericPlan_RangeScanTheCommitSequenceIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.Volume.cs:Correct_OnALargeLane_ReadsItsBatch_NotALookupPerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ARowWhoseFirstHopNamesItsKnownOrigin_KeepsItsOriginAndPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_AFirstHopNamingNoKnownOrigin_FallsBackToTheOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Migration950_SendsTheWalkBackToTheStart_Once_AndTheStepReturnsEveryMovedRowToItsWriterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:Correct_AChildItsOwnerDisowned_GoesToTheServiceThatAnsweredIt_MarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:Migration952_RewalksOnce_ReturningWhatTheOwnerDisownedAsync</tests>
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
  -- 1325: the batch's rows of the listed types, in commit order.
  v_batch_ids UUID[];
  v_batch_streams UUID[];
  v_batch_tenants TEXT[];
  v_batch_types TEXT[];
  v_batch_from UUID[];
  v_batch_type_owners UUID[];
  v_batch_flags INTEGER[];
  v_batch_sequences BIGINT[];
  v_batch_digested BOOLEAN[];
  v_batch_commits BIGINT[];
  v_batch_metadata JSONB[];
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_owners UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  v_marks BOOLEAN[];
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

  -- 1325 (#3087): the batch's rows, one range of idx_event_store_commit_sequence read on its own (the listed types are
  -- joined to it after, so no plan reads a type's whole history), and their bodies in one read.
  WITH batch AS MATERIALIZED (
    SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type,
           es.origin_service_id AS from_origin, es.flags,
           es.origin_commit_sequence AS origin_sequence, __DIGEST_ELIGIBLE_V2__(es) AS digested, es.commit_sequence
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence > p_after
      AND es.commit_sequence <= p_through
      AND es.origin_service_id IS NOT NULL
  ),
  listed AS MATERIALIZED (
    SELECT b.event_id, b.stream_id, b.tenant_scope, b.event_type, b.from_origin, t.owner_id AS type_owner, b.flags,
           b.origin_sequence, b.digested, b.commit_sequence
    FROM batch b
    JOIN unnest(p_event_types, p_owner_ids) AS t(event_type, owner_id) ON t.event_type = b.event_type
  ),
  bodies AS MATERIALIZED (
    SELECT eb.event_id, eb.metadata
    FROM __SCHEMA__.wh_event_body eb
    WHERE eb.event_id = ANY(ARRAY(SELECT l.event_id FROM listed l))
  )
  SELECT array_agg(l.event_id ORDER BY l.commit_sequence), array_agg(l.stream_id ORDER BY l.commit_sequence),
         array_agg(l.tenant_scope ORDER BY l.commit_sequence), array_agg(l.event_type ORDER BY l.commit_sequence),
         array_agg(l.from_origin ORDER BY l.commit_sequence), array_agg(l.type_owner ORDER BY l.commit_sequence),
         array_agg(l.flags ORDER BY l.commit_sequence), array_agg(l.origin_sequence ORDER BY l.commit_sequence),
         array_agg(l.digested ORDER BY l.commit_sequence), array_agg(l.commit_sequence ORDER BY l.commit_sequence),
         array_agg(bd.metadata ORDER BY l.commit_sequence)
    INTO v_batch_ids, v_batch_streams, v_batch_tenants, v_batch_types, v_batch_from, v_batch_type_owners, v_batch_flags,
         v_batch_sequences, v_batch_digested, v_batch_commits, v_batch_metadata
  FROM listed l
  LEFT JOIN bodies bd ON bd.event_id = l.event_id;

  -- The batch's rows to move, held in parallel arrays rather than a temp table: no catalog churn per call.
  SELECT array_agg(c.event_id ORDER BY c.commit_sequence), array_agg(c.stream_id ORDER BY c.commit_sequence),
         array_agg(c.tenant_scope ORDER BY c.commit_sequence), array_agg(c.event_type ORDER BY c.commit_sequence),
         array_agg(c.from_origin ORDER BY c.commit_sequence), array_agg(c.owner_id ORDER BY c.commit_sequence),
         array_agg(c.origin_sequence ORDER BY c.commit_sequence), array_agg(c.digested ORDER BY c.commit_sequence),
         array_agg(c.mark ORDER BY c.commit_sequence)
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_owners, v_sequences, v_digested, v_marks
  FROM (
    SELECT r.event_id, r.stream_id, r.tenant_scope, r.event_type, r.from_origin, COALESCE(fh.origin_service_id, r.type_owner) AS owner_id,
           r.origin_sequence, r.digested, r.commit_sequence,
           -- 985: a fan-out child that moves on its first hop's word is marked, so the word outlives the move.
           (fh.origin_service_id IS NOT NULL AND COALESCE(r.flags, 0) & 4 <> 0) AS mark
    FROM unnest(v_batch_ids, v_batch_streams, v_batch_tenants, v_batch_types, v_batch_from, v_batch_type_owners, v_batch_flags,
                v_batch_sequences, v_batch_digested, v_batch_commits)
      AS r(event_id, stream_id, tenant_scope, event_type, from_origin, type_owner, flags, origin_sequence, digested, commit_sequence)
    -- 983 (#2867): the first hop's known origin wins; the type's owner is only the fallback. 1325: every row's at once.
    LEFT JOIN __SCHEMA__._wh_first_hop_known_origins(v_batch_ids, v_batch_metadata, v_batch_flags, v_batch_from) fh
      ON fh.event_id = r.event_id
  ) c
  WHERE c.from_origin <> c.owner_id
    AND c.owner_id IS DISTINCT FROM v_local_service_id;

  IF v_ids IS NULL THEN
    RETURN QUERY SELECT true, NULL::text, NULL::uuid, NULL::uuid, 0;
    RETURN;
  END IF;

  -- 985: the move and its bookkeeping, through the one helper the disowned return shares.
  PERFORM __SCHEMA__._wh_integrity_move_origins(v_ids, v_streams, v_tenants, v_types, v_from, v_owners, v_sequences, v_digested,
                                                v_marks);

  RETURN QUERY
  SELECT true, m.event_type, m.from_origin, m.owner_id, COUNT(*)::int
  FROM unnest(v_types, v_from, v_owners) AS m(event_type, from_origin, owner_id)
  GROUP BY m.event_type, m.from_origin, m.owner_id
  ORDER BY m.event_type, m.from_origin, m.owner_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_correct_origins(BIGINT, BIGINT, TEXT[], UUID[]) IS
  '346 (#2116), 983, 985 (#2867): corrects one walk batch. A row of a listed type takes the known origin its first hop '
  'names (_wh_first_hop_known_origin), else the listed owner, when that is neither its current origin nor this service, '
  'with no origin sequence, through _wh_integrity_move_origins; a fan-out child moved on its first hop is marked 512. '
  'Never deletes an event. Returns per (type, old origin, new origin) the rows moved, and whether the cursor advanced. '
  '1325 (#3087): the batch is read once, a commit-sequence range, and its first hops together '
  '(_wh_first_hop_known_origins).';
