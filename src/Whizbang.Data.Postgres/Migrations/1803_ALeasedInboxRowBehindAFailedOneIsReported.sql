-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1803_ALeasedInboxRowBehindAFailedOneIsReported.sql
-- Date: 2026-12-27
-- Description: The report of inbox rows that wait behind their stream's head includes the ones an instance still leases
--              (#3346).
--
--              1715 reported only unleased rows: a claim leases nothing behind a head it cannot take, so a leased row was in
--              flight. When a claim leased several rows and the first then failed, the rows behind it keep their lease and
--              wait for its retry (1800), and no one could see it. They are reported now, with the failed row as the head.
--
--                wh_report_inbox_rows_awaiting_head  copied from its last word (1715), its parameters and columns
--                                       unchanged. It also reads the rows under a live lease, oldest lease first, and
--                                       reports one when a row its holder does not have in flight stands before it. A row
--                                       in flight behind others of the same instance is not waiting, and is not reported.
--
--              Cost: one more range of at most p_scan_rows rows (idx_inbox_state_lease_order), and a head per stream met
--              there. Read only, by an operator; nothing on a claim, a drain or a completion.
--
-- Reversal: reversible (the down file restores 1715's function verbatim)
-- Dependencies: 1715 (wh_report_inbox_rows_awaiting_head), 1800 (the fetch's rule)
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:ALeasedRowBehindAFailedOne_IsReported_WithTheFailedOneAsItsHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InboxRowsAwaitingHeadReportSqlTests.cs:RowsInFlightBehindOthersOfTheirOwnInstance_AreNotWaiting_AndBehindAnotherInstancesTheyAreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_report_inbox_rows_awaiting_head(
  -- The streams to look at. NULL looks at the oldest unleased rows of the inbox.
  p_stream_ids UUID[] DEFAULT NULL,
  -- The most rows read from each priority, from the lapsed leases, from the live leases, from each named stream, and in
  -- search of each head.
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
  -- 1803 (#3346): and, oldest lease first, the rows under a live lease, each with its holder: when a claim leased several
  -- rows of a stream and the first then failed, the rows behind it wait under the lease they have (1800).
  looked_at AS MATERIALIZED (
    SELECT u.* FROM priorities p
    CROSS JOIN LATERAL (
      SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for, NULL::UUID AS held_by
      FROM __SCHEMA__.wh_inbox_state s
      WHERE s.processed_at IS NULL AND s.instance_id IS NULL AND s.priority = p.band
      ORDER BY s.received_at, s.message_id
      LIMIT v_scan
    ) u
    UNION ALL
    (SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for, NULL::UUID
     FROM __SCHEMA__.wh_inbox_state s
     WHERE p_stream_ids IS NULL AND s.processed_at IS NULL AND s.instance_id IS NOT NULL AND s.lease_expiry < v_now
     ORDER BY s.lease_expiry, s.received_at, s.message_id
     LIMIT v_scan)
    UNION ALL
    (SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for, s.instance_id
     FROM __SCHEMA__.wh_inbox_state s
     WHERE p_stream_ids IS NULL AND s.processed_at IS NULL AND s.instance_id IS NOT NULL AND s.lease_expiry >= v_now
     ORDER BY s.lease_expiry, s.received_at, s.message_id
     LIMIT v_scan)
    UNION ALL
    SELECT n.message_id, n.stream_id, n.is_event, n.received_at, n.scheduled_for, CASE WHEN n.lease_expiry >= v_now THEN n.instance_id END
    FROM (SELECT DISTINCT a.id FROM unnest(p_stream_ids) AS a(id)) asked
    CROSS JOIN LATERAL (
      SELECT s.message_id, s.stream_id, s.is_event, s.received_at, s.scheduled_for, s.instance_id, s.lease_expiry
      FROM __SCHEMA__.wh_inbox_state s
      WHERE s.stream_id = asked.id AND s.processed_at IS NULL
      ORDER BY s.received_at, s.message_id
      LIMIT v_scan
    ) n
  ),
  due AS (
    SELECT l.* FROM looked_at l
    WHERE l.stream_id IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
      AND (l.scheduled_for IS NULL OR l.scheduled_for <= v_now)
  ),
  -- Each stream's head, commands and events apart: the claim's rule (1711), with the rows any instance has in flight counted.
  -- A row merely scheduled for later, or parked for good (Failed, scheduled for 'infinity'), holds nothing back. Commands
  -- are read from their own index; events from the stream's, passing its commands.
  -- 1803 (#3346): for a row under a live lease, the rows its own holder has in flight are passed over, as the drain's fetch
  -- passes over them (1800): what it waits for is the first row its holder does not have.
  heads AS MATERIALIZED (
    SELECT k.stream_id AS h_stream_id, k.is_event AS h_is_event, k.held_by AS h_held_by, h.message_id AS h_message_id,
           h.received_at AS h_received_at, h.instance_id, h.lease_expiry,
           h.scheduled_for, h.attempts, h.failure_reason, h.error
    FROM (SELECT DISTINCT d.stream_id, d.is_event, d.held_by FROM due d) k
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
        AND (k.held_by IS NULL OR f.instance_id IS DISTINCT FROM k.held_by OR f.lease_expiry <= v_now)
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
  JOIN heads h ON h.h_stream_id = d.stream_id AND h.h_is_event = d.is_event AND h.h_held_by IS NOT DISTINCT FROM d.held_by
  WHERE CASE WHEN d.held_by IS NULL THEN h.h_message_id IS DISTINCT FROM d.message_id
             -- 1803: a leased row with nothing before it that its holder lacks is in flight, not waiting.
             ELSE (h.h_received_at, h.h_message_id) < (d.received_at, d.message_id) END
  ORDER BY d.received_at, d.message_id;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_report_inbox_rows_awaiting_head(UUID[], INTEGER) IS
  '1715 (#3325, #1630): the pending, due inbox rows no instance has in flight that stand behind the first pending row of their kind on their '
  'stream, oldest first, with that head and what holds it (head_state: leased, retry, unleased, beyond_scan), when the '
  'row was received (the earliest its wait can have begun), and the head''s attempts and last error. Read only, and bounded: at most '
  'p_scan_rows rows of each priority, of the lapsed leases and of the live ones, or of each stream in p_stream_ids, and as many in search of '
  'each head. A row an instance leases and its store pass holds back records the wait itself (failure_reason 30). 1803 (#3346): a row under a live lease is reported when a row its holder does not have in flight stands before it: a drain fetches nothing of it until then (1800).';
