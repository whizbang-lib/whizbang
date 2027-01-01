-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1691_TheDrainPublishesAStreamOnlyAsAPrefix.sql
-- Date: 2026-12-25
-- Description: The drain's fetch returns a stream only as a prefix: up to the stream's first pending row this instance
--              does not hold under a live lease (#3001).
--
--              A claim walks a stream past the rows its instance already has in flight (171: they are its run already)
--              and leases the rows behind them. If one of the in-flight rows then fails to publish, the failure flush
--              releases it, deferred, and the rest of the run it read, but not the rows the claim leased after it read
--              the run (930's header accepts this). The next fetch returned the instance's live leases of the stream,
--              the later rows without the failed one, and the drain published them ahead of the retry. The fetch checked
--              that a row was leased to the instance, never that what it returned was a prefix of the stream.
--
--                fetch_outbox_batch_in_stream_order  912's definition, with the prefix gate. Rows behind the gate stay
--                                       leased to the instance and go out once every earlier row is back in its hands
--                                       (its retry is claimed by the walk, which starts at the stream's first row) or
--                                       when their lease lapses. Whatever released or leased the earlier row, the fetch
--                                       never publishes past it.
--
--              The continuation (wh_continue_outbox_streams_in_emission_order, 1340) already stops at the first row
--              neither held here nor takeable; 1692 lets it past a row parked for good, as the gate here does. The legacy fetch_outbox_batch (559), called only by
--              builds older than 579 during a rolling deploy, is unchanged: those builds publish in id order, not
--              emission order, and are not order-safe in other ways a gate would not fix.
--
--              Lock order: the fetch locks nothing.
--
--              Cost: no write, statement or round trip added. Two index probes per real stream asked for: a range of
--              idx_outbox_stream_emission over this instance's own rows of the stream to the first due row that is not, on
--              the index's own columns, and the stream's scheduled rows for a deferred retry (idx_outbox_stream_blocked). One
--              fetch, 912 then 1691, median of 9, PostgreSQL 17.7, 1,000,000 pending rows (custom plan; generic plan):
--                1 stream, 20 rows          139 -> 182 buffers, 0.5 -> 0.8 ms;       119 -> 147, 0.2 -> 0.2 ms
--                25 streams, 500 rows     1,099 -> 1,822 buffers, 1.5 -> 2.1 ms;   1,079 -> 1,787, 1.5 -> 1.7 ms
--                25 streams, 25 rows        149 -> 364 buffers, 0.6 -> 0.9 ms;       129 -> 329, 0.3 -> 0.4 ms
--                1,000 streams, 1,000 rows 2,099 -> 10,114 buffers, 2.8 -> 5.9 ms; 2,079 -> 10,079, 4.2 -> 6.7 ms
--              A claim, fetch and complete loop drains at the same rate (100,000 rows, map mode, 11,225 -> 11,233 rows a
--              second on 50,000 streams). The function keeps the session's plan mode: the gates are read by subscript, so a
--              generic plan expects many and looks each row's up by hash (an unnest it cannot see into is taken for ten, and
--              compared every row with every gate: 34 ms for the last line).
--
-- Reversal: reversible (the down file restores 912's fetch verbatim)
-- Dependencies: 912 (fetch_outbox_batch_in_stream_order), 579 (emission_position, idx_outbox_stream_emission), 897 (the
--               scheduled-row rule), 930 (the failure flush), 1690 (the claim this pairs with)
-- Objects: fetch_outbox_batch_in_stream_order
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- fetch_outbox_batch_in_stream_order: copied from its last word (912), with the 1691 delta: the prefix gate.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('fetch_outbox_batch_in_stream_order');

-- <docs>fundamentals/messaging/sequence-integrity#how-the-hold-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_AnUnstampedEventWithNoHold_IsPublishedAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_AnUnstampedEventWithinItsHold_IsHeld_AndPublishedOnceStampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_ABoundedHoldThatRanOut_IsPublishedUnstampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_ARowBehindAHeldEvent_IsHeldWhateverItsOwnSettingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SequenceIntegritySqlTests.cs:Fetch_AHoldWithNoStoredEvent_HoldsNothingAsync</tests>
-- <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AnEventHeldUntilStamped_CarriesItsRecordedPredecessorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AnEventOfTheNormalFlow_CarriesNoPredecessorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxPredecessorWireSqlTests.cs:Fetch_AReceivedEventHeldUntilStamped_CarriesNoPredecessorAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxOriginVersionSqlTests.cs:Fetch_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#dispatch-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxEmissionOrderTests.cs</tests>
-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_AFailureReleasedWhileAClaimLeasedPastTheRun_ReturnsNothingAheadOfTheRetryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_OnceTheRetryIsBackInTheInstancesHands_TheStreamDrainsInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_AStreamWhoseEarlierRowAnotherInstanceStillLeases_ReturnsNothingOfItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_ARowMerelyScheduledForLater_HoldsBackNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_TheStreamsOfOtherInstancesAndSingletons_AreUnaffectedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_OnAHotStream_TheGateReadsAnIndex_NotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_OnAGenericPlan_JoinsEachRowToItsStreamsGate_NotToEveryGateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_AStreamAskedForTwice_ReturnsItsRowsOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentInstances_PublishEveryStreamInEmissionOrder_ThroughPublishFailuresAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs:Fetch_ARowParkedForever_HoldsBackNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.fetch_outbox_batch_in_stream_order(
  p_stream_ids UUID[],
  p_instance_id UUID,
  p_max_per_stream INTEGER DEFAULT 100,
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
  -- Slice 26.6b: JOINed event-store fields used by the publisher to populate envelope
  -- SourceServiceId + SourceCommitSequence before serializing to transport. NULL for
  -- non-event outbox rows; commit_sequence may be NULL if stamper hasn't caught up.
  commit_sequence BIGINT,
  origin_service_id UUID,
  origin_commit_sequence BIGINT,
  -- Slice 1 of release/v0.648.0-alpha.1: the row's existing error column (real
  -- exception text from the last process_outbox_failures cycle). The pre-publish
  -- DLQ gate uses this as errorText when promoting via move_to_dead_letters so
  -- the DLQ row's fingerprint reflects the real root cause instead of a
  -- meta-message that collapses every failure mode to one fingerprint.
  error TEXT,
  -- 151 (priority step 1 on the wire): the row's number, so the drain publishes what the producer declared.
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
BEGIN
  IF p_stream_ids IS NULL OR array_length(p_stream_ids, 1) IS NULL THEN
    RETURN;
  END IF;

  -- Ordering invariant: sort by (stream_id, commit_sequence NULLS LAST, message_id).
  -- Slice 26.9: live publish order should match the source's commit-completion order so
  -- downstream consumers see events in the same order across live + replay. For unstamped
  -- rows the tail fall-back is message_id (UUIDv7, monotonic-at-generation).
  RETURN QUERY
  -- 1691 (#3001): per real stream asked for, the emission position of its first pending row this instance does not hold
  -- under a live lease: a row another instance leases, a failed row released for its retry, a row nobody has claimed.
  -- The fetch returns only the rows before it. A claim can lease rows past the instance's in-flight run (171), and if
  -- one of those in-flight rows then fails, the failure flush releases it and the rest of the run it read, but not the
  -- rows the claim leased after it read the run (930); without this the next fetch published them ahead of the retry.
  -- A row scheduled for later and never failed is not in its stream's order until it comes due (897), so it holds
  -- nothing back; a deferred retry (the Failed bit) does. Two probes per stream, read only: a range of
  -- idx_outbox_stream_emission in emission order, past this instance's own rows to the first due row that is not, on the
  -- index's own columns (an index-only scan where the pages are all-visible), and the stream's few scheduled rows for a
  -- deferred retry, whose Failed bit needs the heap. One probe reading the status visited the heap for every one of the
  -- instance's own rows it walked.
  WITH prefix_gates AS MATERIALIZED (
    SELECT s.sid AS g_stream_id,
           LEAST(
             -- a row due now that this instance does not hold: read from the index's own columns
             (SELECT f.emission_position
              FROM __SCHEMA__.wh_outbox f
              WHERE f.stream_id = s.sid
                AND f.processed_at IS NULL
                AND f.published_at IS NULL
                AND f.coalesce_group IS NULL
                AND (f.instance_id IS DISTINCT FROM p_instance_id OR f.lease_expiry IS NULL OR f.lease_expiry <= NOW())
                AND (f.scheduled_for IS NULL OR f.scheduled_for <= NOW())
              ORDER BY f.emission_position
              LIMIT 1),
             -- a retry deferred into the future (the Failed bit): among the stream's few scheduled rows
             (SELECT min(f.emission_position)
              FROM __SCHEMA__.wh_outbox f
              WHERE f.stream_id = s.sid
                AND f.processed_at IS NULL
                AND f.scheduled_for IS NOT NULL
                AND f.scheduled_for > NOW()
                AND f.published_at IS NULL
                AND f.coalesce_group IS NULL
                AND (f.status & 32768) <> 0
                -- not a row parked for good (an at-most-once occurrence that failed): it never comes due
                AND f.scheduled_for < 'infinity'::TIMESTAMPTZ
                AND (f.instance_id IS DISTINCT FROM p_instance_id OR f.lease_expiry IS NULL OR f.lease_expiry <= NOW()))
           ) AS g_first_foreign
    -- Each stream once, however often it is asked for: a second gate row would return its rows twice. By subscript, which
    -- the planner takes for many rows on a generic plan too; it takes an unnest it cannot see into for ten, and then
    -- joined a gate to every row by a loop over all of them.
    FROM (SELECT DISTINCT p_stream_ids[i.n] AS sid FROM generate_subscripts(p_stream_ids, 1) AS i(n)) s
    WHERE s.sid IS NOT NULL
      AND s.sid <> __EMPTY_UUID__::uuid
  ),
  ranked AS (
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
      (o.sequence_hold_until IS NOT NULL AND o.sequence_hold_until > NOW()
        AND es.event_id IS NOT NULL AND es.commit_sequence IS NULL) AS sequence_held,
      ROW_NUMBER() OVER (
        PARTITION BY o.stream_id
        ORDER BY o.emission_position
      ) AS rank_in_stream
    FROM __SCHEMA__.wh_outbox o
    LEFT JOIN __SCHEMA__.wh_event_store es
      ON o.is_event AND es.event_id = o.message_id
    -- 1691 (#3001): the stream's prefix gate (none for a singleton, whose stream id is not a gate's).
    LEFT JOIN prefix_gates pg
      ON pg.g_stream_id = o.stream_id
    -- v0.658 slice 7: singleton-stream / Empty-stream rows are looked up by
    -- message_id-as-sentinel rather than stream_id. The coordinator's claim_work
    -- output emits message_id as the sentinel for rows whose stream_id is NULL
    -- (the documented singleton-stream marker) or Guid.Empty (the producer-side
    -- bug from a production forensic investigation: v0.657 slice 3's Empty→WorkId fallback). The
    -- pre-v0.658 filter `stream_id = ANY(p_stream_ids)` couldn't match either
    -- case: NULL=ANY is NULL/false, and Empty doesn't equal the message_id
    -- sentinel. The additive OR branch only fires when stream_id is non-routable,
    -- so real-stream rows still match exclusively via their stream_id.
    WHERE (
        o.stream_id = ANY(p_stream_ids)
        OR ((o.stream_id IS NULL OR o.stream_id = __EMPTY_UUID__::uuid)
            AND o.message_id = ANY(p_stream_ids))
      )
      AND o.instance_id = p_instance_id
      AND o.lease_expiry > NOW()
      AND o.processed_at IS NULL
      AND o.published_at IS NULL  -- skip debug-mode forensic rows
      AND (o.scheduled_for IS NULL OR o.scheduled_for <= NOW())
      -- 1691 (#3001): a stream goes out only as a prefix: its rows before its first pending row this instance does not
      -- hold under a live lease (prefix_gates). A stream with no such row, and a singleton, go out whole.
      AND (pg.g_first_foreign IS NULL OR o.emission_position < pg.g_first_foreign)
  ),
  -- Running byte total in the SAME order the rows are returned, so the cut is a suffix of the
  -- slice and stream-FIFO publish order is preserved. Measured on the payload columns because
  -- those are what cross the wire and land on the heap; the fixed-width columns are noise by
  -- comparison.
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
    WHERE r.rank_in_stream <= p_max_per_stream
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
     OR b.rank_in_stream = 1              -- never starve a stream on an oversized head message
     OR b.running_bytes <= p_max_bytes)
  ORDER BY b.stream_id, b.emission_position;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.fetch_outbox_batch_in_stream_order(UUID[], UUID, INTEGER, BIGINT) IS
  '579 (#2551): fetch_outbox_batch in emission order: a stream''s leased rows ranked and returned by emission position, '
  'never by id, with each row''s stream_position, the order the drain publishes the stream in. fetch_outbox_batch keeps '
  'its result for a caller built before it. 851 (#1627): an order-critical (until-stamped) event written here also returns its published predecessor''s commit sequence and type, as the stamper recorded them.'
  ' 912 (#2800): every event also returns the version its origin appended it at (origin_stream_version), stamped or not. 1691 (#3001): a stream goes out only as a prefix, up to its first pending row this instance does not hold under a live lease (a deferred retry, another instance''s lease, an unclaimed row), so a failure released while a claim had leased past the run cannot put later rows ahead of the retry.';
