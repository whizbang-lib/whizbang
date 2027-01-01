-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1413_AHoldingIsCarriedByWhatWasStoredSinceItsGrant.sql
-- Date: 2026-12-16
-- Description: Passive renewal finds a stored event by the order it was stored in, never by its id (#3151).
--
--              882's _wh_lock_carried looked for a stored event that carries a holding's grant among the events whose
--              id sorts at or after a UUIDv7 of the time the holding was acquired: it read an event id as the time the
--              event was stored. A derived id (#2274) keeps the time of the message that caused it, and an event the
--              lock-holding handler cascades usually has a cause older than the holding, so its id sorts below the bound.
--              Once its outbox row was gone, nothing else carried the grant, and the reaper (or a takeover) vacated a
--              holding the stored work still carried.
--
--              1. Where the event store stood at the grant. Each holding records two positions when it is granted
--                 (_wh_lock_hold): events_inserted_through, the last value wh_event_insert_order_seq had handed out
--                 (the insert order every event row takes by default at insert, CACHE 1 since 197, so a later insert
--                 always takes a higher one), and events_stamped_through, the highest commit sequence stamped so far
--                 (the stamper numbers a row stamped later above every row stamped before it, the promise every commit
--                 sequence cursor rests on, 197). Both are positions the database hands out as rows are stored and
--                 stamped, not times, and neither is read from an id.
--              2. The probe. An event that carries a grant was stored after the grant (the token did not exist before
--                 it), so it is either not stamped yet, with an insert order above events_inserted_through, or stamped
--                 after the grant, with a commit sequence above events_stamped_through. _wh_lock_carried walks each
--                 range in its index order and checks each event's body by its primary key; it stops at the first
--                 event that carries the grant. The bounds only limit the walk: a row they let in that does not carry
--                 the token is passed over, so a bound that lets in more (an event inserted before the grant and
--                 stamped after it) costs a row read, never a wrong answer.
--              3. A token with no holding is carried by nothing (false at once).
--
--              Cost. The grant reads one sequence tuple and the top entry of idx_event_store_commit_sequence (one index
--              probe, a backward scan for max) per holding granted; no write is added, the two columns ride the insert
--              _wh_lock_hold already makes. The probe runs only for a holding whose lease ran out (never on the claim,
--              inbox, outbox or emit paths): the unstamped walk reads idx_event_store_unstamped_insert_order from the
--              grant's insert order (the events stored since the grant that the stamper has not reached), the stamped
--              walk reads idx_event_store_commit_sequence from the grant's commit sequence (the events stamped since the
--              grant), and each entry costs one wh_event_body primary-key probe; both stop at the first match. Rows
--              stored before the grant are never read. That is the set 882 read (the events stored since the grant),
--              found through the store's own order instead of the id; locked by
--              PgNamedLockSqlTests.TheStoredEventProbe_ReadsOnlyTheEventsStoredSinceTheGrantAsync. No index is added.
--
--              Rolling deploys. Nothing outside the database reads or writes the two columns, and no function signature
--              changes, so a release before this one calls the same functions and gets this answer. A holding granted
--              before this migration recorded no position: this migration gives it the commit sequence stamped so far,
--              and leaves its insert order empty as the mark of a holding granted before it. Such a holding is carried
--              by an unstamped event (all of them are walked; the stamper keeps that set short), by an event stamped
--              after this migration, or, as 882 found them, by an event whose id sorts at or after its grant. What is
--              left uncovered is what was uncovered before: an event with a derived id, stored and stamped before this
--              migration, whose outbox row is gone, carrying a holding granted before it.
--
--              Number 1413: 1413 to 1419 reserved for #3151 and #3152.
--
-- Reversal: lossy (the down file restores 882's _wh_lock_hold and _wh_lock_carried and drops the two columns; the
--           positions the holdings recorded go with them)
-- Dependencies: 882 (the named-lock engine; _wh_lock_hold and _wh_lock_carried copied from it), 197
--               (wh_event_insert_order_seq, insert_order, idx_event_store_unstamped_insert_order), 046 (commit_sequence,
--               idx_event_store_commit_sequence), 078 (wh_event_body holds every event's metadata)
-- Objects: events_inserted_through, events_stamped_through, _wh_lock_hold, _wh_lock_carried
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS events_inserted_through BIGINT NULL;
ALTER TABLE __SCHEMA__.wh_lock_holdings ADD COLUMN IF NOT EXISTS events_stamped_through BIGINT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_lock_holdings.events_inserted_through IS
  '1413 (#3151): the last event insert order handed out when the holding was granted; an unstamped event above it was '
  'stored since. Null on a holding granted before 1413.';
COMMENT ON COLUMN __SCHEMA__.wh_lock_holdings.events_stamped_through IS
  '1413 (#3151): the highest commit sequence stamped when the holding was granted (or when 1413 was applied, for a '
  'holding granted before it); an event stamped above it was stamped since.';

-- A holding granted before this migration: the commit sequence stamped so far, its insert order left empty as the mark.
UPDATE __SCHEMA__.wh_lock_holdings h
SET events_stamped_through = (SELECT COALESCE(max(es.commit_sequence), 0) FROM __SCHEMA__.wh_event_store es)
WHERE h.events_inserted_through IS NULL AND h.events_stamped_through IS NULL;

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_hold: 882's, recording where the event store stands at the grant.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedOnlyByAStoredEventWithADerivedId_IsRenewed_NotVacatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:TheStoredEventProbe_ReadsOnlyTheEventsStoredSinceTheGrantAsync</tests>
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
BEGIN
  -- 1413 (#3151): where the event store stands, as positions it hands out, never as a time. A sequence never called
  -- hands out its last_value next, so the position reached is one below it.
  SELECT CASE WHEN s.is_called THEN s.last_value ELSE s.last_value - 1 END
  INTO v_inserted FROM __SCHEMA__.wh_event_insert_order_seq s;
  SELECT COALESCE(max(es.commit_sequence), 0) INTO v_stamped FROM __SCHEMA__.wh_event_store es;

  INSERT INTO __SCHEMA__.wh_lock_holdings
    (token, lock_name, scope_key, lock_key, mode, holder_kind, operation_id, saga_name, saga_id, holder_instance_id, priority,
     acquired_at, lease, lease_expires_at, acquired_by_message_id, permits, lock_order, events_inserted_through,
     events_stamped_through)
  VALUES (v_token, p_name, p_scope, p_key, p_mode, p_holder_kind, p_operation_id, p_saga_name, p_saga_id, p_instance_id,
          p_priority, now(), p_lease, now() + p_lease, p_message_id, p_weight, p_order, v_inserted, v_stamped);
  UPDATE __SCHEMA__.wh_locks l
  SET exclusive_token = CASE WHEN p_mode = 1 AND p_kind <> 2 THEN v_token ELSE l.exclusive_token END,
      write_generation = CASE WHEN p_mode = 1 AND p_kind = 1 THEN v_token ELSE l.write_generation END,
      shared_held = CASE WHEN p_mode = 0 THEN l.shared_held + 1 ELSE l.shared_held END
  WHERE l.lock_name = p_name AND l.scope_key = p_scope AND l.lock_key = p_key;
  RETURN v_token;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_lock_hold(TEXT, TEXT, TEXT, SMALLINT, SMALLINT, INT, INT, SMALLINT, UUID, UUID, SMALLINT, INTERVAL, UUID, TEXT, UUID) IS
  '882 (#1390), 1413 (#3151): one holding with a fresh token from wh_lock_tokens (monotonic per key across holders), '
  'recording the event insert order and commit sequence reached at the grant.';

-- ---------------------------------------------------------------------------------------------
-- _wh_lock_carried: whether live work carries a grant (D3, passive renewal).
-- ---------------------------------------------------------------------------------------------
-- Only asked about a holding whose lease ran out, never on the claim path. Each probe is bounded to the rows that arrived
-- since the holding was granted, through an existing index, and stops at the first match: wh_inbox.received_at,
-- wh_outbox (status, created_at), and for a stored event the order the store hands out (1413, #3151): the insert order
-- of an event not stamped yet, the commit sequence of one stamped, never its id.
-- <docs>fundamentals/locks/named-locks#leases-and-passive-renewal</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedByAPendingInboxRow_IsRenewed_NotExpiredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedByAPendingOutboxRow_OrAStoredEvent_IsRenewedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AnExpiredHolding_CarriedOnlyByAStoredEventWithADerivedId_IsRenewed_NotVacatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Locks/PgNamedLockSqlTests.cs:AHoldingGrantedBeforeTheStoredOrderWasRecorded_IsStillCarriedByWhatCarriesItAsync</tests>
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
BEGIN
  SELECT h.events_inserted_through, h.events_stamped_through INTO v_inserted, v_stamped
  FROM __SCHEMA__.wh_lock_holdings h WHERE h.token = p_token;
  IF NOT FOUND THEN
    RETURN FALSE;
  END IF;

  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_inbox i WHERE i.received_at >= p_since AND i.metadata @> v_probe)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_outbox o WHERE o.created_at >= p_since AND o.metadata @> v_probe) THEN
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
  '882 (#1390, D3), 1413 (#3151): whether a pending inbox or outbox row, or an event stored since the grant (found by the '
  'insert order or commit sequence the store handed out, never by its id), carries the grant p_token.';
