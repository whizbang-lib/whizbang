-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 860_TheOperatingStateAndTheEnvironmentBindingArePersisted.sql
-- Date: 2026-12-01
-- Description: The operating state's runtime source and the environment fence's binding are persisted (#2712).
--
--              1. wh_operating_state: one row, the runtime request in force (mode, request id, reason, actor, the
--                 environment binding it was requested under, and a sequence each write increments). Every instance
--                 of the service reads it at start, and applies a newer one when it is announced.
--              2. wh_operating_state_history: append-only, one row per transition no instance may forget: a runtime
--                 request or release, a fence verdict that isolates, a rebind. Who, when, why, from, to and the source.
--              3. wh_environment_binding: where the database was bound (database host and name, broker namespace,
--                 environment id) under a random binding id, plus a restored copy's provisional bindings, kept beside
--                 the restored one and never in its place. At most one row is the bound one.
--              4. wh_request_operating_mode writes the runtime row, its history row and the announcement in the
--                 caller's transaction, so an instance hears of a change only if it committed. The announcement is a
--                 decision on the signal bus (wh_publish_signal), on channel wh_operating_state with the new sequence
--                 as its payload, recorded in the durable signal log so an instance that missed it is told by its tail.
--              5. wh_bind_environment, wh_rebind_environment and wh_record_provisional_binding are the fence's writes:
--                 the first binding (the first instance wins; every other reads the winner's), the audited rebind (a
--                 new binding id, every provisional binding dropped), and a restored copy's provisional binding.
--
--              Number 860: the next free number after the ones taken on develop and in open pull requests.
--
-- Reversal: lossy
-- Dependencies: 330 (wh_publish_signal)
-- Objects: wh_operating_state, wh_operating_state_history, wh_environment_binding, wh_request_operating_mode,
--          wh_record_operating_state_history, wh_bind_environment, wh_rebind_environment, wh_record_provisional_binding
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_state (
  id SMALLINT PRIMARY KEY DEFAULT 1 CHECK (id = 1),
  mode TEXT NOT NULL,
  request_id UUID NOT NULL,
  reason TEXT NOT NULL,
  actor TEXT NOT NULL,
  binding_id UUID NULL,
  sequence BIGINT NOT NULL,
  changed_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_operating_state IS
  '860 (#2712): the operating state''s runtime source, one row shared by every instance. A row requested under another '
  'environment binding (a restored source''s, or one from before a rebind) is history, not a source.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_operating_state_history (
  id BIGSERIAL PRIMARY KEY,
  recorded_at TIMESTAMPTZ NOT NULL DEFAULT now(),
  source TEXT NOT NULL,
  from_mode TEXT NOT NULL,
  to_mode TEXT NOT NULL,
  reason TEXT NOT NULL,
  actor TEXT NOT NULL,
  request_id UUID NULL
);

COMMENT ON TABLE __SCHEMA__.wh_operating_state_history IS
  '860 (#2712): append-only audit of the operating state: every runtime request and release, every fence verdict that '
  'isolates, every rebind. Who, when, why, from, to and the source.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_environment_binding (
  binding_id UUID PRIMARY KEY,
  kind TEXT NOT NULL CHECK (kind IN ('bound', 'provisional')),
  db_host TEXT NOT NULL,
  db_name TEXT NOT NULL,
  broker_namespace TEXT NULL,
  environment_id TEXT NULL,
  bound_at TIMESTAMPTZ NOT NULL,
  bound_by TEXT NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_wh_environment_binding_bound
  ON __SCHEMA__.wh_environment_binding (kind) WHERE kind = 'bound';

CREATE UNIQUE INDEX IF NOT EXISTS ux_wh_environment_binding_provisional_place
  ON __SCHEMA__.wh_environment_binding (db_host, db_name, (COALESCE(environment_id, ''))) WHERE kind = 'provisional';

COMMENT ON TABLE __SCHEMA__.wh_environment_binding IS
  '860 (#2712): where this database was bound (the one bound row) and a restored copy''s provisional bindings. A '
  'restore copies the data, not the place: a bound row whose place differs from where the database runs is a restored copy.';

-- ---------------------------------------------------------------------------------------------
-- wh_request_operating_mode: a runtime request (or its release, as Normal), its history row and its announcement.
-- ---------------------------------------------------------------------------------------------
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
  -- One writer at a time: the row lock orders concurrent requests, so the sequence never repeats.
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

  -- A decision: recorded with the notification, in the caller's transaction, so it is announced only if it commits.
  PERFORM __SCHEMA__.wh_publish_signal('wh_operating_state', v_sequence::TEXT, 'operating-state-changed');

  RETURN QUERY SELECT v_sequence, v_changed_at;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_request_operating_mode(TEXT, UUID, TEXT, TEXT, UUID) IS
  '860 (#2712): persists a runtime operating-mode request (or its release, as Normal), appends its history row and '
  'announces the new sequence on wh_operating_state, all in the caller''s transaction.';

-- ---------------------------------------------------------------------------------------------
-- wh_record_operating_state_history: a history row for a transition no request caused.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/changing-the-mode#runtime-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RecordHistory_AppendsOneRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_operating_state_history(
  p_source TEXT,
  p_from_mode TEXT,
  p_to_mode TEXT,
  p_reason TEXT,
  p_actor TEXT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_operating_state_history (source, from_mode, to_mode, reason, actor)
  VALUES (p_source, p_from_mode, p_to_mode, p_reason, p_actor);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_record_operating_state_history(TEXT, TEXT, TEXT, TEXT, TEXT) IS
  '860 (#2712): appends an operating-state history row for a fence verdict or a rebind.';

-- ---------------------------------------------------------------------------------------------
-- wh_bind_environment: the first binding. The first instance wins; every instance reads the bound row back.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/environment-fence#decision-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:BindEnvironment_TheFirstBindingWins_ASecondReadsItBackAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_bind_environment(
  p_binding_id UUID,
  p_db_host TEXT,
  p_db_name TEXT,
  p_broker_namespace TEXT,
  p_environment_id TEXT,
  p_bound_at TIMESTAMPTZ,
  p_bound_by TEXT
) RETURNS SETOF __SCHEMA__.wh_environment_binding
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_environment_binding
    (binding_id, kind, db_host, db_name, broker_namespace, environment_id, bound_at, bound_by)
  VALUES (p_binding_id, 'bound', p_db_host, p_db_name, p_broker_namespace, p_environment_id, p_bound_at, p_bound_by)
  ON CONFLICT DO NOTHING;

  RETURN QUERY SELECT * FROM __SCHEMA__.wh_environment_binding b WHERE b.kind = 'bound';
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_bind_environment(UUID, TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ, TEXT) IS
  '860 (#2712): records the environment binding when the database has none, and returns the bound row.';

