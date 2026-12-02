-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 882_NamedLocksAreAcquiredWaitedForAndReaped.sql
-- Date: 2026-12-02
-- Description: The named-lock engine (#1390) on the lock tables 871 created: acquire (one or several keys, all or
--              nothing), re-entry by operation, release by operation or token with FIFO hand-off, renewal, fencing,
--              waiting (a local waiter or a parked inbox message), deadlock detection, the reaper (with passive renewal
--              by the work that carries a grant), the operator's reads, purge and failover marking.
--
--              1. wh_lock_holdings gains permits (a holding's weight in a semaphore, D12), lock_order (the definition's
--                 Order, for the run-time order rule) and failover_suspect. wh_lock_waiters gains permits, lock_order,
--                 holder_kind, lease, kind and kind_permits (what a hand-off grants) and the acquiring message.
--                 wh_lock_store_epoch (new, one row) remembers the database's timeline for failover detection.
--              2. One compatibility rule per kind (exclusive and session: one holder; read-write: any number shared or
--                 one exclusive; semaphore: the weights of its holdings fit its permits), and a key is granted to a new
--                 request only when nobody waits on it (FIFO; no barging past a heavy waiter).
--              3. A definition that changed applies at once (D13): the key row takes the caller's kind and permits, and
--                 holdings granted under the old rules keep them until they end.
--              4. A holding whose lease ran out is first checked for live work carrying its grant (a pending inbox or
--                 outbox row, or an event stored since it was acquired, whose hops carry its token): when one does, the
--                 lease is renewed instead (D3, passive renewal); otherwise it is vacated as expired. A session holding
--                 is void as soon as its instance is not live by the one liveness rule (wh_instance_is_live).
--              5. wh_lock_release_token (871) is redefined to hand off through the same grant rule: a waiter with an
--                 operation is given a holding of its own (8.2), an operating-mode parked waiter is granted as before.
--              Nothing touches the claim, the inbox or the outbox functions; a service that takes no lock pays nothing.
--              Number 882: the next free number after the ones taken on develop (881) and in open pull requests.
--
-- Reversal: lossy
-- Dependencies: 106 (wh_instance_evictions), 316 (wh_instance_is_live), 330 (wh_publish_signal), 626 (_wh_uuid_v7), 871 (the lock tables, wh_lock_release_token)
-- Objects: wh_lock_holdings, wh_lock_waiters, wh_lock_store_epoch, _wh_lock_key, _wh_lock_fits, _wh_lock_carried,
--          _wh_lock_void_reason, _wh_lock_vacate, _wh_lock_grant_waiters, _wh_lock_clear_void, _wh_lock_cycle,
--          _wh_lock_resolve_victim, wh_lock_acquire, wh_lock_release_operation, wh_lock_release_tokens,
--          wh_lock_release_token, wh_lock_renew, wh_lock_renew_operation, wh_lock_is_held, wh_lock_assert,
--          wh_lock_enqueue, wh_lock_park_request, wh_lock_pickup, wh_lock_abandon_wait, wh_lock_cancel_waits,
--          wh_lock_reap, wh_lock_find_cycles, wh_lock_holdings_list, wh_lock_waiters_list, wh_lock_purge,
--          wh_lock_failover_check, wh_lock_definition_drift
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).
--
--   kind:        0 exclusive, 1 read-write, 2 semaphore, 3 session
--   mode:        0 shared, 1 exclusive
--   holder_kind: 0 operation, 1 saga, 2 session, 3 operating mode
--   waiter_kind: 0 local, 1 parked
--   priority:    the work bucket (0 interactive, 1 standard, 2 background, 3 idle)

ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS permits INT NOT NULL DEFAULT 1;
ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS lock_order INT NOT NULL DEFAULT 0;
ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS failover_suspect BOOLEAN NOT NULL DEFAULT FALSE;

ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS permits INT NOT NULL DEFAULT 1;
ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS lock_order INT NOT NULL DEFAULT 0;
ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS holder_kind SMALLINT NULL;
ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS lease INTERVAL NULL;
ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS kind SMALLINT NULL;
ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS kind_permits INT NULL;
ALTER TABLE __SCHEMA__.wh_lock_waiters ADD COLUMN IF NOT EXISTS acquired_by_message_id UUID NULL;

CREATE INDEX IF NOT EXISTS ix_wh_lock_holdings_key ON __SCHEMA__.wh_lock_holdings (lock_name, scope_key, lock_key);
CREATE INDEX IF NOT EXISTS ix_wh_lock_waiters_operation_id
  ON __SCHEMA__.wh_lock_waiters (operation_id) WHERE operation_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wh_lock_waiters_deadline ON __SCHEMA__.wh_lock_waiters (deadline);

COMMENT ON COLUMN __SCHEMA__.wh_lock_holdings.permits IS
  '882 (#1390, D12): the permits this holding takes of a semaphore; 1 for every other kind.';
COMMENT ON COLUMN __SCHEMA__.wh_lock_holdings.lock_order IS
  '882 (#1390): the Order of the definition it was granted under: a later step may only take a higher one.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_lock_store_epoch (
  id SMALLINT PRIMARY KEY DEFAULT 1 CHECK (id = 1),
  epoch TEXT NOT NULL,
  observed_at TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_lock_store_epoch IS
  '882 (#1390): the database timeline the lock store last saw; a different one is a failover.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_key: the key's row, created or taking the caller's definition, locked for the transaction.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#definition-changes</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:DefinitionChange_AppliesToNewAcquires_AndKeepsTheGrantedHoldingsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_key(
  p_name TEXT, p_scope TEXT, p_key TEXT, p_kind SMALLINT, p_permits INT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_locks (lock_name, scope_key, lock_key, kind, permits)
  VALUES (p_name, p_scope, p_key, p_kind, p_permits)
  ON CONFLICT (lock_name, scope_key, lock_key) DO UPDATE SET kind = EXCLUDED.kind, permits = EXCLUDED.permits
  WHERE __SCHEMA__.wh_locks.kind <> EXCLUDED.kind OR __SCHEMA__.wh_locks.permits <> EXCLUDED.permits;
  PERFORM 1 FROM __SCHEMA__.wh_locks l
  WHERE l.lock_name = p_name AND l.scope_key = p_scope AND l.lock_key = p_key FOR UPDATE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_key(TEXT, TEXT, TEXT, SMALLINT, INT) IS
  '882 (#1390): the key''s row with the caller''s kind and permits (a changed definition applies at once), locked.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_try_key: locks a key's row unless another transaction holds it (the sweeps never wait on a key).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/locks/lock-operations#the-reaper</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_try_key(p_name TEXT, p_scope TEXT, p_key TEXT)
RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
BEGIN
  PERFORM 1 FROM __SCHEMA__.wh_locks l
  WHERE l.lock_name = p_name AND l.scope_key = p_scope AND l.lock_key = p_key FOR UPDATE SKIP LOCKED;
  RETURN FOUND;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_try_key(TEXT, TEXT, TEXT) IS
  '882 (#1390): locks the key''s row when nobody else holds it; false (skipped, the next sweep retries) otherwise.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_fits: whether a request is compatible with the key's holdings of other operations.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#kinds</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_fits(
  p_name TEXT, p_scope TEXT, p_key TEXT, p_kind SMALLINT, p_permits INT, p_mode SMALLINT, p_weight INT, p_operation_id UUID
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT CASE
    WHEN p_kind = 2 THEN COALESCE((
      SELECT sum(x.permits) FROM __SCHEMA__.wh_lock_holdings x
      WHERE x.lock_name = p_name AND x.scope_key = p_scope AND x.lock_key = p_key
        AND (p_operation_id IS NULL OR x.operation_id IS DISTINCT FROM p_operation_id)), 0) + p_weight <= p_permits
    WHEN p_kind = 1 AND p_mode = 0 THEN NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_lock_holdings x
      WHERE x.lock_name = p_name AND x.scope_key = p_scope AND x.lock_key = p_key AND x.mode = 1
        AND (p_operation_id IS NULL OR x.operation_id IS DISTINCT FROM p_operation_id))
    ELSE NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_lock_holdings x
      WHERE x.lock_name = p_name AND x.scope_key = p_scope AND x.lock_key = p_key
        AND (p_operation_id IS NULL OR x.operation_id IS DISTINCT FROM p_operation_id))
  END
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_fits(TEXT, TEXT, TEXT, SMALLINT, INT, SMALLINT, INT, UUID) IS
  '882 (#1390): the compatibility rule of each kind against the holdings of other operations.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_carried: whether live work carries a grant (D3, passive renewal).
-- ---------------------------------------------------------------------------------------------
-- Only asked about a holding whose lease ran out, never on the claim path. Each probe is bounded to the rows that
-- arrived since the holding was acquired, through an existing index (wh_inbox.received_at, wh_outbox
-- (status, created_at), and wh_event_body's primary key, whose v7 event ids are time-ordered), and stops at the first match.
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedByAPendingInboxRow_IsRenewed_NotExpiredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedByAPendingOutboxRow_OrAStoredEvent_IsRenewedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_carried(p_token BIGINT, p_since TIMESTAMPTZ)
RETURNS BOOLEAN
LANGUAGE plpgsql STABLE
SET timezone = 'UTC'
AS $$
DECLARE
  v_probe JSONB := jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('md',
    jsonb_build_object('whizbang.locks', jsonb_build_array(jsonb_build_object('t', p_token))))));
BEGIN
  RETURN EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox i WHERE i.received_at >= p_since AND i.metadata @> v_probe)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_outbox o WHERE o.created_at >= p_since AND o.metadata @> v_probe)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body b
                 WHERE b.event_id >= __SCHEMA__._wh_uuid_v7(p_since, '0000000000000000000') AND b.metadata @> v_probe);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_carried(BIGINT, TIMESTAMPTZ) IS
  '882 (#1390, D3): whether a pending inbox or outbox row, or an event stored since p_since, carries the grant p_token.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_void_reason: why a holding no longer holds, or NULL while it does.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:ASessionHolding_IsVoidAsSoonAsItsInstanceIsEvicted_AndTakenOverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_void_reason(
  p_holder_kind SMALLINT, p_instance_id UUID, p_lease_expires_at TIMESTAMPTZ
) RETURNS TEXT
LANGUAGE sql STABLE
AS $$
  -- A lock's lease is the lock's own term, not its holder's liveness: an operation's holding outlives the instance that
  -- took it. Only a session holding also ends with its instance: when the one liveness rule (wh_instance_is_live) no
  -- longer calls it live, or as soon as it is evicted (its tombstone in wh_instance_evictions).
  SELECT CASE
    WHEN p_holder_kind = 3 THEN NULL
    WHEN p_holder_kind = 2 AND (NOT __SCHEMA__.wh_instance_is_live(p_instance_id)
      OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_instance_evictions e WHERE e.instance_id = p_instance_id)) THEN 'holder_dead'
    WHEN p_lease_expires_at <= now() THEN 'expired'
    ELSE NULL
  END
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_void_reason(SMALLINT, UUID, TIMESTAMPTZ) IS
  '882 (#1390): expired (a lease ran out), holder_dead (a session holder''s instance is not live by the one rule) or NULL.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_vacate: removes one holding with its history row; no hand-off (the caller hands off per key).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#release</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_vacate(p_token BIGINT, p_reason TEXT, p_actor TEXT)
RETURNS BOOLEAN
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_holding RECORD;
BEGIN
  -- Returns a flag, not the holding's row type: a function whose signature names wh_lock_holdings would make 871's
  -- reverse unable to drop the table.
  DELETE FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = p_token RETURNING h.* INTO v_holding;
  IF NOT FOUND THEN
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
  RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_vacate(BIGINT, TEXT, TEXT) IS
  '882 (#1390): deletes a holding and writes its history row; false when it was not held.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_hold: creates one holding (the key row is already locked by the caller).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#fencing</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_hold(
  p_name TEXT, p_scope TEXT, p_key TEXT, p_kind SMALLINT, p_mode SMALLINT, p_weight INT, p_order INT,
  p_holder_kind SMALLINT, p_operation_id UUID, p_instance_id UUID, p_priority SMALLINT, p_lease INTERVAL,
  p_message_id UUID, p_saga_name TEXT, p_saga_id UUID
) RETURNS BIGINT
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_token BIGINT := nextval('__SCHEMA__.wh_lock_tokens');
BEGIN
  INSERT INTO __SCHEMA__.wh_lock_holdings
    (token, lock_name, scope_key, lock_key, mode, holder_kind, operation_id, saga_name, saga_id, holder_instance_id, priority,
     acquired_at, lease, lease_expires_at, acquired_by_message_id, permits, lock_order)
  VALUES (v_token, p_name, p_scope, p_key, p_mode, p_holder_kind, p_operation_id, p_saga_name, p_saga_id, p_instance_id,
          p_priority, now(), p_lease, now() + p_lease, p_message_id, p_weight, p_order);
  UPDATE __SCHEMA__.wh_locks l
  SET exclusive_token = CASE WHEN p_mode = 1 AND p_kind <> 2 THEN v_token ELSE l.exclusive_token END,
      write_generation = CASE WHEN p_mode = 1 AND p_kind = 1 THEN v_token ELSE l.write_generation END,
      shared_held = CASE WHEN p_mode = 0 THEN l.shared_held + 1 ELSE l.shared_held END
  WHERE l.lock_name = p_name AND l.scope_key = p_scope AND l.lock_key = p_key;
  RETURN v_token;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_hold(TEXT, TEXT, TEXT, SMALLINT, SMALLINT, INT, INT, SMALLINT, UUID, UUID, SMALLINT, INTERVAL, UUID, TEXT, UUID) IS
  '882 (#1390): one holding with a fresh token from wh_lock_tokens (monotonic per key across holders).';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_grant_waiters: FIFO hand-off on one key (8.2): grants waiters in request order until one does not fit.
-- ---------------------------------------------------------------------------------------------
-- A waiter with a holder kind (a named-lock request) is given a holding of its own and its token; a local waiter gets a
-- pickup window, a parked one is re-dispatched and never lapses. An operating-mode parked waiter (no holder kind) is a
-- shared waiter granted while nobody holds the key exclusively (871). The first waiter that does not fit stops the
-- hand-off, so nobody passes a waiter queued ahead of it (D12: no barging past a heavy waiter).
-- <docs>fundamentals/locks/waiting#hand-off</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:Waiting_AHeavyWaiterIsNotPassed_ByALighterOneThatWouldFitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_grant_waiters(
  p_name TEXT, p_scope TEXT, p_key TEXT, p_pickup INTERVAL
) RETURNS INT
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_waiter RECORD;
  v_granted INT := 0;
  v_token BIGINT;
  v_kind SMALLINT;
  v_permits INT;
