-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1413_AHoldingIsCarriedByWhatWasStoredSinceItsGrant.sql (#3151), lossy: _wh_lock_hold and
-- _wh_lock_carried go back to their 882 definitions, which find a stored event by its id, and the two columns go with
-- the positions the holdings recorded. A version before 1413 never reads them.
-- Objects: events_inserted_through, events_stamped_through, _wh_lock_hold, _wh_lock_carried
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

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

-- RECLAIM: not required: two nullable BIGINT columns on wh_lock_holdings, one row per lock held (a short table that
--          vacated holdings leave).
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS events_stamped_through;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_lock_holdings DROP COLUMN IF EXISTS events_inserted_through;
