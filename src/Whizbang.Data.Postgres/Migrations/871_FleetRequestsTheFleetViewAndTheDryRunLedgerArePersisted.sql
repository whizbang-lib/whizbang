-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 871_FleetRequestsTheFleetViewAndTheDryRunLedgerArePersisted.sql
-- Date: 2026-12-01
-- Description: Fleet-wide operating-mode requests (#2713), the fleet-state view, and the dry-run ledger of suppressed
--              external effects (#2714) are persisted.
--
--              1. wh_operating_state gains the source that wrote it (Runtime or Fleet), the highest fleet sequence the
--                 service has applied and the fleet request it belongs to (the fencing token, kept whatever a runtime
--                 request writes over the row), and when the request in force releases itself.
--              2. wh_request_operating_mode is redefined whole (same signature, so a build before 871 keeps calling it):
--                 a runtime request marks the row Runtime and clears an expiry, and keeps the fleet sequence.
--              3. wh_request_fleet_operating_mode writes a fleet request only when its fleet sequence is higher than the
--                 row's, under the row lock, with its history row and announcement, so two instances that received the
--                 same request (or a late one) cannot both apply it. It returns no row when it was not newer.
--              4. wh_operating_fleet_instances, wh_operating_fleet_requests and wh_operating_fleet_answers hold the
--                 fleet-state view built from the events every service publishes on the control topic: each instance's
--                 mode and last change, each request heard of, and each answer to it.
--              5. wh_operating_dry_run_ledger: one row per effect the operating state suppressed (or an allowlist
--                 refused): capability, target description, tenant, service, instance, outcome and time; never a
--                 payload or an address.
--              6. The lock engine's tables (#2714, shaped as the named-lock plan of #1390 lays them out, so its later
--                 slices add functions, not columns): the wh_lock_tokens sequence, wh_locks, wh_lock_holdings,
--                 wh_lock_waiters and wh_lock_history. Beyond the plan, holder_kind has a value for the operating
--                 mode, and a waiter records the stream and inbox order of the message parked on it.
--                 The operating mode uses them: a capability that resolves to Hold is an exclusive holding of the
--                 operating mode on lock whizbang.capability, key = the capability (scope '' : one per service
--                 database). A message whose receptor needs that capability is parked on the key as a shared
--                 waiter, its inbox row and work-state row kept whole on the waiter row, and its inbox row is gone in
--                 the same statement: no attempt is spent (the claim's is refunded) and nothing is dead-lettered. A
--                 later message of a stream with a parked message parks behind it on the same key, so a stream keeps
--                 its order. Releasing the holding writes its history row and hands off to the waiters (8.2 of the
--                 plan); a granted parked message returns to the inbox as it was, each stream's run in request order,
--                 one re-dispatcher per run (SKIP LOCKED on the run's first waiter). Nothing expires. The claim SQL is
--                 not touched.
--              Number 871: the next free number after the ones taken on develop (870) and in open pull requests.
--
-- Reversal: lossy
-- Dependencies: 330 (wh_publish_signal), 860 (wh_operating_state, wh_operating_state_history, wh_request_operating_mode)
-- Objects: wh_operating_state, wh_request_operating_mode, wh_request_fleet_operating_mode, wh_operating_fleet_instances,
--          wh_operating_fleet_requests, wh_operating_fleet_answers, wh_operating_dry_run_ledger, wh_lock_tokens, wh_locks,
--          wh_lock_holdings, wh_lock_waiters, wh_lock_history, wh_lock_hold_acquire, wh_lock_release_token,
--          wh_lock_park_inbox_message, wh_lock_redispatch_parked, wh_lock_status
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS source TEXT NOT NULL DEFAULT 'Runtime';
ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS fleet_sequence BIGINT NOT NULL DEFAULT 0;
ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS fleet_request_id UUID NULL;
ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS expires_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_operating_state.fleet_sequence IS
  '871 (#2713): the highest fleet sequence this service applied: a fleet request is applied only above it.';

-- ---------------------------------------------------------------------------------------------
-- wh_request_operating_mode: 860's, whole, with the 871 delta: a runtime request marks the row Runtime and clears an
-- expiry, and keeps the fleet sequence and request.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/changing-the-mode#runtime-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RequestOperatingMode_WritesTheRowItsHistoryAndTheAnnouncement_InSequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RequestOperatingMode_InsideATransactionThatRollsBack_LeavesNoTraceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingFleetSqlTests.cs:ARuntimeRequestAfterAFleetRequest_KeepsTheFleetSequence_AndClearsTheExpiryAsync</tests>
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
  -- One writer at a time: the row lock orders concurrent requests, so the sequence never repeats.
  SELECT s.mode INTO v_from FROM __SCHEMA__.wh_operating_state s WHERE s.id = 1 FOR UPDATE;

  INSERT INTO __SCHEMA__.wh_operating_state AS s (id, mode, request_id, reason, actor, binding_id, sequence, changed_at, source, expires_at)
  VALUES (1, p_mode, p_request_id, p_reason, p_actor, p_binding_id, 1, now(), 'Runtime', NULL)
  ON CONFLICT (id) DO UPDATE SET
    mode = EXCLUDED.mode,
    request_id = EXCLUDED.request_id,
    reason = EXCLUDED.reason,
    actor = EXCLUDED.actor,
    binding_id = EXCLUDED.binding_id,
    sequence = s.sequence + 1,
    changed_at = EXCLUDED.changed_at,
    source = 'Runtime',
    expires_at = NULL
  RETURNING s.sequence, s.changed_at INTO v_sequence, v_changed_at;

  INSERT INTO __SCHEMA__.wh_operating_state_history (source, from_mode, to_mode, reason, actor, request_id)
  VALUES ('Runtime', COALESCE(v_from, 'Normal'), p_mode, p_reason, p_actor, p_request_id);

  -- A decision: recorded with the notification, in the caller's transaction, so it is announced only if it commits.
  PERFORM __SCHEMA__.wh_publish_signal('wh_operating_state', v_sequence::TEXT, 'operating-state-changed');

  RETURN QUERY SELECT v_sequence, v_changed_at;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_request_operating_mode(TEXT, UUID, TEXT, TEXT, UUID) IS
  '871 (#2712, #2713): persists a runtime operating-mode request (or its release, as Normal), appends its history row and '
  'announces the new sequence on wh_operating_state, all in the caller''s transaction; the fleet sequence is kept.';

-- ---------------------------------------------------------------------------------------------
-- wh_request_fleet_operating_mode: a fleet request, applied only above the fleet sequence the row holds.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/system-commands-and-events#ordering</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingFleetSqlTests.cs:FleetRequest_IsWrittenOnlyAboveTheFleetSequence_WithItsHistoryAndAnnouncementAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_request_fleet_operating_mode(
  p_mode TEXT,
  p_request_id UUID,
  p_reason TEXT,
  p_actor TEXT,
  p_binding_id UUID,
  p_fleet_sequence BIGINT,
  p_expires_at TIMESTAMPTZ
) RETURNS TABLE (sequence BIGINT, changed_at TIMESTAMPTZ)
LANGUAGE plpgsql
AS $$
DECLARE
  v_from TEXT;
  v_last BIGINT;
  v_sequence BIGINT;
  v_changed_at TIMESTAMPTZ;
BEGIN
  SELECT s.mode, s.fleet_sequence INTO v_from, v_last FROM __SCHEMA__.wh_operating_state s WHERE s.id = 1 FOR UPDATE;

  IF v_last IS NOT NULL AND p_fleet_sequence <= v_last THEN
    -- A request at least as new was applied first: nothing is written.
    RETURN;
  END IF;

  INSERT INTO __SCHEMA__.wh_operating_state AS s
    (id, mode, request_id, reason, actor, binding_id, sequence, changed_at, source, fleet_sequence, fleet_request_id, expires_at)
  VALUES (1, p_mode, p_request_id, p_reason, p_actor, p_binding_id, 1, now(), 'Fleet', p_fleet_sequence, p_request_id, p_expires_at)
  ON CONFLICT (id) DO UPDATE SET
    mode = EXCLUDED.mode,
    request_id = EXCLUDED.request_id,
    reason = EXCLUDED.reason,
    actor = EXCLUDED.actor,
    binding_id = EXCLUDED.binding_id,
    sequence = s.sequence + 1,
    changed_at = EXCLUDED.changed_at,
    source = 'Fleet',
    fleet_sequence = EXCLUDED.fleet_sequence,
    fleet_request_id = EXCLUDED.fleet_request_id,
    expires_at = EXCLUDED.expires_at
  RETURNING s.sequence, s.changed_at INTO v_sequence, v_changed_at;

  INSERT INTO __SCHEMA__.wh_operating_state_history (source, from_mode, to_mode, reason, actor, request_id)
  VALUES ('Fleet', COALESCE(v_from, 'Normal'), p_mode, p_reason, p_actor, p_request_id);

  PERFORM __SCHEMA__.wh_publish_signal('wh_operating_state', v_sequence::TEXT, 'operating-state-changed');

  RETURN QUERY SELECT v_sequence, v_changed_at;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_request_fleet_operating_mode(TEXT, UUID, TEXT, TEXT, UUID, BIGINT, TIMESTAMPTZ) IS
  '871 (#2713): persists a fleet operating-mode request when its fleet sequence is higher than the row''s, with its '
  'history row and announcement; returns no row when a request at least as new was applied first.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_fleet_instances (
  service TEXT NOT NULL,
  instance_id UUID NOT NULL,
  mode TEXT NOT NULL,
  source TEXT NOT NULL,
  since TIMESTAMPTZ NOT NULL,
  last_request_id UUID NULL,
  fleet_sequence BIGINT NOT NULL DEFAULT 0,
  reported_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (service, instance_id)
);

COMMENT ON TABLE __SCHEMA__.wh_operating_fleet_instances IS
  '871 (#2713): the fleet-state view: each service instance''s operating mode as it last reported it; an older report '
  'never overwrites a newer one.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_fleet_requests (
  request_id UUID PRIMARY KEY,
  fleet_sequence BIGINT NULL,
  target_mode TEXT NULL,
  services TEXT[] NULL,
  heard_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_operating_fleet_requests IS
  '871 (#2713): every fleet request a service reported receiving; a row with no sequence is one only answered so far.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_fleet_answers (
  request_id UUID NOT NULL,
  service TEXT NOT NULL,
  instance_id UUID NOT NULL,
  rejected BOOLEAN NOT NULL,
  PRIMARY KEY (request_id, service, instance_id, rejected)
);