BEGIN
  SELECT l.kind, l.permits INTO v_kind, v_permits FROM __SCHEMA__.wh_locks l
  WHERE l.lock_name = p_name AND l.scope_key = p_scope AND l.lock_key = p_key;
  FOR v_waiter IN
    SELECT w.* FROM __SCHEMA__.wh_lock_waiters w
    WHERE w.lock_name = p_name AND w.scope_key = p_scope AND w.lock_key = p_key AND w.granted_token IS NULL
    ORDER BY w.request_seq
  LOOP
    IF v_waiter.holder_kind IS NULL THEN
      -- 871's rule for a waiter with no holder kind: only a shared one is granted, and none behind an exclusive one.
      EXIT WHEN v_waiter.mode = 1 OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_lock_holdings x
                        WHERE x.lock_name = p_name AND x.scope_key = p_scope AND x.lock_key = p_key AND x.mode = 1);
      v_token := nextval('__SCHEMA__.wh_lock_tokens');
    ELSE
      EXIT WHEN NOT __SCHEMA__._wh_lock_fits(p_name, p_scope, p_key, v_kind, v_permits, v_waiter.mode, v_waiter.permits,
                                            v_waiter.operation_id);
      SELECT x.token INTO v_token FROM __SCHEMA__.wh_lock_holdings x
      WHERE x.lock_name = p_name AND x.scope_key = p_scope AND x.lock_key = p_key
        AND v_waiter.operation_id IS NOT NULL AND x.operation_id = v_waiter.operation_id;
      IF v_token IS NULL THEN
        v_token := __SCHEMA__._wh_lock_hold(p_name, p_scope, p_key, v_kind, v_waiter.mode, v_waiter.permits, v_waiter.lock_order,
          v_waiter.holder_kind, v_waiter.operation_id, v_waiter.waiter_instance_id, v_waiter.priority, v_waiter.lease,
          v_waiter.acquired_by_message_id, NULL, NULL);
      END IF;
    END IF;
    UPDATE __SCHEMA__.wh_lock_waiters w
    SET granted_token = v_token,
        pickup_expires_at = CASE WHEN w.waiter_kind = 1 THEN NULL ELSE now() + p_pickup END
    WHERE w.request_seq = v_waiter.request_seq;
    v_granted := v_granted + 1;
    v_token := NULL;
  END LOOP;
  RETURN v_granted;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_grant_waiters(TEXT, TEXT, TEXT, INTERVAL) IS
  '882 (#1390): FIFO hand-off on one key; each granted named-lock waiter gets its own holding; the count granted.';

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
-- wh_lock_acquire: one or several keys, all or nothing, in (Order, name, scope, key) order.
-- ---------------------------------------------------------------------------------------------
-- p_requests: [{"n": name, "s": scope, "k": key, "kind": 0..3, "permits": N, "mode": 0|1, "w": weight, "order": N,
-- "lease_ms": N}]. Rows: status granted (token, reentered), blocker (a holding or a waiter ahead), vacated or renewed
-- (a takeover on the way), violation (the operation holds a higher-ordered lock) or upgrade (it holds the key shared and
-- asked for it exclusively, D11). Nothing is granted unless every key is.
-- <docs>fundamentals/locks/named-locks#acquire</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:TwoConcurrentAcquires_OfOneExclusiveKey_GrantExactlyOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_acquire(
  p_requests JSONB,
  p_operation_id UUID,
  p_holder_kind SMALLINT,
  p_instance_id UUID,
  p_priority SMALLINT,
  p_message_id UUID,
  p_saga_name TEXT,
  p_saga_id UUID
) RETURNS TABLE (
  status TEXT, lock_name TEXT, scope_key TEXT, lock_key TEXT, token BIGINT, operation_id UUID, mode SMALLINT,
  reentered BOOLEAN, lease_expires_at TIMESTAMPTZ, reason TEXT, holder_kind SMALLINT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_req RECORD;
  v_existing __SCHEMA__.wh_lock_holdings;
  v_void RECORD;
  v_blocked BOOLEAN := FALSE;
  v_token BIGINT;
  v_lease INTERVAL;
  v_plan JSONB := '[]'::JSONB;
BEGIN
  -- Keys are locked in (name, scope, key) order, the order every release locks them in, so two statements never wait
  -- on each other's keys in opposite orders. Order decides the run-time order rule, not the locking order.

  FOR v_req IN
    SELECT r->>'n' AS n, r->>'s' AS s, r->>'k' AS k, (r->>'kind')::SMALLINT AS kind, (r->>'permits')::INT AS permits,
           (r->>'mode')::SMALLINT AS mode, (r->>'w')::INT AS w, (r->>'order')::INT AS ord,
           make_interval(secs => (r->>'lease_ms')::DOUBLE PRECISION / 1000) AS lease
    FROM jsonb_array_elements(p_requests) r
    ORDER BY r->>'n', r->>'s', r->>'k'
  LOOP
    PERFORM __SCHEMA__._wh_lock_key(v_req.n, v_req.s, v_req.k, v_req.kind, v_req.permits);

    -- Takeover first: what a void holding held goes to the queue before this request is judged.
    FOR v_void IN SELECT * FROM __SCHEMA__._wh_lock_clear_void(v_req.n, v_req.s, v_req.k) LOOP
      status := CASE WHEN v_void.reason = 'renewed' THEN 'renewed' ELSE 'vacated' END;
      lock_name := v_req.n; scope_key := v_req.s; lock_key := v_req.k; token := v_void.token;
      operation_id := v_void.operation_id; mode := NULL; reentered := NULL; lease_expires_at := NULL; reason := v_void.reason;
      holder_kind := v_void.holder_kind;
      RETURN NEXT;
    END LOOP;
    PERFORM __SCHEMA__._wh_lock_grant_waiters(v_req.n, v_req.s, v_req.k, INTERVAL '30 seconds');

    v_existing := NULL;
    IF p_operation_id IS NOT NULL THEN
      SELECT h.* INTO v_existing FROM __SCHEMA__.wh_lock_holdings h
      WHERE h.lock_name = v_req.n AND h.scope_key = v_req.s AND h.lock_key = v_req.k AND h.operation_id = p_operation_id;
    END IF;

    IF v_existing.token IS NOT NULL THEN
      IF v_existing.mode = 0 AND v_req.mode = 1 AND v_req.kind = 1 THEN
        status := 'upgrade'; lock_name := v_req.n; scope_key := v_req.s; lock_key := v_req.k; token := v_existing.token;
        operation_id := p_operation_id; mode := v_existing.mode; reentered := NULL; lease_expires_at := v_existing.lease_expires_at;
        reason := 'upgrade'; holder_kind := v_existing.holder_kind;
        RETURN NEXT;
        v_blocked := TRUE;
        CONTINUE;
      END IF;
      v_plan := v_plan || jsonb_build_object('n', v_req.n, 's', v_req.s, 'k', v_req.k, 'reenter', v_existing.token,
        'lease_s', EXTRACT(EPOCH FROM v_req.lease));
      CONTINUE;
    END IF;

    IF p_operation_id IS NOT NULL AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_lock_holdings h WHERE h.operation_id = p_operation_id AND h.lock_order > v_req.ord) THEN
      RETURN QUERY SELECT 'violation'::TEXT, h.lock_name, h.scope_key, h.lock_key, h.token, h.operation_id, h.mode, NULL::BOOLEAN,
        h.lease_expires_at, 'order'::TEXT, h.holder_kind
      FROM __SCHEMA__.wh_lock_holdings h WHERE h.operation_id = p_operation_id AND h.lock_order > v_req.ord;
      v_blocked := TRUE;
      CONTINUE;
    END IF;

    IF __SCHEMA__._wh_lock_fits(v_req.n, v_req.s, v_req.k, v_req.kind, v_req.permits, v_req.mode, v_req.w, p_operation_id)
       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_lock_waiters w
                       WHERE w.lock_name = v_req.n AND w.scope_key = v_req.s AND w.lock_key = v_req.k AND w.granted_token IS NULL) THEN
      v_plan := v_plan || jsonb_build_object('n', v_req.n, 's', v_req.s, 'k', v_req.k, 'kind', v_req.kind, 'mode', v_req.mode,
        'w', v_req.w, 'order', v_req.ord, 'lease_s', EXTRACT(EPOCH FROM v_req.lease));
      CONTINUE;
    END IF;

    v_blocked := TRUE;
    RETURN QUERY
      SELECT 'blocker'::TEXT, h.lock_name, h.scope_key, h.lock_key, h.token, h.operation_id, h.mode, NULL::BOOLEAN,
             h.lease_expires_at, 'held'::TEXT, h.holder_kind
      FROM __SCHEMA__.wh_lock_holdings h
      WHERE h.lock_name = v_req.n AND h.scope_key = v_req.s AND h.lock_key = v_req.k
        AND (p_operation_id IS NULL OR h.operation_id IS DISTINCT FROM p_operation_id)
      UNION ALL
      SELECT 'blocker'::TEXT, w.lock_name, w.scope_key, w.lock_key, w.request_seq, w.operation_id, w.mode, NULL::BOOLEAN,
             w.deadline, 'queued'::TEXT, w.holder_kind
      FROM __SCHEMA__.wh_lock_waiters w
      WHERE w.lock_name = v_req.n AND w.scope_key = v_req.s AND w.lock_key = v_req.k AND w.granted_token IS NULL;
  END LOOP;

  IF v_blocked THEN
    RETURN;
  END IF;

  FOR v_req IN
    SELECT p->>'n' AS n, p->>'s' AS s, p->>'k' AS k, (p->>'kind')::SMALLINT AS kind, (p->>'mode')::SMALLINT AS mode,
           (p->>'w')::INT AS w, (p->>'order')::INT AS ord, (p->>'reenter')::BIGINT AS reenter,
           make_interval(secs => (p->>'lease_s')::DOUBLE PRECISION) AS lease
    FROM jsonb_array_elements(v_plan) p
  LOOP
    IF v_req.reenter IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = GREATEST(h.lease_expires_at, now() + v_req.lease)
      WHERE h.token = v_req.reenter AND h.holder_kind <> 3
      RETURNING h.token, h.mode, h.lease_expires_at INTO v_token, mode, lease_expires_at;
      IF v_token IS NULL THEN
        SELECT h.token, h.mode, h.lease_expires_at INTO v_token, mode, lease_expires_at
        FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = v_req.reenter;
      END IF;
      status := 'granted'; lock_name := v_req.n; scope_key := v_req.s; lock_key := v_req.k; token := v_token;
      operation_id := p_operation_id; reentered := TRUE; reason := NULL; holder_kind := p_holder_kind;
      RETURN NEXT;
      v_token := NULL;
      CONTINUE;
    END IF;
    v_lease := v_req.lease;
    v_token := __SCHEMA__._wh_lock_hold(v_req.n, v_req.s, v_req.k, v_req.kind, v_req.mode, v_req.w, v_req.ord, p_holder_kind,
      p_operation_id, p_instance_id, p_priority, v_lease, p_message_id, p_saga_name, p_saga_id);
    status := 'granted'; lock_name := v_req.n; scope_key := v_req.s; lock_key := v_req.k; token := v_token;
    operation_id := p_operation_id; mode := v_req.mode; reentered := FALSE; lease_expires_at := now() + v_lease; reason := NULL;
    holder_kind := p_holder_kind;
    RETURN NEXT;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_acquire(JSONB, UUID, SMALLINT, UUID, SMALLINT, UUID, TEXT, UUID) IS
  '882 (#1390): acquires one or several keys all or nothing (re-entry by operation, FIFO, takeover of void holdings); '
  'granted rows, or the blockers, order violations and upgrade refusals.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_release_keys: hands off on every key a set of vacated holdings held, then announces the release.
