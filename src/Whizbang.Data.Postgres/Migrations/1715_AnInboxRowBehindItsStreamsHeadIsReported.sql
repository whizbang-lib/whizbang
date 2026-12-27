-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1715_AnInboxRowBehindItsStreamsHeadIsReported.sql
-- Date: 2026-12-26
-- Description: An operator can see which inbox rows wait behind their stream's head, and what holds the head (#3325, #1630).
--
--              Since 551 (#1630) a row the store pass held back behind its stream's head recorded the wait in its own columns
--              (failure_reason 30, with the stream and when the wait began). That took a lease: the claim leased the row, and
--              the store pass, writing the row anyway, said why it kept it back. Since 1711 a claim leases nothing behind a
--              head it cannot take, so nothing writes to such a row. It read as a fresh one, or kept the lease expiry of an
--              earlier holder ("process terminated mid-dispatch"), which is the misreading #1630 set out to end.
--
--              Marking it from the claim would be a write on the claim path, for a fact the stream's own rows already state.
--              So it is derived when it is read:
--
--                wh_report_inbox_rows_awaiting_head  new, read only. Each pending, due, unleased row of a stream that is not
--                                       the first of its kind (events, commands) there, with that first row, the head: who
--                                       leases it and until when, or when its retry is due, and its attempts and last
--                                       error. The head is found by the rule the claim leases by (1711).
--
--              A row an instance already leases when its head is taken elsewhere is still held back by the store pass, which
--              still records 30 on it.
--
--              Cost: nothing on a claim, a drain or a completion. The report reads at most p_scan_rows of the oldest unleased
--              rows of each priority (idx_inbox_state_unowned) and of the lapsed leases
--              (idx_inbox_state_lease_order), then looks for each stream's head within p_scan_rows rows of the stream's first
--              (idx_inbox_state_pending_commands, idx_inbox_state_stream_order). Numbers: plans/3002-work-table-lock-order.md.
--
-- Reversal: reversible (the down file drops the function)
-- Dependencies: 162 (wh_inbox_state and its indexes), 1711 (the rule of what ends a stream)
-- Objects: wh_report_inbox_rows_awaiting_head
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_report_inbox_rows_awaiting_head');

-- <docs>fundamentals/work-coordinator/claim-loop#a-row-waiting-for-its-stream-head</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_ARowHeldBackBehindAnUnstoredHead_ShowsItAwaitsTheStreamHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_AWaitingRowWhoseLeaseLapsed_IsReclaimedStillAwaitingTheHead_NotAsALeaseExpiryAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_OnceTheHeadIsHeld_TheWaitingRowIsStored_AndNoLongerShowsItWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AwaitingStreamHeadSqlTests.cs:Claim_AHeldBackRowCarryingAnEarlierLeaseExpiry_ShowsItAwaitsTheHeadInsteadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:AHeadInDeferredRetry_IsNamedWithItsFailureAndWhenItIsTriedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:AHeadNobodyHolds_IsUnleased_AndSoIsOneWhoseLeaseLapsedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:CommandsAndEvents_WaitForTheirOwnHeadsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:WhatHoldsNothingBack_IsNoHead_AndARowNotYetDue_AStreamlessRow_AndADoneRow_DoNotWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:NamedStreams_AreReadWhateverStandsBeforeThem_AndNoOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:AnEventBehindMoreCommandsThanTheScanReads_SaysItsHeadWasNotFoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:TheReport_LocksAndWritesNothing_AndReadsByIndexNeverTheBacklogAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_report_inbox_rows_awaiting_head(
  -- The streams to look at. NULL looks at the oldest unleased rows of the inbox.
  p_stream_ids UUID[] DEFAULT NULL,
  -- The most rows read from each priority, from the lapsed leases, from each named stream, and in search of each head.
  p_scan_rows INTEGER DEFAULT 1000
) RETURNS TABLE(
  message_id UUID,
  stream_id UUID,
  is_event BOOLEAN,
  -- When the row was received. The head was received no later, so the row has stood behind it since then. When the head was
  -- leased, or first failed, is not recorded, so this is when the wait can have begun, not when it did.
  row_received_at TIMESTAMPTZ,
  -- The first pending row of the same kind on the stream: what the row waits for. NULL when head_state is beyond_scan.
  head_message_id UUID,
  -- leased: under an instance's live lease. retry: failed, and waiting for its next attempt. unleased: nobody leases it and
  -- it is due, so the next claim takes it; one that stays so is locked by a session, or no instance owns its partition.
  -- beyond_scan: not among the first p_scan_rows pending rows of the stream.
  head_state TEXT,
  -- The instance that leases the head, when it is leased.
  head_instance_id UUID,
  -- When the head's lease ends (leased) or its next attempt is due (retry).
  head_until TIMESTAMPTZ,
  head_attempts INTEGER,
  head_failure_reason INTEGER,
  head_error TEXT
) LANGUAGE plpgsql STABLE
-- The branches and bounds depend on the arguments, and a plan that cannot read them prices each bound as a tenth of the queue.
SET plan_cache_mode = force_custom_plan
AS $$
#variable_conflict use_column
DECLARE
  v_now TIMESTAMPTZ := NOW();
  v_scan INTEGER := GREATEST(COALESCE(p_scan_rows, 1000), 1);
  -- A priority is one of a few bands; the bound only keeps a queue with a number per row from being walked by number.
  c_max_priorities CONSTANT INTEGER := 100;