COMMENT ON TABLE __SCHEMA__.wh_operating_fleet_answers IS
  '871 (#2713): each instance''s answer to a fleet request: applied, or rejected for its whole service.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_dry_run_ledger (
  id BIGSERIAL PRIMARY KEY,
  recorded_at TIMESTAMPTZ NOT NULL,
  capability TEXT NOT NULL,
  target TEXT NOT NULL,
  outcome TEXT NOT NULL,
  tenant TEXT NULL,
  service TEXT NOT NULL,
  instance_id UUID NOT NULL,
  mode TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_wh_operating_dry_run_ledger_recorded_at
  ON __SCHEMA__.wh_operating_dry_run_ledger (recorded_at);

COMMENT ON TABLE __SCHEMA__.wh_operating_dry_run_ledger IS
  '871 (#2714): one row per external effect the operating state suppressed or an allowlist refused: what would have '
  'left, by count and kind. Never a payload, an address or other personal data.';

-- ---------------------------------------------------------------------------------------------
-- The lock engine's tables (#2714; the shapes of #1390's plan, section 4.6).
--   kind:        0 exclusive, 1 read-write, 2 semaphore, 3 session
--   mode:        0 shared, 1 exclusive
--   holder_kind: 0 operation, 1 saga, 2 session, 3 operating mode
--   waiter_kind: 0 local, 1 parked
-- ---------------------------------------------------------------------------------------------
CREATE SEQUENCE IF NOT EXISTS __SCHEMA__.wh_lock_tokens;

