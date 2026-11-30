-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 801_ACutWaitsForAReceivedEventsPosition.sql (#2700): each redefined function goes back to its previous
-- definition, and the record of carried events, its index, the placing, the holder, the backfill and the column go. A
-- placed event's part stays in the epoch it was placed in, which is correct; an unplaced one keeps counting in the open
-- window, as before 801.

SELECT __SCHEMA__.drop_all_overloads('_wh_backfill_unplaced_carried_events');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'unplaced_carried_events_backfilled';

-- ── _wh_cut_awaits_seal: back to its definition in 662 ──
-- Whether a cut of the streams (at or below p_through_version; NULL: whole streams) must wait for the seal. Only when
-- integrity_cut_waits_for_seal is on. An event the digest counts must sit below its lane's sealed frontier; a received
-- one also below this service's verified seal for its origin, when it audits that origin (560: known, with a request
-- address); a local one, with integrity_cut_waits_for_consumers on, also below the lowest seal a consumer reported in the
-- last 7 days. 557: a received event with no origin position never waits.
-- <docs>resilience/stream-integrity#a-cut-waits-for-the-seal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAnOriginThisServiceNeverAudits_IsNotHeldByItsSealAtZeroAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAnAuditedOrigin_IsStillHeldByItsSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_OfAPositionedEventFromAKnownOriginWithNoRequestAddress_IsNotHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Archive_FromAnUnauditedOrigin_StillWaitsForItsLanesSealedFrontierAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnpositionedReceivedHistorySqlTests.cs:Truncate_OfReceivedHistoryWithNoOriginSequence_IsNotHeld_EvenWithNothingSealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnpositionedReceivedHistorySqlTests.cs:Truncate_OfLocalHistoryTheStamperHasNotSequenced_IsStillHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_OfLocalHistory_WaitsForEveryConsumersReportedSeal_OnlyWhenThatSettingIsOnAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cut_awaits_seal(p_stream_ids UUID[], p_through_version BIGINT)
RETURNS BOOLEAN AS $$
DECLARE
  v_gate BOOLEAN;
  v_consumers BOOLEAN;
  v_lowest_consumer BIGINT;