-- ---------------------------------------------------------------------------------------------
-- The caller holds every key's row lock already.
-- <docs>fundamentals/locks/named-locks#release</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_release_keys(p_keys JSONB, p_token BIGINT)
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_key RECORD;
BEGIN
  FOR v_key IN
    SELECT DISTINCT k->>'n' AS n, k->>'s' AS s, k->>'k' AS k FROM jsonb_array_elements(p_keys) k ORDER BY 1, 2, 3
  LOOP
    PERFORM __SCHEMA__._wh_lock_grant_waiters(v_key.n, v_key.s, v_key.k, INTERVAL '30 seconds');
  END LOOP;
  IF jsonb_array_length(p_keys) > 0 THEN
    PERFORM __SCHEMA__.wh_publish_signal('wh_lock_released', p_token::TEXT, 'lock-released');
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_release_keys(JSONB, BIGINT) IS
  '882 (#1390): FIFO hand-off on each released key, then one lock-released signal.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_release_tokens: releases holdings by token (session release, compensation, forced release).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#release</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_release_tokens(p_tokens BIGINT[], p_reason TEXT, p_actor TEXT)
RETURNS TABLE (token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, operation_id UUID, holder_kind SMALLINT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_token BIGINT;
  v_holding RECORD;
  v_keys JSONB := '[]'::JSONB;
BEGIN
  FOR v_token IN
    SELECT h.token FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = ANY(p_tokens)
    ORDER BY h.lock_name, h.scope_key, h.lock_key, h.token
  LOOP
    SELECT h.* INTO v_holding FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = v_token;
    CONTINUE WHEN NOT FOUND;
    PERFORM 1 FROM __SCHEMA__.wh_locks l
    WHERE l.lock_name = v_holding.lock_name AND l.scope_key = v_holding.scope_key AND l.lock_key = v_holding.lock_key FOR UPDATE;
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_vacate(v_token, p_reason, p_actor);
    v_keys := v_keys || jsonb_build_object('n', v_holding.lock_name, 's', v_holding.scope_key, 'k', v_holding.lock_key);
    token := v_holding.token; lock_name := v_holding.lock_name; scope_key := v_holding.scope_key; lock_key := v_holding.lock_key;
    operation_id := v_holding.operation_id; holder_kind := v_holding.holder_kind;
    RETURN NEXT;
  END LOOP;
  PERFORM __SCHEMA__._wh_lock_release_keys(v_keys, COALESCE(p_tokens[1], 0));
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_release_tokens(BIGINT[], TEXT, TEXT) IS
  '882 (#1390): releases the holdings p_tokens names (a stale token is skipped) and hands their keys off.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_release_operation: releases an operation's holdings (of one lock, or all of them).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#release</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_release_operation(
  p_operation_id UUID, p_lock_name TEXT, p_reason TEXT, p_actor TEXT
) RETURNS TABLE (token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, operation_id UUID, holder_kind SMALLINT)
LANGUAGE sql
AS $$
  SELECT r.* FROM __SCHEMA__.wh_lock_release_tokens(
    ARRAY(SELECT h.token FROM __SCHEMA__.wh_lock_holdings h
          WHERE h.operation_id = p_operation_id AND (p_lock_name IS NULL OR h.lock_name = p_lock_name)),
    p_reason, p_actor) r
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_release_operation(UUID, TEXT, TEXT, TEXT) IS
  '882 (#1390): releases every holding of an operation (of one lock when named); not held releases nothing.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_release_token: 871's, through the one hand-off rule (an operation waiter gets its own holding).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/app-hooks#parked-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:Release_HandsOffToTheKeysWaiters_InRequestOrder_AndAStaleTokenIsANoOpAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_release_token(
  p_token BIGINT,
  p_reason TEXT,
  p_actor TEXT
) RETURNS BOOLEAN
LANGUAGE sql
AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_lock_release_tokens(ARRAY[p_token], p_reason, p_actor))
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_release_token(BIGINT, TEXT, TEXT) IS
  '871 (#2714, #1390), 882: releases a holding with its reason and actor in wh_lock_history and hands off to the key''s '
  'waiters in request order; a stale token is a no-op (false).';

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