COMMENT ON SEQUENCE __SCHEMA__.wh_lock_tokens IS
  '871 (#2714, #1390): fencing tokens and request order, never reused.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_locks (
  lock_name TEXT NOT NULL,
  scope_key TEXT NOT NULL,
  lock_key TEXT NOT NULL,
  kind SMALLINT NOT NULL,
  permits INT NOT NULL,
  shared_held INT NOT NULL DEFAULT 0,
  exclusive_token BIGINT NULL,
  write_generation BIGINT NULL,
  waiters INT NOT NULL DEFAULT 0,
  PRIMARY KEY (lock_name, scope_key, lock_key)
);

COMMENT ON TABLE __SCHEMA__.wh_locks IS
  '871 (#2714, #1390): one row per locked key, the serialization point every acquire, release and grant locks.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_lock_holdings (
  token BIGINT PRIMARY KEY,
  lock_name TEXT NOT NULL,
  scope_key TEXT NOT NULL,
  lock_key TEXT NOT NULL,
  mode SMALLINT NOT NULL,
  holder_kind SMALLINT NOT NULL,
  operation_id UUID NULL,
  saga_name TEXT NULL,
  saga_id UUID NULL,
  saga_step_through TEXT NULL,
  holder_instance_id UUID NULL,
  priority SMALLINT NOT NULL,
  acquired_at TIMESTAMPTZ NOT NULL,
  lease INTERVAL NOT NULL,
  lease_expires_at TIMESTAMPTZ NOT NULL,
  acquired_by_message_id UUID NULL,
  FOREIGN KEY (lock_name, scope_key, lock_key) REFERENCES __SCHEMA__.wh_locks (lock_name, scope_key, lock_key)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_wh_lock_holdings_operation
  ON __SCHEMA__.wh_lock_holdings (lock_name, scope_key, lock_key, operation_id) WHERE operation_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wh_lock_holdings_operation_id
  ON __SCHEMA__.wh_lock_holdings (operation_id) WHERE operation_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wh_lock_holdings_lease_expires_at ON __SCHEMA__.wh_lock_holdings (lease_expires_at);
