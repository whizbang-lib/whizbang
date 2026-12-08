-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1050_ADoorbellIsRungOnlyWhenACallQueuedOne.sql
-- Date: 2026-12-07
-- Description: A call that queues a doorbell tells its caller so in the same response, and the driver rings only after
--              a call that did (#2937).
--
--              Since 146 a hot call queues its doorbells and the driver runs ring_doorbells() after it commits, as its
--              own round trip and transaction. The driver could not tell whether the call queued anything, so it rang
--              after every completion, flush, commit and store: on an idle fleet about 600 ring calls a minute, each a
--              round trip and a transaction that found the queue empty.
--
--              The first doorbell a transaction queues now raises the notice 'whizbang.doorbell_queued=true'. A notice
--              travels in the call's own response, so the driver learns it without a statement of its own, and rings
--              only when it saw one. The notice is raised once per transaction: a transaction-local setting
--              (whizbang.doorbell_queued) records that it was.
--
--                _queue_doorbell              146's definition copied, plus the notice.
--                _notify_dead_letter_ready    317's definition copied (it queues with its own insert), plus the notice
--                                             when it queued any row.
--
--              Rolling deploys: an older driver ignores the notice and rings after every call, as before. A newer
--              driver on a database before this migration sees no notice and rings nothing after its calls; the
--              migration runs before any worker claims work, and the claim poll is the safety net beneath every ring.
--
--              Cost: one transaction-local setting read per queued doorbell, and one setting write and one notice per
--              transaction that queues any. No statement, row or round trip is added; the ring round trip is removed
--              from every call that queued nothing. Measured on one database (3,000 calls, three rounds): a call that
--              queues nothing saves the ring's round trip and transaction; one that queues pays the notice once.
--
-- Reversal: reversible (the down file restores 146's _queue_doorbell and 317's _notify_dead_letter_ready)
-- Dependencies: 146 (wh_doorbell_queue, _queue_doorbell), 317 (_notify_dead_letter_ready, wh_live_instance_ids)
-- Objects: _queue_doorbell, _notify_dead_letter_ready, _wh_note_doorbell_queued
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/work-coordinator/notifications-and-pgbouncer#doorbells-ring-after-commit</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:HotPathCallsThatQueueNoDoorbell_RingNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:ATransactionThatQueuesDoorbells_RaisesTheNoticeOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_doorbell_queued() RETURNS VOID AS $$
BEGIN
  IF current_setting('whizbang.doorbell_queued', true) IS DISTINCT FROM 'true' THEN
    PERFORM set_config('whizbang.doorbell_queued', 'true', true);
    RAISE NOTICE 'whizbang.doorbell_queued=true';
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_note_doorbell_queued() IS
  '1050 (#2937): raises the notice whizbang.doorbell_queued=true the first time the calling transaction queues a '
  'doorbell, so the driver rings after the call only when it queued one.';

-- <docs>fundamentals/work-coordinator/notifications-and-pgbouncer#doorbells-ring-after-commit</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellRingOnlyWhenQueuedTests.cs:ATransactionThatQueuesDoorbells_RaisesTheNoticeOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellsRingAfterCommitSqlTests.cs:RingDoorbells_DeliversQueuedRingsAndCoalescesDuplicatesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._queue_doorbell(
  p_channel TEXT,
  p_payload TEXT
) RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_doorbell_queue (channel, payload) VALUES (p_channel, COALESCE(p_payload, ''));
  -- 1050 (#2937): _wh_note_doorbell_queued's test, written out here: this runs for every doorbell, and a nested call
  -- costs more than the setting read.
  IF current_setting('whizbang.doorbell_queued', true) IS DISTINCT FROM 'true' THEN
    PERFORM set_config('whizbang.doorbell_queued', 'true', true);
    RAISE NOTICE 'whizbang.doorbell_queued=true';
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._queue_doorbell(TEXT, TEXT) IS
  'Records a doorbell to ring after the caller''s transaction commits (146). A plain insert: takes no lock the '
  'caller does not already hold and never the NOTIFY serialization lock. Rolls back with the caller. The first one '
  'in a transaction raises whizbang.doorbell_queued=true, so the driver knows to ring (1050).';

-- <docs>fundamentals/workers/instance-liveness</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:DeadLetterReady_WakesOnlyInstancesTheRuleCallsLiveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:ADeadLetterThatQueuesDoorbells_RaisesTheNoticeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._notify_dead_letter_ready() RETURNS TRIGGER AS $$
BEGIN
  -- 146: queued, rung after the inserting transaction commits (see ring_doorbells).
  INSERT INTO __SCHEMA__.wh_doorbell_queue (channel, payload)
  SELECT 'wh_work_i_' || instance_id::text, 'deadletter'
  FROM __SCHEMA__.wh_live_instance_ids();   -- 317 (#2027): the instances the one liveness rule calls live
  IF FOUND THEN
    PERFORM __SCHEMA__._wh_note_doorbell_queued();   -- 1050 (#2937)
  END IF;
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;
