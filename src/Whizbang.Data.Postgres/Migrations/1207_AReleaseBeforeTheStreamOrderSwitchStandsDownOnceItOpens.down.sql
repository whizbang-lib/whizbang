-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.sql (#2994): restores 1200's wh_open_stream_order_gate and drops the helper that records
-- the switch in the ledger. A switch already recorded stays in the ledger as its own change, reversed by its own row.
-- Objects: _wh_record_stream_order_switch, wh_open_stream_order_gate
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- Opens the gate once every live instance orders streams by rule 2: at least one instance is live (the one liveness
-- rule), and each live instance's registry row says stream_order_level 1 or higher in its metadata (an earlier release
-- writes none). The latch is one-way.
-- Returns 'opened' (this call), 'open' (already), 'open (n live instance(s) of an earlier release ...)' when an earlier
-- release started after the switch, or 'closed (n of m live instances order streams by origin stream version)'.
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_AFreshService_OpensOnlyOnceThisInstanceHasRegisteredWithItsMarkerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_StaysClosedWhileALiveInstanceLacksTheMarker_AndOpensOnceItIsGoneOrStaleAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_OnceOpen_StaysOpen_AndNamesHowManyLiveInstancesOfAnEarlierReleaseRemainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_open_stream_order_gate()
RETURNS TEXT AS $$
DECLARE
  v_live BIGINT;
  v_ready BIGINT;
  v_opened BOOLEAN;
BEGIN
  SELECT count(*),
         count(*) FILTER (WHERE jsonb_typeof(si.metadata -> 'stream_order_level') = 'number'
                            AND (si.metadata ->> 'stream_order_level')::NUMERIC >= 1)
    INTO v_live, v_ready
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  IF __SCHEMA__._wh_stream_order_version_first() THEN
    RETURN CASE WHEN v_ready < v_live
                THEN 'open (' || (v_live - v_ready) || ' live instance(s) of an earlier release still order by commit sequence)'
                ELSE 'open' END;
  END IF;

  IF v_live = 0 OR v_ready < v_live THEN
    RETURN 'closed (' || v_ready || ' of ' || v_live || ' live instances order streams by origin stream version)';
  END IF;

  WITH latched AS (
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('stream_order_rule', '2', 'integer',
            'Migration 1200 (#2994): every live instance ordered an origin''s events by origin stream version when this '
            'was written, so every stream position is decided by rule 2. One-way: never cleared.',
            NOW(), 'wh_open_stream_order_gate')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '2', updated_at = NOW(), updated_by = EXCLUDED.updated_by
    WHERE __SCHEMA__.wh_settings.setting_value IS DISTINCT FROM '2'
    RETURNING 1
  )
  SELECT EXISTS (SELECT 1 FROM latched) INTO v_opened;

  RETURN CASE WHEN v_opened THEN 'opened' ELSE 'open' END;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_open_stream_order_gate() IS
  'Issue #2994: latches wh_settings stream_order_rule = 2 (one-way) once at least one instance is live and every live '
  'instance''s registry metadata says stream_order_level >= 1. Returns opened, open, open (n live instance(s) of an '
  'earlier release still order by commit sequence) or closed (n of m live instances order streams by origin stream '
  'version). Called by the stream-order-gate maintenance step.';

SELECT __SCHEMA__.drop_all_overloads('_wh_record_stream_order_switch');