CREATE INDEX IF NOT EXISTS ix_wh_lock_holdings_holder_kind ON __SCHEMA__.wh_lock_holdings (holder_kind);

COMMENT ON TABLE __SCHEMA__.wh_lock_holdings IS
  '871 (#2714, #1390): one row per holder. An operating-mode holding (holder_kind 3) has no lease: its '
  'lease_expires_at is infinity, and only the operating mode releases it.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_lock_waiters (
  request_seq BIGINT PRIMARY KEY,
  lock_name TEXT NOT NULL,
  scope_key TEXT NOT NULL,
  lock_key TEXT NOT NULL,
  mode SMALLINT NOT NULL,
  operation_id UUID NULL,
  waiter_kind SMALLINT NOT NULL,
  waiter_instance_id UUID NULL,
  parked_message JSONB NULL,
  priority SMALLINT NOT NULL,
  requested_at TIMESTAMPTZ NOT NULL,
  deadline TIMESTAMPTZ NOT NULL,
  granted_token BIGINT NULL,
  pickup_expires_at TIMESTAMPTZ NULL,
  -- Beyond the plan, for an inbox message parked by the operating mode: which message, its stream, and its arrival
  -- order in the inbox, so a stream's later messages park behind it and return in order.
  parked_message_id UUID NULL,
  stream_id UUID NULL,
  inbox_order BIGINT NULL,
  FOREIGN KEY (lock_name, scope_key, lock_key) REFERENCES __SCHEMA__.wh_locks (lock_name, scope_key, lock_key)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_wh_lock_waiters_parked_message
  ON __SCHEMA__.wh_lock_waiters (parked_message_id) WHERE parked_message_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wh_lock_waiters_key_seq ON __SCHEMA__.wh_lock_waiters (lock_name, scope_key, lock_key, request_seq);
CREATE INDEX IF NOT EXISTS ix_wh_lock_waiters_stream_seq
  ON __SCHEMA__.wh_lock_waiters (stream_id, request_seq) WHERE stream_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wh_lock_waiters_granted
  ON __SCHEMA__.wh_lock_waiters (request_seq) WHERE granted_token IS NOT NULL AND waiter_kind = 1;

COMMENT ON TABLE __SCHEMA__.wh_lock_waiters IS
  '871 (#2714, #1390): FIFO waiters by request_seq. A parked waiter (waiter_kind 1) carries the message it parked '
  '(its envelope, and for an inbox message the inbox and work-state rows as they were); it never expires.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_lock_history (
  token BIGINT NOT NULL,
  lock_name TEXT NOT NULL,
  scope_key TEXT NOT NULL,
  lock_key TEXT NOT NULL,
  operation_id UUID NULL,
  holder_instance_id UUID NULL,
  acquired_at TIMESTAMPTZ NOT NULL,
  vacated_at TIMESTAMPTZ NOT NULL,
  reason TEXT NOT NULL,
  actor TEXT NULL
);

