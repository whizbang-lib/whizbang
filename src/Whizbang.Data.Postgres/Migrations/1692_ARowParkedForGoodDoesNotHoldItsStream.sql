-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1692_ARowParkedForGoodDoesNotHoldItsStream.sql
-- Date: 2026-12-26
-- Description: A row that will never be published does not hold the rows behind it.
--
--              An at-most-once occurrence whose publish fails is parked for good: process_outbox_failures (930) sets its
--              Failed bit and schedules it for 'infinity'. The stream-order rule (897) reads a Failed row scheduled for
--              later as a retry on its way, and holds the stream's later rows behind it. For a parked row that retry never
--              comes, so the rest of its stream never went out. A schedule names its stream, so other messages can share it.
--
--                wh_continue_outbox_streams_in_emission_order  copied from its last word (1340): its walk skips a parked
--                                       row, as it skips one merely scheduled for later.
--
--              The claim (1690) and the fetch (1691) carry the same rule in their own definitions. The legacy
--              wh_continue_outbox_streams, called only by older builds during a rolling deploy, is unchanged.
--
--              Lock order: unchanged from 1340. Cost: one more comparison on a row the walk already reads.
--
-- Reversal: reversible (the down file restores 1340's definition verbatim)
-- Dependencies: 1340 (wh_continue_outbox_streams_in_emission_order), 897 (the scheduled-row rule), 930 (the parked row)
-- Objects: wh_continue_outbox_streams_in_emission_order
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_continue_outbox_streams_in_emission_order: copied from its last word (1340), with the 1692 delta: a parked row.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_continue_outbox_streams_in_emission_order');

-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ContinueOutboxStreams_WhileAnotherSessionHoldsTheStreamLedger_NeverWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ContinueOutboxStreams_LeasesTheNextRunAndReturnsOnlyRowsAfterTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ContinueOutboxStreams_AStreamThisInstanceDoesNotOwn_IsNotContinuedAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OwnershipByMapClaimSqlTests.cs:Continuation_ContinuesOnlyAStreamOnAPartitionThisInstanceOwnsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ClaimPathsDecideThroughTheOwnershipTableGuardTests.cs:EveryClaimFunction_DecidesThroughWhIOwn_AndRanksOnlyInTheLegacyBranchAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#how-the-hold-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Continue_StopsAStreamAtItsHeldEvent_AsTheFetchDoesAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Continue_ReturnsTheRecordedPredecessor_AsTheFetchDoesAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxOriginVersionSqlTests.cs:Continue_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxEmissionOrderTests.cs</tests>
-- <docs>fundamentals/event-store/version-ordering#scheduled-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduledRowStreamOrderSqlTests.cs:ContinueOutboxStreams_WalksPastARowNotYetDue_InEmissionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperScheduledRowStreamOrderTests.cs:ContinueOutboxStreamsAsync_WalksPastARowNotYetDueAsync</tests>
-- <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ContinueOutboxStreamsInEmissionOrder_TakesItsRunsInOneCanonicalSequence_InStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.OnePass.cs:ContinueOutboxStreams_AFirstRowAnotherTransactionHolds_LeavesNoneOfItsStreamsRowsLockedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Continue_ARowParkedForever_HoldsBackNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_continue_outbox_streams_in_emission_order(
  p_instance_id UUID,
  p_stream_ids UUID[],
  -- The last message the drain PUBLISHED on each stream, position for position with p_stream_ids.
  -- Rows this instance holds at or before it are published and waiting for their completion to
  -- land; they are neither leased again nor returned.
  p_after_positions BIGINT[],
  p_run_length INTEGER DEFAULT 100,
  p_max_bytes BIGINT DEFAULT NULL
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  destination VARCHAR(200),
  message_type VARCHAR(500),
  envelope_type VARCHAR(500),
  event_data TEXT,
  metadata JSONB,
  scope JSONB,
  status INTEGER,
  attempts INTEGER,
  partition_number INTEGER,
  is_event BOOLEAN,
  commit_sequence BIGINT,
  origin_service_id UUID,
  origin_commit_sequence BIGINT,
  error TEXT,
  priority INTEGER,
  stream_position BIGINT,
  -- 851 (#1627): for an order-critical event (held until stamped) written here, the commit sequence and type of the
  -- stream's previous event that went out carrying its sequence, as the stamper recorded them (850); NULL otherwise.
  predecessor_commit_sequence BIGINT,
  predecessor_event_type TEXT,
  -- 912 (#2800): the version the origin appended the event at in its stream: this store's version for an event written
  -- here, the received event's own origin version for one forwarded from here; NULL for a command, or a forwarded event
  -- received from an origin that sent none.
  origin_stream_version BIGINT
) AS $$
#variable_conflict use_column
DECLARE
  v_now TIMESTAMPTZ := NOW();
  v_run INTEGER := GREATEST(COALESCE(p_run_length, 1), 1);
  v_run_ids UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
BEGIN
  IF p_stream_ids IS NULL OR array_length(p_stream_ids, 1) IS NULL THEN
    RETURN;
  END IF;

  -- Lease each stream's next run. Only a stream whose lease this instance holds is continued: the
  -- claim took that lease with the stream's earlier rows, and continuing under it is what lets the
  -- drain move on without waiting for the next claim cycle while keeping the stream on one instance.
  -- The rows join the stream's lease rather than starting a new one.
  WITH asked AS (
    SELECT a.a_stream_id, a.a_after_position
    FROM unnest(p_stream_ids, p_after_positions) AS a(a_stream_id, a_after_position)
    WHERE a.a_stream_id IS NOT NULL
      AND a.a_stream_id <> __EMPTY_UUID__::uuid
  ),
  owned AS (
    SELECT DISTINCT ON (ak.a_stream_id) ak.a_stream_id AS o_stream_id, ak.a_after_position AS o_after_position,
           ast.lease_expiry AS o_lease_expiry
    FROM asked ak
    JOIN __SCHEMA__.wh_active_streams ast
      ON ast.stream_id = ak.a_stream_id
     -- 566 (#2555): in map mode a stream is continued only while this instance owns its partition (wh_i_own), so a
     -- moved partition's next run is not leased by its old owner; the stored owner is the legacy mode's test.
     AND CASE WHEN v_map THEN __SCHEMA__.wh_i_own(ast.partition_number, p_instance_id) IS NOT NULL ELSE ast.assigned_instance_id = p_instance_id END
     AND ast.lease_expiry > v_now
    ORDER BY ak.a_stream_id
  ),
  run_walk AS (
    SELECT ow.o_stream_id, ow.o_lease_expiry, w.w_message_id, w.w_created_at, w.w_mine, w.w_takeable, w.w_pos
    FROM owned ow
    CROSS JOIN LATERAL (
      -- The stream's pending rows in its own order, skipping the ones already published and waiting
      -- for their completion (held here, at or before the cursor). Rows this instance holds after
      -- the cursor are unpublished work of the run already and count toward it. Same range scan as
      -- the claim's run walk: idx_outbox_stream_run, Index Cond stream_id = $, LIMIT the run.
      SELECT o.message_id AS w_message_id,
             -- 1340 (#2845): the arrival key, for the one lock order.
             o.created_at AS w_created_at,
             COALESCE(o.instance_id = p_instance_id AND o.lease_expiry > v_now, FALSE) AS w_mine,
             -- COALESCEd because bool_and below skips a NULL, which would read as "not blocking".
             COALESCE((o.instance_id IS NULL OR o.lease_expiry < v_now)
               AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now), FALSE) AS w_takeable,
             ROW_NUMBER() OVER (ORDER BY o.emission_position) AS w_pos
      FROM __SCHEMA__.wh_outbox o
      WHERE o.stream_id = ow.o_stream_id
        AND o.processed_at IS NULL
        AND o.published_at IS NULL
        AND o.coalesce_group IS NULL
        AND NOT COALESCE(o.instance_id = p_instance_id
                         AND o.lease_expiry > v_now
                         AND o.emission_position <= ow.o_after_position, FALSE)
        -- 897 (#2786): as in the claim's walk, a row scheduled for later and never failed is skipped; a deferred retry
        -- stays and ends the run.
        -- 1692: a row parked for good (Failed, scheduled for 'infinity') is skipped too: it never comes due.
        AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now
             OR ((o.status & 32768) <> 0 AND o.scheduled_for < 'infinity'::TIMESTAMPTZ))
      ORDER BY o.emission_position
      LIMIT v_run
    ) w
  ),
  -- A prefix, as in the claim: it ends at the first row neither held here nor takeable.
  run_open AS (
    SELECT rw.*, bool_and(rw.w_mine OR rw.w_takeable) OVER (PARTITION BY rw.o_stream_id ORDER BY rw.w_pos) AS w_open
    FROM run_walk rw
  ),
  -- 1340 (#2845): what this call may lease on each stream, as in the claim: the first row in the one order (the GATE)
  -- and the rest behind it, of the rows not already held here.
  cont_gate AS MATERIALIZED (
    SELECT DISTINCT ON (ro.o_stream_id)
           ro.o_stream_id AS gate_stream_id, ro.w_message_id AS gate_message_id, ro.w_created_at AS gate_created_at
    FROM run_open ro
    WHERE ro.w_open AND NOT ro.w_mine
    ORDER BY ro.o_stream_id, ro.w_created_at, ro.w_message_id
  ),
  cont_rest AS (
    SELECT g.gate_stream_id AS rest_stream_id, array_agg(ro.w_message_id) AS rest_ids
    FROM cont_gate g
    JOIN run_open ro ON ro.o_stream_id = g.gate_stream_id
    WHERE ro.w_open AND NOT ro.w_mine
      AND (ro.w_created_at, ro.w_message_id) > (g.gate_created_at, g.gate_message_id)
    GROUP BY g.gate_stream_id
  ),
  -- 1340 (#2845): one lock sequence, as in claim_orphaned_outbox's lock_seq: the streams driven in the one order
  -- (stream_id, created_at, message_id), each stream's gate locked, and its rest locked, sorted the same way, only when
  -- the gate is obtained. So the continuation's locks run in the one order, and a stream whose gate another session holds
  -- is skipped whole, none of its rows left locked here. SKIP LOCKED is not a promise never to wait (PostgreSQL 17 can
  -- wait on a row whose updater committed mid-lock); in the one order any such wait is on a row that sorts after every
  -- row this statement holds, so it closes no cycle.
  --
  -- 172: as in the claim, each lock re-asserts that the row is still takeable, so a row another session leased since the
  -- snapshot is neither held nor leased here; it ends the run as a gap does. 1340: coalesce_group too, which the UPDATE
  -- below re-asserts.
  cont_seq AS MATERIALIZED (
    SELECT d.gate_stream_id AS seq_stream_id, gl.gate_locked AS seq_gate, rl.rest_locked AS seq_rest
    FROM (
      SELECT g.gate_stream_id, g.gate_message_id, g.gate_created_at, cr.rest_ids
      FROM cont_gate g
      LEFT JOIN cont_rest cr ON cr.rest_stream_id = g.gate_stream_id
      ORDER BY g.gate_stream_id, g.gate_created_at, g.gate_message_id
    ) d
    CROSS JOIN LATERAL (
      SELECT o.message_id AS gate_locked
      FROM __SCHEMA__.wh_outbox o
      WHERE o.message_id = d.gate_message_id
        AND (o.instance_id IS NULL OR o.lease_expiry < v_now)
        AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
        AND o.processed_at IS NULL
        AND o.coalesce_group IS NULL
      FOR UPDATE OF o SKIP LOCKED
    ) gl
    CROSS JOIN LATERAL (
      SELECT array_agg(l.message_id) AS rest_locked
      FROM (
        SELECT o.message_id
        FROM __SCHEMA__.wh_outbox o
        WHERE o.message_id = ANY(d.rest_ids)
          -- Reads the gate's lock, so this step runs after it and only for a gate obtained.
          AND gl.gate_locked IS NOT NULL
          AND (o.instance_id IS NULL OR o.lease_expiry < v_now)
          AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
          AND o.processed_at IS NULL
          AND o.coalesce_group IS NULL
        ORDER BY o.stream_id, o.created_at, o.message_id
        FOR UPDATE OF o SKIP LOCKED
      ) l
    ) rl
  ),
  run_locked AS MATERIALIZED (
    SELECT cs.seq_gate AS locked_message_id FROM cont_seq cs
    UNION ALL
    SELECT unnest(cs.seq_rest) FROM cont_seq cs
  ),
  run_first_gap AS (
    SELECT ro.o_stream_id AS gap_stream_id, MIN(ro.w_pos) AS gap_pos
    FROM run_open ro
    WHERE ro.w_open
      AND NOT ro.w_mine
      AND NOT EXISTS (SELECT 1 FROM run_locked rl WHERE rl.locked_message_id = ro.w_message_id)
    GROUP BY ro.o_stream_id
  ),
  run_rows AS (
    SELECT ro.w_message_id, ro.w_mine, ro.o_lease_expiry
    FROM run_open ro
    LEFT JOIN run_first_gap g ON g.gap_stream_id = ro.o_stream_id
    WHERE ro.w_open
      AND (g.gap_pos IS NULL OR ro.w_pos < g.gap_pos)
  ),
  leased AS (
    UPDATE __SCHEMA__.wh_outbox o
    SET instance_id = p_instance_id,
        lease_expiry = r.o_lease_expiry,
        -- Single-source attempt counting, as in claim_orphaned_outbox: a lease charges one.
        attempts = o.attempts + 1
    FROM run_rows r
    WHERE o.message_id = r.w_message_id
      AND NOT r.w_mine
      AND (o.instance_id IS NULL OR o.lease_expiry < v_now)
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= v_now)
      AND o.processed_at IS NULL
      AND o.coalesce_group IS NULL
    RETURNING o.message_id AS leased_message_id
  ),
  -- 172: the ledger renewal skips a locked row. Its outbox locks already skip what another session
  -- holds; this is its only other write, and it used to wait. It only moves last_activity_at, and the
  -- session holding a ledger row is the claim refreshing it or the lease renewal extending it, both
  -- of which keep the stream's lease current themselves, so a locked row is skipped. Waiting here,
  -- holding the run rows it had just locked, against the claim's refresh of the same instance's
  -- ledger rows in another order, was the deadlock of #936. 1340 (#2845): 172 said a statement that
  -- waits for nothing cannot be part of a cycle, but SKIP LOCKED can still wait in a narrow race, so
  -- what keeps the continuation out of a cycle is order: its outbox rows in one ordered sequence, then
  -- its ledger rows in stream_id order, the tables in the work-table order.
  renew_locked AS (
    SELECT ast.stream_id AS locked_stream_id
    FROM owned ow
    JOIN __SCHEMA__.wh_active_streams ast ON ast.stream_id = ow.o_stream_id
    WHERE (v_map OR ast.assigned_instance_id = p_instance_id)
    ORDER BY ast.stream_id
    FOR UPDATE OF ast SKIP LOCKED
  ),
  renewed AS (
    -- The stream's activity follows its work, as the claim's refresh does. Nothing reads this CTE;
    -- a data-modifying CTE runs exactly once whether or not the statement reads it.
    UPDATE __SCHEMA__.wh_active_streams ast
    SET last_activity_at = v_now
    FROM renew_locked rl
    WHERE ast.stream_id = rl.locked_stream_id
    RETURNING ast.stream_id
  )
  SELECT array_agg(x.run_id)
  INTO v_run_ids
  FROM (
    SELECT r.w_message_id AS run_id FROM run_rows r WHERE r.w_mine
    UNION
    SELECT l.leased_message_id FROM leased l
  ) x;

  IF v_run_ids IS NULL THEN
    RETURN;
  END IF;

  -- The run's rows, as fetch_outbox_batch (151) returns them: the same columns, the same event
  -- store join, the same order, and the same byte budget that trims a slice's tail and never its
  -- head. Addressed by primary key, so this reads exactly the run.
  RETURN QUERY
  WITH ranked AS (
    SELECT
      o.*,
      es.commit_sequence AS es_commit_sequence,
      es.origin_service_id AS es_origin_service_id,
      es.origin_commit_sequence AS es_origin_commit_sequence,
      -- 912 (#2800): read from the event-store row the fetch already joins by its primary key.
      CASE WHEN es.origin_service_id IS NULL THEN es.version::BIGINT ELSE es.origin_stream_version END AS es_origin_stream_version,
      -- 851 (#1627): an order-critical event's published predecessor. Only an event held until stamped (the hold with no
      -- deadline, 'infinity') and written here carries it: the normal flow puts nothing new on the wire, and a received
      -- event goes out with its origin's position, which this service's sequences do not number.
      CASE WHEN o.sequence_hold_until = 'infinity'::TIMESTAMPTZ AND es.origin_service_id IS NULL
           THEN es.predecessor_commit_sequence END AS es_predecessor_commit_sequence,
      CASE WHEN o.sequence_hold_until = 'infinity'::TIMESTAMPTZ AND es.origin_service_id IS NULL
           AND es.predecessor_commit_sequence IS NOT NULL
           THEN es.predecessor_event_type END AS es_predecessor_event_type,
      -- 559 (#2542): an event held for its commit-order stamp: it has a hold that has not run out, and its stored
      -- event has no commit sequence yet. A row with no stored event is never held, since nothing would stamp it.
      (o.sequence_hold_until IS NOT NULL AND o.sequence_hold_until > v_now
        AND es.event_id IS NOT NULL AND es.commit_sequence IS NULL) AS sequence_held,
      ROW_NUMBER() OVER (
        PARTITION BY o.stream_id
        ORDER BY o.emission_position
      ) AS rank_in_stream
    FROM __SCHEMA__.wh_outbox o
    LEFT JOIN __SCHEMA__.wh_event_store es
      ON o.is_event AND es.event_id = o.message_id
    WHERE o.message_id = ANY(v_run_ids)
      AND o.instance_id = p_instance_id
      AND o.lease_expiry > v_now
      AND o.processed_at IS NULL
      AND o.published_at IS NULL
  ),
  budgeted AS (
    SELECT
      r.*,
      -- 559 (#2542): true from a stream's first held row on. That row and every row after it stay where they are,
      -- whatever their own setting, so a receiver never sees the stream out of order.
      bool_or(r.sequence_held)
        OVER (PARTITION BY r.stream_id
              ORDER BY r.emission_position
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS behind_hold,
      SUM(COALESCE(octet_length(r.event_data::TEXT), 0)
          + COALESCE(octet_length(r.metadata::TEXT), 0))
        OVER (PARTITION BY r.stream_id
              ORDER BY r.emission_position
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running_bytes
    FROM ranked r
  )
  SELECT
    b.message_id,
    b.stream_id,
    b.destination::VARCHAR(200),
    b.message_type::VARCHAR(500),
    b.envelope_type::VARCHAR(500),
    b.event_data::TEXT,
    b.metadata,
    b.scope,
    b.status,
    b.attempts,
    b.partition_number,
    b.is_event,
    b.es_commit_sequence,
    b.es_origin_service_id,
    b.es_origin_commit_sequence,
    b.error,
    b.priority,
    b.emission_position,
    b.es_predecessor_commit_sequence,
    b.es_predecessor_event_type,
    b.es_origin_stream_version
  FROM budgeted b
  WHERE NOT b.behind_hold
    AND (p_max_bytes IS NULL
     OR b.rank_in_stream = 1
     OR b.running_bytes <= p_max_bytes)
  ORDER BY b.stream_id, b.emission_position;
END;
$$ LANGUAGE plpgsql SET plan_cache_mode = force_custom_plan;

COMMENT ON FUNCTION __SCHEMA__.wh_continue_outbox_streams_in_emission_order(UUID, UUID[], BIGINT[], INTEGER, BIGINT) IS
  '579 (#2551): wh_continue_outbox_streams in emission order: each stream''s next run after the last position the drain '
  'published (p_after_positions), walked and returned by emission position, never by id, with each row''s stream_position. '
  'wh_continue_outbox_streams keeps its id cursor for a caller built before it. 851 (#1627): an order-critical (until-stamped) event written here also returns its published predecessor''s commit sequence and type, as the stamper recorded them. '
  '897 (#2786): a row scheduled for later and never failed is skipped by the walk, as the claim skips it.'
  ' 912 (#2800): every event also returns the version its origin appended it at (origin_stream_version), stamped or not.'
  ' 1340 (#2845): the run rows are locked in one sequence driven in (stream_id, created_at, message_id) order, each stream''s first row before the rest, and a stream whose first row another session holds leaves no row locked. 1692: a row parked for good (Failed, scheduled for ''infinity'') holds back nothing.';