BEGIN
  RETURN QUERY
  -- The priorities with unleased rows, each found by one descent of idx_inbox_state_unowned (priority, received_at,
  -- message_id), so each one's oldest rows are a range of it.
  WITH RECURSIVE priorities AS (
    (SELECT s.priority AS band, 1 AS found
     FROM __SCHEMA__.wh_inbox_state s
     WHERE p_stream_ids IS NULL AND s.processed_at IS NULL AND s.instance_id IS NULL
     ORDER BY s.priority
     LIMIT 1)
    UNION ALL
    SELECT n.priority, p.found + 1
    FROM priorities p
    CROSS JOIN LATERAL (
      SELECT s.priority
      FROM __SCHEMA__.wh_inbox_state s
      WHERE s.processed_at IS NULL AND s.instance_id IS NULL AND s.priority > p.band
      ORDER BY s.priority
      LIMIT 1
    ) n
    WHERE p.found < c_max_priorities
  ),
  -- The rows looked at. Each range is cut before a row's schedule is tested, so timers cannot stretch it.
  looked_at AS MATERIALIZED (
    SELECT u.* FROM priorities p
    CROSS JOIN LATERAL (
      SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for
      FROM __SCHEMA__.wh_inbox_state s
      WHERE s.processed_at IS NULL AND s.instance_id IS NULL AND s.priority = p.band
      ORDER BY s.received_at, s.message_id
      LIMIT v_scan
    ) u
    UNION ALL
    (SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for
     FROM __SCHEMA__.wh_inbox_state s
     WHERE p_stream_ids IS NULL AND s.processed_at IS NULL AND s.instance_id IS NOT NULL AND s.lease_expiry < v_now
     ORDER BY s.lease_expiry, s.received_at, s.message_id
     LIMIT v_scan)
    UNION ALL
    SELECT n.message_id, n.stream_id, n.is_event, n.received_at, n.scheduled_for
    FROM (SELECT DISTINCT a.id FROM unnest(p_stream_ids) AS a(id)) asked
    CROSS JOIN LATERAL (
      SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for, s.instance_id, s.lease_expiry
      FROM __SCHEMA__.wh_inbox_state s
      WHERE s.stream_id = asked.id AND s.processed_at IS NULL
      ORDER BY s.received_at, s.message_id
      LIMIT v_scan
    ) n
    WHERE n.instance_id IS NULL OR n.lease_expiry < v_now
  ),
  due AS (
    SELECT l.* FROM looked_at l
    WHERE l.stream_id IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
      AND (l.scheduled_for IS NULL OR l.scheduled_for <= v_now)
  ),
  -- Each stream's head, commands and events apart: the claim's rule (1711), with the rows any instance has in flight counted.
  -- A row merely scheduled for later, or parked for good (Failed, scheduled for 'infinity'), holds nothing back. Commands
  -- are read from their own index; events from the stream's, passing its commands.
  heads AS MATERIALIZED (
    SELECT k.stream_id AS h_stream_id, k.is_event AS h_is_event, h.message_id AS h_message_id, h.instance_id, h.lease_expiry,
           h.scheduled_for, h.attempts, h.failure_reason, h.error
    FROM (SELECT DISTINCT d.stream_id, d.is_event FROM due d) k
    LEFT JOIN LATERAL (
      SELECT f.*
      FROM (
        (SELECT s.message_id, s.received_at, s.is_event, s.instance_id, s.lease_expiry, s.scheduled_for, s.status, s.attempts,
                s.failure_reason, s.error
         FROM __SCHEMA__.wh_inbox_state s
         WHERE NOT k.is_event AND s.stream_id = k.stream_id AND s.processed_at IS NULL AND s.is_event = FALSE
         ORDER BY s.received_at, s.message_id
         LIMIT v_scan)
        UNION ALL
        (SELECT s.message_id, s.received_at, s.is_event, s.instance_id, s.lease_expiry, s.scheduled_for, s.status, s.attempts,
                s.failure_reason, s.error
         FROM __SCHEMA__.wh_inbox_state s
         WHERE k.is_event AND s.stream_id = k.stream_id AND s.processed_at IS NULL
         ORDER BY s.received_at, s.message_id
         LIMIT v_scan)
      ) f
      WHERE f.is_event = k.is_event
        AND (f.scheduled_for IS NULL OR f.scheduled_for <= v_now
             OR ((f.status & 32768) <> 0 AND f.scheduled_for < 'infinity'::TIMESTAMPTZ))
      ORDER BY f.received_at, f.message_id
      LIMIT 1
    ) h ON TRUE
  )
  SELECT d.message_id, d.stream_id, d.is_event, d.received_at, h.h_message_id,
         CASE
           WHEN h.h_message_id IS NULL THEN 'beyond_scan'
           WHEN h.instance_id IS NOT NULL AND h.lease_expiry > v_now THEN 'leased'
           WHEN h.scheduled_for > v_now THEN 'retry'
           ELSE 'unleased'
         END,
         CASE WHEN h.lease_expiry > v_now THEN h.instance_id END,
         CASE WHEN h.instance_id IS NOT NULL AND h.lease_expiry > v_now THEN h.lease_expiry
              WHEN h.scheduled_for > v_now THEN h.scheduled_for END,
         h.attempts, h.failure_reason, h.error
  FROM due d
  JOIN heads h ON h.h_stream_id = d.stream_id AND h.h_is_event = d.is_event
  WHERE h.h_message_id IS DISTINCT FROM d.message_id
  ORDER BY d.received_at, d.message_id;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_report_inbox_rows_awaiting_head(UUID[], INTEGER) IS
  '1715 (#3325, #1630): the pending, due, unleased inbox rows that stand behind the first pending row of their kind on their '
  'stream, oldest first, with that head and what holds it (head_state: leased, retry, unleased, beyond_scan), when the '
  'row was received (the earliest its wait can have begun), and the head''s attempts and last error. Read only, and bounded: at most '
  'p_scan_rows rows of each priority and of the lapsed leases, or of each stream in p_stream_ids, and as many in search of '
  'each head. A row an instance leases and its store pass holds back records the wait itself (failure_reason 30).';
