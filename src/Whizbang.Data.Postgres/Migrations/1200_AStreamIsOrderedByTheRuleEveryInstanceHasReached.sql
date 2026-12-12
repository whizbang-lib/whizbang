-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1200_AStreamIsOrderedByTheRuleEveryInstanceHasReached.sql
-- Date: 2026-12-09
-- Description: The rule that orders one origin's events within a stream has a version, and the version in force is the
--              highest one every live instance of the service has reached (#2994).
--
--              Rule 1 (#2257, #2379, #2800) orders an origin's events by its commit sequence, then its stream version,
--              then the id. Rule 2 (#2994) orders two events that both carry an origin stream version by that version,
--              and lets the commit sequence decide only when either lacks one: commit sequences stamped before migration
--              197 can be inverted within a stream, so rule 1 replayed an update before the event that created its row.
--
--              A service's instances share one store. An instance of an earlier release folds and re-sequences by rule
--              1, and it cannot be told otherwise, so while one is live every instance and every SQL path keeps rule 1;
--              once none is, they all take rule 2. Otherwise two instances would store one stream in two orders, each
--              rewinding the other's.
--
--                the marker     each heartbeat of this release writes stream_order_level 1 in the instance's registry
--                               metadata (HeartbeatRequest.STREAM_ORDER_LEVEL); a release before it writes none
--                the gate       wh_open_stream_order_gate, called by the stream-order-gate maintenance step each cycle,
--                               latches wh_settings stream_order_rule = 2 once at least one instance is live
--                               (wh_live_instance_ids) and every live instance records level 1 or higher. One-way: never
--                               cleared. After the latch it reports the live instances that still record no marker (an
--                               earlier release started after the switch), which fold by rule 1 until they are replaced
--                the switch     _wh_stream_order_version_first: one primary-key probe of wh_settings, read once per
--                               call by the SQL that decides a stream position (the receive chain, the straggler check,
--                               the re-sequence window, the fan-out refile) and once per replay by an instance
--                the answer     wh_stream_order_rule: the rule in force, 1 or 2, for an operator
--
--              Cost: nothing on a write path but the one probe named above, beside the probes the trim and packing gates
--              already make. The fleet is read once a maintenance cycle, by the gate.
--
--              Number 1200: the first of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: reversible (the down file drops the three functions and the latch, so every path reads rule 1 again)
-- Dependencies: 316 (wh_live_instance_ids), 105 (wh_settings)
-- Objects: _wh_stream_order_version_first, wh_stream_order_rule, wh_open_stream_order_gate
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_stream_order_version_first');
SELECT __SCHEMA__.drop_all_overloads('wh_stream_order_rule');
SELECT __SCHEMA__.drop_all_overloads('wh_open_stream_order_gate');

-- Whether rule 2 is in force: the latch wh_open_stream_order_gate writes. One primary-key probe of wh_settings.
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_AFreshService_OpensOnlyOnceThisInstanceHasRegisteredWithItsMarkerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_OnceOpen_StaysOpen_AndNamesHowManyLiveInstancesOfAnEarlierReleaseRemainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_stream_order_version_first()
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_settings s
    WHERE s.setting_key = 'stream_order_rule' AND s.setting_value = '2');
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_stream_order_version_first() IS
  'Issue #2994: whether stream order rule 2 is in force (wh_settings stream_order_rule = 2): two events of one origin '
  'that both carry an origin stream version are ordered by it. Read once per call by the SQL that decides a stream '
  'position.';

-- The rule in force, for an operator and for an instance that asks before a replay.
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Rule_IsOneUntilTheGateOpens_AndTwoAfterAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_stream_order_rule()
RETURNS INTEGER AS $$
  SELECT CASE WHEN __SCHEMA__._wh_stream_order_version_first() THEN 2 ELSE 1 END;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_order_rule() IS
  'Issue #2994: the stream order rule in force: 1 (the origin''s commit sequence first) until every live instance '
  'orders by origin stream version, 2 (the origin stream version first) from then on.';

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