CREATE INDEX IF NOT EXISTS ix_wh_lock_history_vacated_at ON __SCHEMA__.wh_lock_history (vacated_at);

COMMENT ON TABLE __SCHEMA__.wh_lock_history IS
  '871 (#2714, #1390): vacated holdings, for status and audit: who held which key, when it was vacated, why and by whom.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_hold_acquire: an exclusive holding with no lease (the operating mode's), or the one already held.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/app-hooks#parked-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:HoldAcquire_ReturnsTheKeysHolding_AndANewTokenAfterARelease_WithHistoryAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_hold_acquire(
  p_lock_name TEXT,
  p_scope_key TEXT,
  p_lock_key TEXT,
  p_holder_kind SMALLINT,
  p_instance_id UUID
) RETURNS BIGINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_token BIGINT;
BEGIN
  INSERT INTO __SCHEMA__.wh_locks (lock_name, scope_key, lock_key, kind, permits)
  VALUES (p_lock_name, p_scope_key, p_lock_key, 0, 1)
  ON CONFLICT (lock_name, scope_key, lock_key) DO NOTHING;

  SELECT l.exclusive_token INTO v_token FROM __SCHEMA__.wh_locks l
  WHERE l.lock_name = p_lock_name AND l.scope_key = p_scope_key AND l.lock_key = p_lock_key FOR UPDATE;
  IF v_token IS NOT NULL THEN
    RETURN v_token;
  END IF;

  v_token := nextval('__SCHEMA__.wh_lock_tokens');
  INSERT INTO __SCHEMA__.wh_lock_holdings
    (token, lock_name, scope_key, lock_key, mode, holder_kind, holder_instance_id, priority, acquired_at, lease, lease_expires_at)
  VALUES (v_token, p_lock_name, p_scope_key, p_lock_key, 1, p_holder_kind, p_instance_id, 0, now(), INTERVAL '0', 'infinity');
  UPDATE __SCHEMA__.wh_locks l SET exclusive_token = v_token
  WHERE l.lock_name = p_lock_name AND l.scope_key = p_scope_key AND l.lock_key = p_lock_key;
  RETURN v_token;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_hold_acquire(TEXT, TEXT, TEXT, SMALLINT, UUID) IS
  '871 (#2714): an exclusive holding without a lease on a key, or the key''s exclusive holding when it has one.';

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

-- ---------------------------------------------------------------------------------------------
-- wh_lock_park_inbox_message: parks a claimed inbox message on a key, in place of its completion.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/app-hooks#parked-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:Park_KeepsTheRowAsItWas_RefundsTheAttempt_AndRedispatchRestoresItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:ALaterMessageOfAParkedStream_ParksBehindIt_AndReturnsInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:AForcedReleaseWhileTheCapabilityHolds_ReturnsAMessageOnce_AndItsNextParkHoldsTheKeyAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_park_inbox_message(
  p_message_id UUID,
  p_lock_name TEXT,
  p_scope_key TEXT,
  p_lock_key TEXT,
  p_hold_as SMALLINT,
  p_instance_id UUID
) RETURNS BIGINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_stream UUID;
  v_name TEXT := p_lock_name;
  v_scope TEXT := p_scope_key;
  v_key TEXT := p_lock_key;
  v_seq BIGINT;
  v_granted BIGINT;
