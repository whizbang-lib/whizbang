-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 950_AnEventsFirstHopNamesItsOrigin.sql
-- Date: 2026-12-05
-- Description: A received event whose first hop names a known origin keeps that origin; the owner of its type's namespace
--              is only the fallback (#2867).
--
--              The misattributed-origin correction (346, #2116) gave every row of a type another service owns to that
--              owner, with its origin position cleared, whatever the row's first hop said. A service that writes events
--              in another service's namespace therefore had every one of them taken from it: the consumer asked the
--              owner for their positions, the owner answered unknown (it never wrote them), and the walk did the same to
--              every new event the writer sent.
--
--                _wh_first_hop_known_origin (new): the known origin a stored event's first hop names. The first hop's
--                                 service is read wherever the event keeps it (_wh_first_hop_service, 594) and matched,
--                                 without case, against the origins this service knows by name (the origins it records
--                                 checkpoints from, wh_integrity_known_origins, and the owners of announced domains,
--                                 wh_integrity_domain_claims). A name two services share names none. A fan-out child
--                                 whose id was carried by its bundle rather than derived from the composite that caused
--                                 it (a redelivery child) names none either: its first hop is the bundle's lineage hop,
--                                 which names the service that answered the bundle, not the one that wrote the event, so
--                                 it is no evidence of the writer (#2116's case: a service answering with events it had
--                                 only received).
--                wh_first_hop_origins (new): the same answer for a list of held events, which the redelivery receive
--                                 path reads once per bundle: a child this service already holds under a first hop that
--                                 names a known origin keeps that origin, so its copy is reconciled under the bundle
--                                 when the bundle names that origin.
--                wh_integrity_correct_origins: copied whole from 662 with one delta: a row's target is the known origin
--                                 its first hop names, else its type's owner, and a row already under its target is left.
--                                 A row the earlier rule moved to the owner whose first hop names the writer goes back to
--                                 the writer, with no origin position (the writer's answer fills it); leaving the owner
--                                 forgets the owner's unknown answer (561's trigger), so the writer is asked.
--                the re-walk      once (marker origin_correction_first_hop_rewalked in wh_settings), the correction's
--                                 cursor goes back to the start, so the walk visits every row once more in its bounded
--                                 batches and returns the rows the earlier rule moved. Re-running the walk changes
--                                 nothing: a row at its target is never touched.
--
--              Cost: the walk reads each row of a type with a known owner once more per pass, one primary-key probe of
--              wh_event_body each (and of wh_routes or the staged form for a slim row, as 594's first-hop read does),
--              inside the existing idle-gated maintenance batches. The receive path adds one probe per child of a
--              redelivery bundle, only when this service knows an owner.
--
--              The integrity rule versions are unchanged: what a digest counts is the same; only which lane holds a
--              row changes, through the one fold helper.
--
--              Number 950: reserved for this change (950 to 955).
--
-- Reversal: reversible (the correction goes back to its last word in 662; the two new functions go; rows already
--           returned to their writer stay there, which is correct)
-- Dependencies: 325 (wh_integrity_domain_claims), 339 (wh_integrity_known_origins), 346 (the correction walk and its
--               cursor), 561 (the unknown answers and their triggers), 594 (_wh_first_hop_service), 662
--               (wh_integrity_correct_origins, copied with the delta above)
-- Objects: _wh_first_hop_known_origin, wh_first_hop_origins, wh_integrity_correct_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The known origin a stored event's first hop names, or NULL. p_flags is the row's flags: a fan-out child (NoRebroadcast,
-- 4) names its writer only when its id was derived from the composite its first hop's causation names (the id keeps the
-- composite's first 80 bits: timestamp, the counter bits and the variant's low bits, compared on the text form with the
-- version and variant characters left out).
SELECT __SCHEMA__.drop_all_overloads('_wh_first_hop_known_origin');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ACarriedFanOutChild_FollowsTheOwner_ADerivedOneItsFirstHopAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ANameTwoKnownOriginsShare_FallsBackToTheOwnerAsync</tests>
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

COMMENT ON FUNCTION __SCHEMA__._wh_first_hop_known_origin(UUID, JSONB, INTEGER) IS
  '950 (#2867): the known origin (wh_integrity_known_origins, wh_integrity_domain_claims) a stored event''s first hop '
  'names, matched without case; NULL when none or two do, and for a fan-out child whose id its bundle carried (its first '
  'hop names the service that answered the bundle, not the writer).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The receive path's question: of the given events, the held ones whose first hop names a known origin, with it.
-- Primary-key probes only.
SELECT __SCHEMA__.drop_all_overloads('wh_first_hop_origins');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_ThroughTheCoordinator_AnswerTheHeldEventsAsync</tests>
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

COMMENT ON FUNCTION __SCHEMA__.wh_first_hop_origins(UUID[]) IS
  '950 (#2867): of the given events, each one held here whose first hop names a known origin, with that origin '
  '(_wh_first_hop_known_origin). The redelivery receive path reads it once per bundle.';

-- ── wh_integrity_correct_origins: last word 662, copied whole; 950 lets the first hop's known origin win ──
-- <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_ARowUnderAnOriginThatDoesNotOwnItsType_TakesTheOwner_AndItsDigestMovesLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_LeavesTheOwnersRows_AndTypesNotListedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_RefoldsTheWrongOriginsSealedEpoch_AndReArmsBothLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Correct_FromAStaleCursor_ChangesNothingAndReportsNotAdvancedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:WindowAndCorrection_UnderAGenericPlan_RangeScanTheCommitSequenceIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ARowWhoseFirstHopNamesItsKnownOrigin_KeepsItsOriginAndPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ARowMovedToTheOwner_ReturnsToTheWriterItsFirstHopNames_AndForgetsTheOwnersUnknownAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_AFirstHopNamingAThirdKnownOrigin_TakesThatOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_AFirstHopNamingNoKnownOrigin_FallsBackToTheOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ACarriedFanOutChild_FollowsTheOwner_ADerivedOneItsFirstHopAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ACollectiveRow_FollowsTheSameRuleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Migration950_SendsTheWalkBackToTheStart_Once_AndTheStepReturnsEveryMovedRowToItsWriterAsync</tests>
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
      -- 950 (#2867): the first hop's known origin wins; the type's owner is only the fallback.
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

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_correct_origins(BIGINT, BIGINT, TEXT[], UUID[]) IS
  '346 (#2116), 950 (#2867): corrects one walk batch. A row of a listed type takes the known origin its first hop names '
  '(_wh_first_hop_known_origin), else the listed owner, when that is neither its current origin nor this service, with no '
  'origin sequence; its digest moves lanes through the shared fold, the old origin''s sealed epochs over it are refolded '
  'and both lanes'' ledger buckets re-armed. Never deletes an event. Returns per (type, old origin, new origin) the rows '
  'moved, and whether the cursor advanced.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The re-walk, once: the correction's cursor goes back to the start so the walk returns the rows the earlier rule moved.
-- Gated on a marker, not on this file's hash, because a later file redefining the correction re-runs this one (rule 11).
DO $once$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'origin_correction_first_hop_rewalked') THEN
    UPDATE __SCHEMA__.wh_integrity_origin_correction c
    SET through_commit_sequence = 0, updated_at = now()
    WHERE c.singleton;
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('origin_correction_first_hop_rewalked', 'true', 'boolean',
            'Set when migration 950 sent the misattributed-origin correction back to the start of the store, once, so rows '
            'moved to a type''s owner although their first hop named their writer go back to it (#2867).',
            NOW(), 'migration:950_AnEventsFirstHopNamesItsOrigin')
    ON CONFLICT (setting_key) DO NOTHING;
  END IF;
END
$once$;