-- <docs>fundamentals/locks/named-locks#fencing</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:Assert_RaisesWhl01_ForAStaleOrLapsedToken_AndPassesAValidOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_assert(p_token BIGINT)
RETURNS VOID
LANGUAGE plpgsql STABLE
AS $$
BEGIN
  IF NOT __SCHEMA__.wh_lock_is_held(p_token) THEN
    RAISE EXCEPTION 'lock token % is not a current holding', p_token USING ERRCODE = 'WHL01';
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_assert(BIGINT) IS
  '882 (#1390): raises SQLSTATE WHL01 unless p_token is a current, valid holding: fence a write with it.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_cycle: a wait-for cycle through an operation, as the path of operation ids, or NULL.
-- ---------------------------------------------------------------------------------------------
-- An edge runs from a waiting operation to each other operation holding its key, and to each other operation queued
-- ahead of it on the key. Depth-bounded.
-- <docs>fundamentals/locks/waiting#deadlock</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_cycle(p_operation_id UUID)
RETURNS UUID[]
LANGUAGE sql STABLE
AS $$
  WITH RECURSIVE edges AS (
    SELECT DISTINCT w.operation_id AS waiter, x.operation_id AS blocker
    FROM __SCHEMA__.wh_lock_waiters w
    JOIN __SCHEMA__.wh_lock_holdings x
      ON x.lock_name = w.lock_name AND x.scope_key = w.scope_key AND x.lock_key = w.lock_key
    WHERE w.granted_token IS NULL AND w.operation_id IS NOT NULL
      AND x.operation_id IS NOT NULL AND x.operation_id <> w.operation_id
    UNION
    SELECT DISTINCT w.operation_id, e.operation_id
    FROM __SCHEMA__.wh_lock_waiters w
    JOIN __SCHEMA__.wh_lock_waiters e
      ON e.lock_name = w.lock_name AND e.scope_key = w.scope_key AND e.lock_key = w.lock_key AND e.request_seq < w.request_seq
    WHERE w.granted_token IS NULL AND w.operation_id IS NOT NULL
      AND e.granted_token IS NULL AND e.operation_id IS NOT NULL AND e.operation_id <> w.operation_id
  ),
  walk (node, path, depth) AS (
    SELECT e.blocker, ARRAY[p_operation_id, e.blocker], 1 FROM edges e WHERE e.waiter = p_operation_id
    UNION ALL
    SELECT e.blocker, w.path || e.blocker, w.depth + 1
    FROM walk w JOIN edges e ON e.waiter = w.node
    WHERE w.node <> p_operation_id AND w.depth < 16 AND NOT (e.blocker = ANY (w.path[2:]))
  )
  SELECT w.path FROM walk w WHERE w.node = p_operation_id ORDER BY w.depth LIMIT 1
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_cycle(UUID) IS
  '882 (#1390): the wait-for cycle through an operation (its path of operation ids), or NULL; depth 16 at most.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_resolve_victim: chooses the cycle's victim and breaks the cycle (9.3).
-- ---------------------------------------------------------------------------------------------
-- The victim is the least urgent operation (highest priority bucket), then the youngest (the highest of its oldest
-- holding token and request). Its waits are refused and its holdings on the keys the cycle waits for are released as
-- deadlock_victim. Rows: what was refused (waiter) and what was released (holding).
-- <docs>fundamentals/locks/waiting#deadlock</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_resolve_victim(p_cycle UUID[])
RETURNS TABLE (victim UUID, what TEXT, token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, message_id UUID, waiter_kind SMALLINT,
               message_type TEXT, operation_id UUID)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_victim UUID;
  v_released BOOLEAN := FALSE;
  v_row RECORD;
BEGIN
  SELECT o.op INTO v_victim FROM (
    SELECT op,
           GREATEST(COALESCE((SELECT max(h.priority) FROM __SCHEMA__.wh_lock_holdings h WHERE h.operation_id = op), 0),
                    COALESCE((SELECT max(w.priority) FROM __SCHEMA__.wh_lock_waiters w WHERE w.operation_id = op), 0)) AS bucket,
           LEAST(COALESCE((SELECT min(h.token) FROM __SCHEMA__.wh_lock_holdings h WHERE h.operation_id = op), 9223372036854775807),
                 COALESCE((SELECT min(w.request_seq) FROM __SCHEMA__.wh_lock_waiters w WHERE w.operation_id = op), 9223372036854775807)) AS age
    FROM (SELECT DISTINCT unnest(p_cycle) AS op) ops
  ) o
  ORDER BY o.bucket DESC, o.age DESC
  LIMIT 1;

  FOR v_row IN
    DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.operation_id = v_victim AND w.granted_token IS NULL
    RETURNING w.request_seq, w.lock_name, w.scope_key, w.lock_key, w.parked_message_id, w.waiter_kind, w.parked_message->>'message_type' AS message_type
  LOOP
    UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
    WHERE l.lock_name = v_row.lock_name AND l.scope_key = v_row.scope_key AND l.lock_key = v_row.lock_key;
    -- The queue behind a refused wait moves on.
    IF __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key)
       AND __SCHEMA__._wh_lock_grant_waiters(v_row.lock_name, v_row.scope_key, v_row.lock_key, INTERVAL '30 seconds') > 0 THEN
      v_released := TRUE;
    END IF;
    victim := v_victim; what := 'waiter'; token := v_row.request_seq; lock_name := v_row.lock_name;
    scope_key := v_row.scope_key; lock_key := v_row.lock_key; message_id := v_row.parked_message_id; waiter_kind := v_row.waiter_kind;
    message_type := v_row.message_type; operation_id := v_victim;
    RETURN NEXT;
  END LOOP;

  -- A holding on a key another transaction holds is left for the next scan (the victim's waits are refused already).
  FOR v_row IN
    SELECT h.token, h.lock_name, h.scope_key, h.lock_key FROM __SCHEMA__.wh_lock_holdings h
    WHERE h.operation_id = v_victim
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_lock_waiters w
                  WHERE w.lock_name = h.lock_name AND w.scope_key = h.scope_key AND w.lock_key = h.lock_key
                    AND w.granted_token IS NULL AND w.operation_id = ANY (p_cycle))
    ORDER BY h.lock_name, h.scope_key, h.lock_key
  LOOP
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key);
    CONTINUE WHEN NOT __SCHEMA__._wh_lock_vacate(v_row.token, 'deadlock_victim', 'lock-engine');
    PERFORM __SCHEMA__._wh_lock_grant_waiters(v_row.lock_name, v_row.scope_key, v_row.lock_key, INTERVAL '30 seconds');
    v_released := TRUE;
    victim := v_victim; what := 'holding'; token := v_row.token; lock_name := v_row.lock_name;
    scope_key := v_row.scope_key; lock_key := v_row.lock_key; message_id := NULL; waiter_kind := NULL;
    message_type := NULL; operation_id := v_victim;
    RETURN NEXT;
  END LOOP;
  IF v_released THEN
    PERFORM __SCHEMA__.wh_publish_signal('wh_lock_released', '0', 'lock-released');
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_resolve_victim(UUID[]) IS
  '882 (#1390, D15): refuses the cycle''s victim (least urgent, then youngest) and releases its holdings the cycle waits for.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_enqueue_row: records one waiter, hands off at once if it fits, then checks for a cycle through it.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/waiting#deadlock</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_enqueue_row(
  p_request JSONB, p_operation_id UUID, p_holder_kind SMALLINT, p_instance_id UUID, p_priority SMALLINT,
  p_message_id UUID, p_deadline TIMESTAMPTZ, p_waiter_kind SMALLINT, p_parked JSONB, p_stream_id UUID, p_inbox_order BIGINT
) RETURNS TABLE (request_seq BIGINT, granted_token BIGINT, victim UUID, what TEXT, token BIGINT, lock_name TEXT,
                 scope_key TEXT, lock_key TEXT, message_id UUID, waiter_kind SMALLINT, message_type TEXT, cycle UUID[])
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_seq BIGINT;
  v_n TEXT := p_request->>'n';
  v_s TEXT := p_request->>'s';
  v_k TEXT := p_request->>'k';
  v_cycle UUID[];
  v_granted BIGINT;
