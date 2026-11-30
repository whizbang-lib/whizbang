-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 850_TheStampRecordsEachEventsPublishedPredecessor.sql
-- Date: 2026-11-30
-- Description: The commit-order stamper records, with each event's stamp, the stream's previous published event (#1627).
--
--              An order-critical event (SequenceIntegrity.UntilStamped) carries, beside its own commit sequence, the
--              commit sequence and type of the event of its stream that went out before it, so a receiver that consumes
--              that type can wait for it when the transport delivers the two out of order. Only the stamper can say what
--              that event is at the moment the event is stamped, so it records it, folded into the stamp it already
--              writes:
--
--                wh_event_store.predecessor_commit_sequence / predecessor_event_type  the stream's previous event that
--                                 goes out carrying its sequence: written here, and its outbox row still waiting to be
--                                 published with a destination. An event that raced its stamp went out with no
--                                 position, and one that is only stored never goes out, so neither is a predecessor.
--                                 Stored only where it is read: on an order-critical event (the drain's wire) and on an
--                                 event that does not go out positioned (the next stamp's continuation).
--                wh_event_store.published_with_sequence  whether the row itself is such an event, so the next stamp of
--                                 the stream continues from it without asking the outbox again (its row may be gone).
--                stamp_pending_commit_sequences  569's definition copied, with the predecessor computed from the rows
--                                 the statement already holds and written by the update that writes the stamp.
--
--              The values are recorded for every stamped event; the drain puts them on the wire only for an
--              order-critical one (851). A row stamped before this migration recorded none, so the first event stamped
--              after it on such a stream records no predecessor, which a receiver treats as the normal flow.
--
--              Cost (no extra write): the update writes the same rows, once, in the same statement; the three columns are
--              in no index, and a published event of the normal flow (nearly every event) stores only the one-byte flag.
--              The update already changes commit_sequence, which idx_event_store_commit_sequence and the unstamped
--              partial indexes key on, so it was never heap-only and the wider tuple adds no index write. The
--              reads it adds are bounded by the batch, never the backlog or the stream: one primary-key probe of wh_outbox
--              per stamped row (the outbox row is the same one the post-stamp ring already probes the stream run of, and
--              is hot), one backward probe of idx_event_store_stream (stream_id, version DESC, LIMIT 1) per stamped stream,
--              and a window over the batch's arrays in memory. The walk, the prefixes, the lock and the sequence
--              allocation are unchanged, and no step joins the batch with itself. With seqscan and bitmapscan off, as the
--              function already sets them, both probes plan as index scans. Measured shape: for a batch of B rows over S
--              streams the stamp read about 3B index entries before (walk, lateral prefix, lock) and about 4B + S after.
--
--              Number 850: the first of the range reserved for #1627.
--
-- Reversal: reversible (the down file restores 569's definition; the three columns are left, and nothing reads them
--           once 851 is reversed)
-- Dependencies: 569 (stamp_pending_commit_sequences, copied apart from the predecessor), 046 (wh_event_store.commit_sequence)
-- Objects: stamp_pending_commit_sequences, wh_event_store.predecessor_commit_sequence, wh_event_store.predecessor_event_type, wh_event_store.published_with_sequence
-- Constants: the double-underscore tokens in this file (for example __CATEGORY_OUTBOX__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- 850 (#1627): the stamp's record of each event's published predecessor. Nullable, no default: a row stamped before 850,
-- or not yet stamped, records none.
ALTER TABLE __SCHEMA__.wh_event_store ADD COLUMN IF NOT EXISTS predecessor_commit_sequence BIGINT;
ALTER TABLE __SCHEMA__.wh_event_store ADD COLUMN IF NOT EXISTS predecessor_event_type TEXT;
ALTER TABLE __SCHEMA__.wh_event_store ADD COLUMN IF NOT EXISTS published_with_sequence BOOLEAN;

COMMENT ON COLUMN __SCHEMA__.wh_event_store.predecessor_commit_sequence IS
'850 (#1627): written by the commit-order stamper with the stamp. The commit sequence of the previous event of this stream that went out carrying its sequence (written here, published with a destination after it was stamped); NULL when none, or when the event was stamped before 850. The drain puts it on the wire for an order-critical (UntilStamped) event, and a receiver that consumes predecessor_event_type waits for it.';
COMMENT ON COLUMN __SCHEMA__.wh_event_store.predecessor_event_type IS
'850 (#1627): the type of the event predecessor_commit_sequence names.';
COMMENT ON COLUMN __SCHEMA__.wh_event_store.published_with_sequence IS
'850 (#1627): written by the stamper: TRUE when this event was written here and its outbox row was still waiting to be published with a destination when it was stamped, so it goes out carrying its commit sequence and is the next event''s predecessor. NULL for an event stamped before 850.';

SELECT __SCHEMA__.drop_all_overloads('stamp_pending_commit_sequences');

-- <docs>fundamentals/work-coordinator/commit-sequence</docs>
-- <docs>fundamentals/messaging/sequence-integrity#released-by-the-stamp</docs>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_EachEventRecordsTheStreamsPreviousPublishedEvent_InOneBatchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_AcrossBatches_TheFirstEventFollowsTheLastOneStampedBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_AnEventThatIsNotPublished_IsPassedOver_InTheBatchAndAcrossBatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_AnEventPublishedBeforeItsStamp_IsNotAPredecessorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_AReceivedEvent_IsNotAPredecessorOfThisServicesOwnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_AfterAnEventStampedBeforeThePredecessorWasRecorded_RecordsNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPredecessorSqlTests.cs:Stamp_APublishedEventOfTheNormalFlow_RecordsNoPredecessor_ButStillCarriesTheChainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Stamp_AStreamWithPendingOutboxRows_RingsItsOutboxOwnerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Stamp_AStreamWithNoPendingOutboxRows_DoesNotRingTheOutboxAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_ABacklogTheStatisticsDoNotKnow_IsReadOnceThroughTheInsertXidIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_ABacklogTheStatisticsDoNotKnow_NeverComparesTheBatchWithItselfAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_ABacklogTheStatisticsDoNotKnow_DrainsInInsertionOrderBehindTheFenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_RowsBehindAnOpenTransaction_AreNotReadToFindNothingEligibleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_StreamsInDifferentBatches_FollowTheOrderTheirTransactionsBeganInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_ALowerIdTransactionAppendsAfterAHigherOne_TheStreamKeepsItsVersionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_TheEarlierVersionIsNotYetEligible_TheLaterOneWaitsForItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_OneTransactionInsertsAStreamOutOfVersionOrder_TheSequenceStillFollowsTheVersionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_ABatchSmallerThanAStream_StampsTheStreamFromItsFirstVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_StreamsEligibleTogether_AreNumberedInInsertionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CommitSequenceStreamOrderSqlTests.cs:Stamp_ABacklog_CostsWhatTheBatchStampsNotWhatTheBacklogHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampFenceAutovacuumSqlTests.cs:Stamp_AnAutovacuumWorkerHoldingAnOlderTransactionId_DoesNotHoldBackTheRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampFenceAutovacuumSqlTests.cs:Stamp_AClientBackendHoldingAnOlderTransactionId_StillHoldsBackTheRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPendingCommitSequencesSqlTests.cs:Stamp_DefersWhileOlderTxStillInFlightAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPendingCommitSequencesSqlTests.cs:Stamp_ConcurrentCallers_NoRowStampedTwiceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StampPendingCommitSequencesSqlTests.cs:Stamp_BatchSizeLimitsPerCallAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.stamp_pending_commit_sequences(
  p_batch_size INTEGER DEFAULT 1000,
  p_notify_owners BOOLEAN DEFAULT FALSE
) RETURNS INTEGER AS $$
DECLARE
  v_stamped_count INTEGER;
  v_stream_ids UUID[];
  v_outbox_streams UUID[];
  v_horizon xid8;
  v_reached UUID[];
  v_event_ids UUID[];
  v_ranks INTEGER[];
  v_sequences BIGINT[];
  -- 850 (#1627): the batch's rows in the order of v_event_ids (stream, then version), what places each among its
  -- stream's published events, and what the update writes for each.
  v_streams UUID[];
  v_versions BIGINT[];
  v_types TEXT[];
  v_locals BOOLEAN[];
  v_pred_seqs BIGINT[];
  v_pred_types TEXT[];
  v_publishes BOOLEAN[];
  v_seqscan TEXT := current_setting('enable_seqscan');
  v_bitmapscan TEXT := current_setting('enable_bitmapscan');
  v_sort TEXT := current_setting('enable_sort');
  v_hashjoin TEXT := current_setting('enable_hashjoin');
  v_mergejoin TEXT := current_setting('enable_mergejoin');
BEGIN
  -- The visibility fence (116): the oldest transaction id still in flight in THIS database that could still write
  -- its event store (prepared transactions included), or the snapshot's xmax when none is. Every row whose inserting
  -- transaction is below it has committed or aborted, so nothing below it can still appear. 569 (#2562): an
  -- autovacuum worker is not counted. It never inserts an event row, so its id cannot hide one, but it holds an id
  -- while it vacuums or analyzes (a shared catalog included, from whichever database it is connected to), and
  -- fencing on it held every newer event unstamped, unseen by perspectives and held by the outbox, until it finished.
  SELECT LEAST(
    COALESCE((SELECT min(sa.backend_xid::text::xid8)
              FROM pg_stat_activity sa
              WHERE sa.datname = current_database()
                AND sa.pid <> pg_backend_pid()
                AND sa.backend_xid IS NOT NULL
                AND sa.backend_type IS DISTINCT FROM 'autovacuum worker'),
             pg_snapshot_xmax(pg_current_snapshot())),
    COALESCE((SELECT min(px.transaction::text::xid8)
              FROM pg_prepared_xacts px
              WHERE px.database = current_database()),
             pg_snapshot_xmax(pg_current_snapshot()))
  ) INTO v_horizon;

  -- The statements below are written to be read through their indexes and nothing else. Scans that read every
  -- row are switched off for them and put back after them (197).
  PERFORM set_config('enable_seqscan', 'off', true);
  PERFORM set_config('enable_bitmapscan', 'off', true);

  -- The walk (205, now its own statement): unstamped rows past the horizon, found through the id of the
  -- transaction that wrote them, earliest transaction first and insertion order within one, stopped at the batch.
  -- With sort off, the range scan of idx_event_store_unstamped_insert_xid is the only plan that yields this order,
  -- so the walk reads the batch and stops, however many rows are unstamped and whatever their statistics say.
  -- It decides which streams move and how many rows each may stamp; it is not the set stamped.
  PERFORM set_config('enable_sort', 'off', true);
  SELECT array_agg(w.stream_id)
  INTO v_reached
  FROM (
    SELECT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence IS NULL
      AND es.insert_xid < v_horizon
    ORDER BY es.insert_xid, es.insert_order
    LIMIT p_batch_size
  ) w;
  PERFORM set_config('enable_sort', v_sort, true);

  IF v_reached IS NULL THEN
    PERFORM set_config('enable_seqscan', v_seqscan, true);
    PERFORM set_config('enable_bitmapscan', v_bitmapscan, true);
    RETURN 0;
  END IF;

  WITH chosen AS MATERIALIZED (
    SELECT r.stream_id, count(*)::INTEGER AS row_budget
    FROM unnest(v_reached) AS r(stream_id)
    GROUP BY r.stream_id
  ),
  prefixes AS MATERIALIZED (
    -- Each chosen stream from its lowest unstamped version, as many rows as the walk gave it. A row is
    -- admitted only while every lower version of its stream is eligible too.
    SELECT p.event_id, p.stream_id, p.version, p.insert_order, p.event_type, p.origin_service_id,
           bool_and(p.eligible) OVER (PARTITION BY p.stream_id ORDER BY p.version) AS admitted
    FROM chosen c
    CROSS JOIN LATERAL (
      SELECT u.event_id, u.stream_id, u.version, u.insert_order, u.event_type, u.origin_service_id,
             (u.xmin::text::xid8 < v_horizon) AS eligible
      FROM __SCHEMA__.wh_event_store u
      WHERE u.stream_id = c.stream_id
        AND u.commit_sequence IS NULL
      ORDER BY u.version
      LIMIT c.row_budget
    ) p
  ),
  locked AS MATERIALIZED (
    -- Re-asserts the predicate that chose the row (172's rule 4): a row another session stamped since this
    -- statement's snapshot is not locked. Looked up by key, never joined to a walk of the unstamped rows.
    SELECT es.event_id, es.stream_id, es.version, es.insert_order, es.event_type, es.origin_service_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY (ARRAY(SELECT pr.event_id FROM prefixes pr WHERE pr.admitted))
      AND es.commit_sequence IS NULL
    ORDER BY es.event_id
    FOR UPDATE OF es SKIP LOCKED
  ),
  marked AS (
    -- Every admitted row once, and once more if the lock took it; grouped below. Grouping two lists of the batch
    -- costs the batch at any estimate, where a join of them could be planned as every row against every row.
    SELECT pr.event_id, pr.stream_id, pr.version, pr.insert_order, pr.event_type, pr.origin_service_id, FALSE AS is_locked
    FROM prefixes pr
    WHERE pr.admitted
    UNION ALL
    SELECT l.event_id, l.stream_id, l.version, l.insert_order, l.event_type, l.origin_service_id, TRUE
    FROM locked l
  ),
  admitted AS (
    SELECT m.event_id, m.stream_id, m.version, m.insert_order, m.event_type, m.origin_service_id,
           bool_or(m.is_locked) AS is_locked
    FROM marked m
    GROUP BY m.event_id, m.stream_id, m.version, m.insert_order, m.event_type, m.origin_service_id
  ),
  held AS (
    -- A version another session holds stops its stream here: nothing after it is stamped in this call.
    SELECT h.event_id, h.stream_id, h.version, h.insert_order, h.event_type, h.origin_service_id
    FROM (
      SELECT a.event_id, a.stream_id, a.version, a.insert_order, a.event_type, a.origin_service_id,
             bool_and(a.is_locked) OVER (PARTITION BY a.stream_id ORDER BY a.version) AS contiguous
      FROM admitted a
    ) h
    WHERE h.contiguous
  ),
  ranked AS (
    SELECT hd.event_id, hd.stream_id, hd.version, hd.event_type, hd.origin_service_id,
           row_number() OVER (ORDER BY hd.insert_order, hd.event_id)::INTEGER AS batch_rank
    FROM held hd
  )
  -- Insertion order across the batch; within a stream the same ranks go to its rows in version order. Both
  -- lists are sorted by stream first and hold the same number of rows per stream, so the n-th row of a stream
  -- in version order sits at the same position as the stream's n-th rank: the arrays pair them by position.
  -- 850 (#1627): the stream, version, type and whether the event was written here go with each row, in v_event_ids'
  -- order, for the predecessor below; they are read from the rows the statement already holds.
  SELECT array_agg(rk.event_id ORDER BY rk.stream_id, rk.version),
         array_agg(rk.batch_rank ORDER BY rk.stream_id, rk.batch_rank),
         array_agg(rk.stream_id ORDER BY rk.stream_id, rk.version),
         array_agg(rk.version ORDER BY rk.stream_id, rk.version),
         array_agg(rk.event_type ORDER BY rk.stream_id, rk.version),
         array_agg(rk.origin_service_id IS NULL ORDER BY rk.stream_id, rk.version)
  INTO v_event_ids, v_ranks, v_streams, v_versions, v_types, v_locals
  FROM ranked rk;

  -- Sequence values for the batch, handed out in rank order so the promise does not rest on the order a
  -- statement happens to emit rows in.
  SELECT array_agg(a.seq ORDER BY a.seq)
  INTO v_sequences
  FROM (
    SELECT nextval('__SCHEMA__.wh_commit_seq') AS seq
    FROM generate_series(1, COALESCE(cardinality(v_event_ids), 0))
  ) a;

  -- 850 (#1627): each row's predecessor, the stream's previous event that goes out carrying its commit sequence: its
  -- sequence and its type, which the drain puts on the wire beside an order-critical event's own position, so a
  -- receiver can tell that an earlier event it consumes has not arrived yet. An event goes out carrying its sequence
  -- when it was written here (a received event carries its own origin's position, never this service's) and its outbox
  -- row is still waiting to be published with a destination: one primary-key probe of wh_outbox per row. An event
  -- published before its stamp raced it and went out without a position, so no receiver could match it, and an event
  -- that is only stored never reaches a receiver; neither is a predecessor. Within the batch a row's predecessor is the
  -- last such row before it in its stream; the first row of each stream continues from the row stamped just before it
  -- (one backward probe of idx_event_store_stream per stream, its lowest unstamped version being the batch's first),
  -- whose own columns say whether it went out positioned and, if not, which event came before it. A row stamped before
  -- 850 recorded neither, so the stream starts again with no predecessor: a receiver treats that as the normal flow.
  -- Nothing here writes: the three values ride on the update below, which writes the same rows once. The predecessor is
  -- stored only where it is read: on an order-critical event (held until stamped, whose outbox row says 'infinity'),
  -- which the drain puts on the wire, and on an event that does not go out positioned, which the next stamp of the
  -- stream continues from. A published event of the normal flow stores only its flag, since the next stamp continues
  -- from its own position, so the event store does not grow by a type name per event.
  SELECT array_agg(CASE WHEN c.keeps THEN c.pred_seq END ORDER BY c.pos),
         array_agg(CASE WHEN c.keeps THEN c.pred_type END ORDER BY c.pos),
         array_agg(c.publishes ORDER BY c.pos)
  INTO v_pred_seqs, v_pred_types, v_publishes
  FROM (
    SELECT w.pos, w.publishes, (NOT w.publishes OR w.until_stamped) AS keeps,
           CASE WHEN w.pred_pos IS NOT NULL THEN v_sequences[v_ranks[w.pred_pos]]
                ELSE first_value(w.start_seq) OVER (PARTITION BY w.stream_id ORDER BY w.pos) END AS pred_seq,
           CASE WHEN w.pred_pos IS NOT NULL THEN v_types[w.pred_pos]
                ELSE first_value(w.start_type) OVER (PARTITION BY w.stream_id ORDER BY w.pos) END AS pred_type
    FROM (
      SELECT r.pos, r.stream_id, r.publishes, r.until_stamped,
             max(CASE WHEN r.publishes THEN r.pos END)
               OVER (PARTITION BY r.stream_id ORDER BY r.pos ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS pred_pos,
             st.chain_seq AS start_seq, st.chain_type AS start_type
      FROM (
        SELECT k.pos, k.stream_id, k.version, k.is_first,
               (k.is_local AND k.outbox_hold IS NOT NULL) AS publishes,
               COALESCE(k.outbox_hold = 'infinity'::TIMESTAMPTZ, false) AS until_stamped
        FROM (
          SELECT b.pos, b.stream_id, b.version, b.is_local,
                 (b.pos = 1 OR v_streams[b.pos - 1] IS DISTINCT FROM b.stream_id) AS is_first,
                 -- The outbox row waiting to be published with a destination, and its hold ('-infinity' standing for
                 -- none, so a row with no hold is still told apart from no row): one primary-key probe.
                 (SELECT COALESCE(o.sequence_hold_until, '-infinity'::TIMESTAMPTZ)
                  FROM __SCHEMA__.wh_outbox o
                  WHERE o.message_id = b.event_id
                    AND o.destination IS NOT NULL
                    AND o.published_at IS NULL
                    AND o.processed_at IS NULL) AS outbox_hold
          FROM unnest(v_event_ids, v_streams, v_versions, v_locals) WITH ORDINALITY AS b(event_id, stream_id, version, is_local, pos)
        ) k
      ) r
      LEFT JOIN LATERAL (
        SELECT CASE WHEN p.published_with_sequence THEN p.commit_sequence ELSE p.predecessor_commit_sequence END AS chain_seq,
               CASE WHEN p.published_with_sequence THEN p.event_type ELSE p.predecessor_event_type END AS chain_type
        FROM __SCHEMA__.wh_event_store p
        WHERE r.is_first
          AND p.stream_id = r.stream_id
          AND p.version < r.version
        ORDER BY p.version DESC
        LIMIT 1
      ) st ON TRUE
    ) w
  ) c;

  -- The update reaches each row by its key. Hash and merge joins are off for it so that no estimate of the
  -- paired lists can make a scan of the table look cheaper than one lookup per row.
  PERFORM set_config('enable_hashjoin', 'off', true);
  PERFORM set_config('enable_mergejoin', 'off', true);
  WITH stamped AS (
    UPDATE __SCHEMA__.wh_event_store es
    SET commit_sequence = v_sequences[s.batch_rank],
        -- 850 (#1627): written with the stamp, on the same rows, in the same statement.
        predecessor_commit_sequence = s.pred_seq,
        predecessor_event_type = s.pred_type,
        published_with_sequence = s.publishes
    FROM unnest(v_event_ids, v_ranks, v_pred_seqs, v_pred_types, v_publishes)
           AS s(event_id, batch_rank, pred_seq, pred_type, publishes)
    WHERE es.event_id = s.event_id
    RETURNING es.stream_id
  )
  SELECT COUNT(*)::INTEGER, array_agg(DISTINCT stream_id)
  INTO v_stamped_count, v_stream_ids
  FROM stamped;
  PERFORM set_config('enable_hashjoin', v_hashjoin, true);
  PERFORM set_config('enable_mergejoin', v_mergejoin, true);

  PERFORM set_config('enable_seqscan', v_seqscan, true);
  PERFORM set_config('enable_bitmapscan', v_bitmapscan, true);

  -- Unchanged from 132: every stamp that affected rows rings the owners; the debounce owns redundancy.
  IF v_stamped_count > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_PERSPECTIVE__, v_stream_ids);

    -- 559 (#2542): the outbox holds an event until it is stamped, so the stamp is what releases it. The owners of the
    -- stamped streams that still have pending outbox rows are rung on the outbox doorbell, and a held event goes out as
    -- soon as its stamp lands instead of when its hold runs out. One probe per stamped stream, the first entry of
    -- idx_outbox_stream_run (the ORDER BY is the index's own key, which is what keeps the probe on the index).
    SELECT array_agg(s.stream_id)
    INTO v_outbox_streams
    FROM unnest(v_stream_ids) AS s(stream_id)
    WHERE (
      SELECT 1 FROM __SCHEMA__.wh_outbox o
      WHERE o.stream_id = s.stream_id
        AND o.processed_at IS NULL
        AND o.published_at IS NULL
      ORDER BY o.created_at, o.message_id
      LIMIT 1
    ) IS NOT NULL;
    IF v_outbox_streams IS NOT NULL THEN
      PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_OUTBOX__, v_outbox_streams);
    END IF;
  END IF;

  RETURN v_stamped_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.stamp_pending_commit_sequences(INTEGER, BOOLEAN) IS
'248 supersedes 205. Stamps rows past the visibility horizon (569, #2562: an autovacuum worker''s transaction id does not hold it back, since such a worker never writes the event store): the walk, its own statement with sort off, range-scans insert_xid past the horizon, earliest transaction first and insertion order within one, and stops at the batch; each stream it reaches is stamped from its lowest unstamped version and stops at the first that is not yet eligible or is held elsewhere; values go out in insertion order across the batch and version order within each stream. No step joins the batch with itself and the update reaches each row by its key, so a call costs what it stamps under any statistics or plan. The post-stamp ring is 132''s; 559 (#2542) also rings the outbox owners of stamped streams with pending outbox rows, which releases the events held for their stamp. 850 (#1627) writes, with the stamp and on the same rows, each row''s predecessor: the stream''s previous event that goes out carrying its commit sequence (its sequence and type), and whether the row itself does, read from the rows the statement holds, one primary-key probe of wh_outbox per row and one backward probe of the stream index per stream. p_notify_owners is retained for signature compatibility and ignored. Returns count of rows stamped.';
