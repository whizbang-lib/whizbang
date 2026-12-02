-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 871_FleetRequestsTheFleetViewAndTheDryRunLedgerArePersisted.sql (#2713, #2714): the lock tables (their
-- parked inbox messages returned to the inbox first), the fleet request's function, the fleet-state view and the dry-run ledger go, and wh_request_operating_mode returns to 860's. Lossy: the
-- view, the ledger and the fleet sequence are gone, so a fleet request after the reversal is applied above none.

SELECT __SCHEMA__.drop_all_overloads('wh_request_fleet_operating_mode');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_hold_acquire');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_release_token');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_park_inbox_message');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_redispatch_parked');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_status');
-- A parked inbox message returns to the inbox as it was before the tables go, so reversing never loses one. Guarded:
-- on a database the lock tables never reached, there is nothing to return.
DO $$
BEGIN
  IF to_regclass('__SCHEMA__.wh_lock_waiters') IS NOT NULL THEN
    INSERT INTO __SCHEMA__.wh_inbox SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_inbox, w.parked_message -> 'inbox_row')).*
    FROM __SCHEMA__.wh_lock_waiters w WHERE w.parked_message ? 'inbox_row' ORDER BY w.request_seq ON CONFLICT DO NOTHING;
    INSERT INTO __SCHEMA__.wh_inbox_state SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_inbox_state, w.parked_message -> 'inbox_state')).*
    FROM __SCHEMA__.wh_lock_waiters w WHERE w.parked_message ? 'inbox_state' ORDER BY w.request_seq ON CONFLICT DO NOTHING;
  END IF;
END
$$;
DROP TABLE IF EXISTS __SCHEMA__.wh_lock_history;
DROP TABLE IF EXISTS __SCHEMA__.wh_lock_waiters;
DROP TABLE IF EXISTS __SCHEMA__.wh_lock_holdings;
DROP TABLE IF EXISTS __SCHEMA__.wh_locks;
DROP SEQUENCE IF EXISTS __SCHEMA__.wh_lock_tokens;
DROP TABLE IF EXISTS __SCHEMA__.wh_operating_dry_run_ledger;
DROP TABLE IF EXISTS __SCHEMA__.wh_operating_fleet_answers;
DROP TABLE IF EXISTS __SCHEMA__.wh_operating_fleet_requests;
DROP TABLE IF EXISTS __SCHEMA__.wh_operating_fleet_instances;

-- Restores the 860 definition (same signature) so a rollback keeps runtime requests working.
-- <docs>operations/operating-mode/changing-the-mode#runtime-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RequestOperatingMode_WritesTheRowItsHistoryAndTheAnnouncement_InSequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RequestOperatingMode_InsideATransactionThatRollsBack_LeavesNoTraceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_request_operating_mode(
  p_mode TEXT,
  p_request_id UUID,
  p_reason TEXT,
  p_actor TEXT,
  p_binding_id UUID
) RETURNS TABLE (sequence BIGINT, changed_at TIMESTAMPTZ)
LANGUAGE plpgsql
AS $$
DECLARE
  v_from TEXT;
  v_sequence BIGINT;
  v_changed_at TIMESTAMPTZ;
BEGIN
  SELECT s.mode INTO v_from FROM __SCHEMA__.wh_operating_state s WHERE s.id = 1 FOR UPDATE;

  INSERT INTO __SCHEMA__.wh_operating_state AS s (id, mode, request_id, reason, actor, binding_id, sequence, changed_at)
  VALUES (1, p_mode, p_request_id, p_reason, p_actor, p_binding_id, 1, now())
  ON CONFLICT (id) DO UPDATE SET
    mode = EXCLUDED.mode,
    request_id = EXCLUDED.request_id,
    reason = EXCLUDED.reason,
    actor = EXCLUDED.actor,
    binding_id = EXCLUDED.binding_id,
    sequence = s.sequence + 1,
    changed_at = EXCLUDED.changed_at
  RETURNING s.sequence, s.changed_at INTO v_sequence, v_changed_at;

  INSERT INTO __SCHEMA__.wh_operating_state_history (source, from_mode, to_mode, reason, actor, request_id)
  VALUES ('Runtime', COALESCE(v_from, 'Normal'), p_mode, p_reason, p_actor, p_request_id);

  PERFORM __SCHEMA__.wh_publish_signal('wh_operating_state', v_sequence::TEXT, 'operating-state-changed');

  RETURN QUERY SELECT v_sequence, v_changed_at;
END;
$$;

-- RECLAIM: not required: wh_operating_state holds one row per service database, so the dropped bytes are negligible.
ALTER TABLE __SCHEMA__.wh_operating_state DROP COLUMN IF EXISTS expires_at;
-- RECLAIM: not required: one row per service database.
ALTER TABLE __SCHEMA__.wh_operating_state DROP COLUMN IF EXISTS fleet_request_id;
-- RECLAIM: not required: one row per service database.
ALTER TABLE __SCHEMA__.wh_operating_state DROP COLUMN IF EXISTS fleet_sequence;
-- RECLAIM: not required: one row per service database.
ALTER TABLE __SCHEMA__.wh_operating_state DROP COLUMN IF EXISTS source;
