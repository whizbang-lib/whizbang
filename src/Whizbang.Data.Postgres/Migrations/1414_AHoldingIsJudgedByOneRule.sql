-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1414_AHoldingIsJudgedByOneRule.sql
-- Date: 2026-12-16
-- Description: One rule answers whether a named-lock holding still holds, and the fence, the renewals, the takeover and
--              the reaper all ask it (#3152).
--
--              882 judged a holding past its lease two ways. wh_lock_is_held, wh_lock_assert and wh_lock_renew asked
--              _wh_lock_void_reason alone, so a holding whose lease ran out was gone to them; the reaper and the takeover
--              (_wh_lock_clear_void) asked _wh_lock_void_reason and then _wh_lock_carried, and renewed a holding live work
--              still carried; wh_lock_renew_operation wrote the lease rule inline. For an operation's holding past its
--              lease with a pending outbox row carrying its grant, wh_lock_assert raised WHL01 and wh_lock_renew refused,
--              then the next sweep renewed it and wh_lock_is_held read true again: the answer depended on which ran last.
--
--              1. _wh_lock_standing(token), the one rule: held (a session holder's instance is live and the lease has
--                 not run out, or the operating mode's holding), carried (an operation's or a saga's lease ran out, but
--                 live work still carries its grant: it holds, and the next sweep or takeover renews its lease), expired,
--                 holder_dead, or NULL when there is no such holding.
--              2. wh_lock_is_held answers held or carried, and so the fence (wh_lock_assert, through it) passes a carried
--                 holding exactly when the reaper would renew it. wh_lock_renew and wh_lock_renew_operation renew what
--                 wh_lock_is_held calls held (wh_lock_renew_operation no longer writes the lease rule inline, and no
--                 longer renews a session holding whose instance is not live). _wh_lock_clear_void and wh_lock_reap act on
--                 _wh_lock_standing: carried is renewed, expired and holder_dead are vacated.
--              3. The reaper still chooses its candidates by _wh_lock_void_reason (a lease ran out, or a session's
--                 instance is not live), which only selects; each candidate is judged by _wh_lock_standing before anything
--                 is done to it. CoordinationSourceGuardTests fails when a function other than the rule asks
--                 _wh_lock_carried or _wh_lock_void_reason, or compares a lease, so the rule cannot be written again.
--
--              Cost. No new read or write on the claim, inbox, outbox or emit paths. A holding within its lease costs what
--              it did: the rule reads the holding by its primary key and stops at the lease. Only a holding past its lease
--              (or a dead session's) goes further, and only an operation's or a saga's asks _wh_lock_carried (the bounded
--              probe 1413 describes): the fence and the renewals now pay that probe for such a holding, where 882 refused
--              it unread, and the reaper and the takeover pay what they paid before.
--
--              Rolling deploys. No signature changes, so a release before this one calls the same functions and gets
--              this answer: its fence passes and its renewal renews a holding live work carries, the verdict its own
--              reaper (the same database functions) reaches. No column or table changes.
--
--              Number 1414: 1413 to 1419 reserved for #3151 and #3152.
--
-- Reversal: reversible (the down file restores 882's five definitions and drops _wh_lock_standing)
-- Dependencies: 882 (the named-lock engine; the five functions copied from it), 1413 (_wh_lock_carried's stored-event probe)
-- Objects: _wh_lock_standing, wh_lock_is_held, wh_lock_renew, wh_lock_renew_operation, _wh_lock_clear_void, wh_lock_reap
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_standing: THE rule for whether a holding still holds.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:TheFenceAndTheReaper_JudgeAnExpiredButCarriedHoldingAlike_InEitherOrderAsync</tests>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:AnExpiredHolding_LiveWorkCarries_IsHeldByTheFence_AsTheReaperJudgesItAsync</tests>
-- <tests>tests/Whizbang.Core.Component.Tests/Startup/CoordinationSourceGuardTests.cs:ANamedLockHolding_IsJudgedByTheOneStandingRuleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_standing(p_token BIGINT)
RETURNS TEXT
LANGUAGE plpgsql STABLE
SET timezone = 'UTC'
AS $$
DECLARE
  v_holding RECORD;
  v_void TEXT;
BEGIN
  SELECT h.holder_kind, h.holder_instance_id, h.lease_expires_at, h.acquired_at INTO v_holding
  FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = p_token;
  IF NOT FOUND THEN
    RETURN NULL;
  END IF;
  v_void := __SCHEMA__._wh_lock_void_reason(v_holding.holder_kind, v_holding.holder_instance_id, v_holding.lease_expires_at);
  IF v_void IS NULL THEN
    RETURN 'held';
  END IF;
  -- Passive renewal (D3): an operation's or a saga's lease is its own term, and live work carrying its grant extends it.
  IF v_void = 'expired' AND v_holding.holder_kind IN (0, 1) AND __SCHEMA__._wh_lock_carried(p_token, v_holding.acquired_at) THEN
    RETURN 'carried';
  END IF;
  RETURN v_void;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_standing(BIGINT) IS
  '1414 (#3152): the one rule for whether a holding holds: held, carried (its lease ran out but live work carries its '
  'grant; it holds and the next sweep renews it), expired, holder_dead, or NULL for no such holding.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_is_held / wh_lock_renew / wh_lock_renew_operation: a holding the rule calls held or carried holds.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#fencing</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:Assert_RaisesWhl01_ForAStaleOrLapsedToken_AndPassesAValidOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:TheFenceAndTheReaper_JudgeAnExpiredButCarriedHoldingAlike_InEitherOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_is_held(p_token BIGINT)
RETURNS BOOLEAN
LANGUAGE sql STABLE
SET timezone = 'UTC'
AS $$
  SELECT COALESCE(__SCHEMA__._wh_lock_standing(p_token) IN ('held', 'carried'), FALSE)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_is_held(BIGINT) IS
  '882 (#1390), 1414 (#3152): whether p_token is a current, valid holding: one _wh_lock_standing calls held or carried.';

-- <docs>fundamentals/locks/session-locks#keepalive</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:AnExpiredHolding_LiveWorkCarries_IsRenewedByItsHolder_AsTheReaperWouldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_renew(p_tokens BIGINT[])
RETURNS TABLE (token BIGINT, lease_expires_at TIMESTAMPTZ)
LANGUAGE sql
SET timezone = 'UTC'
AS $$
  UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease
  WHERE h.token = ANY(p_tokens) AND h.holder_kind <> 3 AND __SCHEMA__.wh_lock_is_held(h.token)
  RETURNING h.token, h.lease_expires_at
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_renew(BIGINT[]) IS
  '882 (#1390), 1414 (#3152): renews the holdings among p_tokens that wh_lock_is_held calls held (a lapsed one nothing '
  'carries, or a void one, is not renewed).';

-- <docs>fundamentals/locks/sagas#watchdog</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:AnExpiredHolding_LiveWorkCarries_IsRenewedByItsHolder_AsTheReaperWouldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_renew_operation(p_operation_id UUID)
RETURNS INT
LANGUAGE sql
SET timezone = 'UTC'
AS $$
  WITH renewed AS (
    UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease
    WHERE h.operation_id = p_operation_id AND h.holder_kind <> 3 AND __SCHEMA__.wh_lock_is_held(h.token)
    RETURNING 1)
  SELECT count(*)::INT FROM renewed
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_renew_operation(UUID) IS
  '882 (#1390), 1414 (#3152): renews every holding of an operation that wh_lock_is_held calls held (a saga''s, on '
  'watchdog progress); the count.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_clear_void: 882's, acting on the one rule: a carried holding is renewed, a void one vacated.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:AnExpiredHolding_IsTakenOver_WithItsReasonAsync</tests>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:AnExpiredHolding_LiveWorkCarries_IsRenewed_NotTakenOverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_clear_void(p_name TEXT, p_scope TEXT, p_key TEXT)
RETURNS TABLE (token BIGINT, operation_id UUID, reason TEXT, holder_kind SMALLINT)
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  v_holding RECORD;
  v_standing TEXT;
BEGIN
  FOR v_holding IN
    SELECT h.* FROM __SCHEMA__.wh_lock_holdings h
    WHERE h.lock_name = p_name AND h.scope_key = p_scope AND h.lock_key = p_key
    ORDER BY h.token
  LOOP
    v_standing := __SCHEMA__._wh_lock_standing(v_holding.token);
    CONTINUE WHEN v_standing = 'held';
    IF v_standing = 'carried' THEN
      UPDATE __SCHEMA__.wh_lock_holdings h SET lease_expires_at = now() + h.lease WHERE h.token = v_holding.token;
      token := v_holding.token;
      operation_id := v_holding.operation_id;
      holder_kind := v_holding.holder_kind;
      reason := 'renewed';
      RETURN NEXT;
      CONTINUE;
    END IF;
    PERFORM __SCHEMA__._wh_lock_vacate(v_holding.token, v_standing, 'lock-engine');
    token := v_holding.token;
    operation_id := v_holding.operation_id;
    holder_kind := v_holding.holder_kind;
    reason := v_standing;
    RETURN NEXT;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_clear_void(TEXT, TEXT, TEXT) IS
  '882 (#1390), 1414 (#3152): vacates the key''s expired and void holdings (or renews one live work carries), as '
  '_wh_lock_standing judges each, returning each.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_reap: 882's, judging each candidate by the one rule.
-- ---------------------------------------------------------------------------------------------
-- Rows: kind holding (reason expired | holder_dead | renewed | stuck_waiter) or waiter (reason timeout).
-- <docs>operations/locks/lock-operations#the-reaper</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedByAPendingInboxRow_IsRenewed_NotExpiredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:TheFenceAndTheReaper_JudgeAnExpiredButCarriedHoldingAlike_InEitherOrderAsync</tests>
-- <tests>src/Whizbang.Testing/Contracts/LockStoreContractTests.cs:TheReaper_ExpiresAHolding_OrRenewsOneLiveWorkCarriesAsync</tests>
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

  -- Holdings whose lease ran out (operations, sagas, sessions), and sessions whose instance died. The void reason only
  -- chooses the candidates; the one rule judges each.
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
    v_reason := __SCHEMA__._wh_lock_standing(v_h.token);
    CONTINUE WHEN v_reason = 'held';
    IF v_reason = 'carried' THEN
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
  '882 (#1390), 1414 (#3152): reaps expired and void holdings as _wh_lock_standing judges each (renewing those live work '
  'carries, D3), unclaimed hand-offs and waiters past their deadline, each bounded by p_batch, and hands the keys off.';
