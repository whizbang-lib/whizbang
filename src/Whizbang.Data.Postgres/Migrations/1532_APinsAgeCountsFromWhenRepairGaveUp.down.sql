-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1532_APinsAgeCountsFromWhenRepairGaveUp.sql (#3220): restores 1481's wh_integrity_sync_seal_pins
-- verbatim. pinned_since values recorded meanwhile stay.
-- Objects: wh_integrity_sync_seal_pins

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_sync_seal_pins');

-- Records pinned_since = p_now for every audited origin newly pinned (unhealable or exhausted at or above the seal),
-- preserves existing pinned_since timestamps, clears pinned_since when a pin clears, and prunes empty or resolved rows.
-- <docs>resilience/stream-integrity#integrity-health-report</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:PinAge_IsRecordedWhenFirstSeen_KeptAcrossTicks_AndClearedWhenPinClearsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealthReportSqlTests.cs:SealStops_PrunesStopOnly_KeepingPinnedSince_WhilePinStandsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_sync_seal_pins(
  p_max_attempts INTEGER,
  p_now          TIMESTAMPTZ
) RETURNS VOID
LANGUAGE plpgsql
VOLATILE
AS $$
DECLARE
  v_pinned UUID[];
BEGIN
  WITH audited AS (
    SELECT s.origin_service_id AS origin, s.sealed_through
    FROM __SCHEMA__.wh_integrity_seals s
    JOIN __SCHEMA__.wh_integrity_known_origins k
      ON k.origin_service_id = s.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  )
  SELECT COALESCE(array_agg(DISTINCT l.origin_service_id), ARRAY[]::UUID[])
  INTO v_pinned
  FROM __SCHEMA__.wh_integrity_ledger l
  JOIN audited a ON a.origin = l.origin_service_id
  WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL OR l.repair_attempts >= p_max_attempts
         OR l.given_up_rearms > 0)
    AND (l.window_until IS NULL OR l.window_until >= a.sealed_through);

  INSERT INTO __SCHEMA__.wh_integrity_seal_stops AS st (origin_service_id, pinned_since)
  SELECT p_origin, p_now
  FROM unnest(v_pinned) AS p_origin
  ON CONFLICT (origin_service_id) DO UPDATE SET
    pinned_since = COALESCE(st.pinned_since, EXCLUDED.pinned_since);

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
  '1481 (#3190, #3209): records pinned_since when each origin''s pin is first seen, clears it when the pin clears, and prunes resolved wh_integrity_seal_stops rows.';
