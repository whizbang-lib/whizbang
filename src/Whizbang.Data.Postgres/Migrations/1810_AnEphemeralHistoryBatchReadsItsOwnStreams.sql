-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1810_AnEphemeralHistoryBatchReadsItsOwnStreams.sql
-- Date: 2026-12-28
-- Description: A batch of the ephemeral history walk reads its own streams, whatever the size of the store (#3377).
--
--              A batch works on the streams of its window (up to 5,000), and several of its statements handed those streams
--              to the planner as an array to filter or join wh_event_store by. On a store of millions of events the distinct
--              count of stream_id is an estimate from a sample, so the planner takes each stream to hold many events, and one
--              pass over the whole store looks cheaper than the streams' lookups. The batch then cost the size of the store,
--              ran past the command timeout, rolled back, and was asked for again in the next cycle.
--
--              Each such read is now one index lookup per stream, a LATERAL subquery OFFSET 0 keeps the planner from
--              folding back into a join. What each function answers and writes is unchanged.
--
--                _wh_reclassify_ephemeral_events  1252's whole: the read of the events to stamp.
--                _wh_ephemeral_stream_verdicts    397's whole: the read of the types each stream holds (run twice a batch
--                                                 when the blocker report is on).
--                _wh_stream_lifecycle_settle      443's whole: the check that a stream still holds a counted event, and the
--                                                 recount of its bytes, which read wh_event_body whole too.
--
--              The batch's other statements read by event id, by the type's own index or by the digest table's stream index
--              and stay as they are (_wh_record_ephemeral_blockers, _wh_fold_stream_digests, the digest cleanup).
--
--              Cost: one lookup in the stream's index per stream of the batch and statement, and one in wh_event_body's
--              primary key per event of the batch's streams. None of the three is on the emit path.
--
--              Rolling deploys: the signatures, the answers and the locks are the same, so instances of either release may
--              call them.
--
-- Reversal: reversible (the down file restores the three functions' previous definitions)
-- Dependencies: 1252 (_wh_reclassify_ephemeral_events), 397 (_wh_ephemeral_stream_verdicts), 443
--               (_wh_stream_lifecycle_settle), each copied whole with the change above
-- Objects: _wh_ephemeral_stream_verdicts, _wh_reclassify_ephemeral_events, _wh_stream_lifecycle_settle
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ===========================================================================================
-- _wh_ephemeral_stream_verdicts: 397's, copied whole; 1810 looks each stream up by its index
-- ===========================================================================================

-- <docs>fundamentals/events/ephemeral-events#a-stream-becomes-ephemeral-whole</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:OneWalk_ConvertsEveryDeclaredEphemeralTypeInTheStream_Together_AndTheDigestsEqualARecountAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:AStreamHoldingAGenuinelyDurableType_IsRefusedWhole_AndTheReportNamesOnlyThatTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:AReleaseOfTheOtherDeclaredType_AppliesInTheStreamsItIsIn_ToTheFirstWalkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:AnAllowedDurableType_ThatOnlyOneDeclaredTypeIsPairedWith_RefusesTheStream_AndIsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:AnAllowedDurableType_PairedWithEveryDeclaredTypeInTheStream_StaysDurable_AndTheRestConvertAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralHistoryReclassifyPlanSqlTests.cs:ABatch_ReadsItsOwnStreams_NeverTheWholeStoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_ephemeral_stream_verdicts(
  p_stream_ids UUID[],
  p_names TEXT[],
  p_released TEXT[] DEFAULT NULL,
  p_allowed TEXT[] DEFAULT NULL,
  p_declared TEXT[] DEFAULT NULL,
  p_rule_owner TEXT[] DEFAULT NULL,
  p_rule_kind TEXT[] DEFAULT NULL,
  p_rule_type TEXT[] DEFAULT NULL
)
RETURNS TABLE(stream_id UUID, event_type TEXT, verdict TEXT)
LANGUAGE plpgsql
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;
  v_names TEXT[] := COALESCE(p_names, ARRAY[]::TEXT[]);
  v_declared TEXT[];
