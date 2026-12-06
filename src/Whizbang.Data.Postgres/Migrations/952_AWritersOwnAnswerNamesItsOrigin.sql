-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 952_AWritersOwnAnswerNamesItsOrigin.sql
-- Date: 2026-12-06
-- Description: A child a service shipped in a redelivery answer about its own events keeps that service as its origin, and
--              rows the old rule moved to the type's owner go back to it (#2867).
--
--              950 let a stored event's first hop name its origin, except for a redelivery child: its first hop is the
--              bundle's lineage hop, which names whoever answered, and before #2032 an answering service could ship events
--              it had only received (a relay). So a child a writer shipped in an answer about its own events still followed
--              ownership, and the old rule had moved such children to the owner, which answers "unknown" for them.
--
--              What a stored row cannot say: whether the bundle that brought it was answered by the event's writer. The
--              row keeps only the lineage hop (the answerer's name) and the bundle's origin; the bundle, and whether its
--              answerer selected only what it wrote, are gone. A relay's answer and a writer's answer leave identical rows.
--              Two things settle it from here on:
--
--                new rows         every answer since #2032 selects only events the answering service wrote, and says so:
--                                 the bundle carries AnsweredByWriter, and the receiver stores each of its children with
--                                 EventFlags.AnsweredByWriter (512). _wh_first_hop_known_origin counts such a child's
--                                 first hop like any writer's.
--                existing rows    the owner's answer settles it. A relay shipped events their owner wrote, so the owner
--                                 answers them with a position; an owner that answers "unknown" disowns the row, and the
--                                 service the lineage hop names is the only one left that can have written it.
--                                 _wh_first_hop_known_origin counts a fan-out child's first hop when its current origin
--                                 answered it unknown (wh_origin_position_unknown), and a row moved on that word is
--                                 marked 512, so the word outlives the move (which forgets the unknown answer).
--
--                _wh_first_hop_known_origin  takes the row's current origin (p_origin) for the disowned case.
--                _wh_integrity_move_origins  (new, internal): the move and its bookkeeping, as 950's correction did it
--                                 inline: the streams' append locks, origin set and origin position cleared (marked rows
--                                 take 512), the digests moved through the one fold helper (emptied buckets removed), the
--                                 old origin's sealed epochs refolded, both lanes' ledger buckets re-armed.
--                wh_integrity_correct_origins  copied whole from 950: the move is the helper's, and a fan-out child moved
--                                 on its first hop is marked.
--                wh_first_hop_origins  copied whole from 950, passing the row's origin.
--                wh_integrity_return_disowned (new): the answer path's call. Of the events an origin just answered
--                                 unknown, each held under it without a position whose first hop now names another known
--                                 origin goes to that origin, with no position, through the helper.
--                the re-walk      once more (marker origin_correction_disowned_rewalked), so rows already answered unknown
--                                 by their owner go back to the service that answered them.
--
--              A row an owner disowns because it no longer holds it (purged, or archived without a position) moves to the
--              answerer too; that answerer then answers it as it can, and an event no one places is resolved as any other
--              (910).
--
--              Number 952: reserved for this change (950 to 955).
--
-- Reversal: reversible (the functions go back to their definitions in 950, the new ones go; rows already returned and
--           their marks stay)
-- Dependencies: 561 (wh_origin_position_unknown), 950 (the three functions, copied with the delta above)
-- Objects: _wh_first_hop_known_origin, _wh_integrity_move_origins, wh_first_hop_origins, wh_integrity_correct_origins,
--          wh_integrity_return_disowned
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_first_hop_known_origin');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ACarriedFanOutChild_FollowsTheOwner_ADerivedOneItsFirstHopAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ANameTwoKnownOriginsShare_FallsBackToTheOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:Correct_AChildAWriterAnsweredAbout_KeepsTheWriterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:Correct_AChildItsOwnerDisowned_GoesToTheServiceThatAnsweredIt_MarkedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_first_hop_known_origin(p_event_id UUID, p_metadata JSONB, p_flags INTEGER, p_origin UUID)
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
     -- 952: a writer's own answer (or a row already moved on its first hop's word)
     OR COALESCE(p_flags, 0) & 512 <> 0
     OR (left(f.id, 13) = left(f.causation, 13)
         AND substr(f.id, 16, 3) = substr(f.causation, 16, 3)
         AND substr(f.id, 21, 3) = substr(f.causation, 21, 3))
     -- 952: its current origin disowned it
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                WHERE u.event_id = p_event_id AND u.origin_service_id = p_origin);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_first_hop_known_origin(UUID, JSONB, INTEGER, UUID) IS
  '950, 952 (#2867): the known origin (wh_integrity_known_origins, wh_integrity_domain_claims) a stored event''s first '
  'hop names, matched without case; NULL when none or two do. A fan-out child whose id its bundle carried counts only when '
  'its writer answered it (flag 512) or its current origin p_origin answered it unknown.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_move_origins');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:Correct_ARowMovedToTheOwner_ReturnsToTheWriterItsFirstHopNames_AndForgetsTheOwnersUnknownAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:ReturnDisowned_MovesWhatTheOwnerDisowned_ToItsAnswerer_AndNothingElseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_move_origins(
  p_ids UUID[],
  p_streams UUID[],
  p_tenants TEXT[],
  p_types TEXT[],
  p_from UUID[],
  p_to UUID[],
  p_sequences BIGINT[],
  p_digested BOOLEAN[],
  p_marks BOOLEAN[]
) RETURNS VOID AS $$
DECLARE
  r_epoch RECORD;
