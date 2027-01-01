-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.sql
-- Date: 2026-12-10
-- Description: Once the stream order switch opens, an instance of a release before it stands down at startup, and the
--              message says what to do (#2994, question 2c, owner decision).
--
--              A release before #2994 orders an origin's events by commit sequence and cannot be told otherwise. Started
--              after the switch (an image rolled back, or a late replica), it would fold and store streams by rule 1
--              beside instances on rule 2. The startup gate every release already has refuses a schema to which a
--              newer version applied a change that this version cannot make, so the switch is recorded as such a
--              change, and that release stands down like any other schema-ahead case.
--
--                the record     _wh_record_stream_order_switch: one row of wh_schema_migrations, applied by the
--                               release that applied 1200, lossy, named '0000_stream order switched to rule 2 at
--                               <UTC time>: deploy the release that switched it or newer, or start this image once
--                               with Whizbang:Startup:Platform:AllowLossyRollback=true'. The earlier release's
--                               message names it with the release that applied it, after its own versions.
--                               Its reverse script clears the switch.
--                the gate       wh_open_stream_order_gate: 1200's definition copied whole; the call that latches the
--                               switch records it in the same transaction.
--
--              Before the switch opens nothing is recorded, so a rolling deploy is as it was. Started once with
--              Whizbang:Startup:Platform:AllowLossyRollback=true, the earlier release reverses 1207 to 1200 and the
--              switch with the reverse scripts this release stored, newest first, and serves on rule 1; its own
--              re-sequence then stores each stream this release reordered back in commit sequence order.
--
--              Cost: one ledger insert, once, when the switch opens. Nothing on any other path.
--
--              Number 1207: the eighth of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: reversible (1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.down.sql restores 1200's gate and drops the helper; a switch already recorded is
--           reversed by its own row)
-- Dependencies: 1200 (wh_open_stream_order_gate, _wh_stream_order_version_first), 359 (applied_version_id), 386
--               (reversal, down_sql), 000 (wh_schema_migrations)
-- Objects: _wh_record_stream_order_switch, wh_open_stream_order_gate
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_record_stream_order_switch');

-- ── _wh_record_stream_order_switch: the switch as a change in the migration ledger ──
-- One row of wh_schema_migrations, recorded as applied by the release that applied 1200 (the release an operator
-- deploys to serve this schema), marked lossy, with a reverse script that clears the switch. An instance of a release
-- before it sees a change a newer version applied that it cannot make, so its startup gate stands it down, naming the
-- row; the row's name is what the operator reads. With the platform's lossy rollback allowed, that release reverses it
-- with 1200 to 1207, newest first, and serves on rule 1. Nothing is written when the ledger is missing (a pass run
-- without tracking) or records no 1200.
-- <docs>fundamentals/event-store/origin-version-order#rolling-the-image-back-after-the-switch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:Gate_ClosedWhileAReleaseBeforeItIsLive_RecordsNothing_SoARollingDeployIsAsItWasAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:Gate_Opening_RecordsTheSwitchAsAChangeOfTheReleaseThatApplied1200_Lossy_WhoseReverseScriptClearsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:AfterTheSwitch_TheReleaseBeforeIt_StandsDown_NamingItself_TheReleaseThatSwitched_When_AndTheWaysOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:AfterTheSwitch_WithItsLossyRollbackAllowed_TheReleaseBeforeIt_Rolls1207To1200Back_ClearsTheSwitch_AndServesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.AfterTheSwitchIsRolledBack.cs:AfterTheSwitchIsRolledBack_TheReleaseBeforeIt_StoresAStreamOrderedByRuleTwo_BackInItsOwnOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:Record_WithNoLedger_OrNo1200InIt_RecordsNothing_AndTheSwitchStillOpensAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_stream_order_switch()
RETURNS BOOLEAN AS $$
DECLARE
  v_version INTEGER;
  v_name TEXT;
BEGIN
  IF to_regclass('__SCHEMA__.wh_schema_migrations') IS NULL THEN
    RETURN FALSE;
  END IF;
  SELECT COALESCE(m.applied_version_id, m.version_id) INTO v_version
  FROM __SCHEMA__.wh_schema_migrations m
  WHERE m.file_name LIKE '1200\_%'
  ORDER BY m.file_name
  LIMIT 1;
  IF v_version IS NULL THEN
    RETURN FALSE;
  END IF;

  -- At most 200 characters (the ledger's name column). The '0000_' prefix sorts it first among the changes a release
  -- before it names, so its message always shows it; the gate appends who applied it.
  v_name := '0000_stream order switched to rule 2 at ' || to_char(NOW() AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI"Z"')
    || ': deploy the release that switched it or newer, or start this image once with '
    || 'Whizbang:Startup:Platform:AllowLossyRollback=true';
  INSERT INTO __SCHEMA__.wh_schema_migrations
    (file_name, content_hash, version_id, applied_version_id, status, status_description, reversal, down_sql)
  VALUES (v_name, md5(v_name), v_version, v_version, 1,
          'Migration 1207 (#2994): stream order rule 2 is in force; a release before it stands down at startup',
          'lossy',
          'DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = ''stream_order_rule'';')
  ON CONFLICT (file_name) DO NOTHING;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_record_stream_order_switch() IS
  'Issue #2994 (1207): records stream order rule 2 in wh_schema_migrations as a lossy change applied by the release that '
  'applied 1200, whose name tells an operator what to do and whose reverse script clears the switch, so an instance of '
  'a release before it stands down at startup. Called by wh_open_stream_order_gate when it latches the switch.';

-- ── wh_open_stream_order_gate: last word 1200, copied whole; 1207 records the switch when it latches it ──
-- Opens the gate once every live instance orders streams by rule 2: at least one instance is live (the one liveness
-- rule), and each live instance's registry row says stream_order_level 1 or higher in its metadata (an earlier release
-- writes none). The latch is one-way: only rolling the schema back clears it.
-- 1207 (#2994, question 2c): the call that latches it also records the switch in the migration ledger
-- (_wh_record_stream_order_switch), so an instance of a release before it stands down at startup.
-- Returns 'opened' (this call), 'open' (already), 'open (n live instance(s) of an earlier release ...)' when an earlier
-- release started after the switch, or 'closed (n of m live instances order streams by origin stream version)'.
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_AFreshService_OpensOnlyOnceThisInstanceHasRegisteredWithItsMarkerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:Gate_ClosedWhileAReleaseBeforeItIsLive_RecordsNothing_SoARollingDeployIsAsItWasAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.Switch.cs:Gate_Opening_RecordsTheSwitchAsAChangeOfTheReleaseThatApplied1200_Lossy_WhoseReverseScriptClearsItAsync</tests>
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
            'was written, so every stream position is decided by rule 2. Cleared only by rolling the schema back (1207).',
            NOW(), 'wh_open_stream_order_gate')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '2', updated_at = NOW(), updated_by = EXCLUDED.updated_by
    WHERE __SCHEMA__.wh_settings.setting_value IS DISTINCT FROM '2'
    RETURNING 1
  )
  SELECT EXISTS (SELECT 1 FROM latched) INTO v_opened;

  -- 1207: the switch is recorded in the ledger in the same transaction as the latch, so neither is ever seen alone.
  IF v_opened THEN
    PERFORM __SCHEMA__._wh_record_stream_order_switch();
  END IF;

  RETURN CASE WHEN v_opened THEN 'opened' ELSE 'open' END;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_open_stream_order_gate() IS
  'Issue #2994: latches wh_settings stream_order_rule = 2 (one-way) once at least one instance is live and every live '
  'instance''s registry metadata says stream_order_level >= 1. Returns opened, open, open (n live instance(s) of an '
  'earlier release still order by commit sequence) or closed (n of m live instances order streams by origin stream '
  'version). 1207: the call that latches it records the switch in the migration ledger (_wh_record_stream_order_switch). '
  'Called by the stream-order-gate maintenance step.';