BEGIN
  IF cardinality(COALESCE(p_stream_ids, ARRAY[]::UUID[])) = 0 OR cardinality(v_names) = 0 THEN
    RETURN;
  END IF;

  -- The other declared-ephemeral types' names; a name of the walked type is the walked type.
  SELECT COALESCE(array_agg(DISTINCT t), ARRAY[]::TEXT[]) INTO v_declared
  FROM unnest(COALESCE(p_declared, ARRAY[]::TEXT[])) AS t
  WHERE t IS NOT NULL AND NOT (t = ANY(v_names));

  RETURN QUERY
  WITH present AS (
    -- Each Sourced type each stream holds: one index lookup per stream. OFFSET 0 keeps the lookup per stream: without it
    -- the planner may read the whole store once instead (1810, #3377).
    SELECT DISTINCT s.sid AS stream_id, e.event_type
    FROM unnest(p_stream_ids) AS s(sid)
    CROSS JOIN LATERAL (
      SELECT es.event_type::TEXT AS event_type
      FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = s.sid
        AND (es.flags & c_flag_ephemeral) = 0
      OFFSET 0
    ) e
  ),
  -- Every declared type's rules, by each of its stored names: the walked type's released and allowed types for each of
  -- its names, and the other declared types' rules as given.
  rule AS (
    SELECT n AS owner, 'released'::TEXT AS kind, r AS rule_type
    FROM unnest(v_names) AS n CROSS JOIN unnest(COALESCE(p_released, ARRAY[]::TEXT[])) AS r
    WHERE r IS NOT NULL
    UNION
    SELECT n, 'allowed', a
    FROM unnest(v_names) AS n CROSS JOIN unnest(COALESCE(p_allowed, ARRAY[]::TEXT[])) AS a
    WHERE a IS NOT NULL
    UNION
    SELECT x.o, x.k, x.t
    FROM unnest(COALESCE(p_rule_owner, ARRAY[]::TEXT[]), COALESCE(p_rule_kind, ARRAY[]::TEXT[]), COALESCE(p_rule_type, ARRAY[]::TEXT[])) AS x(o, k, t)
    WHERE x.o = ANY(v_declared) AND x.k IN ('released', 'allowed') AND x.t IS NOT NULL
  ),
  -- The declared types each stream holds: the ones whose rules judge its other types.
  holder AS (
    SELECT p.stream_id, p.event_type
    FROM present p
    WHERE p.event_type = ANY(v_names) OR p.event_type = ANY(v_declared)
  )
  SELECT p.stream_id,
         p.event_type,
         CASE
           WHEN p.event_type = ANY(v_names) THEN 'walked'
           WHEN p.event_type = ANY(v_declared) THEN 'declared'
           -- Released for any declared type the stream holds: the release applies in that type's streams.
           WHEN EXISTS (
             SELECT 1 FROM holder h JOIN rule r ON r.owner = h.event_type
             WHERE h.stream_id = p.stream_id AND r.kind = 'released' AND r.rule_type = p.event_type
           ) THEN 'released'
           -- Allowed with every declared type the stream holds: kept, and no declared type is left beside a Sourced type
           -- it is not paired with.
           WHEN EXISTS (SELECT 1 FROM holder h WHERE h.stream_id = p.stream_id)
            AND NOT EXISTS (
             SELECT 1 FROM holder h
             WHERE h.stream_id = p.stream_id
               AND NOT EXISTS (
                 SELECT 1 FROM rule r
                 WHERE r.owner = h.event_type AND r.kind = 'allowed' AND r.rule_type = p.event_type)
           ) THEN 'allowed'
           ELSE 'blocking'
         END::TEXT
  FROM present p;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_ephemeral_stream_verdicts(UUID[], TEXT[], TEXT[], TEXT[], TEXT[], TEXT[], TEXT[], TEXT[]) IS
  'Issue #2278: judges each Sourced type each given stream holds, for the ephemeral history walk of the type stored under '
  'p_names: walked (a name of it), declared (a name of another declared-ephemeral type, p_declared), released (released '
  'for a declared type the stream holds), allowed (allowed with every declared type the stream holds; it stays Sourced) '
  'or blocking. p_released and p_allowed are the walked type''s rules; the other declared types'' are the parallel '
  'arrays p_rule_owner (a stored name), p_rule_kind (released or allowed) and p_rule_type. A stream with no blocking '
  'type converts whole. Read by _wh_reclassify_ephemeral_events and _wh_record_ephemeral_blockers.';

-- ===========================================================================================
-- _wh_reclassify_ephemeral_events: 1252's, copied whole; 1810 looks each stream up by its index
-- ===========================================================================================

SELECT __SCHEMA__.drop_all_overloads('_wh_reclassify_ephemeral_events');
-- <docs>fundamentals/events/ephemeral-events#making-an-existing-type-ephemeral</docs>
-- <docs>fundamentals/events/ephemeral-events#what-holds-ephemeral-history-back</docs>
-- <docs>fundamentals/events/ephemeral-events#allowing-mixed-streams</docs>
-- <docs>fundamentals/events/ephemeral-events#a-stream-becomes-ephemeral-whole</docs>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralHistoryReclassifySqlTests.cs:Reclassify_AMixedStream_IsReportedAndLeftUntouched_AndTheDigestsEqualARecountAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReclassifySqlTests.cs:Reclassify_MixedStream_SkipsAndReportsBlocked_ButReclassifiesCleanStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralBlockerReportSqlTests.cs:Release_StampsTheBlockingEvents_OnlyInStreamsHoldingTheEphemeralType_AndTheDigestsEqualARecountAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralBlockerReportSqlTests.cs:NoRelease_NoDurableEventChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralBlockerReportSqlTests.cs:Release_AStreamStillHeldByAnUnreleasedType_IsLeftWhole_AndReportedForThatTypeOnlyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedStreamAllowanceSqlTests.cs:Reclassify_AnAllowedPair_ReclassifiesTheEphemeralEvents_KeepsTheDurable_AndTheDigestsEqualARecountAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestWritersTests.cs:ReclassifyEphemeral_SubtractsEveryLaneOfTheReclassifiedEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:OneWalk_ConvertsEveryDeclaredEphemeralTypeInTheStream_Together_AndTheDigestsEqualARecountAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralStreamByStreamSqlTests.cs:AnAllowedDurableType_PairedWithEveryDeclaredTypeInTheStream_StaysDurable_AndTheRestConvertAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:Reclassification_RecordsOnlyTheTypesItReclassified_AboveTheSealedEndTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRewriteTests.cs:ReclassifyingATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralHistoryReclassifyPlanSqlTests.cs:ABatch_ReadsItsOwnStreams_NeverTheWholeStoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_reclassify_ephemeral_events(
  p_names TEXT[],
  p_event_ids UUID[],
  p_released TEXT[] DEFAULT NULL,
  p_allowed TEXT[] DEFAULT NULL,
  p_declared TEXT[] DEFAULT NULL,
  p_rule_owner TEXT[] DEFAULT NULL,
  p_rule_kind TEXT[] DEFAULT NULL,
  p_rule_type TEXT[] DEFAULT NULL
)
RETURNS TABLE(
  events_reclassified BIGINT,
  streams_reclassified BIGINT,
  events_blocked BIGINT,
  streams_blocked BIGINT,
  events_released BIGINT,
  events_declared BIGINT
) AS $$
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_streams UUID[];
  v_refused UUID[];
  v_stream_ids UUID[];
  v_types TEXT[];
  v_verdicts TEXT[];
  v_ids UUID[];
  v_events BIGINT := 0;
  v_streams_done BIGINT := 0;
  v_released_events BIGINT := 0;
  v_declared_events BIGINT := 0;
  v_blocked_events BIGINT := 0;
  v_blocked_streams BIGINT := 0;
  v_touched UUID[];
  v_touched_types TEXT[];
  v_lanes UUID[];
  v_mins BIGINT[];
  v_maxs BIGINT[];
  v_i INTEGER;
  v_rewritten_types TEXT[];