BEGIN
  -- The work tables are locked in the order work moves through them: the inbox row here, its work state only by the
  -- cascade of the inbox row's delete below. The state row is checked, not locked, so a message with no state parks
  -- nothing (the delete would otherwise drop a row it could not keep).
  SELECT i.stream_id INTO v_stream FROM __SCHEMA__.wh_inbox i WHERE i.message_id = p_message_id FOR UPDATE;
  IF NOT FOUND THEN
    RETURN NULL;
  END IF;
  PERFORM 1 FROM __SCHEMA__.wh_inbox_state s WHERE s.message_id = p_message_id;
  IF NOT FOUND THEN
    RETURN NULL;
  END IF;

  IF v_key IS NULL THEN
    -- A stream follower: it parks behind the stream's last parked message, on the same key; a stream with none
    -- parked (its run was re-dispatched meanwhile) parks nothing.
    SELECT w.lock_name, w.scope_key, w.lock_key INTO v_name, v_scope, v_key FROM __SCHEMA__.wh_lock_waiters w
    WHERE v_stream IS NOT NULL AND w.stream_id = v_stream AND w.waiter_kind = 1
    ORDER BY w.request_seq DESC LIMIT 1;
    IF v_key IS NULL THEN
      RETURN NULL;
    END IF;
  END IF;

  INSERT INTO __SCHEMA__.wh_locks (lock_name, scope_key, lock_key, kind, permits)
  VALUES (v_name, v_scope, v_key, 0, 1)
  ON CONFLICT (lock_name, scope_key, lock_key) DO NOTHING;
  PERFORM 1 FROM __SCHEMA__.wh_locks l WHERE l.lock_name = v_name AND l.scope_key = v_scope AND l.lock_key = v_key FOR UPDATE;
  IF p_hold_as IS NOT NULL THEN
    -- A park under a hold (the operating mode's) holds the key first when nobody does, in this transaction: a holding
    -- released behind its holder's back is held again, so the message waits instead of returning only to park again.
    PERFORM __SCHEMA__.wh_lock_hold_acquire(v_name, v_scope, v_key, p_hold_as, p_instance_id);
  END IF;

  v_seq := nextval('__SCHEMA__.wh_lock_tokens');
  -- A key nobody holds exclusively, with no exclusive waiter queued, grants at once (it was released meanwhile).
  SELECT CASE WHEN EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_lock_holdings x WHERE x.lock_name = v_name AND x.scope_key = v_scope AND x.lock_key = v_key AND x.mode = 1)
    THEN NULL ELSE nextval('__SCHEMA__.wh_lock_tokens') END
  INTO v_granted;

  WITH moved AS (
    -- Deleting the inbox row deletes its work state too (the cascade); both are kept in the waiter as they were.
    DELETE FROM __SCHEMA__.wh_inbox i WHERE i.message_id = p_message_id
    RETURNING i.stream_id, i.message_type, i.event_data, i.metadata, i.priority, i.arrival_position, to_jsonb(i.*) AS row
  ),
  state AS (
    -- The claim charged an attempt for this delivery; a park spends none, and the lease goes with it.
    SELECT to_jsonb(s.*) || jsonb_build_object(
             'attempts', GREATEST(s.attempts - 1, 0), 'instance_id', NULL, 'lease_expiry', NULL) AS row
    FROM __SCHEMA__.wh_inbox_state s WHERE s.message_id = p_message_id
  )
  INSERT INTO __SCHEMA__.wh_lock_waiters
    (request_seq, lock_name, scope_key, lock_key, mode, waiter_kind, waiter_instance_id, parked_message, priority, requested_at,
     deadline, granted_token, parked_message_id, stream_id, inbox_order)
  SELECT v_seq, v_name, v_scope, v_key, 0, 1, p_instance_id,
         jsonb_build_object('message_type', m.message_type, 'envelope', jsonb_build_object('event_data', m.event_data, 'metadata', m.metadata),
                            'inbox_row', m.row, 'inbox_state', st.row),
         LEAST(GREATEST(m.priority, -32768), 32767)::SMALLINT, now(), 'infinity', v_granted, p_message_id, m.stream_id, m.arrival_position
  FROM moved m CROSS JOIN state st;

  UPDATE __SCHEMA__.wh_locks l SET waiters = l.waiters + 1
  WHERE l.lock_name = v_name AND l.scope_key = v_scope AND l.lock_key = v_key;
  PERFORM __SCHEMA__.wh_publish_signal('wh_lock_waiters', COALESCE(v_stream::TEXT, ''), 'lock-waiter-parked');
  RETURN v_seq;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_park_inbox_message(UUID, TEXT, TEXT, TEXT, SMALLINT, UUID) IS
  '871 (#2714): parks a claimed inbox message as a shared waiter on a key (a NULL key parks it behind its stream''s '
  'last parked message; a holder kind holds the key first when nobody does), keeping its inbox and work-state rows '
  'and refunding the claim''s attempt; its request_seq, '
  'or NULL when the row is gone or a follower''s stream has nothing parked.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_redispatch_parked: returns granted parked messages to the inbox, each stream's run in request order.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/app-hooks#parked-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:TwoRedispatchersAtOnce_ReturnEveryMessageOnce_EachStreamWholeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_redispatch_parked(
  p_max_runs INTEGER
) RETURNS TABLE (message_id UUID, stream_id UUID)
LANGUAGE plpgsql
AS $$
DECLARE
  v_head RECORD;
  v_row RECORD;
