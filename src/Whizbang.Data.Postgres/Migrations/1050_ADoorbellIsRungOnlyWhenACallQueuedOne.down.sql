-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1050_ADoorbellIsRungOnlyWhenACallQueuedOne.sql (#2937): restores 146's _queue_doorbell and 317's
-- _notify_dead_letter_ready, which raise no notice, and drops 1050's helper. A driver that rings only on the notice
-- must not run against the reversed schema: it would ring nothing, and only the claim poll would wake the work.
-- Objects: _queue_doorbell, _notify_dead_letter_ready, _wh_note_doorbell_queued

-- <docs>fundamentals/work-coordinator/notifications-and-pgbouncer#doorbells-ring-after-commit</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DoorbellsRingAfterCommitSqlTests.cs:RingDoorbells_DeliversQueuedRingsAndCoalescesDuplicatesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._queue_doorbell(
  p_channel TEXT,
  p_payload TEXT
) RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_doorbell_queue (channel, payload) VALUES (p_channel, COALESCE(p_payload, ''));
END;
$$ LANGUAGE plpgsql;

-- <docs>fundamentals/workers/instance-liveness</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LivenessRuleReadersSqlTests.cs:DeadLetterReady_WakesOnlyInstancesTheRuleCallsLiveAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._notify_dead_letter_ready() RETURNS TRIGGER AS $$
BEGIN
  -- 146: queued, rung after the inserting transaction commits (see ring_doorbells).
  INSERT INTO __SCHEMA__.wh_doorbell_queue (channel, payload)
  SELECT 'wh_work_i_' || instance_id::text, 'deadletter'
  FROM __SCHEMA__.wh_live_instance_ids();   -- 317 (#2027): the instances the one liveness rule calls live
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP FUNCTION IF EXISTS __SCHEMA__._wh_note_doorbell_queued();