BEGIN
  IF cardinality(COALESCE(p_names, ARRAY[]::TEXT[])) = 0 OR cardinality(COALESCE(p_event_ids, ARRAY[]::UUID[])) = 0 THEN
    RETURN QUERY SELECT 0::BIGINT, 0::BIGINT, 0::BIGINT, 0::BIGINT, 0::BIGINT, 0::BIGINT;
    RETURN;
  END IF;

  -- The streams of the given Sourced events of the names: the candidates.
  SELECT array_agg(DISTINCT es.stream_id) INTO v_streams
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.event_type = ANY(p_names)
    -- not the digest rule: the events still Sourced
    AND (es.flags & c_flag_ephemeral) = 0;

  -- 397 (#2278): each candidate stream judged once, by every Sourced type it holds. A stream holding a blocking type is
  -- refused whole; in every other stream the walked, declared and released types are stamped, and the allowed stay.
  SELECT COALESCE(array_agg(DISTINCT v.stream_id) FILTER (WHERE v.verdict = 'blocking'), ARRAY[]::UUID[]),
         array_agg(v.stream_id) FILTER (WHERE v.verdict IN ('walked', 'declared', 'released')),
         array_agg(v.event_type) FILTER (WHERE v.verdict IN ('walked', 'declared', 'released')),
         array_agg(v.verdict) FILTER (WHERE v.verdict IN ('walked', 'declared', 'released'))
  INTO v_refused, v_stream_ids, v_types, v_verdicts
  FROM __SCHEMA__._wh_ephemeral_stream_verdicts(
    v_streams, p_names, p_released, p_allowed, p_declared, p_rule_owner, p_rule_kind, p_rule_type) v;

  -- The given Sourced events whose stream would become MIXED, left Sourced and reported here.
  SELECT COUNT(*), COUNT(DISTINCT es.stream_id) INTO v_blocked_events, v_blocked_streams
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.event_type = ANY(p_names)
    -- not the digest rule: the events still Sourced
    AND (es.flags & c_flag_ephemeral) = 0
    AND es.stream_id = ANY(v_refused);

  -- Every Sourced event of a stamped type in the streams that convert: the whole stream, never part of it. One index
  -- lookup per stream; OFFSET 0 keeps it so: without it the planner may read and sort the whole store (1810, #3377).
  SELECT array_agg(e.event_id) INTO v_ids
  FROM unnest(v_stream_ids, v_types) AS c(sid, event_type)
  CROSS JOIN LATERAL (
    SELECT es.event_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = c.sid AND es.event_type = c.event_type
      -- not the digest rule: the events still Sourced
      AND (es.flags & c_flag_ephemeral) = 0
    OFFSET 0
  ) e
  WHERE NOT (c.sid = ANY(v_refused));
  v_ids := COALESCE(v_ids, ARRAY[]::UUID[]);

  -- Migration 093 (#80-F): capture, per lane, the sequence range of the fold-relevant rows the stamp below will remove
  -- from the fold, evaluated BEFORE it.
  SELECT array_agg(t.lane), array_agg(t.mn), array_agg(t.mx)
  INTO v_lanes, v_mins, v_maxs
  FROM (
    SELECT COALESCE(es.origin_service_id, c_zero) AS lane,
           MIN(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mn,
           MAX(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mx
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids)
      AND __DIGEST_ELIGIBLE_V2__(es)
    GROUP BY 1
  ) t
  WHERE t.mn IS NOT NULL;

  -- Full split (078): bodies live in wh_event_body from birth for both classes, so reclassification is a flags stamp.
  WITH reclassified AS (
    UPDATE __SCHEMA__.wh_event_store es
    SET flags = es.flags | c_flag_ephemeral
    WHERE es.event_id = ANY(v_ids)
      -- not the digest rule: the events still Sourced
      AND (es.flags & c_flag_ephemeral) = 0
    RETURNING es.event_id, es.stream_id, es.event_type, es.scope, es.origin_service_id, es.flags
  ),
  -- Migration 087 (A1c): the reclassified rows leave the audited digest set (flags & 8 excluded), so they are XORed
  -- back out of wh_stream_digests. 336 (#2106): every lane leaves through the one fold helper; read by the final
  -- SELECT, so it always runs.
  digest_subtract AS (
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(r.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(r.scope ->> 't', '')),
      array_agg(r.event_type), array_agg(r.stream_id), array_agg(r.event_id), 'unfold', NOW()) AS unfolded
    FROM reclassified r
    -- 453 (#2352): a reclassified row was Sourced before the stamp, so it counted exactly when the rest of the rule held:
    -- not at most once (214, #1484) and not exempt. Its flags now carry the ephemeral bit, so the digest rule would
    -- read every one as never folded.
    WHERE __INTEGRITY_COUNTED_V2__(r)
  ),
  judged AS (
    -- Each stamped row with its stream's verdict on its type (one verdict per stream and type, so one row each).
    SELECT r.stream_id, r.event_type, x.verdict
    FROM reclassified r
    JOIN unnest(v_stream_ids, v_types, v_verdicts) AS x(sid, event_type, verdict)
      ON x.sid = r.stream_id AND x.event_type = r.event_type
  )
  SELECT COUNT(*) FILTER (WHERE j.verdict = 'walked'),
         COUNT(DISTINCT j.stream_id) FILTER (WHERE j.verdict = 'walked'),
         COUNT(*) FILTER (WHERE j.verdict = 'released'),
         COUNT(*) FILTER (WHERE j.verdict = 'declared'),
         array_agg(DISTINCT j.stream_id),
         array_agg(DISTINCT j.event_type)
  INTO v_events, v_streams_done, v_released_events, v_declared_events, v_touched, v_touched_types
  FROM judged j CROSS JOIN digest_subtract;

  -- Migration 087: drop the buckets the subtraction emptied, in the streams it touched (a separate statement, so it sees
  -- the subtraction).
  IF v_touched IS NOT NULL THEN
    DELETE FROM __SCHEMA__.wh_stream_digests d
    WHERE d.stream_id = ANY(v_touched) AND d.event_type = ANY(v_touched_types) AND d.event_count <= 0;
  END IF;

  -- Migration 093 (#80-F): refold the sealed epochs the reclassification touched, then bump the generation once.
  -- 1252 (#3046): the part above the sealed end is recorded for the types this changed: those it stamped, and those that
  -- share a superseding key with them.
  IF v_lanes IS NOT NULL AND v_events + v_released_events + v_declared_events > 0 THEN
    v_rewritten_types := __SCHEMA__._wh_rewritten_types_of(v_ids);
    FOR v_i IN 1 .. array_length(v_lanes, 1) LOOP
      PERFORM __SCHEMA__._wh_refold_epochs_covering_types(v_lanes[v_i], v_mins[v_i], v_maxs[v_i], v_rewritten_types);
    END LOOP;
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;

  RETURN QUERY SELECT v_events, v_streams_done, v_blocked_events, v_blocked_streams, v_released_events, v_declared_events;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_reclassify_ephemeral_events(TEXT[], UUID[], TEXT[], TEXT[], TEXT[], TEXT[], TEXT[], TEXT[]) IS
  'Issue #2206: stamps EventFlags.Ephemeral on the Sourced history of the named types, subtracts it from the stream '
  'digests through _wh_fold_stream_digests, drops the buckets that emptied, refolds the sealed epochs it was in and '
  'bumps the origin generation (093). 397 (#2278): stream by stream. Each stream of the given events is judged by '
  '_wh_ephemeral_stream_verdicts; a stream holding a blocking type is left whole and its given events reported '
  '(events_blocked); every other stream is converted whole: every Sourced event in it of the names, of another '
  'declared-ephemeral type (p_declared, events_declared) or of a type released for one of them (events_released). The '
  'allowed types stay Sourced. The one body behind reclassify_events_ephemeral and the batched history walk.';

-- ===========================================================================================
-- _wh_stream_lifecycle_settle: 443's, copied whole; 1810 looks each stream up by its index
-- ===========================================================================================

-- <docs>fundamentals/events/stream-end-of-life#ephemeral-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamLifecycleEphemeralSqlTests.cs:Reclassifying_AStreamWhole_RemovesItsLedgerRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamLifecycleEphemeralSqlTests.cs:Release_RemovesHeldEphemeralRows_InBatches_AndRecountsAMixedStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralHistoryReclassifyPlanSqlTests.cs:ABatch_ReadsItsOwnStreams_NeverTheWholeStoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_stream_lifecycle_settle(p_streams UUID[])
RETURNS BIGINT
LANGUAGE plpgsql
AS $$
DECLARE
  -- EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  v_removed BIGINT;
BEGIN
  -- Both statements look each stream up by its index. OFFSET 0 keeps the lookup per stream: without it the planner may
  -- read the whole store once instead (1810, #3377).
  DELETE FROM __SCHEMA__.wh_stream_lifecycle l
  WHERE l.stream_id = ANY(p_streams)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = l.stream_id AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0
      OFFSET 0);
  GET DIAGNOSTICS v_removed = ROW_COUNT;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET approx_bytes = a.bytes
  FROM (
    SELECT s.sid AS stream_id,
           COALESCE(SUM(e.bytes) FILTER (WHERE e.counted), 0) AS bytes
    FROM (SELECT DISTINCT u.sid FROM unnest(p_streams) AS u(sid)) s
    CROSS JOIN LATERAL (
      SELECT COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0 AS counted, COALESCE(b.bytes, 0) AS bytes
      FROM __SCHEMA__.wh_event_store es
      LEFT JOIN LATERAL (
        SELECT COALESCE(pg_column_size(eb.event_data), 0) + COALESCE(pg_column_size(eb.metadata), 0) AS bytes
        FROM __SCHEMA__.wh_event_body eb
        WHERE eb.event_id = es.event_id
        OFFSET 0
      ) b ON TRUE
      WHERE es.stream_id = s.sid
      OFFSET 0
    ) e
    GROUP BY s.sid
    HAVING bool_or(NOT e.counted)
  ) a
  WHERE l.stream_id = a.stream_id
    AND l.approx_bytes IS DISTINCT FROM a.bytes;

  RETURN v_removed;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_stream_lifecycle_settle(UUID[]) IS
  'Issue #2328: removes the wh_stream_lifecycle row of each given stream that holds no counted event (an ephemeral '
  'stream), and recounts approx_bytes over the counted events of one that also holds uncounted ones. Returns the rows '
  'removed. The caller holds the streams'' append locks.';