BEGIN
  -- Enqueues are serialized against each other only (never against a grant or a release), so two cycles cannot form
  -- unseen between two enqueues.
  PERFORM pg_advisory_xact_lock(hashtext('__SCHEMA__.wh_lock_wait_graph'));
  PERFORM __SCHEMA__._wh_lock_key(v_n, v_s, v_k, (p_request->>'kind')::SMALLINT, (p_request->>'permits')::INT);
  v_seq := nextval('__SCHEMA__.wh_lock_tokens');
  INSERT INTO __SCHEMA__.wh_lock_waiters
    (request_seq, lock_name, scope_key, lock_key, mode, operation_id, waiter_kind, waiter_instance_id, parked_message, priority,
     requested_at, deadline, permits, lock_order, holder_kind, lease, kind, kind_permits, acquired_by_message_id,
     parked_message_id, stream_id, inbox_order)
  VALUES (v_seq, v_n, v_s, v_k, (p_request->>'mode')::SMALLINT, p_operation_id, p_waiter_kind, p_instance_id, p_parked, p_priority,
          now(), p_deadline, (p_request->>'w')::INT, (p_request->>'order')::INT, p_holder_kind,
          make_interval(secs => (p_request->>'lease_ms')::DOUBLE PRECISION / 1000), (p_request->>'kind')::SMALLINT,
          (p_request->>'permits')::INT, p_message_id, CASE WHEN p_waiter_kind = 1 THEN p_message_id END, p_stream_id, p_inbox_order);
  UPDATE __SCHEMA__.wh_locks l SET waiters = l.waiters + 1
  WHERE l.lock_name = v_n AND l.scope_key = v_s AND l.lock_key = v_k;

  PERFORM __SCHEMA__._wh_lock_clear_void(v_n, v_s, v_k);
  PERFORM __SCHEMA__._wh_lock_grant_waiters(v_n, v_s, v_k, INTERVAL '30 seconds');
  SELECT w.granted_token INTO v_granted FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = v_seq;

  request_seq := v_seq;
  granted_token := v_granted;
  IF v_granted IS NULL AND p_operation_id IS NOT NULL THEN
    v_cycle := __SCHEMA__._wh_lock_cycle(p_operation_id);
    IF v_cycle IS NOT NULL THEN
      cycle := v_cycle;
      FOR victim, what, token, lock_name, scope_key, lock_key, message_id, waiter_kind, message_type IN
        SELECT r.victim, r.what, r.token, r.lock_name, r.scope_key, r.lock_key, r.message_id, r.waiter_kind, r.message_type
        FROM __SCHEMA__._wh_lock_resolve_victim(v_cycle) r
      LOOP
        RETURN NEXT;
      END LOOP;
      -- The victim's refusal may have granted this waiter meanwhile.
      SELECT w.granted_token INTO granted_token FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = v_seq;
      IF NOT FOUND THEN
        request_seq := NULL;
      END IF;
      victim := NULL; what := 'done'; token := NULL; lock_name := NULL; scope_key := NULL; lock_key := NULL;
      message_id := NULL; waiter_kind := NULL; message_type := NULL;
      RETURN NEXT;
      RETURN;
    END IF;
  END IF;
  victim := NULL; what := 'done'; token := NULL; lock_name := NULL; scope_key := NULL; lock_key := NULL;
  message_id := NULL; waiter_kind := NULL; message_type := NULL; cycle := NULL;
  RETURN NEXT;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_enqueue_row(JSONB, UUID, SMALLINT, UUID, SMALLINT, UUID, TIMESTAMPTZ, SMALLINT, JSONB, UUID, BIGINT) IS
  '882 (#1390): records a waiter (FIFO by request_seq), grants it at once if it fits, and resolves a cycle through it.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_enqueue: a local waiter (the caller polls wh_lock_pickup until granted, refused or its deadline).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/waiting#local-waits</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_enqueue(
  p_request JSONB, p_operation_id UUID, p_holder_kind SMALLINT, p_instance_id UUID, p_priority SMALLINT,
  p_message_id UUID, p_wait_ms BIGINT
) RETURNS TABLE (request_seq BIGINT, granted_token BIGINT, victim UUID, what TEXT, token BIGINT, lock_name TEXT,
                 scope_key TEXT, lock_key TEXT, message_id UUID, waiter_kind SMALLINT, message_type TEXT, cycle UUID[])
LANGUAGE sql
SET timezone = 'UTC'
AS $$
  SELECT * FROM __SCHEMA__._wh_lock_enqueue_row(p_request, p_operation_id, p_holder_kind, p_instance_id, p_priority,
    p_message_id, now() + make_interval(secs => p_wait_ms::DOUBLE PRECISION / 1000), 0::SMALLINT, NULL, NULL, NULL)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_enqueue(JSONB, UUID, SMALLINT, UUID, SMALLINT, UUID, BIGINT) IS
  '882 (#1390): enqueues a local waiter with a deadline p_wait_ms from now.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_park_request: parks a claimed inbox command on a key, as a waiter that holds what it is granted (D10).
-- ---------------------------------------------------------------------------------------------
-- The inbox row and its work state move onto the waiter row as they were (871's park), the claim's attempt refunded.
-- On grant the hand-off gives the command's operation a holding, and 871's re-dispatcher returns the row to the inbox,
-- where the command re-enters the holding by its operation id and runs.
-- <docs>fundamentals/locks/waiting#parked-commands</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AParkedCommand_IsGrantedOnRelease_AndReturnsToTheInboxHoldingItsKeyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_park_request(
  p_message_id UUID, p_request JSONB, p_operation_id UUID, p_holder_kind SMALLINT, p_instance_id UUID, p_priority SMALLINT,
  p_wait_ms BIGINT
) RETURNS TABLE (request_seq BIGINT, granted_token BIGINT, victim UUID, what TEXT, token BIGINT, lock_name TEXT,
                 scope_key TEXT, lock_key TEXT, message_id UUID, waiter_kind SMALLINT, message_type TEXT, cycle UUID[])
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_inbox RECORD;
  v_state JSONB;
