-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1254_ALocalLaneChangeAboveTheSealedEndIsRecorded.sql (#3046): restores 792's
-- _wh_return_to_local_lane, 662's wh_integrity_reattribute_origins and 454's wh_superseding_history_apply verbatim, and
-- drops the two notes. Their changes above the sealed end are recorded nowhere again.
-- Objects: _wh_note_origin_rewrite_ranges, _wh_note_local_rows_rewritten, _wh_return_to_local_lane,
--          wh_integrity_reattribute_origins, wh_superseding_history_apply
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- _wh_return_to_local_lane: 792's definition, restored verbatim.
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

-- wh_integrity_reattribute_origins: 662's definition, restored verbatim.
-- ── wh_integrity_reattribute_origins: last word 594, copied whole; the eligibility rule is version 2 ──
-- <docs>resilience/stream-integrity#re-attribution</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ARowAnotherServiceOwns_TakesTheOwnerAsOrigin_AndItsDigestMovesLanesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_AFirstHopWithoutAServiceIdentity_FollowsOwnershipAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_AFirstHopNamingAThirdService_IsLeftAndCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ATypeWithNoKnownOwner_IsCountedAsUnattributedAndLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_AnEphemeralRow_TakesItsOwnerWithoutTouchingDigestsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_ReArmsTheOwnersLedgerBucketsTheRowsLandIn_AndNoOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_IntoASealedLocalEpoch_RefoldsIt_AndAdvancesTheOriginGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginReattributionSqlTests.cs:Reattribute_FromAStaleCursor_MovesNothingAndReportsNotAdvancedAsync</tests>
-- <docs>resilience/stream-integrity#events-written-here-stay-local</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_AnEventWrittenHere_WhoseSlimRowRecordsNoService_StaysLocalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_AnEventWrittenHere_WhoseStagedFormNamesThisService_IsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_AnEventWrittenHere_WhoseRouteNamesThisService_IsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventsWrittenHereStayLocalSqlTests.cs:Reattribute_HistoryWhoseRouteNamesTheOwner_TakesTheOwnerAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_reattribute_origins(
  p_after BIGINT,
  p_through BIGINT,
  p_event_types TEXT[],
  p_owner_ids UUID[],
  p_owner_names TEXT[]
) RETURNS TABLE(reattributed_count INTEGER, hop_disagreement_count INTEGER, unattributed_count INTEGER, advanced BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  c_flag_ephemeral CONSTANT INTEGER := 8;      -- EventFlags.Ephemeral (1 << 3)
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  c_field_route_id CONSTANT TEXT := 'rid';    -- 285: the route id every route-stamping write path adds to the row
  c_unknown_service CONSTANT TEXT := 'unknown';  -- ServiceInstanceInfo.Unknown, lower-cased: no service identity
  v_moved INTEGER := 0;
  v_disagreed INTEGER := 0;
  v_unattributed INTEGER := 0;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_owners UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  v_min BIGINT;
  v_max BIGINT;
  v_width BIGINT;
BEGIN
  IF cardinality(p_event_types) IS DISTINCT FROM cardinality(p_owner_ids)
     OR cardinality(p_event_types) IS DISTINCT FROM cardinality(p_owner_names) THEN
    RAISE EXCEPTION 'wh_integrity_reattribute_origins: % event types, % owner ids and % owner names must pair by position',
      cardinality(p_event_types), cardinality(p_owner_ids), cardinality(p_owner_names);
  END IF;

  -- The cursor compare-and-swap first: it also serializes overlapping passes on the state row.
  UPDATE __SCHEMA__.wh_integrity_reattribution r
  SET through_commit_sequence = p_through, updated_at = now()
  WHERE r.singleton AND r.through_commit_sequence = p_after AND p_through >= p_after;
  IF NOT FOUND THEN
    RETURN QUERY SELECT 0, 0, 0, false;
    RETURN;
  END IF;

  -- The batch's candidates, held in parallel arrays rather than a temp table: no catalog churn per call. Only the rows
  -- that move are kept; the left ones are only counted.
  SELECT
    COUNT(*) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    COUNT(*) FILTER (WHERE c.owner_id IS NOT NULL AND c.disagreed),
    COUNT(*) FILTER (WHERE c.owner_id IS NULL),
    array_agg(c.event_id) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.stream_id) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.tenant_scope) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.event_type) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.owner_id) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.local_sequence) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here),
    array_agg(c.digested) FILTER (WHERE c.owner_id IS NOT NULL AND NOT c.disagreed AND NOT c.written_here)
    INTO v_moved, v_disagreed, v_unattributed, v_ids, v_streams, v_tenants, v_types, v_owners, v_sequences, v_digested
  FROM (
    SELECT
      es.event_id,
      es.stream_id,
      COALESCE(es.scope ->> 't', '') AS tenant_scope,
      es.event_type,
      t.owner_id,
      es.commit_sequence AS local_sequence,
      COALESCE(fh.service IS NOT NULL AND fh.service <> c_unknown_service
               AND fh.service <> lower(btrim(t.owner_name)), false) AS disagreed,
      -- 594 (#2573): a row written by a route-stamping path whose first hop records no service anywhere is this
      -- service's own: left in the local lane, as a row of an owned type is.
      COALESCE(fh.service IS NULL AND fh.routed, false) AS written_here,
      __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM __SCHEMA__.wh_event_store es
    JOIN unnest(p_event_types, p_owner_ids, p_owner_names) AS t(event_type, owner_id, owner_name)
      ON t.event_type = es.event_type
    -- The first hop's service, read only for a row with a known owner to cross-check: a primary-key probe of the body.
    LEFT JOIN LATERAL (
      -- 594 (#2573): the first hop's service wherever it is kept (the row, its staged full form, its route), and whether
      -- the row was written by a path that stamps a route id: such a row recording no service was written here.
      SELECT __SCHEMA__._wh_first_hop_service(eb.event_id, eb.metadata) AS service,
             eb.metadata ? c_field_route_id AS routed
      FROM (SELECT eb0.event_id, eb0.metadata
            FROM __SCHEMA__.wh_event_body eb0
            WHERE eb0.event_id = es.event_id AND t.owner_id IS NOT NULL) eb
    ) fh ON true
    WHERE es.commit_sequence > p_after
      AND es.commit_sequence <= p_through
      AND es.origin_service_id IS NULL
  ) c;

  IF v_moved > 0 THEN
    -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
    PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
    FROM (SELECT DISTINCT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY 1) s;

    UPDATE __SCHEMA__.wh_event_store es
    SET origin_service_id = m.owner_id
    FROM unnest(v_ids, v_owners) AS m(event_id, owner_id)
    WHERE es.event_id = m.event_id;

    -- Digests: XOR is self-inverse, so a moved event's hash leaves the local bucket and joins its owner's.
    -- 336 (#2106): every lane leaves the local bucket and joins the owner's through the one fold helper.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
      array_agg(m.event_id), 'unfold', now())
    FROM unnest(v_ids, v_streams, v_tenants, v_types, v_digested) AS m(event_id, stream_id, tenant_scope, event_type, digested)
    WHERE m.digested;
    DELETE FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = __EMPTY_UUID__::uuid
      AND d.event_count <= 0
      AND d.stream_id = ANY(v_streams);

    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(m.owner_id), array_agg(m.tenant_scope), array_agg(m.event_type), array_agg(m.stream_id),
      array_agg(m.event_id), 'fold', now())
    FROM unnest(v_ids, v_streams, v_tenants, v_types, v_owners, v_digested)
      AS m(event_id, stream_id, tenant_scope, event_type, owner_id, digested)
    WHERE m.digested;

    -- Sealed local epochs over the moved events, by local sequence. The owner's lane has no sequence for them.
    SELECT MIN(m.local_sequence), MAX(m.local_sequence) INTO v_min, v_max
    FROM unnest(v_sequences, v_digested) AS m(local_sequence, digested)
    WHERE m.digested AND m.local_sequence IS NOT NULL;
    SELECT f.epoch_width INTO v_width
    FROM __SCHEMA__.wh_digest_epoch_frontiers f
    WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
    IF v_min IS NOT NULL AND v_width IS NOT NULL
       AND __SCHEMA__.refold_digest_epochs(__EMPTY_UUID__::uuid, v_min / v_width, v_max / v_width) > 0 THEN
      PERFORM __SCHEMA__._wh_bump_origin_generation();
    END IF;

    -- The owner's ledger buckets the moved rows land in changed on this side: their ladder starts afresh.
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET unhealable_at = NULL, exhausted_at = NULL, answer_pending_until = NULL, answered_at = NULL, repair_attempts = 0
    FROM (
      SELECT m.owner_id, m.tenant_scope, m.event_type, m.stream_id
      FROM unnest(v_owners, v_tenants, v_types, v_streams) AS m(owner_id, tenant_scope, event_type, stream_id)
      UNION
      SELECT m.owner_id, m.tenant_scope, m.event_type, __EMPTY_UUID__::uuid
      FROM unnest(v_owners, v_tenants, v_types) AS m(owner_id, tenant_scope, event_type)
    ) k(owner_id, tenant_scope, event_type, stream_id)
    WHERE l.origin_service_id = k.owner_id AND l.tenant_scope = k.tenant_scope
      AND l.event_type = k.event_type AND l.stream_id = k.stream_id;
  END IF;

  RETURN QUERY SELECT v_moved, v_disagreed, v_unattributed, true;
END;
$$ LANGUAGE plpgsql;

-- wh_superseding_history_apply: 454's definition, restored verbatim.
-- ── wh_superseding_history_apply: last word 380, copied whole ──
-- <docs>fundamentals/events/superseding-events#history-stored-before-the-declaration</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_HistoryStoredBeforeTheDeclaration_IsReapedDownToTheNewestOfEachKey_OnceConsumedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_ANullKey_IsStampedUnkeyed_AndNeverQueued_AKeylessTypeKeepsOnePerStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_OldEventsTheGatesProtect_StayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_ASecondRun_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_AnOldEventStampedAfterTheNewerOneOfItsKey_IsQueuedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_ARowAnotherTransactionHolds_IsLeftForTheNextBatch_WithoutWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Reconcile_ReceivedCopies_AreReconciledInTheReceivingStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingHistoryReconcileSqlTests.cs:Apply_MismatchedArrays_OrAWindowThatIsNotItsOwn_ChangeNothingAsync</tests>
-- <docs>fundamentals/events/superseding-events#superseding-groups</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingGroupSqlTests.cs:Reconcile_TypesThatJoinAGroupLater_AreReStamped_AndTheOlderEventOfTheGroupIsReapedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_superseding_history_apply(
  p_event_type TEXT,
  p_after BIGINT,
  p_through BIGINT,
  p_scan_size INTEGER,
  p_rows_scanned BIGINT,
  p_event_ids UUID[],
  p_keys TEXT[]
)
RETURNS TABLE(
  status TEXT,
  events_stamped BIGINT,
  events_queued BIGINT,
  events_held BIGINT,
  events_total BIGINT,
  events_matched BIGINT
) AS $$
DECLARE
  c_operation CONSTANT TEXT := 'superseding';
  c_flag_superseding CONSTANT INTEGER := 128;    -- EventFlags.Superseding (1 << 7), 295
  c_flags_state_based CONSTANT INTEGER := 24;    -- Ephemeral (1 << 3) | Compacted (1 << 4)
  v_type TEXT := __SCHEMA__.normalize_event_type(p_event_type);
  v_group TEXT;                                   -- 352 (#2124): the group the walk stamps
  v_streams UUID[];
  v_stamped BIGINT := 0;
  v_queued BIGINT := 0;
  v_held BIGINT := 0;
  v_first_held BIGINT;
  v_cursor BIGINT;
  v_end RECORD;
BEGIN
  IF cardinality(COALESCE(p_event_ids, ARRAY[]::UUID[])) <> cardinality(COALESCE(p_keys, ARRAY[]::TEXT[])) THEN
    RAISE EXCEPTION 'wh_superseding_history_apply: % event ids and % keys', cardinality(p_event_ids), cardinality(p_keys)
      USING ERRCODE = '22023';
  END IF;

  -- The walk's row, which the begin call of this transaction holds. Another instance holding it, or a cursor that moved
  -- since the window was chosen, means this window is not this call's to apply.
  IF NOT __SCHEMA__._wh_type_history_window_is_mine(c_operation, v_type, p_after) THEN
    RETURN QUERY SELECT 'skipped (the window is no longer this call''s)'::TEXT, 0::BIGINT, 0::BIGINT, 0::BIGINT,
      COALESCE((SELECT h.events_total FROM __SCHEMA__.wh_type_history_walks h WHERE h.operation = c_operation AND h.event_type = v_type), 0),
      COALESCE((SELECT h.events_matched FROM __SCHEMA__.wh_type_history_walks h WHERE h.operation = c_operation AND h.event_type = v_type), 0);
    RETURN;
  END IF;
  SELECT h.variant INTO v_group
  FROM __SCHEMA__.wh_type_history_walks h WHERE h.operation = c_operation AND h.event_type = v_type;

  IF cardinality(p_event_ids) > 0 THEN
    -- The emit chains' per-stream locks, in stream id order (array_agg DISTINCT sorts), taken before any row lock. A
    -- newer event of a key stored concurrently is then either seen here or sees the stamp, so no old event is missed.
    SELECT array_agg(DISTINCT es.stream_id) INTO v_streams
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids);
    PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || u.sid::text))
    FROM unnest(v_streams) AS u(sid)
    ORDER BY u.sid;

    -- Stamp the rows still unflagged that no other transaction holds; a held row waits for the next batch.
    WITH given AS (
      SELECT g.event_id, g.supersede_key FROM unnest(p_event_ids, p_keys) AS g(event_id, supersede_key)
    ),
    locked AS MATERIALIZED (
      SELECT es.event_id
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(p_event_ids)
        AND es.event_type = v_type
        AND COALESCE(es.flags, 0) & c_flags_state_based = 0
        AND (COALESCE(es.flags, 0) & c_flag_superseding = 0 OR es.supersede_group IS DISTINCT FROM v_group)
      ORDER BY es.event_id
      FOR UPDATE SKIP LOCKED
    ),
    stamped AS (
      UPDATE __SCHEMA__.wh_event_store es
      SET flags = COALESCE(es.flags, 0) | c_flag_superseding,
          supersede_key = g.supersede_key,
          supersede_group = v_group
      FROM locked l
      JOIN given g ON g.event_id = l.event_id
      WHERE es.event_id = l.event_id
      RETURNING es.event_id
    )
    SELECT count(*) INTO v_stamped FROM stamped;

    -- Queue every event a newer event of its stream, group (352: the event type when ungrouped) and key supersedes, in
    -- both directions: the older events of each event stamped here, and each event stamped here that a newer one already
    -- supersedes. So the order in which the history is stamped never leaves an old event unqueued. A separate statement,
    -- so it sees the stamps.
    WITH s AS (
      SELECT es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type) AS grp, es.supersede_key, es.version,
             es.origin_service_id, es.origin_commit_sequence
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(p_event_ids)
        AND es.supersede_key IS NOT NULL
        AND COALESCE(es.flags, 0) & c_flag_superseding <> 0
    ),
    to_queue AS (
      SELECT o.event_id, o.stream_id
      FROM s
      JOIN __SCHEMA__.wh_event_store o
        ON o.stream_id = s.stream_id
       AND COALESCE(o.supersede_group, o.event_type) = s.grp
       AND o.supersede_key = s.supersede_key
       -- 454 (#2350): which copy is newer, in the origin's order where both carry it
       AND __SCHEMA__._wh_supersedes(s.origin_service_id, s.origin_commit_sequence, s.version,
                                  o.origin_service_id, o.origin_commit_sequence, o.version)
      UNION
      SELECT s.event_id, s.stream_id
      FROM s
      WHERE EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store n
        WHERE n.stream_id = s.stream_id
          AND COALESCE(n.supersede_group, n.event_type) = s.grp
          AND n.supersede_key = s.supersede_key
          AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                    s.origin_service_id, s.origin_commit_sequence, s.version))
    ),
    queued AS (
      INSERT INTO __SCHEMA__.wh_superseded_events (event_id, stream_id, queued_at)
      SELECT q.event_id, q.stream_id, NOW() FROM to_queue q
      ON CONFLICT DO NOTHING
      RETURNING 1
    )
    SELECT count(*) INTO v_queued FROM queued;

    -- A given row of the type still unflagged was held by another transaction (a row deleted meanwhile is gone).
    SELECT count(*), min(es.commit_sequence) INTO v_held, v_first_held
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids)
      AND es.event_type = v_type
      AND COALESCE(es.flags, 0) & c_flags_state_based = 0
      AND (COALESCE(es.flags, 0) & c_flag_superseding = 0 OR es.supersede_group IS DISTINCT FROM v_group);
  END IF;

  -- The cursor passes the window, or stops just before the first held row so the next batch reads it again.
  IF v_held = 0 THEN
    v_cursor := p_through;
  ELSE
    SELECT max(es.commit_sequence) INTO v_cursor
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_type = v_type
      AND es.commit_sequence IS NOT NULL
      AND es.commit_sequence > COALESCE(p_after, -1)
      AND es.commit_sequence < v_first_held;
    v_cursor := COALESCE(v_cursor, p_after);
  END IF;

  SELECT * INTO v_end
  FROM __SCHEMA__._wh_type_history_advance(
    c_operation, v_type, p_after, v_cursor, p_scan_size, p_rows_scanned, v_held, v_stamped, v_queued, 0);

  RETURN QUERY SELECT v_end.status, v_stamped, v_queued, v_held, v_end.events_total, v_end.events_matched;
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = force_custom_plan;

COMMENT ON FUNCTION __SCHEMA__.wh_superseding_history_apply(TEXT, BIGINT, BIGINT, INTEGER, BIGINT, UUID[], TEXT[]) IS
  'Issue #2110: under the emit chains'' per-stream locks, stamps EventFlags.Superseding, the given keys and the walk''s '
  'group on the given unflagged events of the type (SKIP LOCKED), queues every event a newer one of its stream, group '
  'and key supersedes, and moves the type''s walk past the window or to just before the first held row. Deletes nothing: '
  'the reaper''s gates remain the only path to deletion. 380 (#2205): the window is a range of the type''s commit '
  'sequences, and the walk ends through _wh_type_history_advance.';

SELECT __SCHEMA__.drop_all_overloads('_wh_note_local_rows_rewritten');
SELECT __SCHEMA__.drop_all_overloads('_wh_note_origin_rewrite_ranges');