BEGIN
  SELECT (s.setting_value = 'true') INTO v_gate
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_cut_waits_for_seal';
  IF NOT COALESCE(v_gate, FALSE) THEN
    RETURN FALSE;
  END IF;

  SELECT (s.setting_value = 'true') INTO v_consumers
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_cut_waits_for_consumers';
  IF COALESCE(v_consumers, FALSE) THEN
    SELECT MIN(c.sealed_through) INTO v_lowest_consumer
    FROM __SCHEMA__.wh_integrity_consumer_seals c
    WHERE c.reported_at >= NOW() - INTERVAL '7 days';
  END IF;

  RETURN EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_digest_epoch_frontiers f
      ON f.origin_service_id = COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)
    LEFT JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = es.origin_service_id
    -- 560 (#2544): this service's seal for an origin counts only while this service audits that origin.
    LEFT JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = es.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
    WHERE es.stream_id = ANY(p_stream_ids)
      AND (p_through_version IS NULL OR es.version <= p_through_version)
      AND __DIGEST_ELIGIBLE_V2__(es)
      -- 557 (#2529): a received event with no origin position is never sealed; its cut is carried into the open window.
      AND NOT (es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL)
      AND (
        f.origin_service_id IS NULL
        OR CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END IS NULL
        OR CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END
             >= (f.closed_through_epoch + 1) * f.epoch_width
        OR (es.origin_service_id IS NOT NULL AND s.sealed_through IS NOT NULL AND k.origin_service_id IS NOT NULL
            AND es.origin_commit_sequence >= s.sealed_through)
        OR (es.origin_service_id IS NULL AND v_lowest_consumer IS NOT NULL
            AND es.commit_sequence >= v_lowest_consumer)));
END;
$$ LANGUAGE plpgsql STABLE;


COMMENT ON FUNCTION __SCHEMA__._wh_cut_awaits_seal(UUID[], BIGINT) IS
  '460 (#2363): whether a cut of the streams must wait: integrity_cut_waits_for_seal on and an event the digest counts at or above its lane''s sealed frontier, a received one at or above this service''s seal for its origin, or (integrity_cut_waits_for_consumers) a local one at or above the lowest seal a consumer reported in 7 days. 557 (#2529): a received event with no origin position never waits. 560 (#2544): the seal counts only for an origin this service audits (in wh_integrity_known_origins with a request address); a seal nothing audits has no path to advance, so it never holds a cut, and the lane''s sealed frontier still does.';

-- ── wh_record_cut_awaiting_seal: back to its definition in 795 ──
SELECT __SCHEMA__.drop_all_overloads('wh_record_cut_awaiting_seal');

-- Records how a cut of p_stream_id answered. A cut the seal gate held (p_task: truncate or archive) is upserted: its
-- refusals in a row grow by one, and the origin holding it is named again. Any other answer (p_task NULL) forgets the
-- stream. Returns the refusals in a row, 0 once forgotten.
-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_CountsEachRefusalInARow_NamesTheOriginWhoseSealHoldsIt_AndForgetsOnAnyOtherAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/HeldStreamBackoffSqlTests.cs:Record_OfAPrefix_NamesOnlyThePositionsTheCutWouldRemove_AndALaneHoldNamesNoOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsAwaitingSealSqlTests.cs:AStreamHeldByTheSeal_IsCountedPerTask_UntilItsCutAnswersOtherwiseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_cut_awaiting_seal(
  p_stream_id UUID, p_task TEXT, p_through_version BIGINT, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_origin UUID;
  v_through BIGINT;
  v_refusals INTEGER;
BEGIN
  IF p_task IS NULL THEN
    DELETE FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c WHERE c.stream_id = p_stream_id;
    RETURN 0;
  END IF;

  SELECT h.holder_origin_service_id, h.holder_through INTO v_origin, v_through
  FROM __SCHEMA__._wh_cut_seal_holder(p_stream_id, p_through_version) h;

  INSERT INTO __SCHEMA__.wh_integrity_cuts_awaiting_seal AS c
    (stream_id, task, since, refusals, origin_service_id, held_through)
  VALUES (p_stream_id, p_task, p_now, 1, v_origin, v_through)
  ON CONFLICT (stream_id) DO UPDATE
    SET task = EXCLUDED.task,
        refusals = c.refusals + 1,
        origin_service_id = EXCLUDED.origin_service_id,
        held_through = EXCLUDED.held_through
  RETURNING c.refusals INTO v_refusals;
  RETURN v_refusals;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_cut_awaiting_seal(UUID, TEXT, BIGINT, TIMESTAMPTZ) IS
  '795 (#2666): records a cut the seal gate held (refusals + 1, the holding origin named) or forgets the stream (task '
  'null). Returns the refusals in a row, 0 once forgotten.';

-- ── _wh_carry_cut: back to its definition in 662 ──
-- Carries the events of the streams (at or below p_through_version; NULL: whole streams) that the digest counts, which
-- the caller is about to remove: their contribution moves into their buckets' carried part (the bucket's digest stays;
-- a missing bucket is written with the contribution as both) and into the removed row of the epoch each sat in.
-- Returns the buckets it carried into. Call it while the rows are still stored.
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Truncate_CarriesWhatItRemoves_TheDigestStaysAndNothingIsRefoldedOrBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Purge_KeepsTheBucketCarried_AndARedeliveryOfThePurgedStreamIsRefusedAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_carry_cut(p_stream_ids UUID[], p_through_version BIGINT, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_rows INTEGER := 0;
  v_epochs INTEGER := 0;   -- the removed rows written; read so both inserts run before the function returns
BEGIN
  WITH ev AS (
    -- 461 (#2364): a superseding key counts as its slot, once, at its first copy's place. A cut carries it only when it
    -- removes every copy of the key; when a newer copy stays, the slot stays counted and its place is handed on below.
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id = ANY(p_stream_ids)
      AND (p_through_version IS NULL OR es.version <= p_through_version)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND (es.supersede_key IS NULL OR p_through_version IS NULL OR NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store o
        WHERE o.stream_id = es.stream_id
          AND COALESCE(o.supersede_group, o.event_type) = COALESCE(es.supersede_group, es.event_type)
          AND o.supersede_key = es.supersede_key
          AND o.version > p_through_version))
  ),
  removed AS (
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT e.lane, e.tenant, e.ty,
           CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END,
           bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)),
           COUNT(*)::int, p_now
    FROM ev e
    GROUP BY 1, 2, 3, 4
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
      updated_at = EXCLUDED.updated_at
    RETURNING 1
  ),
  carried AS (
    INSERT INTO __SCHEMA__.wh_stream_digests AS d
      (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, updated_at, id_lo, id_hi,
       carried_lo, carried_hi, carried_count, carried_id_lo, carried_id_hi, carried_at)
    SELECT b.lane, b.tenant, b.ty, b.s, b.lo, b.hi, b.n, p_now, b.ilo, b.ihi, b.lo, b.hi, b.n, b.ilo, b.ihi, p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e
      GROUP BY 1, 2, 3, 4
    ) b
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO UPDATE SET
      carried_lo = d.carried_lo # EXCLUDED.carried_lo,
      carried_hi = d.carried_hi # EXCLUDED.carried_hi,
      carried_count = d.carried_count + EXCLUDED.carried_count,
      carried_id_lo = d.carried_id_lo # EXCLUDED.carried_id_lo,
      carried_id_hi = d.carried_id_hi # EXCLUDED.carried_id_hi,
      carried_at = EXCLUDED.carried_at
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM carried)::int, (SELECT COUNT(*) FROM removed)::int INTO v_rows, v_epochs;

  -- 461 (#2364): a prefix that removes a key's anchor while a newer copy stays hands the anchor's place on to it.
  IF p_through_version IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_hand_on_slots(ARRAY(
      SELECT es.event_id FROM __SCHEMA__.wh_event_store es
      WHERE es.stream_id = ANY(p_stream_ids) AND es.version <= p_through_version AND es.supersede_key IS NOT NULL));
  END IF;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;


-- ── _wh_uncarry_restored: back to its definition in 662 ──
-- Takes restored events back out of what was carried for them: out of their buckets' carried part and their epochs'
-- removed rows. Only when every bucket they belong to carries at least as many events as come back; otherwise (a stream
-- archived before 460, which carried nothing) it changes nothing and returns false, and the caller folds them in.
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_uncarry_restored(p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
DECLARE
  v_short BOOLEAN;
  v_buckets INTEGER;   -- the buckets and removed rows updated; read so both updates run
  v_epochs INTEGER;
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN TRUE;
  END IF;

  SELECT EXISTS (
    SELECT 1
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
             CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, COUNT(*)::int AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      GROUP BY 1, 2, 3, 4
    ) b
    LEFT JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    WHERE d.carried_count IS NULL OR d.carried_count < b.n) INTO v_short;
  IF v_short THEN
    RETURN FALSE;
  END IF;

  WITH ev AS (
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane, COALESCE(es.scope ->> 't', '') AS tenant,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty, es.stream_id AS s, CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS event_id,
           COALESCE(es.supersede_slot_at,
                    CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND __DIGEST_ELIGIBLE_V2__(es) AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
  ),
  buckets AS (
    UPDATE __SCHEMA__.wh_stream_digests d
    SET carried_lo = d.carried_lo # b.lo, carried_hi = d.carried_hi # b.hi, carried_count = d.carried_count - b.n,
        carried_id_lo = d.carried_id_lo # b.ilo, carried_id_hi = d.carried_id_hi # b.ihi
    FROM (
      SELECT e.lane, e.tenant, e.ty, e.s,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 2)) AS ilo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 3)) AS ihi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) b
    WHERE d.origin_service_id = b.lane AND d.scope_tenant = b.tenant AND d.event_type = b.ty AND d.stream_id = b.s
    RETURNING 1
  ),
  epochs AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT e.lane, e.tenant, e.ty,
             CASE WHEN e.pos IS NULL THEN -1 ELSE e.pos / __SCHEMA__._wh_epoch_width(e.lane) END AS epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(e.event_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM ev e GROUP BY 1, 2, 3, 4
    ) x
    WHERE r.origin_service_id = x.lane AND r.scope_tenant = x.tenant AND r.event_type = x.ty AND r.epoch_id = x.epoch
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM buckets)::int, (SELECT COUNT(*) FROM epochs)::int INTO v_buckets, v_epochs;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_fill_origin_positions: back to its definition in 590 ──
SELECT __SCHEMA__.drop_all_overloads('wh_fill_origin_positions');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_FillsOnlyNullPositions_AndNeverOverwritesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_RefoldsTheSealedEpochAFilledEventFallsIn_AndTheHeldFoldLetsItGoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_RecordsUnknownAnswers_AndTheAskNeverReturnsThemAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_ThatChangesAStreamsOriginOrder_RewindsItsPerspectivesFromTheStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Fill_ThatReordersTheStream_ButNotAPerspectivesOwnEvents_LeavesThatPerspectiveAndItsSnapshotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_fill_origin_positions(
  p_origin UUID,
  p_event_ids UUID[],
  p_sequences BIGINT[],
  p_unknown_ids UUID[],
  p_rewind_streams UUID[],
  p_rewind_perspectives TEXT[],
  p_rewind_triggers UUID[],
  p_now TIMESTAMPTZ
) RETURNS TABLE(filled INTEGER, unknown_recorded INTEGER, perspectives_rewound INTEGER) AS $$
DECLARE
  v_ids UUID[];
  v_seqs BIGINT[];
  v_filled INTEGER := 0;
  v_unknown INTEGER := 0;
  v_rewound INTEGER;
