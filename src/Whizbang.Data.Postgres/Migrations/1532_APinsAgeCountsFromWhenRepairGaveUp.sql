-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1532_APinsAgeCountsFromWhenRepairGaveUp.sql
-- Date: 2026-12-19
-- Description: 1481 recorded a pin's pinned_since as the moment wh_integrity_sync_seal_pins first saw it. On a database
--              upgraded to 1481 that is the upgrade, so every long-standing pin read as age 0 for the whole
--              DegradedAfter threshold (#3220).
--
--              wh_integrity_sync_seal_pins (redefined): pinned_since is when repair gave up on the earliest of the
--              origin's pinning discrepancies (the ledger's unhealable_at or exhausted_at), or p_now when no pinning row
--              records either (one at the attempt bound, or re-armed), and a recorded pinned_since only ever moves
--              earlier. So the first sync after this migration takes every pin recorded at the upgrade back to when
--              repair gave up (the backfill, with no marker: it is the rule), and a re-arm, which clears unhealable_at,
--              never restarts a pin's age. An unchanged row is no longer written on every tick.
--
-- Reversal: reversible (the down file restores 1481's definition verbatim; pinned_since values stay as recorded).
-- Dependencies: 1481 (wh_integrity_seal_stops.pinned_since, wh_integrity_sync_seal_pins), 090 (wh_integrity_ledger),
--               460 (wh_integrity_seals), 560 (wh_integrity_known_origins)
-- Objects: wh_integrity_sync_seal_pins

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_sync_seal_pins');

-- 1481's wh_integrity_sync_seal_pins; 1532 (#3220): a pin's pinned_since is when repair gave up on the earliest of the
-- origin's pinning discrepancies (its unhealable_at or exhausted_at), or p_now when none records it, and a recorded
-- pinned_since only ever moves earlier: a pin recorded at the upgrade is taken back to when repair gave up, and a
-- re-arm (which clears unhealable_at) never restarts it.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:PinAge_IsRecordedWhenFirstSeen_KeptAcrossTicks_AndClearedWhenPinClearsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:SealStops_PrunesStopOnly_KeepingPinnedSince_WhilePinStandsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:PinAge_RecordedAtTheUpgrade_IsTakenBackToWhenRepairGaveUpAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/PlacedChildChunkAndPinStabilityTests.cs:PinnedSince_IsWhenRepairGaveUp_NotTheFirstReading_AndSurvivesARearmAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_sync_seal_pins(
  p_max_attempts INTEGER,
  p_now          TIMESTAMPTZ
) RETURNS VOID
LANGUAGE plpgsql
VOLATILE
AS $$
DECLARE
  v_pinned UUID[];
  v_since  TIMESTAMPTZ[];
BEGIN
  WITH audited AS (
    SELECT s.origin_service_id AS origin, s.sealed_through
    FROM __SCHEMA__.wh_integrity_seals s
    JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = s.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  ),
  pins AS (
    SELECT l.origin_service_id AS origin,
           -- 1532 (#3220): when repair gave up on the earliest of them; LEAST ignores the NULL of either column.
           LEAST(COALESCE(min(LEAST(l.unhealable_at, l.exhausted_at)), p_now), p_now) AS since
    FROM __SCHEMA__.wh_integrity_ledger l
    JOIN audited a ON a.origin = l.origin_service_id
    WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts
           OR l.given_up_rearms > 0)
      AND (l.window_until IS NULL OR l.window_until >= a.sealed_through)
    GROUP BY l.origin_service_id
  )
  SELECT COALESCE(array_agg(p.origin ORDER BY p.origin), ARRAY[]::UUID[]),
         COALESCE(array_agg(p.since ORDER BY p.origin), ARRAY[]::TIMESTAMPTZ[])
  INTO v_pinned, v_since
  FROM pins p;

  -- A recorded pinned_since only moves earlier (LEAST ignores a NULL one); unchanged rows are not written.
  INSERT INTO __SCHEMA__.wh_integrity_seal_stops AS st (origin_service_id, pinned_since)
  SELECT t.origin, t.since
  FROM unnest(v_pinned, v_since) AS t(origin, since)
  ON CONFLICT (origin_service_id) DO UPDATE SET
    pinned_since = LEAST(st.pinned_since, EXCLUDED.pinned_since)
  WHERE st.pinned_since IS DISTINCT FROM LEAST(st.pinned_since, EXCLUDED.pinned_since);

  UPDATE __SCHEMA__.wh_integrity_seal_stops st
  SET pinned_since = NULL
  WHERE st.pinned_since IS NOT NULL
    AND NOT (st.origin_service_id = ANY(v_pinned));

  UPDATE __SCHEMA__.wh_integrity_seal_stops st
  SET reason = NULL, stop_from = NULL, stop_until = NULL, recorded_at = NULL
  FROM __SCHEMA__.wh_integrity_seals s
  WHERE st.origin_service_id = s.origin_service_id
    AND st.stop_from IS NOT NULL
    AND st.stop_from < s.sealed_through
    AND st.pinned_since IS NOT NULL;

  DELETE FROM __SCHEMA__.wh_integrity_seal_stops st
  WHERE st.pinned_since IS NULL
    AND (st.stop_from IS NULL
         OR EXISTS (
           SELECT 1 FROM __SCHEMA__.wh_integrity_seals s
           WHERE s.origin_service_id = st.origin_service_id
             AND st.stop_from < s.sealed_through));
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_sync_seal_pins(INTEGER, TIMESTAMPTZ) IS
  '1481 (#3190, #3209), 1532 (#3220): records pinned_since as when repair gave up on the origin''s earliest pinning discrepancy (p_now when none records it), only ever moving it earlier, clears it when the pin clears, and prunes resolved wh_integrity_seal_stops rows.';