BEGIN
  SELECT i.stream_id, i.message_type, i.event_data, i.metadata, i.arrival_position, to_jsonb(i.*) AS row
  INTO v_inbox FROM __SCHEMA__.wh_inbox i WHERE i.message_id = p_message_id FOR UPDATE;
  IF NOT FOUND THEN
    RETURN;
  END IF;
  SELECT to_jsonb(s.*) || jsonb_build_object('attempts', GREATEST(s.attempts - 1, 0), 'instance_id', NULL, 'lease_expiry', NULL)
  INTO v_state FROM __SCHEMA__.wh_inbox_state s WHERE s.message_id = p_message_id;
  IF v_state IS NULL THEN
    RETURN;
  END IF;
  -- Deleting the inbox row deletes its work state too (the cascade); both are kept on the waiter as they were.
  DELETE FROM __SCHEMA__.wh_inbox i WHERE i.message_id = p_message_id;
  RETURN QUERY SELECT * FROM __SCHEMA__._wh_lock_enqueue_row(p_request, p_operation_id, p_holder_kind, p_instance_id, p_priority,
    p_message_id, now() + make_interval(secs => p_wait_ms::DOUBLE PRECISION / 1000), 1::SMALLINT,
    jsonb_build_object('message_type', v_inbox.message_type,
                       'envelope', jsonb_build_object('event_data', v_inbox.event_data, 'metadata', v_inbox.metadata),
                       'inbox_row', v_inbox.row, 'inbox_state', v_state),
    v_inbox.stream_id, v_inbox.arrival_position);
  PERFORM __SCHEMA__.wh_publish_signal('wh_lock_waiters', COALESCE(v_inbox.stream_id::TEXT, ''), 'lock-waiter-parked');
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_park_request(UUID, JSONB, UUID, SMALLINT, UUID, SMALLINT, BIGINT) IS
  '882 (#1390, D10): parks a claimed inbox command as a named-lock waiter, keeping its inbox and work-state rows.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_pickup: a local waiter's poll; a granted one picks its holding up (the waiter row goes).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/waiting#local-waits</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_pickup(p_request_seq BIGINT)
RETURNS TABLE (state TEXT, token BIGINT, lease_expires_at TIMESTAMPTZ)
LANGUAGE plpgsql
AS $$
DECLARE
  v_waiter RECORD;
BEGIN
  SELECT w.* INTO v_waiter FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = p_request_seq FOR UPDATE;
  IF NOT FOUND THEN
    state := 'gone'; token := NULL; lease_expires_at := NULL;
    RETURN NEXT;
    RETURN;
  END IF;
  IF v_waiter.granted_token IS NULL THEN
    state := 'pending'; token := NULL; lease_expires_at := NULL;
    RETURN NEXT;
    RETURN;
  END IF;
  DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = p_request_seq;
  UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
  WHERE l.lock_name = v_waiter.lock_name AND l.scope_key = v_waiter.scope_key AND l.lock_key = v_waiter.lock_key;
  state := 'granted';
  token := v_waiter.granted_token;
  SELECT h.lease_expires_at INTO lease_expires_at FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = v_waiter.granted_token;
  RETURN NEXT;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_pickup(BIGINT) IS
  '882 (#1390): pending, granted (the waiter row is removed and its holding is the caller''s) or gone (refused or reaped).';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_abandon_wait: a local waiter gives up (timeout or cancellation); a grant it never picked up is released.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/waiting#local-waits</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_abandon_wait(p_request_seq BIGINT, p_reason TEXT)
RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  v_waiter RECORD;
BEGIN
  DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.request_seq = p_request_seq RETURNING w.* INTO v_waiter;
  IF NOT FOUND THEN
    RETURN FALSE;
  END IF;
  PERFORM 1 FROM __SCHEMA__.wh_locks l
  WHERE l.lock_name = v_waiter.lock_name AND l.scope_key = v_waiter.scope_key AND l.lock_key = v_waiter.lock_key FOR UPDATE;
  UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
  WHERE l.lock_name = v_waiter.lock_name AND l.scope_key = v_waiter.scope_key AND l.lock_key = v_waiter.lock_key;
  IF v_waiter.granted_token IS NOT NULL THEN
    PERFORM __SCHEMA__.wh_lock_release_tokens(ARRAY[v_waiter.granted_token], p_reason, 'lock-engine');
  ELSE
    PERFORM __SCHEMA__._wh_lock_grant_waiters(v_waiter.lock_name, v_waiter.scope_key, v_waiter.lock_key, INTERVAL '30 seconds');
  END IF;
  RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_abandon_wait(BIGINT, TEXT) IS
  '882 (#1390): removes a waiter (releasing a hand-off it never picked up) and lets the queue move on.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_cancel_waits: an operation's pending waits are canceled (a parked command is dropped and refused).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/waiting#cancellation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_cancel_waits(p_operation_id UUID)
RETURNS TABLE (request_seq BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, message_id UUID, waiter_kind SMALLINT, message_type TEXT)
LANGUAGE plpgsql
AS $$
DECLARE
  v_row RECORD;
BEGIN
  FOR v_row IN
    DELETE FROM __SCHEMA__.wh_lock_waiters w WHERE w.operation_id = p_operation_id AND w.granted_token IS NULL
    RETURNING w.*
  LOOP
    UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
    WHERE l.lock_name = v_row.lock_name AND l.scope_key = v_row.scope_key AND l.lock_key = v_row.lock_key;
    IF __SCHEMA__._wh_lock_try_key(v_row.lock_name, v_row.scope_key, v_row.lock_key) THEN
      PERFORM __SCHEMA__._wh_lock_grant_waiters(v_row.lock_name, v_row.scope_key, v_row.lock_key, INTERVAL '30 seconds');
    END IF;
    request_seq := v_row.request_seq; lock_name := v_row.lock_name; scope_key := v_row.scope_key; lock_key := v_row.lock_key;
    message_id := v_row.parked_message_id; waiter_kind := v_row.waiter_kind; message_type := v_row.parked_message->>'message_type';
    RETURN NEXT;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_cancel_waits(UUID) IS
  '882 (#1390): deletes an operation''s ungranted waiters (parked commands with them) and returns each.';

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

-- ---------------------------------------------------------------------------------------------
-- wh_lock_find_cycles: the periodic deadlock scan (9.2), the backstop of the enqueue check.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/waiting#deadlock</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_find_cycles(p_limit INT)
RETURNS TABLE (cycle UUID[], victim UUID, what TEXT, token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT,
               message_id UUID, waiter_kind SMALLINT, message_type TEXT, operation_id UUID)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_op UUID;
  v_cycle UUID[];
  v_found INT := 0;
BEGIN
  PERFORM pg_advisory_xact_lock(hashtext('__SCHEMA__.wh_lock_wait_graph'));
  FOR v_op IN
    SELECT DISTINCT w.operation_id FROM __SCHEMA__.wh_lock_waiters w
    WHERE w.granted_token IS NULL AND w.operation_id IS NOT NULL
  LOOP
    EXIT WHEN v_found >= p_limit;
    v_cycle := __SCHEMA__._wh_lock_cycle(v_op);
    CONTINUE WHEN v_cycle IS NULL;
    v_found := v_found + 1;
    RETURN QUERY SELECT v_cycle, r.* FROM __SCHEMA__._wh_lock_resolve_victim(v_cycle) r;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_find_cycles(INT) IS
  '882 (#1390): finds and breaks up to p_limit wait-for cycles, returning each cycle with what its victim lost.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_holdings_list / wh_lock_waiters_list: the operator's reads (12).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/locks/lock-operations#operator-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_holdings_list(
  p_lock_name TEXT, p_scope_key TEXT, p_lock_key TEXT, p_operation_id UUID
) RETURNS TABLE (token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, mode SMALLINT, holder_kind SMALLINT,
                 operation_id UUID, holder_instance_id UUID, priority SMALLINT, permits INT, lock_order INT,
                 acquired_at TIMESTAMPTZ, lease_expires_at TIMESTAMPTZ, acquired_by_message_id UUID, failover_suspect BOOLEAN,
                 saga_name TEXT, saga_id UUID)