BEGIN
  IF cardinality(p_event_ids) IS DISTINCT FROM cardinality(p_sequences) THEN
    RAISE EXCEPTION 'wh_fill_origin_positions: % event ids and % sequences must pair by position',
      cardinality(p_event_ids), cardinality(p_sequences);
  END IF;

  -- Only events still held from this origin without a position, and only real positions: never an overwrite.
  SELECT array_agg(m.eid ORDER BY m.eid), array_agg(m.seq ORDER BY m.eid) INTO v_ids, v_seqs
  FROM unnest(p_event_ids, p_sequences) AS m(eid, seq)
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = m.eid
  WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND m.seq > 0;

  IF v_ids IS NOT NULL THEN
    SELECT COALESCE(SUM(r.adopted_count), 0)::int INTO v_filled
    FROM __SCHEMA__.wh_reconcile_redelivered_bundles_counting_satisfied(
      ARRAY[p_origin], ARRAY[NULL::text], array_fill(1, ARRAY[cardinality(v_ids)]), v_ids, v_seqs) r;
  END IF;

  WITH recorded AS (
    INSERT INTO __SCHEMA__.wh_origin_position_unknown (event_id, origin_service_id, recorded_at)
    SELECT es.event_id, p_origin, p_now
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(COALESCE(p_unknown_ids, ARRAY[]::UUID[]))
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
    ON CONFLICT (event_id) DO NOTHING
    RETURNING 1
  )
  SELECT count(*)::int INTO v_unknown FROM recorded;

  v_rewound := __SCHEMA__._wh_rewind_perspectives_from(p_rewind_streams, p_rewind_perspectives, p_rewind_triggers, p_now);

  RETURN QUERY SELECT v_filled, v_unknown, v_rewound;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_fill_origin_positions(UUID, UUID[], BIGINT[], UUID[], UUID[], TEXT[], UUID[], TIMESTAMPTZ) IS
