-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 861_FleetRequestsTheFleetViewAndTheDryRunLedgerArePersisted.sql
-- Date: 2026-12-01
-- Description: Fleet-wide operating-mode requests (#2713), the fleet-state view, and the dry-run ledger of suppressed
--              external effects (#2714) are persisted.
--
--              1. wh_operating_state gains the source that wrote it (Runtime or Fleet), the highest fleet sequence the
--                 service has applied and the fleet request it belongs to (the fencing token, kept whatever a runtime
--                 request writes over the row), and when the request in force releases itself.
--              2. wh_request_operating_mode is redefined whole (same signature, so a build before 861 keeps calling it):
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
--
--              Number 861: the next free number after the ones taken on develop and in open pull requests.
--
-- Reversal: lossy
-- Dependencies: 330 (wh_publish_signal), 860 (wh_operating_state, wh_operating_state_history, wh_request_operating_mode)
-- Objects: wh_operating_state, wh_request_operating_mode, wh_request_fleet_operating_mode, wh_operating_fleet_instances,
--          wh_operating_fleet_requests, wh_operating_fleet_answers, wh_operating_dry_run_ledger
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS source TEXT NOT NULL DEFAULT 'Runtime';
ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS fleet_sequence BIGINT NOT NULL DEFAULT 0;
ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS fleet_request_id UUID NULL;
ALTER TABLE __SCHEMA__.wh_operating_state ADD COLUMN IF NOT EXISTS expires_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_operating_state.fleet_sequence IS
  '861 (#2713): the highest fleet sequence this service applied: a fleet request is applied only above it.';

-- ---------------------------------------------------------------------------------------------
-- wh_request_operating_mode: 860's, whole, with the 861 delta: a runtime request marks the row Runtime and clears an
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
  '861 (#2712, #2713): persists a runtime operating-mode request (or its release, as Normal), appends its history row and '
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
  '861 (#2713): persists a fleet operating-mode request when its fleet sequence is higher than the row''s, with its '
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
  '861 (#2713): the fleet-state view: each service instance''s operating mode as it last reported it; an older report '
  'never overwrites a newer one.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_fleet_requests (
  request_id UUID PRIMARY KEY,
  fleet_sequence BIGINT NULL,
  target_mode TEXT NULL,
  services TEXT[] NULL,
  heard_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_operating_fleet_requests IS
  '861 (#2713): every fleet request a service reported receiving; a row with no sequence is one only answered so far.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_fleet_answers (
  request_id UUID NOT NULL,
  service TEXT NOT NULL,
  instance_id UUID NOT NULL,
  rejected BOOLEAN NOT NULL,
  PRIMARY KEY (request_id, service, instance_id, rejected)
);

COMMENT ON TABLE __SCHEMA__.wh_operating_fleet_answers IS
  '861 (#2713): each instance''s answer to a fleet request: applied, or rejected for its whole service.';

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
  '861 (#2714): one row per external effect the operating state suppressed or an allowlist refused: what would have '
  'left, by count and kind. Never a payload, an address or other personal data.';
