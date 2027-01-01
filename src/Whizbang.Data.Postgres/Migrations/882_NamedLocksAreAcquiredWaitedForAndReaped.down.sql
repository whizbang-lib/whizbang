-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 882_NamedLocksAreAcquiredWaitedForAndReaped.sql (#1390): the named-lock engine's functions go,
-- wh_lock_release_token returns to 871's, and the columns and table 882 added are dropped. A command parked on a named
-- lock returns to the inbox as it was (a build before 882 runs it without the lock), and the named-lock holdings and
-- waiters are removed, since nothing before 882 can release them. Lossy: those holdings and the recorded timeline go.
-- The operating mode's holdings and parked messages (holder kind 3, no holder kind on a waiter) are kept.

DO $$
BEGIN
  INSERT INTO __SCHEMA__.wh_inbox SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_inbox, w.parked_message -> 'inbox_row')).*
  FROM __SCHEMA__.wh_lock_waiters w WHERE w.holder_kind IS NOT NULL AND w.parked_message ? 'inbox_row'
  ORDER BY w.request_seq ON CONFLICT DO NOTHING;
  INSERT INTO __SCHEMA__.wh_inbox_state SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_inbox_state, w.parked_message -> 'inbox_state')).*
  FROM __SCHEMA__.wh_lock_waiters w WHERE w.holder_kind IS NOT NULL AND w.parked_message ? 'inbox_state'
  ORDER BY w.request_seq ON CONFLICT DO NOTHING;
  DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.holder_kind IS NOT NULL;
  DELETE FROM __SCHEMA__.wh_lock_holdings h WHERE h.holder_kind <> 3;
EXCEPTION WHEN undefined_table OR undefined_column THEN
  -- A database 882 never reached (no lock tables, or none of 882's columns) has nothing to return.
  RAISE NOTICE '882 reverse: no named-lock rows to return (%)', SQLERRM;
END
$$;

SELECT __SCHEMA__.drop_all_overloads('wh_lock_definition_drift');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_failover_check');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_purge');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_waiters_list');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_holdings_list');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_find_cycles');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_reap');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_cancel_waits');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_abandon_wait');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_pickup');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_park_request');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_enqueue');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_enqueue_row');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_resolve_victim');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_cycle');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_assert');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_is_held');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_renew_operation');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_renew');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_release_operation');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_release_token');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_release_tokens');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_release_keys');
SELECT __SCHEMA__.drop_all_overloads('wh_lock_acquire');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_clear_void');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_grant_waiters');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_hold');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_vacate');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_void_reason');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_carried');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_try_key');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_fits');
SELECT __SCHEMA__.drop_all_overloads('_wh_lock_key');

DROP TABLE IF EXISTS __SCHEMA__.wh_lock_store_epoch;
DROP INDEX IF EXISTS __SCHEMA__.ix_wh_lock_waiters_deadline;
DROP INDEX IF EXISTS __SCHEMA__.ix_wh_lock_waiters_operation_id;
DROP INDEX IF EXISTS __SCHEMA__.ix_wh_lock_holdings_key;

-- RECLAIM: not required: the lock tables hold one row per live holding or waiter, which churn and are rewritten on
--          every grant and release, so no dropped bytes outlive the next hand-off.
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS acquired_by_message_id;
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS kind_permits;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS kind;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS lease;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS holder_kind;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS lock_order;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_waiters DROP COLUMN IF EXISTS permits;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS failover_suspect;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS lock_order;  -- RECLAIM: as noted above
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS permits;  -- RECLAIM: as noted above

-- ---------------------------------------------------------------------------------------------
-- wh_lock_release_token: releases a holding (history row), then hands off to the key's waiters (8.2).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/app-hooks#parked-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:Release_HandsOffToTheKeysWaiters_InRequestOrder_AndAStaleTokenIsANoOpAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_release_token(
  p_token BIGINT,
  p_reason TEXT,
  p_actor TEXT
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  v_holding RECORD;
BEGIN
  SELECT h.* INTO v_holding FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = p_token;
  IF NOT FOUND THEN
    RETURN FALSE;
  END IF;
  PERFORM 1 FROM __SCHEMA__.wh_locks l
  WHERE l.lock_name = v_holding.lock_name AND l.scope_key = v_holding.scope_key AND l.lock_key = v_holding.lock_key FOR UPDATE;

  DELETE FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = p_token;
  IF NOT FOUND THEN
    -- Another release took it first.
    RETURN FALSE;
  END IF;
  INSERT INTO __SCHEMA__.wh_lock_history
    (token, lock_name, scope_key, lock_key, operation_id, holder_instance_id, acquired_at, vacated_at, reason, actor)
  VALUES (p_token, v_holding.lock_name, v_holding.scope_key, v_holding.lock_key, v_holding.operation_id,
          v_holding.holder_instance_id, v_holding.acquired_at, now(), p_reason, p_actor);
  UPDATE __SCHEMA__.wh_locks l
  SET exclusive_token = CASE WHEN l.exclusive_token = p_token THEN NULL ELSE l.exclusive_token END,
      shared_held = CASE WHEN v_holding.mode = 0 THEN GREATEST(l.shared_held - 1, 0) ELSE l.shared_held END
  WHERE l.lock_name = v_holding.lock_name AND l.scope_key = v_holding.scope_key AND l.lock_key = v_holding.lock_key;

  -- Hand-off: with no exclusive holding left, every shared waiter ahead of the first exclusive one is granted, in
  -- request order. A parked waiter has no pickup window: its message is re-dispatched, and never lapses.
  UPDATE __SCHEMA__.wh_lock_waiters w
  SET granted_token = nextval('__SCHEMA__.wh_lock_tokens'),
      pickup_expires_at = CASE WHEN w.waiter_kind = 1 THEN NULL ELSE now() + INTERVAL '30 seconds' END
  WHERE w.lock_name = v_holding.lock_name AND w.scope_key = v_holding.scope_key AND w.lock_key = v_holding.lock_key
    AND w.granted_token IS NULL AND w.mode = 0
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_lock_holdings x
      WHERE x.lock_name = w.lock_name AND x.scope_key = w.scope_key AND x.lock_key = w.lock_key AND x.mode = 1)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_lock_waiters e
      WHERE e.lock_name = w.lock_name AND e.scope_key = w.scope_key AND e.lock_key = w.lock_key
        AND e.mode = 1 AND e.granted_token IS NULL AND e.request_seq < w.request_seq);

  PERFORM __SCHEMA__.wh_publish_signal('wh_lock_released', p_token::TEXT, 'lock-released');
  RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_release_token(BIGINT, TEXT, TEXT) IS
  '871 (#2714, #1390): releases a holding with its reason and actor in wh_lock_history and hands off to the key''s '
  'compatible waiters in request order; a stale token is a no-op (false).';
