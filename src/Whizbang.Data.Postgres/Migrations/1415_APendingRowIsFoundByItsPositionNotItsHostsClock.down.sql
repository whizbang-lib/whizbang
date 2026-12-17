-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1415_APendingRowIsFoundByItsPositionNotItsHostsClock.sql (#3185), lossy: _wh_lock_hold and
-- _wh_lock_carried go back to their 1413 definitions, which find a pending inbox or outbox row by the time it records,
-- the two columns go with the positions the holdings recorded, and the two indexes the maintenance step built for the
-- probe go too, so a version before 1415 does not keep paying for them on every write.
-- Objects: inbox_arrived_through, outbox_emitted_through, _wh_lock_hold, _wh_lock_carried, idx_inbox_lock_carriers,
--          idx_outbox_lock_carriers
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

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


DROP INDEX IF EXISTS __SCHEMA__.idx_inbox_lock_carriers;
DROP INDEX IF EXISTS __SCHEMA__.idx_outbox_lock_carriers;

-- RECLAIM: not required: two nullable BIGINT columns on wh_lock_holdings, one row per lock held (a short table that
--          vacated holdings leave).
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS outbox_emitted_through;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS inbox_arrived_through;