LANGUAGE sql STABLE
AS $$
  SELECT h.token, h.lock_name, h.scope_key, h.lock_key, h.mode, h.holder_kind, h.operation_id, h.holder_instance_id,
         h.priority, h.permits, h.lock_order, h.acquired_at, h.lease_expires_at, h.acquired_by_message_id, h.failover_suspect,
         h.saga_name, h.saga_id
  FROM __SCHEMA__.wh_lock_holdings h
  WHERE (p_lock_name IS NULL OR h.lock_name = p_lock_name) AND (p_scope_key IS NULL OR h.scope_key = p_scope_key)
    AND (p_lock_key IS NULL OR h.lock_key = p_lock_key) AND (p_operation_id IS NULL OR h.operation_id = p_operation_id)
  ORDER BY h.token
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_holdings_list(TEXT, TEXT, TEXT, UUID) IS
  '882 (#1390): holdings, filtered by lock, scope, key and operation (NULL matches all), by token.';

-- <docs>operations/locks/lock-operations#operator-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_waiters_list(
  p_lock_name TEXT, p_scope_key TEXT, p_lock_key TEXT, p_operation_id UUID
) RETURNS TABLE (request_seq BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, mode SMALLINT, operation_id UUID,
                 waiter_kind SMALLINT, priority SMALLINT, permits INT, requested_at TIMESTAMPTZ, deadline TIMESTAMPTZ,
                 granted_token BIGINT, parked_message_id UUID)
LANGUAGE sql STABLE
AS $$
  SELECT w.request_seq, w.lock_name, w.scope_key, w.lock_key, w.mode, w.operation_id, w.waiter_kind, w.priority, w.permits,
         w.requested_at, w.deadline, w.granted_token, w.parked_message_id
  FROM __SCHEMA__.wh_lock_waiters w
  WHERE (p_lock_name IS NULL OR w.lock_name = p_lock_name) AND (p_scope_key IS NULL OR w.scope_key = p_scope_key)
    AND (p_lock_key IS NULL OR w.lock_key = p_lock_key) AND (p_operation_id IS NULL OR w.operation_id = p_operation_id)
  ORDER BY w.request_seq
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_waiters_list(TEXT, TEXT, TEXT, UUID) IS
  '882 (#1390): waiters, filtered by lock, scope, key and operation (NULL matches all), in request order.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_purge: bounded retention of history rows and idle key rows.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/locks/lock-operations#the-reaper</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_purge(p_history_retention INTERVAL, p_batch INT)
RETURNS INT
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_history INT;
  v_keys INT;
BEGIN
  WITH old AS (
    SELECT h.ctid FROM __SCHEMA__.wh_lock_history h WHERE h.vacated_at < now() - p_history_retention LIMIT p_batch)
  DELETE FROM __SCHEMA__.wh_lock_history h USING old WHERE h.ctid = old.ctid;
  GET DIAGNOSTICS v_history = ROW_COUNT;
  WITH idle AS (
    SELECT l.lock_name, l.scope_key, l.lock_key FROM __SCHEMA__.wh_locks l
    WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_lock_holdings h
                      WHERE h.lock_name = l.lock_name AND h.scope_key = l.scope_key AND h.lock_key = l.lock_key)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_lock_waiters w
                      WHERE w.lock_name = l.lock_name AND w.scope_key = l.scope_key AND w.lock_key = l.lock_key)
    LIMIT p_batch
    FOR UPDATE SKIP LOCKED)
  DELETE FROM __SCHEMA__.wh_locks l USING idle
  WHERE l.lock_name = idle.lock_name AND l.scope_key = idle.scope_key AND l.lock_key = idle.lock_key;
  GET DIAGNOSTICS v_keys = ROW_COUNT;
  RETURN v_history + v_keys;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_purge(INTERVAL, INT) IS
  '882 (#1390): deletes history older than the retention and key rows nothing holds or waits on; tokens come from a '
  'sequence, so a purge never lets one repeat.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_failover_check: on a new database timeline, the token gap and the suspect marking (11.2).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/locks/lock-operations#failover</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockStoreTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_failover_check(p_epoch TEXT, p_window INTERVAL, p_gap BIGINT)
RETURNS TABLE (failed_over BOOLEAN, suspect_token BIGINT, operation_id UUID, lock_name TEXT, scope_key TEXT, lock_key TEXT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_known TEXT;
BEGIN
  SELECT e.epoch INTO v_known FROM __SCHEMA__.wh_lock_store_epoch e WHERE e.id = 1 FOR UPDATE;
  IF NOT FOUND THEN
    INSERT INTO __SCHEMA__.wh_lock_store_epoch (id, epoch, observed_at) VALUES (1, p_epoch, now()) ON CONFLICT (id) DO NOTHING;
    failed_over := FALSE;
    RETURN NEXT;
    RETURN;
  END IF;
  IF v_known = p_epoch THEN
    failed_over := FALSE;
    RETURN NEXT;
    RETURN;
  END IF;
  UPDATE __SCHEMA__.wh_lock_store_epoch e SET epoch = p_epoch, observed_at = now() WHERE e.id = 1;
  -- No token from a tail the old primary handed out and the new one never saw can repeat.
  PERFORM setval('__SCHEMA__.wh_lock_tokens', nextval('__SCHEMA__.wh_lock_tokens') + p_gap);
  RETURN QUERY
    WITH marked AS (
      UPDATE __SCHEMA__.wh_lock_holdings h SET failover_suspect = TRUE
      WHERE h.acquired_at >= now() - p_window AND h.holder_kind <> 3
      RETURNING h.token, h.operation_id, h.lock_name, h.scope_key, h.lock_key)
    SELECT TRUE, m.token, m.operation_id, m.lock_name, m.scope_key, m.lock_key FROM marked m;
  IF NOT FOUND THEN
    failed_over := TRUE; suspect_token := NULL; operation_id := NULL; lock_name := NULL; scope_key := NULL; lock_key := NULL;
    RETURN NEXT;
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_failover_check(TEXT, INTERVAL, BIGINT) IS
  '882 (#1390, D14): on a timeline other than the one recorded, advances wh_lock_tokens by p_gap and marks holdings '
  'acquired within p_window as failover suspects; the first call records the timeline.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_definition_drift: the definitions whose stored keys hold another kind or permit count (D13 startup report).
-- ---------------------------------------------------------------------------------------------
-- p_definitions: [{"n": name, "kind": 0..3, "permits": N}].
-- <docs>fundamentals/locks/named-locks#definition-changes</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:DefinitionChange_AppliesToNewAcquires_AndKeepsTheGrantedHoldingsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_definition_drift(p_definitions JSONB)
RETURNS TABLE (lock_name TEXT, stored_kind SMALLINT, stored_permits INT, keys BIGINT, holdings BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT l.lock_name, l.kind, l.permits, count(*),
         (SELECT count(*) FROM __SCHEMA__.wh_lock_holdings h WHERE h.lock_name = l.lock_name)
  FROM __SCHEMA__.wh_locks l
  JOIN jsonb_array_elements(p_definitions) d ON d->>'n' = l.lock_name
  WHERE l.kind <> (d->>'kind')::SMALLINT OR l.permits <> (d->>'permits')::INT
  GROUP BY l.lock_name, l.kind, l.permits
  ORDER BY l.lock_name
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_definition_drift(JSONB) IS
  '882 (#1390, D13): keys stored with a kind or permit count other than their definition''s, per lock.';