'590 (#2571, from 561): applies an origin''s position answer: fills only NULL positions of events held from p_origin (through wh_reconcile_redelivered_bundles_counting_satisfied, which refolds each touched sealed epoch once), records the events it answered unknown so they are not asked again, and rewinds each named perspective cursor from the trigger the caller found, the first version its own replay order changed at.';

-- ── wh_origin_position_ask: back to its definition in 800 (both forms) ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
BEGIN
  -- Every origin holding a row without its position, one index probe per origin (a skip scan of the held index).
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id INTO v_origin, v_after_at, v_after_id
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE w.next_lap_at IS NULL OR w.next_lap_at <= p_now
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id)
                    FILTER (WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                              WHERE u.event_id = b.event_id
                                                -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                                AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck))
                            -- 663 (#2588): an excluded row is not asked for; its mark is asked through wh_integrity_exclusion_ask.
                            AND NOT b.excluded),
                  ARRAY[]::UUID[]),
         count(*)::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1]
    INTO v_ids, v_read, v_last_at, v_last_id
  FROM (
    -- not the digest rule: an excluded held row is read (so the cursor passes it) but not asked for
    SELECT es.event_id, es.created_at, COALESCE(es.flags, 0) & 256 <> 0 AS excluded
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = v_origin
      AND es.origin_commit_sequence IS NULL
      AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
    ORDER BY es.created_at, es.event_id
    LIMIT GREATEST(p_batch_size, 1)
  ) b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  IF v_read < GREATEST(p_batch_size, 1) THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_read < GREATEST(p_batch_size, 1);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL) IS