BEGIN
  -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
  FROM (SELECT DISTINCT u.sid FROM unnest(p_streams) AS u(sid) ORDER BY 1) s;

  -- 952 (#2867): a fan-out child moved on its first hop's word keeps the mark (AnsweredByWriter, 512), so that word
  -- still counts once the move has forgotten the disowning answer.
  UPDATE __SCHEMA__.wh_event_store es
  SET origin_service_id = m.owner_id, origin_commit_sequence = NULL,
      flags = CASE WHEN m.mark THEN COALESCE(es.flags, 0) | 512 ELSE es.flags END
  FROM unnest(p_ids, p_to, p_marks) AS m(event_id, owner_id, mark)
  WHERE es.event_id = m.event_id;

  -- Digests: every lane leaves the wrong origin's bucket and joins the owner's, through the one fold helper.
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
    array_agg(m.owner_id), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
    array_agg(m.event_id), 'fold', now())
  FROM unnest(p_ids, p_streams, p_tenants, p_types, p_to, p_digested)
    AS m(event_id, stream_id, tenant_scope, event_type, owner_id, digested)
  WHERE m.digested;

  -- The wrong origin's sealed epochs that held a moved event, each once, by its old origin sequence. The owner's lane
  -- holds the moved events without a sequence, so none of its epochs changed.
  FOR r_epoch IN
    SELECT DISTINCT m.from_origin AS lane, m.origin_sequence / f.epoch_width AS epoch, f.epoch_width AS width
    FROM unnest(p_from, p_sequences, p_digested) AS m(from_origin, origin_sequence, digested)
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
    FROM unnest(p_to, p_tenants, p_types, p_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, m.stream_id
    FROM unnest(p_from, p_tenants, p_types, p_streams) AS m(lane, tenant_scope, event_type, stream_id)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(p_to, p_tenants, p_types) AS m(lane, tenant_scope, event_type)
    UNION
    SELECT m.lane, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
    FROM unnest(p_from, p_tenants, p_types) AS m(lane, tenant_scope, event_type)
  ) k(lane, tenant_scope, event_type, stream_id)
  WHERE l.origin_service_id = k.lane AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type AND l.stream_id = k.stream_id;
END;
$$ LANGUAGE plpgsql;

