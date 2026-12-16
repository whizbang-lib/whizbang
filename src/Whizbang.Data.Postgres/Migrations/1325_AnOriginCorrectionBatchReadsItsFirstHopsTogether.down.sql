-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1325_AnOriginCorrectionBatchReadsItsFirstHopsTogether.sql (#3087): 985's batch correction comes back,
-- and the many-row first-hop rule goes.
-- Objects: _wh_first_hop_known_origins, wh_integrity_correct_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── wh_integrity_correct_origins: last word 983, copied whole; 985 moves through the helper and marks fan-out children ──
-- <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_ARowUnderAnOriginThatDoesNotOwnItsType_TakesTheOwner_AndItsDigestMovesLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_RefoldsTheWrongOriginsSealedEpoch_AndReArmsBothLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_FromAStaleCursor_ChangesNothingAndReportsNotAdvancedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:WindowAndCorrection_UnderAGenericPlan_RangeScanTheCommitSequenceIndexAsync</tests>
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

  -- The batch's rows to move, held in parallel arrays rather than a temp table: no catalog churn per call.
  SELECT array_agg(c.event_id), array_agg(c.stream_id), array_agg(c.tenant_scope), array_agg(c.event_type),
         array_agg(c.from_origin), array_agg(c.owner_id), array_agg(c.origin_sequence), array_agg(c.digested), array_agg(c.mark)
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_owners, v_sequences, v_digested, v_marks
  FROM (
    SELECT r.event_id, r.stream_id, r.tenant_scope, r.event_type, r.from_origin, COALESCE(r.first_hop, r.type_owner) AS owner_id,
           r.origin_sequence, r.digested, r.commit_sequence,
           -- 985: a fan-out child that moves on its first hop's word is marked, so the word outlives the move.
           (r.first_hop IS NOT NULL AND COALESCE(r.flags, 0) & 4 <> 0) AS mark
    FROM (
      -- 983 (#2867): the first hop's known origin wins; the type's owner is only the fallback.
      SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type,
             es.origin_service_id AS from_origin,
             __SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags, es.origin_service_id) AS first_hop,
             t.owner_id AS type_owner, es.flags,
             es.origin_commit_sequence AS origin_sequence, __DIGEST_ELIGIBLE_V2__(es) AS digested, es.commit_sequence
      FROM __SCHEMA__.wh_event_store es
      JOIN unnest(p_event_types, p_owner_ids) AS t(event_type, owner_id) ON t.event_type = es.event_type
      LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.commit_sequence > p_after
        AND es.commit_sequence <= p_through
        AND es.origin_service_id IS NOT NULL
    ) r
    WHERE r.from_origin <> COALESCE(r.first_hop, r.type_owner)
      AND COALESCE(r.first_hop, r.type_owner) IS DISTINCT FROM v_local_service_id
    ORDER BY r.commit_sequence
  ) c;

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
  'Never deletes an event. Returns per (type, old origin, new origin) the rows moved, and whether the cursor advanced.';

SELECT __SCHEMA__.drop_all_overloads('_wh_first_hop_known_origins');
