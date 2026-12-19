-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1414_AHoldingIsJudgedByOneRule.sql (#3152), reversible: wh_lock_is_held, wh_lock_renew,
-- wh_lock_renew_operation, _wh_lock_clear_void and wh_lock_reap go back to their 882 definitions, and _wh_lock_standing,
-- which nothing then calls, goes.
-- Objects: _wh_lock_standing, wh_lock_is_held, wh_lock_renew, wh_lock_renew_operation, _wh_lock_clear_void, wh_lock_reap
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_clear_void: vacates the key's void holdings (takeover), renewing those live work still carries.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:AnExpiredHolding_IsTakenOver_WithItsReasonAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_clear_void(p_name TEXT, p_scope TEXT, p_key TEXT)
RETURNS TABLE (token BIGINT, operation_id UUID, reason TEXT, holder_kind SMALLINT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_holding RECORD;
  v_reason TEXT;
BEGIN
  FOR v_holding IN
    SELECT h.* FROM __SCHEMA__.wh_lock_holdings h
    WHERE h.lock_name = p_name AND h.scope_key = p_scope AND h.lock_key = p_key
    ORDER BY h.token
  LOOP
    v_reason := __SCHEMA__._wh_lock_void_reason(v_holding.holder_kind, v_holding.holder_instance_id, v_holding.lease_expires_at);
    CONTINUE WHEN v_reason IS NULL;
    IF v_reason = 'expired' AND v_holding.holder_kind IN (0, 1) AND __SCHEMA__._wh_lock_carried(v_holding.token, v_holding.acquired_at) THEN
      UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease WHERE h.token = v_holding.token;
      token := v_holding.token;
      operation_id := v_holding.operation_id;
      holder_kind := v_holding.holder_kind;
      reason := 'renewed';
      RETURN NEXT;
      CONTINUE;
    END IF;
    PERFORM __SCHEMA__._wh_lock_vacate(v_holding.token, v_reason, 'lock-engine');
    token := v_holding.token;
    operation_id := v_holding.operation_id;
    holder_kind := v_holding.holder_kind;
    reason := v_reason;
    RETURN NEXT;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_clear_void(TEXT, TEXT, TEXT) IS
  '882 (#1390): vacates the key''s expired and void holdings (or renews one live work carries), returning each.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_renew / wh_lock_renew_operation: extends live holdings' leases; a void one is refused.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/session-locks#keepalive</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_renew(p_tokens BIGINT[])
RETURNS TABLE (token BIGINT, lease_expires_at TIMESTAMPTZ)
LANGUAGE sql
SET timezone = 'UTC'
AS $$
  UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease
  WHERE h.token = ANY(p_tokens) AND h.holder_kind <> 3
    AND __SCHEMA__._wh_lock_void_reason(h.holder_kind, h.holder_instance_id, h.lease_expires_at) IS NULL
  RETURNING h.token, h.lease_expires_at
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_renew(BIGINT[]) IS
  '882 (#1390): renews the live holdings among p_tokens (a lapsed or void one is not renewed).';

-- <docs>fundamentals/locks/sagas#watchdog</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_renew_operation(p_operation_id UUID)
RETURNS INT
LANGUAGE sql
SET timezone = 'UTC'
AS $$
  WITH renewed AS (
    UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease
    WHERE h.operation_id = p_operation_id AND h.holder_kind <> 3 AND h.lease_expires_at > now()
    RETURNING 1)
  SELECT count(*)::INT FROM renewed
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_renew_operation(UUID) IS
  '882 (#1390): renews every live holding of an operation (a saga''s, on watchdog progress); the count.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_is_held / wh_lock_assert: application fencing (a token is valid only while its holding holds).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#fencing</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:Assert_RaisesWhl01_ForAStaleOrLapsedToken_AndPassesAValidOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_is_held(p_token BIGINT)
RETURNS BOOLEAN
LANGUAGE sql STABLE
SET timezone = 'UTC'
AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_lock_holdings h
    WHERE h.token = p_token AND __SCHEMA__._wh_lock_void_reason(h.holder_kind, h.holder_instance_id, h.lease_expires_at) IS NULL)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_is_held(BIGINT) IS
  '882 (#1390): whether p_token is a current, valid holding.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_reap: the maintenance sweep (bounded, SKIP LOCKED): expired and void holdings (with passive renewal),
-- waiters past their deadline, and hand-offs never picked up.
-- ---------------------------------------------------------------------------------------------
-- Rows: kind holding (reason expired | holder_dead | renewed | stuck_waiter) or waiter (reason timeout).
-- <docs>operations/locks/lock-operations#the-reaper</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedByAPendingInboxRow_IsRenewed_NotExpiredAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_reap(p_batch INT, p_pickup INTERVAL)
RETURNS TABLE (kind TEXT, token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, operation_id UUID, holder_kind SMALLINT,
               reason TEXT, message_id UUID, message_type TEXT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_row RECORD;
  v_h RECORD;
  v_reason TEXT;
  v_released BOOLEAN := FALSE;
BEGIN
  -- Every write locks the key first, and a key another transaction holds is skipped for the next sweep, so the reaper
  -- never waits and never takes two locks in an order an acquire or a release could take in reverse.

  -- Holdings whose lease ran out (operations, sagas, sessions), and sessions whose instance died.
  FOR v_row IN
    SELECT h.token, h.lock_name, h.scope_key, h.lock_key FROM __SCHEMA__.wh_lock_holdings h
    WHERE h.holder_kind <> 3
      AND __SCHEMA__._wh_lock_void_reason(h.holder_kind, h.holder_instance_id, h.lease_expires_at) IS NOT NULL
    ORDER BY h.lease_expires_at
    LIMIT p_batch
  LOOP
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key);
    SELECT h.* INTO v_h FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = v_row.token;
    CONTINUE WHEN NOT FOUND;
    v_reason := __SCHEMA__._wh_lock_void_reason(v_h.holder_kind, v_h.holder_instance_id, v_h.lease_expires_at);
    CONTINUE WHEN v_reason IS NULL;
    IF v_reason = 'expired' AND v_h.holder_kind IN (0, 1) AND __SCHEMA__._wh_lock_carried(v_h.token, v_h.acquired_at) THEN
      UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease WHERE h.token = v_h.token;
      v_reason := 'renewed';
    ELSE
      PERFORM __SCHEMA__._wh_lock_vacate(v_h.token, v_reason, 'lock-reaper');
      PERFORM __SCHEMA__._wh_lock_grant_waiters(v_h.lock_name, v_h.scope_key, v_h.lock_key, p_pickup);
      v_released := TRUE;
    END IF;
    kind := 'holding'; token := v_h.token; lock_name := v_h.lock_name; scope_key := v_h.scope_key;
    lock_key := v_h.lock_key; operation_id := v_h.operation_id; holder_kind := v_h.holder_kind; reason := v_reason;
    message_id := NULL; message_type := NULL;
    RETURN NEXT;
  END LOOP;

  -- Hand-offs a local waiter never picked up: the holding goes, the waiter with it.
  FOR v_row IN
    SELECT w.request_seq, w.lock_name, w.scope_key, w.lock_key FROM __SCHEMA__.wh_lock_waiters w
    WHERE w.waiter_kind = 0 AND w.granted_token IS NOT NULL AND w.pickup_expires_at <= now()
    ORDER BY w.request_seq
    LIMIT p_batch
  LOOP
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key);
    DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = v_row.request_seq RETURNING w.* INTO v_h;
    CONTINUE WHEN NOT FOUND;
    UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
    WHERE l.lock_name = v_h.lock_name AND l.scope_key = v_h.scope_key AND l.lock_key = v_h.lock_key;
    PERFORM __SCHEMA__._wh_lock_vacate(v_h.granted_token, 'stuck_waiter', 'lock-reaper');
    PERFORM __SCHEMA__._wh_lock_grant_waiters(v_h.lock_name, v_h.scope_key, v_h.lock_key, p_pickup);
    v_released := TRUE;
    kind := 'holding'; token := v_h.granted_token; lock_name := v_h.lock_name; scope_key := v_h.scope_key;
    lock_key := v_h.lock_key; operation_id := v_h.operation_id; holder_kind := v_h.holder_kind; reason := 'stuck_waiter';
    message_id := NULL; message_type := NULL;
    RETURN NEXT;
  END LOOP;

  -- Waiters past their deadline (a parked command is dropped here; the caller refuses it).
  FOR v_row IN
    SELECT w.request_seq, w.lock_name, w.scope_key, w.lock_key FROM __SCHEMA__.wh_lock_waiters w
    WHERE w.granted_token IS NULL AND w.deadline <= now()
    ORDER BY w.deadline
    LIMIT p_batch
  LOOP
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key);
    DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = v_row.request_seq AND w.granted_token IS NULL
    RETURNING w.* INTO v_h;
    CONTINUE WHEN NOT FOUND;
    UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
    WHERE l.lock_name = v_h.lock_name AND l.scope_key = v_h.scope_key AND l.lock_key = v_h.lock_key;
    PERFORM __SCHEMA__._wh_lock_grant_waiters(v_h.lock_name, v_h.scope_key, v_h.lock_key, p_pickup);
    v_released := TRUE;
    kind := 'waiter'; token := v_h.request_seq; lock_name := v_h.lock_name; scope_key := v_h.scope_key;
    lock_key := v_h.lock_key; operation_id := v_h.operation_id; holder_kind := v_h.holder_kind; reason := 'timeout';
    message_id := v_h.parked_message_id; message_type := v_h.parked_message->>'message_type';
    RETURN NEXT;
  END LOOP;

  -- Backstop: a key whose queue head fits but was not handed off (a hand-off skipped a busy key) moves on.
  FOR v_row IN
    SELECT DISTINCT w.lock_name, w.scope_key, w.lock_key FROM __SCHEMA__.wh_lock_waiters w
    WHERE w.granted_token IS NULL
    LIMIT p_batch
  LOOP
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key);
    IF __SCHEMA__._wh_lock_grant_waiters(v_row.lock_name, v_row.scope_key, v_row.lock_key, p_pickup) > 0 THEN
      v_released := TRUE;
    END IF;
  END LOOP;

  IF v_released THEN
    PERFORM __SCHEMA__.wh_publish_signal('wh_lock_released', '0', 'lock-released');
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_reap(INT, INTERVAL) IS
  '882 (#1390): reaps expired and void holdings (renewing those live work carries, D3), unclaimed hand-offs and '
  'waiters past their deadline, each bounded by p_batch, and hands the keys off.';

DROP FUNCTION IF EXISTS __SCHEMA__._wh_lock_standing(BIGINT);