BEGIN
  -- The first parked waiter of each stream (or one with no stream) that is granted. Its row lock is the run's: a
  -- second re-dispatcher skips it, and the rest of its stream are not first, so it never starts there.
  FOR v_head IN
    SELECT w.request_seq, w.stream_id FROM __SCHEMA__.wh_lock_waiters w
    WHERE w.waiter_kind = 1 AND w.granted_token IS NOT NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_lock_waiters e
        WHERE w.stream_id IS NOT NULL AND e.stream_id = w.stream_id AND e.waiter_kind = 1 AND e.request_seq < w.request_seq)
    ORDER BY w.request_seq
    LIMIT p_max_runs
    FOR UPDATE SKIP LOCKED
  LOOP
    -- The run: from the first waiter on, in request order, until one that is not granted.
    FOR v_row IN
      SELECT r.request_seq, r.lock_name, r.scope_key, r.lock_key, r.parked_message_id, r.stream_id, r.granted_token, r.parked_message
      FROM __SCHEMA__.wh_lock_waiters r
      WHERE r.request_seq = v_head.request_seq OR (v_head.stream_id IS NOT NULL AND r.stream_id = v_head.stream_id AND r.waiter_kind = 1)
      ORDER BY r.request_seq
      FOR UPDATE
    LOOP
      EXIT WHEN v_row.granted_token IS NULL;
      INSERT INTO __SCHEMA__.wh_inbox
      SELECT * FROM jsonb_populate_record(NULL::__SCHEMA__.wh_inbox, v_row.parked_message -> 'inbox_row')
      ON CONFLICT DO NOTHING;
      INSERT INTO __SCHEMA__.wh_inbox_state
      SELECT * FROM jsonb_populate_record(NULL::__SCHEMA__.wh_inbox_state, v_row.parked_message -> 'inbox_state')
      ON CONFLICT DO NOTHING;
      DELETE FROM __SCHEMA__.wh_lock_waiters d WHERE d.request_seq = v_row.request_seq;
      UPDATE __SCHEMA__.wh_locks l SET waiters = GREATEST(l.waiters - 1, 0)
      WHERE l.lock_name = v_row.lock_name AND l.scope_key = v_row.scope_key AND l.lock_key = v_row.lock_key;
      message_id := v_row.parked_message_id;
      stream_id := v_row.stream_id;
      RETURN NEXT;
    END LOOP;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_redispatch_parked(INTEGER) IS
  '871 (#2714): returns up to p_max_runs runs of granted parked inbox messages to the inbox as they were, each '
  'stream''s run in request order and taken by one re-dispatcher; idempotent by message id.';

-- ---------------------------------------------------------------------------------------------
-- wh_lock_status: every holding with its waiters (plan 12, the operator's read).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/app-hooks#parked-messages</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LockSqlTests.cs:Status_ListsEachHoldingWithItsWaiters_AndTheOldestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_lock_status(
  p_lock_name TEXT
) RETURNS TABLE (
  token BIGINT, lock_name TEXT, scope_key TEXT, lock_key TEXT, mode SMALLINT, holder_kind SMALLINT,
  holder_instance_id UUID, acquired_at TIMESTAMPTZ, waiters BIGINT, oldest_waiter_at TIMESTAMPTZ)
LANGUAGE sql STABLE
AS $$
  SELECT h.token, h.lock_name, h.scope_key, h.lock_key, h.mode, h.holder_kind, h.holder_instance_id, h.acquired_at,
         (SELECT count(*) FROM __SCHEMA__.wh_lock_waiters w
          WHERE w.lock_name = h.lock_name AND w.scope_key = h.scope_key AND w.lock_key = h.lock_key),
         (SELECT min(w.requested_at) FROM __SCHEMA__.wh_lock_waiters w
          WHERE w.lock_name = h.lock_name AND w.scope_key = h.scope_key AND w.lock_key = h.lock_key)
  FROM __SCHEMA__.wh_lock_holdings h
  WHERE p_lock_name IS NULL OR h.lock_name = p_lock_name
  ORDER BY h.token;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_lock_status(TEXT) IS
  '871 (#2714, #1390): every holding (of one lock, or all when NULL) with its key''s waiter count and oldest waiter.';

