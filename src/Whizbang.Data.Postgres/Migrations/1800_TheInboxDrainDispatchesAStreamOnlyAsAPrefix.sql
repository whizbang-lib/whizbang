-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1800_TheInboxDrainDispatchesAStreamOnlyAsAPrefix.sql
-- Date: 2026-12-27
-- Description: The inbox drain's fetch returns a stream only as a prefix of each kind (commands, events): up to the first
--              pending row of that kind this instance does not hold under a live lease (#3346).
--
--              Since 1711 a claim leases a stream only from its first pending row. When one claim leased several rows and
--              the first then failed, process_inbox_failures released that row alone, deferred; the rows behind it stayed
--              leased, and the next fetch returned them ahead of its retry. The outbox's fetch has had this gate since 1691.
--
--                fetch_inbox_batch_with_derivation_scheme  740's definition, with the prefix gates. fetch_inbox_batch_stored
--                                       (1142), the drain's fetch in both drivers, returns what it returns.
--
--              What releases the rows behind a gate: the claim that takes the retry (its walk starts at the stream's first
--              row, and passes over the rows held here), or the head leaving the queue, completed or dead-lettered. They
--              keep their leases while they wait, no attempt is charged for it, and claim_work offers every stream whose
--              rows the instance holds, so the drain fetches again at the next poll. No lease has to lapse.
--
--              fetch_inbox_batch_in_stream_order (576) and fetch_inbox_batch, called only by builds older than 740 during a
--              rolling deploy, are unchanged, as 1691 left the outbox's older fetch.
--
--              Lock order: the fetch locks nothing.
--
--              Cost: no write, statement or round trip added. One index range per stream and kind asked for, over the rows
--              before the last one the instance could dispatch, never the backlog behind it; a stream whose rows wait
--              returns, and so detoasts, none of them. One fetch, 740 then 1800, median, PostgreSQL 17, 1,040,000 pending
--              rows (custom plan; generic plan):
--                1 stream, 20 rows                    143 -> 181 buffers, 1.6 -> 2.4 ms;     109 -> 137, 0.8 -> 0.9 ms
--                25 streams, 500 rows             2,415 -> 3,125 buffers, 241 -> 252 ms;  2,109 -> 2,809, 242 -> 250 ms
--                1,000 streams, 20,000 rows     80,748 -> 108,803 buffers, 338 -> 384 ms
--                100 rows held of a stream of 20,000  787 -> 805 buffers, 2.8 -> 3.6 ms;   1,011 -> 1,019, 15.7 -> 16.1 ms
--                20 events before 19,980 commands     465 -> 480 buffers, 1.9 -> 2.7 ms;     670 -> 675, 4.7 -> 4.4 ms
--                25 streams, every head in retry  2,215 -> 2,450 buffers, 204 -> 10 ms;   1,930 -> 2,155, 193 -> 4 ms
--
-- Reversal: reversible (the down file restores 740's fetch verbatim)
-- Dependencies: 740 (fetch_inbox_batch_with_derivation_scheme), 162 (idx_inbox_state_stream_order,
--               idx_inbox_state_pending_commands), 1142 (fetch_inbox_batch_stored), 1711 (the claim's rule)
-- Objects: fetch_inbox_batch_with_derivation_scheme
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- fetch_inbox_batch_with_derivation_scheme: copied from its last word (740), with the 1800 delta: the prefix gates.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('fetch_inbox_batch_with_derivation_scheme');

-- <docs>fundamentals/identity/whizbang-ids#a-receptor-invoked-locally</docs>
-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchDerivationSchemeSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FetchInboxBatchStreamOrderSqlTests.cs</tests>
-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_TheHeadOfALeasedRunFails_ReturnsNothingAheadOfItsRetryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_OnceTheRetryIsClaimed_TheStreamIsOfferedAndDispatchedInOrder_UnchargedForTheWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_OnceTheHeadIsGone_TheRowsBehindItAreOfferedAndDispatched_UnderTheLeaseTheyHaveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_ARowInTheMiddleFails_WhatStandsBeforeItStillGoesOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_AFailedRow_HoldsBackOnlyItsOwnKindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_ARowParkedForGood_AndARowMerelyScheduledForLater_HoldBackNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_AFirstRowThisInstanceDoesNotHold_HoldsBackTheRowsBehindItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_OtherStreams_AndRowsWithNoStream_AreUnaffected_AndAStreamNamedTwiceIsReturnedOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_OnAHotStream_TheGateReadsTheRowsBeforeWhatItHolds_NotTheBacklogAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxDrainPrefixSqlTests.cs:Fetch_OnAGenericPlan_ReadsItsGatesOnceAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperInboxDrainPrefixTests.cs:TheHeadOfALeasedRunFails_TheRowsBehindItWaitForItsRetry_ThenGoOutInOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.fetch_inbox_batch_with_derivation_scheme(
  p_stream_ids UUID[],
  p_instance_id UUID,
  p_max_per_stream INTEGER DEFAULT 100,
  p_max_bytes BIGINT DEFAULT NULL
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  handler_name VARCHAR(200),
  message_type VARCHAR(500),
  event_data TEXT,
  metadata JSONB,
  scope JSONB,
  status INTEGER,
  attempts INTEGER,
  partition_number INTEGER,
  is_event BOOLEAN,
  error TEXT,
  priority INTEGER,
  stream_position BIGINT,
  derivation_scheme SMALLINT
) AS $$
BEGIN
  IF p_stream_ids IS NULL OR array_length(p_stream_ids, 1) IS NULL THEN
    RETURN;
  END IF;

  -- 740 (#2633): fetch_inbox_batch_in_stream_order (576) verbatim, returning the scheme each row's first claim
  -- recorded. A read only: the claim records it.
  --
  -- 576 (#2551): a stream's rows are ranked in its stream order, never by id: its events by stored version (the receive
  -- order 574 stored them in), its commands by arrival, each kind dealt into the arrival slots it holds. The rank is
  -- returned as stream_position, and the drain dispatches by it.
  --
  -- 162: this function needs both tables, because it returns the message and selects on its claim
  -- state. The LEASE table drives the join: every predicate below is on it, so the narrow table is
  -- scanned and the wide row is fetched only for the rows that survive. The previous form scanned
  -- the wide row to apply the same predicate. i.* is enumerated rather than starred because the
  -- moved columns are no longer on wh_inbox and a star would silently change the result shape.
  RETURN QUERY
  -- Materialized, so each row's stored version is probed once however often the ranking below reads it.
  WITH candidates AS MATERIALIZED (
    SELECT
      i.message_id,
      ist.stream_id,
      i.handler_name,
      i.message_type,
      i.event_data,
      i.metadata,
      i.scope,
      ist.status,
      ist.attempts,
      ist.partition_number,
      ist.is_event,
      ist.error,
      i.priority,
      i.arrival_position,
      ist.received_at,
      ist.derivation_scheme AS recorded_scheme,
      -- An event's stored version: one primary-key probe per leased row. A command has none.
      (SELECT es.version FROM __SCHEMA__.wh_event_store es WHERE es.event_id = i.message_id) AS stored_version
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    -- v0.658 slice 7: mirror of fetch_outbox_batch's Empty/NULL stream handling -- see the matching
    -- comment in the outbox query for the full rationale.
    WHERE (
        ist.stream_id = ANY(p_stream_ids)
        OR ((ist.stream_id IS NULL OR ist.stream_id = __EMPTY_UUID__::uuid)
            AND ist.message_id = ANY(p_stream_ids))
      )
      AND ist.instance_id = p_instance_id
      AND ist.lease_expiry > NOW()
      AND ist.processed_at IS NULL  -- inbox uses processed_at as both production-marker and debug-kept-marker
      -- 230 (#1607): an event is dispatched once it is stored. The emit chain stores a leased event in the claim
      -- that leased it, unless the event waits behind its stream's head; such a row stays leased and unstored,
      -- and completing it would delete it before it ever reached the event store.
      AND (ist.chain_emitted_at IS NOT NULL OR ist.is_event = false OR ist.stream_id IS NULL)
      AND (ist.scheduled_for IS NULL OR ist.scheduled_for <= NOW())
  ),
  -- 1800 (#3346): the last row of each kind the instance could dispatch on each stream: a gate looks no further. Rows with
  -- no stream, or on the empty stream id, are independent messages and have none.
  last_held AS MATERIALIZED (
    SELECT DISTINCT ON (c.stream_id, c.is_event) c.stream_id, c.is_event, c.received_at, c.message_id
    FROM candidates c
    WHERE c.stream_id IS NOT NULL
      AND c.stream_id <> __EMPTY_UUID__::uuid
    ORDER BY c.stream_id, c.is_event, c.received_at DESC, c.message_id DESC
  ),
  -- 1800 (#3346): per stream and kind, the first pending row before that last one that this instance does not hold under a
  -- live lease: a failed row waiting for its retry, a row another instance leases, a row nobody has claimed. A claim leases
  -- a stream only from its first pending row (1711), but when it leased several and the first then failed, the failure
  -- flush released that row alone, and this fetch returned the rows behind it ahead of its retry.
  --
  -- The rule is the claim's (1711): commands and events apart (#721, #1607); a row merely scheduled for later (897), and
  -- one parked for good (Failed, scheduled for 'infinity', 1692), hold back nothing. In the claim's order, received_at then
  -- message_id. The kinds are written as literals, so each probe uses its own index: idx_inbox_state_pending_commands for
  -- commands, idx_inbox_state_stream_order for events. A stream nothing holds back has no row here.
  prefix_gates AS MATERIALIZED (
    SELECT h.stream_id, h.is_event, f.received_at, f.message_id
    FROM last_held h
    CROSS JOIN LATERAL (
      (SELECT g.received_at, g.message_id
       FROM __SCHEMA__.wh_inbox_state g
       WHERE NOT h.is_event
         AND g.stream_id = h.stream_id
         AND g.processed_at IS NULL
         AND g.is_event = FALSE
         AND (g.received_at, g.message_id) < (h.received_at, h.message_id)
         AND (g.instance_id IS DISTINCT FROM p_instance_id OR g.lease_expiry IS NULL OR g.lease_expiry <= NOW())
         AND (g.scheduled_for IS NULL OR g.scheduled_for <= NOW()
              OR ((g.status & 32768) <> 0 AND g.scheduled_for < 'infinity'::TIMESTAMPTZ))
       ORDER BY g.received_at, g.message_id
       LIMIT 1)
      UNION ALL
      (SELECT g.received_at, g.message_id
       FROM __SCHEMA__.wh_inbox_state g
       WHERE h.is_event
         AND g.stream_id = h.stream_id
         AND g.processed_at IS NULL
         AND g.is_event = TRUE
         AND (g.received_at, g.message_id) < (h.received_at, h.message_id)
         AND (g.instance_id IS DISTINCT FROM p_instance_id OR g.lease_expiry IS NULL OR g.lease_expiry <= NOW())
         AND (g.scheduled_for IS NULL OR g.scheduled_for <= NOW()
              OR ((g.status & 32768) <> 0 AND g.scheduled_for < 'infinity'::TIMESTAMPTZ))
       ORDER BY g.received_at, g.message_id
       LIMIT 1)
    ) f
  ),
  -- 1800 (#3346): the rows at or behind a gate, by one pass over the rows and the gates in the claim's order. A join of the
  -- two would do, but a generic plan expects one row of each and compares every row with every gate; this reads each once
  -- whatever the planner expects. Nothing is sorted when no gate was found, the ordinary case.
  behind_gates AS (
    SELECT w.message_id,
           bool_or(w.is_gate) OVER (PARTITION BY w.stream_id, w.is_event ORDER BY w.received_at, w.message_id) AS is_behind
    FROM (SELECT c.message_id, c.stream_id, c.is_event, c.received_at, FALSE AS is_gate FROM candidates c
          UNION ALL
          SELECT p.message_id, p.stream_id, p.is_event, p.received_at, TRUE FROM prefix_gates p) w
    WHERE EXISTS (SELECT 1 FROM prefix_gates)
  ),
  -- 1800 (#3346): what goes out of a stream is a prefix of each kind. The rows behind a gate stay leased here and unread.
  open_rows AS (
    SELECT c.*
    FROM candidates c
    WHERE c.message_id NOT IN (SELECT b.message_id FROM behind_gates b WHERE b.is_behind)
  ),
  -- Each kind's rank in its own order, and the arrival slots each kind holds.
  kinds AS (
    SELECT c.*,
           (c.stored_version IS NOT NULL) AS versioned,
           row_number() OVER (PARTITION BY c.stream_id ORDER BY c.arrival_position) AS slot,
           row_number() OVER (PARTITION BY c.stream_id, (c.stored_version IS NOT NULL)
                              ORDER BY c.stored_version, c.arrival_position) AS kind_rank
    FROM open_rows c
  ),
  -- The row of rank n in its kind takes its kind's n-th slot. Both sides are numbered over the batch in (stream, kind,
  -- rank) order, so they meet on one key.
  by_kind AS (
    SELECT k.*, row_number() OVER (ORDER BY k.stream_id, k.versioned, k.kind_rank) AS pair FROM kinds k
  ),
  slots AS (
    SELECT k.slot, row_number() OVER (ORDER BY k.stream_id, k.versioned, k.slot) AS pair FROM kinds k
  ),
  ranked AS (
    SELECT r.*, s.slot AS rank_in_stream
    FROM by_kind r
    JOIN slots s ON s.pair = r.pair
  ),
  -- Running byte total in the SAME order the rows are returned, so the cut is a suffix of the
  -- slice and stream-FIFO is preserved. Measured on the payload columns because those are what
  -- cross the wire and land on the heap; the fixed-width columns are noise by comparison.
  budgeted AS (
    SELECT
      r.*,
      SUM(COALESCE(octet_length(r.event_data::TEXT), 0)
          + COALESCE(octet_length(r.metadata::TEXT), 0))
        OVER (PARTITION BY r.stream_id ORDER BY r.rank_in_stream
              ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running_bytes
    FROM ranked r
    WHERE r.rank_in_stream <= p_max_per_stream
  )
  SELECT
    b.message_id,
    b.stream_id,
    b.handler_name::VARCHAR(200),
    b.message_type::VARCHAR(500),
    b.event_data::TEXT,
    b.metadata,
    b.scope,
    b.status,
    b.attempts,
    b.partition_number,
    b.is_event,
    b.error,
    b.priority,
    b.rank_in_stream,
    -- 740 (#2633): the scheme the row's first claim recorded; 0 (shared) for a row a build before 740 claimed first.
    COALESCE(b.recorded_scheme, 0)::SMALLINT
  FROM budgeted b
  WHERE p_max_bytes IS NULL
     OR b.rank_in_stream = 1              -- never starve a stream on an oversized head message
     OR b.running_bytes <= p_max_bytes
  ORDER BY b.stream_id, b.rank_in_stream;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.fetch_inbox_batch_with_derivation_scheme(UUID[], UUID, INTEGER, BIGINT) IS
  '740 (#2633): fetch_inbox_batch_in_stream_order (576) returning the derivation scheme each row''s first claim recorded, 0 when none (a row a build before the column claimed first). A read only. A new name, because a function''s result never changes under its name (migration 454). 1800 (#3346): a stream goes out only as a prefix of each kind (commands, events), up to the first pending row of it this instance does not hold under a live lease; a row merely scheduled for later or parked for good holds back nothing.';