-- ── wh_integrity_correct_origins: last word 950, copied whole; 952 moves through the helper and marks fan-out children ──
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
           -- 952: a fan-out child that moves on its first hop's word is marked, so the word outlives the move.
           (r.first_hop IS NOT NULL AND COALESCE(r.flags, 0) & 4 <> 0) AS mark
    FROM (
      -- 950 (#2867): the first hop's known origin wins; the type's owner is only the fallback.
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

  -- 952: the move and its bookkeeping, through the one helper the disowned return shares.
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
  '346 (#2116), 950, 952 (#2867): corrects one walk batch. A row of a listed type takes the known origin its first hop '
  'names (_wh_first_hop_known_origin), else the listed owner, when that is neither its current origin nor this service, '
  'with no origin sequence, through _wh_integrity_move_origins; a fan-out child moved on its first hop is marked 512. '
  'Never deletes an event. Returns per (type, old origin, new origin) the rows moved, and whether the cursor advanced.';

-- ── wh_first_hop_origins: last word 950, copied whole; 952 passes the row's origin ──
SELECT __SCHEMA__.drop_all_overloads('wh_first_hop_origins');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_NameTheKnownOriginOfEachHeldEvent_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginFirstHopCorrectionSqlTests.cs:FirstHopOrigins_ThroughTheCoordinator_AnswerTheHeldEventsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_first_hop_origins(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, origin_service_id UUID) AS $$
  SELECT x.event_id, x.origin_service_id
  FROM (
    SELECT es.event_id,
           __SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags, es.origin_service_id) AS origin_service_id
    FROM (SELECT DISTINCT u.eid FROM unnest(p_event_ids) AS u(eid)) u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
  ) x
  WHERE x.origin_service_id IS NOT NULL
  ORDER BY x.event_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_first_hop_origins(UUID[]) IS
  '950, 952 (#2867): of the given events, each one held here whose first hop names a known origin, with that origin '
  '(_wh_first_hop_known_origin). The redelivery receive path reads it once per bundle.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The answer path: of the events p_origin just answered unknown, each held under it without a position whose first hop
-- now names another known origin goes there. Primary-key probes of the named events only.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_return_disowned');
-- <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:ReturnDisowned_MovesWhatTheOwnerDisowned_ToItsAnswerer_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WriterAnsweredOriginSqlTests.cs:TheAnswerReceptor_ReturnsWhatTheOriginDisowned_ToItsAnswererAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_return_disowned(p_origin UUID, p_event_ids UUID[])
RETURNS TABLE(event_id UUID, to_origin UUID) AS $$
#variable_conflict use_column
DECLARE
  v_local_service_id UUID;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_to UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  v_marks BOOLEAN[];
BEGIN
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  SELECT array_agg(c.event_id), array_agg(c.stream_id), array_agg(c.tenant_scope), array_agg(c.event_type),
         array_agg(c.from_origin), array_agg(c.to_origin), array_agg(c.origin_sequence), array_agg(c.digested),
         array_agg(c.mark)
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_to, v_sequences, v_digested, v_marks
  FROM (
    SELECT r.*
    FROM (
      SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type,
             es.origin_service_id AS from_origin,
             __SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags, es.origin_service_id) AS to_origin,
             es.origin_commit_sequence AS origin_sequence, __DIGEST_ELIGIBLE_V2__(es) AS digested,
             COALESCE(es.flags, 0) & 4 <> 0 AS mark
      FROM (SELECT DISTINCT u.eid FROM unnest(p_event_ids) AS u(eid)) u
      JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.eid
      LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
      WHERE es.origin_service_id = p_origin
        AND es.origin_commit_sequence IS NULL
    ) r
    WHERE r.to_origin IS NOT NULL
      AND r.to_origin <> r.from_origin
      AND r.to_origin IS DISTINCT FROM v_local_service_id
    ORDER BY r.event_id
  ) c;

  IF v_ids IS NULL THEN
    RETURN;
  END IF;

  PERFORM __SCHEMA__._wh_integrity_move_origins(v_ids, v_streams, v_tenants, v_types, v_from, v_to, v_sequences, v_digested,
                                                v_marks);

  RETURN QUERY SELECT m.event_id, m.to_origin FROM unnest(v_ids, v_to) AS m(event_id, to_origin) ORDER BY m.event_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_return_disowned(UUID, UUID[]) IS
  '952 (#2867): of the events p_origin just answered unknown, each held under it without a position whose first hop now '
  'names another known origin moves there with no position (a fan-out child marked 512), through '
  '_wh_integrity_move_origins. Returns each moved event and where it went.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The re-walk, once more, gated on its own marker (rule 11 re-runs this file whenever an earlier definition re-runs).
DO $once$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'origin_correction_disowned_rewalked') THEN
    UPDATE __SCHEMA__.wh_integrity_origin_correction c
    SET through_commit_sequence = 0, updated_at = now()
    WHERE c.singleton;
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('origin_correction_disowned_rewalked', 'true', 'boolean',
            'Set when migration 952 sent the misattributed-origin correction back to the start of the store, once, so rows '
            'their owner disowned go to the service that answered them (#2867).',
            NOW(), 'migration:952_AWritersOwnAnswerNamesItsOrigin')
    ON CONFLICT (setting_key) DO NOTHING;
  END IF;
END
$once$;