'561 (#2544), 663 (#2588), 800 (#2701): the next batch of received events held without a position to ask their origin for: at most p_batch_size held rows of the origin served least recently, after its cursor, without those an operator excluded or the origin answered unknown less than p_unknown_recheck ago (null: never asked again). A lap that reaches the end restarts after p_lap_pause.';

-- The form an instance of the previous release calls during a rolling deploy: an unknown answer is never asked again.
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN) AS $$
  SELECT * FROM __SCHEMA__.wh_origin_position_ask(p_batch_size, p_lap_pause, p_now, NULL::INTERVAL);
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ) IS
'800 (#2701): wh_origin_position_ask without a recheck (an unknown answer is never asked again), the form the previous release calls.';

-- ── wh_origin_positions_unfilled: back to its definition in 561 ──
SELECT __SCHEMA__.drop_all_overloads('wh_origin_positions_unfilled');
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Unfilled_CountsTheEligibleHeldEventsPerOrigin_AndFallsAsTheyFillAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_positions_unfilled()
RETURNS TABLE(origin_service_id UUID, unfilled BIGINT) AS $$
  SELECT x.origin, SUM(x.n)::bigint
  FROM (
    SELECT t.origin_service_id AS origin, t.event_count AS n FROM __SCHEMA__.wh_unsequenced_digest_totals t
    UNION ALL
    SELECT c.origin_service_id, c.event_count::bigint FROM __SCHEMA__.wh_unsequenced_digest_changes c
  ) x
  GROUP BY x.origin
  HAVING SUM(x.n) > 0
  ORDER BY x.origin;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_positions_unfilled() IS
'561 (#2544): per origin, the digest-eligible events this service holds from it without its commit sequence, from the maintained held totals and their pending changes (452). The gauge behind whizbang.stream_integrity.origin_positions_unfilled.';

SELECT __SCHEMA__.drop_all_overloads('_wh_place_carried_events');
SELECT __SCHEMA__.drop_all_overloads('_wh_cut_position_holder');
DROP INDEX IF EXISTS __SCHEMA__.idx_unplaced_carried_events_walk;
DROP TABLE IF EXISTS __SCHEMA__.wh_unplaced_carried_events;
-- RECLAIM: not required: wh_integrity_cuts_awaiting_seal holds one small row per stream the seal gate holds now.
ALTER TABLE IF EXISTS __SCHEMA__.wh_integrity_cuts_awaiting_seal DROP COLUMN IF EXISTS position_origin_service_id;
