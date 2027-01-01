-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 799_AnUnownedTypeIsSilentByItsOwnReports.sql (#2703): wh_integrity_ledger_origin_types as 372 defined it,
-- the pair's clock again the later of its origin's last checkpoint and its own last report. It stored nothing.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_ledger_origin_types');

-- The distinct (origin, type) pairs the ledger holds, each with its origin's last report, for the audit to judge once.
-- <docs>resilience/stream-integrity#a-type-no-service-owns</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnownedAgeOutSqlTests.cs:Read_ReportsEachPairsOriginLastReport_TheLaterOfItsCheckpointAndItsRowsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_ledger_origin_types()
RETURNS TABLE (origin_service_id UUID, event_type TEXT, origin_last_reported_at TIMESTAMPTZ)
LANGUAGE sql
STABLE
AS $$
  SELECT l.origin_service_id, l.event_type,
         GREATEST(MAX(k.last_checkpoint_at), MAX(COALESCE(l.last_reported_at, l.first_seen_at)))
  FROM __SCHEMA__.wh_integrity_ledger l
  LEFT JOIN __SCHEMA__.wh_integrity_known_origins k ON k.origin_service_id = l.origin_service_id
  GROUP BY l.origin_service_id, l.event_type
  ORDER BY 1, 2;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_ledger_origin_types() IS
'372: the distinct (origin, event type) pairs the integrity ledger holds, each with its origin''s last report (the later of its last checkpoint and the pair''s last report on the ledger). The integrity audit forgets the pairs whose origin does not own the type, and the pairs of a type no service owns whose origin has been silent past UnownedTypeOriginSilenceDays (wh_integrity_forget_origin_types).';
