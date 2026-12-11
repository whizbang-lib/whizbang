-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1252_ReclassificationAndPurgeRecordTheTypesTheyChanged.sql
-- Date: 2026-12-10
-- Description: Ephemeral reclassification and the retired-type purge record their rewrite for the types they changed, not
--              for every type (#3046).
--
--              Both rewrite a range of the origin's history through _wh_refold_epochs_covering. Since 1250 the part of the
--              range in sealed epochs is recorded by each epoch's refold, for exactly the types whose bucket changed; the
--              part above the lane's sealed end, which no epoch fold describes, is recorded for the types the caller names.
--              Both named none, so that part counted for every type, and every consumer of the origin lowered its seal for
--              history of types nothing of which changed.
--
--                the types      _wh_rewritten_types_of(event ids): the types of the events, and of every event sharing a
--                               superseding key with one of them (an epoch counts a key's slot once, so moving one copy
--                               can move the slot to another type of its group).
--                reclassify     _wh_reclassify_ephemeral_events (662's whole): the types of the events it stamped, through
--                               _wh_refold_epochs_covering_types.
--                purge          wh_retire_event_types (662's whole): the retired types, and the types of the victims'
--                               superseding keys, read before the victims are deleted (the slot hand-on moves them).
--
--              Cost: one read of the stamped or retired events by id, and of their streams' rows sharing a superseding key,
--              once per call (not per lane); neither function is on the emit path.
--
--              Number 1252: 1250 to 1254 are this change's.
--
-- Reversal: reversible (the down file restores 662's two functions and drops the helper)
-- Dependencies: 662 (_wh_reclassify_ephemeral_events, wh_retire_event_types, copied with the delta above), 1250
--               (_wh_refold_epochs_covering_types)
-- Objects: _wh_rewritten_types_of, _wh_reclassify_ephemeral_events, wh_retire_event_types
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ===========================================================================================
-- The types a removal or reclassification of events changes
-- ===========================================================================================

SELECT __SCHEMA__.drop_all_overloads('_wh_rewritten_types_of');
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:TheTypesChanged_IncludeTheTypesSharingASupersedingKeyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:Reclassification_RecordsOnlyTheTypesItReclassified_AboveTheSealedEndTooAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_rewritten_types_of(p_event_ids UUID[]) RETURNS TEXT[]
LANGUAGE sql STABLE
AS $$
  SELECT COALESCE(array_agg(DISTINCT x.event_type ORDER BY x.event_type), ARRAY[]::text[])
  FROM (
    SELECT es.event_type
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids)
    UNION
    SELECT k.event_type
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_event_store k
      ON k.stream_id = es.stream_id
     AND k.supersede_key = es.supersede_key
     AND COALESCE(k.supersede_group, k.event_type) = COALESCE(es.supersede_group, es.event_type)
    WHERE es.event_id = ANY(p_event_ids) AND es.supersede_key IS NOT NULL
  ) x;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_rewritten_types_of(UUID[]) IS
  'Internal (#3046): the event types a removal or reclassification of the events changes: theirs, and those of every event sharing a superseding key with one of them.';

-- ===========================================================================================
-- _wh_reclassify_ephemeral_events: 662's, copied whole with the 1252 delta (the types it stamped)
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

  -- Every Sourced event of a stamped type in the streams that convert: the whole stream, never part of it.
  SELECT array_agg(es.event_id) INTO v_ids
  FROM unnest(v_stream_ids, v_types) AS c(sid, event_type)
  JOIN __SCHEMA__.wh_event_store es ON es.stream_id = c.sid AND es.event_type = c.event_type
  WHERE NOT (c.sid = ANY(v_refused))
    -- not the digest rule: the events still Sourced
    AND (es.flags & c_flag_ephemeral) = 0;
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

-- ===========================================================================================
-- wh_retire_event_types: 662's, copied whole with the 1252 delta (the retired types)
-- ===========================================================================================

-- <docs>fundamentals/events/retired-event-types#what-the-purge-does</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_RemovesEveryEventOfTheType_FromAMixedStream_AndTheOtherTypesStayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_UnfoldsTheTypeFromTheDigests_SoTheyEqualARecount_AndRefoldsAndBumpsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_DropsWhatACutCarriedForTheType_AndItsRemovedEpochRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_TakesTheEventsCompanionRows_AndKeepsTheirDeduplicationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_AStreamAGateHolds_WaitsWhole_AndTheOthersAreRetiredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_TakesAtMostTheBatchOfStreams_AndTheNextBatchTakesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ASupersedingType_UnfoldsEachKeysSlotOnce_AndASlotSharedWithAStayingTypeIsHandedOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_DebugMode_NoNames_OrNothingStored_ChangeNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorOnARetiredEvent_StepsBackToTheEventBeforeIt_AndTheStreamIsPurgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorWithNoEarlierEventToStepBackTo_KeepsTheStreamWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorWithOtherWorkPendingBeforeIt_KeepsTheStreamWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_TheStreamsFirstEvent_LeavesItsBusinessTimeOnTheLedgerAsync</tests>
-- <docs>resilience/stream-integrity#retired-event-types</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CleanupIntegrityMatrixTests.cs:CleanupAndIntegrity_Converge_AndAGenuineLossBesideTheCleanupIsStillRepairedAsync</tests>
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.cs:RetiredTypePurge_RecordsOnlyTheRetiredTypes_AboveTheSealedEndTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceRewriteTests.cs:RetiringATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_retire_event_types(p_names TEXT[], p_batch_streams INTEGER DEFAULT 500)
RETURNS TABLE(events_retired BIGINT, streams_retired INTEGER, streams_waiting INTEGER, status TEXT) AS $$
DECLARE
  v_debug BOOLEAN;
  v_stored TEXT[];
  v_streams UUID[];
  v_leaving UUID[];
  v_waiting UUID[];
  v_victims UUID[];
  v_done UUID[];
  v_held INTEGER := 0;
  v_lanes UUID[];
  v_mins BIGINT[];
  v_maxs BIGINT[];
  v_i INTEGER;
  v_deleted BIGINT := 0;
  v_rewritten_types TEXT[];
BEGIN
  IF COALESCE(cardinality(p_names), 0) = 0 THEN
    RETURN QUERY SELECT 0::BIGINT, 0, 0, 'ok'::TEXT;
    RETURN;
  END IF;

  -- debug_mode keeps every event for forensics, as every other reaper does.
  SELECT COALESCE(
    (SELECT s.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode'),
    FALSE
  ) INTO v_debug;
  IF v_debug THEN
    RETURN QUERY SELECT 0::BIGINT, 0, 0, 'skipped (debug_mode=true)'::TEXT;
    RETURN;
  END IF;

  SELECT array_agg(DISTINCT n.stored_name) INTO v_stored
  FROM __SCHEMA__.wh_retired_event_type_names(p_names) n
  WHERE n.stored_name IS NOT NULL;
  IF v_stored IS NULL THEN
    RETURN QUERY SELECT 0::BIGINT, 0, 0, 'ok'::TEXT;
    RETURN;
  END IF;

  -- The streams a gate holds wait whole: the stamper has not reached one of their retired events, a destruction hold
  -- is active on one, or a snapshot rests on one (a rewind restores a snapshot and moves the cursor onto its event).
  SELECT COUNT(DISTINCT g.stream_id)::INTEGER INTO v_held
  FROM __SCHEMA__.wh_event_store g
  WHERE g.event_type = ANY(v_stored)
    AND (g.commit_sequence IS NULL
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = g.event_id AND h.hold_until > NOW())
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots sn
                 WHERE sn.stream_id = g.stream_id AND sn.snapshot_event_id = g.event_id));

  -- The batch: streams holding a retired event, none of which a gate holds, in stream id order.
  SELECT array_agg(c.stream_id ORDER BY c.stream_id) INTO v_streams
  FROM (
    SELECT DISTINCT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_type = ANY(v_stored)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store g
        WHERE g.stream_id = es.stream_id
          AND g.event_type = ANY(v_stored)
          AND (g.commit_sequence IS NULL
            OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = g.event_id AND h.hold_until > NOW())
            OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots sn
                       WHERE sn.stream_id = g.stream_id AND sn.snapshot_event_id = g.event_id)))
    ORDER BY es.stream_id
    LIMIT GREATEST(p_batch_streams, 1)
  ) c;
  IF v_streams IS NULL THEN
    RETURN QUERY SELECT 0::BIGINT, 0, v_held,
      CASE WHEN v_held > 0 THEN 'waiting (' || v_held || ' streams held)' ELSE 'ok' END;
    RETURN;
  END IF;

  -- The emit chains' per-stream locks, in stream id order, so nothing is appended to, truncated from or archived out of
  -- these streams while their events are judged and removed.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || u.sid::text))
  FROM unnest(v_streams) AS u(sid)
  ORDER BY u.sid;

  SELECT array_agg(es.event_id) INTO v_leaving
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = ANY(v_streams) AND es.event_type = ANY(v_stored);

  -- A cursor resting on a retired event steps back to the stream's last event before it, which its perspective applied
  -- too: the one hand-on every removal shares (538).
  PERFORM __SCHEMA__._wh_hand_on_cursors(v_leaving, v_streams, FALSE);

  -- Read again under the locks: a stream whose retired events a gate now holds, or a cursor still rests on, waits whole.
  SELECT COALESCE(array_agg(DISTINCT es.stream_id), ARRAY[]::UUID[]) INTO v_waiting
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_leaving)
    AND (es.commit_sequence IS NULL
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = es.event_id AND h.hold_until > NOW())
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots sn
                 WHERE sn.stream_id = es.stream_id AND sn.snapshot_event_id = es.event_id)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_cursors cu
                 WHERE cu.stream_id = es.stream_id AND cu.last_event_id = es.event_id));

  SELECT array_agg(es.event_id), array_agg(DISTINCT es.stream_id) INTO v_victims, v_done
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_leaving) AND es.stream_id <> ALL(v_waiting);

  IF v_victims IS NOT NULL THEN
    -- 1252 (#3046): the types this purge changes, read before the victims go: the retired types, and those that share a
    -- superseding key with a victim (a slot is handed on to them below).
    v_rewritten_types := v_stored || __SCHEMA__._wh_rewritten_types_of(v_victims);

    -- The sequence range of the counted victims and of the retired types' removed-epoch rows, per lane, for the epoch
    -- refold after the delete (as 263). An epoch row's range is its epoch's.
    SELECT array_agg(t.lane), array_agg(t.mn), array_agg(t.mx)
    INTO v_lanes, v_mins, v_maxs
    FROM (
      SELECT r.lane, MIN(r.mn) AS mn, MAX(r.mx) AS mx
      FROM (
        SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
               CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END AS mn,
               CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END AS mx
        FROM __SCHEMA__.wh_event_store es
        WHERE es.event_id = ANY(v_victims)
          AND __DIGEST_ELIGIBLE_V2__(es)
        UNION ALL
        SELECT er.origin_service_id, er.epoch_id * __SCHEMA__._wh_epoch_width(er.origin_service_id),
               (er.epoch_id + 1) * __SCHEMA__._wh_epoch_width(er.origin_service_id) - 1
        FROM __SCHEMA__.wh_digest_epoch_removed er
        WHERE er.event_type = ANY(v_stored)
          AND er.epoch_id >= 0
      ) r
      WHERE r.mn IS NOT NULL
      GROUP BY r.lane
    ) t;

    -- Unfold the victims from their stream buckets through the one fold. A superseding copy counts as its key's slot
    -- through the key's anchor; the whole stream leaves, so each slot is unfolded once. A key whose copies of another
    -- type of its group stay keeps its slot: it is handed on to them below, not unfolded.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(es.scope ->> 't', '')),
      array_agg(es.event_type), array_agg(es.stream_id), array_agg(es.event_id), 'unfold', NOW())
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_victims)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT (es.supersede_key IS NOT NULL AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store k
        WHERE k.stream_id = es.stream_id
          AND COALESCE(k.supersede_group, k.event_type) = COALESCE(es.supersede_group, es.event_type)
          AND k.supersede_key = es.supersede_key
          AND k.event_id <> ALL(v_victims)));
    PERFORM __SCHEMA__._wh_hand_on_slots(v_victims);

    -- A retired type is counted by no digest: its buckets in these streams with no live part left go, with whatever cuts
    -- carried into them (460), and so do its removed-epoch rows. Any other bucket the unfold emptied goes too.
    DELETE FROM __SCHEMA__.wh_stream_digests d
    WHERE d.stream_id = ANY(v_done)
      AND (d.event_count <= 0
        OR (d.event_type = ANY(v_stored) AND d.event_count - COALESCE(d.carried_count, 0) <= 0));
    DELETE FROM __SCHEMA__.wh_digest_epoch_removed er WHERE er.event_type = ANY(v_stored);

    PERFORM __SCHEMA__._wh_keep_stream_start(v_victims);

    -- Each victim's companion rows go with it. Deduplication rows stay: a resend of a retired event is recognized as
    -- one, and the receive boundary turns away the type anyway.
    DELETE FROM __SCHEMA__.wh_perspective_events pe WHERE pe.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_perspective_applied pa WHERE pa.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_lifecycle_completions lc WHERE lc.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_superseded_events q WHERE q.event_id = ANY(v_victims);

    -- Bodies first, then pointers.
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_victims);
    DELETE FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(v_victims);
    GET DIAGNOSTICS v_deleted = ROW_COUNT;

    -- A retirement is a rule change: refold the sealed epochs the type sat in, then bump the generation once, floored at
    -- the lowest position touched, so consumers lower their seals that far and re-verify instead of alarming (093, 408).
    IF v_lanes IS NOT NULL THEN
      FOR v_i IN 1 .. array_length(v_lanes, 1) LOOP
        PERFORM __SCHEMA__._wh_refold_epochs_covering_types(v_lanes[v_i], v_mins[v_i], v_maxs[v_i], v_rewritten_types);
      END LOOP;
      PERFORM __SCHEMA__._wh_bump_origin_generation();
    END IF;
  END IF;

  v_held := v_held + COALESCE(cardinality(v_waiting), 0);
  RETURN QUERY SELECT v_deleted, COALESCE(cardinality(v_done), 0), v_held,
    CASE WHEN v_held > 0 THEN 'ok (' || v_held || ' streams waiting)' ELSE 'ok' END;
END;
$$ LANGUAGE plpgsql;
