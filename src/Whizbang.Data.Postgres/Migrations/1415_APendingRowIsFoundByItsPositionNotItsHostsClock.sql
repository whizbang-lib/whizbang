-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1415_APendingRowIsFoundByItsPositionNotItsHostsClock.sql
-- Date: 2026-12-16
-- Description: Passive renewal finds a pending inbox or outbox row that carries a grant by the position the database gave
--              the row, never by the time the row records (#3185).
--
--              _wh_lock_carried looked for a pending outbox row among the rows whose created_at is at or after the
--              holding's acquired_at, and a pending inbox row by received_at the same way. acquired_at is the database's
--              clock; created_at and received_at are the caller's p_now (store_outbox_messages, store_inbox_messages),
--              the writing host's clock. A host whose clock runs behind the database's writes a row after the grant that
--              records a time before it, the probe misses it, and the reaper or a takeover vacates a holding pending work
--              still carries.
--
--              1. Where the inbox and outbox stood at the grant. Each holding records, when it is granted
--                 (_wh_lock_hold), inbox_arrived_through and outbox_emitted_through: the last values wh_inbox_arrival_seq
--                 and wh_outbox_emission_seq had handed out (576, 579; CACHE 1, so a later store call always takes a
--                 higher one). store_inbox_messages and store_outbox_messages take each row's position from those
--                 sequences when they are called, so a row written after the grant, the only kind that can carry its
--                 token, has a position above the one recorded.
--              2. The probe walks the rows above that position in position order through two partial indexes built
--                 after the migrations (ConcurrentIndexBuild.FrameworkIndexes): idx_inbox_lock_carriers on
--                 wh_inbox (arrival_position) and idx_outbox_lock_carriers on wh_outbox (emission_position), each holding
--                 only the rows whose metadata carries some grant (metadata @> '{"Hops":[{"md":{"whizbang.locks":[]}}]}').
--                 The probe writes that predicate verbatim, so the planner proves the index covers it, and stops at the
--                 first row that carries this grant.
--              3. Fallback. Until an index is valid (the maintenance step builds it concurrently on the maintainer's turn,
--                 so writes are never held for a build), and for a holding granted before this migration (no position
--                 recorded), that side keeps 882's time bound, through the indexes it used (wh_inbox.received_at,
--                 wh_outbox (status, created_at)).
--
--              Cost.
--                Write path (every service, locks or not): each insert into wh_inbox or wh_outbox, and each update that
--                is not heap-only, evaluates the indexes' predicate once (one jsonb containment test of the row's metadata
--                against a constant); a row that carries no grant adds no index entry. A row that carries a grant (only
--                work running under a named lock) adds one entry to one index, and one more on each update that is not
--                heap-only, as every index on the table does. No write is added to any statement.
--                Grant: two more sequence tuples read per holding granted, written into the insert _wh_lock_hold makes.
--                Probe (only for a holding whose lease ran out, never on the claim, inbox, outbox or emit paths): the
--                index entries of the grant-carrying rows written since the grant, each with one heap fetch for its
--                metadata, stopping at the first match; rows written before the grant, and rows that carry no grant, are
--                never read. Locked by PgNamedLockCarrierIndexTests (TheInboxAndOutboxProbes_ReadOnlyTheCarriersWritten-
--                SinceTheGrantAsync counts the entries and sequential reads inside the probe's transaction;
--                TheCarrierIndexes_HoldOnlyRowsThatCarryAGrant_SoAnOrdinaryWriteAddsNoEntryAsync counts each index's entries).
--
--              Rolling deploys. No function signature changes. A release before this one calls the same functions and
--              gets this answer; its maintenance step does not know the two indexes, so they are built by this release's
--              step, and until they are, every holding is judged by the time bound it was judged by before. A holding
--              granted before this migration keeps that time bound for its life.
--
--              Number 1415: 1413 to 1419 reserved for #3151, #3152 and #3185.
--
-- Reversal: lossy (the down file restores 1413's _wh_lock_hold and _wh_lock_carried, drops the two columns, and drops the
--           two indexes the maintenance step built; the positions the holdings recorded go with them)
-- Dependencies: 1413 (_wh_lock_hold and _wh_lock_carried copied from it), 576 (wh_inbox.arrival_position,
--               wh_inbox_arrival_seq), 579 (wh_outbox.emission_position, wh_outbox_emission_seq)
-- Objects: inbox_arrived_through, outbox_emitted_through, _wh_lock_hold, _wh_lock_carried
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS inbox_arrived_through BIGINT NULL;
ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS outbox_emitted_through BIGINT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_lock_holdings.inbox_arrived_through IS
  '1415 (#3185): the last inbox arrival position handed out when the holding was granted; an inbox row above it arrived '
  'since. Null on a holding granted before 1415, which keeps the time bound.';
COMMENT ON COLUMN __SCHEMA__.wh_lock_holdings.outbox_emitted_through IS
  '1415 (#3185): the last outbox emission position handed out when the holding was granted; an outbox row above it was '
  'written since. Null on a holding granted before 1415, which keeps the time bound.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_hold: 1413's, recording where the inbox and outbox stand at the grant too.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockCarrierIndexTests.cs:AnExpiredHolding_CarriedByARowAHostBehindTheDatabaseWrote_IsRenewed_NotVacatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedOnlyByAStoredEventWithADerivedId_IsRenewed_NotVacatedAsync</tests>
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
  v_inserted BIGINT;
  v_stamped BIGINT;
  v_arrived BIGINT;
  v_emitted BIGINT;
BEGIN
  -- 1413 (#3151): where the event store stands, as positions it hands out, never as a time. A sequence never called
  -- hands out its last_value next, so the position reached is one below it.
  SELECT CASE WHEN s.is_called THEN s.last_value ELSE s.last_value - 1 END
  INTO v_inserted FROM __SCHEMA__.wh_event_insert_order_seq s;
  SELECT COALESCE(max(es.commit_sequence), 0) INTO v_stamped FROM __SCHEMA__.wh_event_store es;
  -- 1415 (#3185): the inbox arrival and outbox emission positions handed out so far, as the event insert order is.
  SELECT CASE WHEN s.is_called THEN s.last_value ELSE s.last_value - 1 END
  INTO v_arrived FROM __SCHEMA__.wh_inbox_arrival_seq s;
  SELECT CASE WHEN s.is_called THEN s.last_value ELSE s.last_value - 1 END
  INTO v_emitted FROM __SCHEMA__.wh_outbox_emission_seq s;

  INSERT INTO __SCHEMA__.wh_lock_holdings
    (token, lock_name, scope_key, lock_key, mode, holder_kind, operation_id, saga_name, saga_id, holder_instance_id, priority,
     acquired_at, lease, lease_expires_at, acquired_by_message_id, permits, lock_order, events_inserted_through,
     events_stamped_through, inbox_arrived_through, outbox_emitted_through)
  VALUES (v_token, p_name, p_scope, p_key, p_mode, p_holder_kind, p_operation_id, p_saga_name, p_saga_id, p_instance_id,
          p_priority, now(), p_lease, now() + p_lease, p_message_id, p_weight, p_order, v_inserted, v_stamped, v_arrived,
          v_emitted);
  UPDATE __SCHEMA__.wh_locks l
  SET exclusive_token = CASE WHEN p_mode = 1 AND p_kind <> 2 THEN v_token ELSE l.exclusive_token END,
      write_generation = CASE WHEN p_mode = 1 AND p_kind = 1 THEN v_token ELSE l.write_generation END,
      shared_held = CASE WHEN p_mode = 0 THEN l.shared_held + 1 ELSE l.shared_held END
  WHERE l.lock_name = p_name AND l.scope_key = p_scope AND l.lock_key = p_key;
  RETURN v_token;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_hold(TEXT, TEXT, TEXT, SMALLINT, SMALLINT, INT, INT, SMALLINT, UUID, UUID, SMALLINT, INTERVAL, UUID, TEXT, UUID) IS
  '882 (#1390), 1413 (#3151), 1415 (#3185): one holding with a fresh token from wh_lock_tokens (monotonic per key across '
  'holders), recording the event insert order, commit sequence, inbox arrival and outbox emission positions at the grant.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_carried: whether live work carries a grant (D3, passive renewal).
-- ---------------------------------------------------------------------------------------------
-- Only asked about a holding whose lease ran out, never on the claim path. Each probe reads only rows that arrived since
-- the holding was granted, by an order the database hands out, through an index, and stops at the first match: an inbox
-- or outbox row by its arrival or emission position (1415, #3185), an event by its insert order or commit sequence (1413,
-- #3151); never by a time a host recorded or an id.
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockCarrierIndexTests.cs:AnExpiredHolding_CarriedByARowAHostBehindTheDatabaseWrote_IsRenewed_NotVacatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockCarrierIndexTests.cs:WithoutTheCarrierIndexes_OrForAHoldingGrantedBeforeThePositions_TheProbeKeepsItsTimeBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockCarrierIndexTests.cs:TheInboxAndOutboxProbes_ReadOnlyTheCarriersWrittenSinceTheGrantAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedOnlyByAStoredEventWithADerivedId_IsRenewed_NotVacatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:TheStoredEventProbe_ReadsOnlyTheEventsStoredSinceTheGrantAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_lock_carried(p_token BIGINT, p_since TIMESTAMPTZ)
RETURNS BOOLEAN
LANGUAGE plpgsql STABLE
SET timezone = 'UTC'
AS $$
DECLARE
  v_probe JSONB := jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('md',
    jsonb_build_object('whizbang.locks', jsonb_build_array(jsonb_build_object('t', p_token))))));
  v_inserted BIGINT;
  v_stamped BIGINT;
  v_arrived BIGINT;
  v_emitted BIGINT;
BEGIN
  SELECT h.events_inserted_through, h.events_stamped_through, h.inbox_arrived_through, h.outbox_emitted_through
  INTO v_inserted, v_stamped, v_arrived, v_emitted
  FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = p_token;
  IF NOT FOUND THEN
    RETURN FALSE;
  END IF;

  -- 1415 (#3185): a pending inbox or outbox row, by the position the database gave it since the grant, through the index
  -- of the rows that carry a grant (the predicate is written as the index's, so the planner can use it). The time a row
  -- records is the writing host's clock and is never compared with the grant's. Until that index is valid, or for a
  -- holding granted before 1415 (no position recorded), the time bound 882 used.
  IF v_arrived IS NOT NULL AND EXISTS (SELECT 1 FROM pg_index x
                                       WHERE x.indexrelid = to_regclass('__SCHEMA__.idx_inbox_lock_carriers') AND x.indisvalid) THEN
    PERFORM 1
    FROM __SCHEMA__.wh_inbox i
    WHERE i.metadata @> '{"Hops":[{"md":{"whizbang.locks":[]}}]}'::jsonb AND i.arrival_position > v_arrived
      AND i.metadata @> v_probe
    ORDER BY i.arrival_position
    LIMIT 1;
  ELSE
    PERFORM 1 FROM __SCHEMA__.wh_inbox i WHERE i.received_at >= p_since AND i.metadata @> v_probe LIMIT 1;
  END IF;
  IF FOUND THEN
    RETURN TRUE;
  END IF;

  IF v_emitted IS NOT NULL AND EXISTS (SELECT 1 FROM pg_index x
                                       WHERE x.indexrelid = to_regclass('__SCHEMA__.idx_outbox_lock_carriers') AND x.indisvalid) THEN
    PERFORM 1
    FROM __SCHEMA__.wh_outbox o
    WHERE o.metadata @> '{"Hops":[{"md":{"whizbang.locks":[]}}]}'::jsonb AND o.emission_position > v_emitted
      AND o.metadata @> v_probe
    ORDER BY o.emission_position
    LIMIT 1;
  ELSE
    PERFORM 1 FROM __SCHEMA__.wh_outbox o WHERE o.created_at >= p_since AND o.metadata @> v_probe LIMIT 1;
  END IF;
  IF FOUND THEN
    RETURN TRUE;
  END IF;

  -- An event the stamper has not reached, inserted since the grant (a holding granted before 1413: any not reached).
  PERFORM 1
  FROM __SCHEMA__.wh_event_store es
  JOIN __SCHEMA__.wh_event_body b ON b.event_id = es.event_id
  WHERE es.commit_sequence IS NULL AND es.insert_order > COALESCE(v_inserted, 0) AND b.metadata @> v_probe
  ORDER BY es.insert_order
  LIMIT 1;
  IF FOUND THEN
    RETURN TRUE;
  END IF;

  -- An event stamped since the grant.
  PERFORM 1
  FROM __SCHEMA__.wh_event_store es
  JOIN __SCHEMA__.wh_event_body b ON b.event_id = es.event_id
  WHERE es.commit_sequence > v_stamped AND b.metadata @> v_probe
  ORDER BY es.commit_sequence
  LIMIT 1;
  IF FOUND THEN
    RETURN TRUE;
  END IF;

  -- A holding granted before 1413 recorded no insert order: an event stored before 1413 is found as 882 found it.
  IF v_inserted IS NULL THEN
    RETURN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_body b
                   WHERE b.event_id >= __SCHEMA__._wh_uuid_v7(p_since, '0000000000000000000') AND b.metadata @> v_probe);
  END IF;
  RETURN FALSE;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_carried(BIGINT, TIMESTAMPTZ) IS
  '882 (#1390, D3), 1413 (#3151), 1415 (#3185): whether a pending inbox or outbox row, or an event stored since the grant, '
  'carries the grant p_token, each found by a position the database handed out since the grant (the inbox arrival, the '
  'outbox emission, the event insert order or commit sequence), never by a host''s time or an id.';