-- ---------------------------------------------------------------------------------------------
-- wh_rebind_environment: the audited rebind. A new bound row; every earlier and provisional binding is dropped.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/environment-fence#leaving-the-fence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RebindEnvironment_ReplacesTheBinding_DropsProvisionals_AndAuditsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rebind_environment(
  p_binding_id UUID,
  p_db_host TEXT,
  p_db_name TEXT,
  p_broker_namespace TEXT,
  p_environment_id TEXT,
  p_bound_at TIMESTAMPTZ,
  p_bound_by TEXT,
  p_reason TEXT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_previous UUID;
BEGIN
  SELECT b.binding_id INTO v_previous FROM __SCHEMA__.wh_environment_binding b WHERE b.kind = 'bound' FOR UPDATE;
  DELETE FROM __SCHEMA__.wh_environment_binding;
  INSERT INTO __SCHEMA__.wh_environment_binding
    (binding_id, kind, db_host, db_name, broker_namespace, environment_id, bound_at, bound_by)
  VALUES (p_binding_id, 'bound', p_db_host, p_db_name, p_broker_namespace, p_environment_id, p_bound_at, p_bound_by);

  INSERT INTO __SCHEMA__.wh_operating_state_history (source, from_mode, to_mode, reason, actor)
  VALUES ('Fence', 'binding ' || COALESCE(v_previous::TEXT, 'none'), 'binding ' || p_binding_id::TEXT, p_reason, p_bound_by);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_rebind_environment(UUID, TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ, TEXT, TEXT) IS
  '860 (#2712): binds the database to where it runs now under a new binding id, drops every other binding, and audits it.';

-- ---------------------------------------------------------------------------------------------
-- wh_record_provisional_binding: a restored copy's own binding on a broker of its own.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/operating-mode/environment-fence#decision-table</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OperatingStateSqlTests.cs:RecordProvisionalBinding_KeepsOnePerPlace_BesideTheBoundRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_provisional_binding(
  p_binding_id UUID,
  p_db_host TEXT,
  p_db_name TEXT,
  p_broker_namespace TEXT,
  p_environment_id TEXT,
  p_bound_at TIMESTAMPTZ,
  p_bound_by TEXT
) RETURNS SETOF __SCHEMA__.wh_environment_binding
LANGUAGE plpgsql
AS $$
BEGIN
  -- One provisional binding per place (the unique index): a second instance of the copy reads the first one's.
  INSERT INTO __SCHEMA__.wh_environment_binding
    (binding_id, kind, db_host, db_name, broker_namespace, environment_id, bound_at, bound_by)
  VALUES (p_binding_id, 'provisional', p_db_host, p_db_name, p_broker_namespace, p_environment_id, p_bound_at, p_bound_by)
  ON CONFLICT DO NOTHING;

  RETURN QUERY SELECT * FROM __SCHEMA__.wh_environment_binding b
  WHERE b.kind = 'provisional' AND b.db_host = p_db_host AND b.db_name = p_db_name
    AND b.environment_id IS NOT DISTINCT FROM p_environment_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_record_provisional_binding(UUID, TEXT, TEXT, TEXT, TEXT, TIMESTAMPTZ, TEXT) IS
  '860 (#2712): records a restored copy''s provisional binding for its place when it has none, and returns the one it holds.';
