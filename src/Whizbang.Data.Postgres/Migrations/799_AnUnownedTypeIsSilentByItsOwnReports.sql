-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 799_AnUnownedTypeIsSilentByItsOwnReports.sql
-- Date: 2026-11-30
-- Description: The integrity audit judges an unowned type's silence by the (origin, type) pair's own reports (#2703).
--
--              372 handed the audit each (origin, type) pair with its origin's last report: the later of the origin's
--              last checkpoint and the pair's last report on the ledger. An origin that checkpoints the types it owns
--              every cycle therefore never read as silent, however long ago it last said anything about a type no service
--              owns, and that type's rows (asked for until their repair budget ran out, never answered) pinned the
--              origin's seal for good. The checkpoint is evidence the origin is alive, not that it still answers for the
--              type.
--
--              wh_integrity_ledger_origin_types: re-created from 372; the third column is the pair's own last report,
--              the latest COALESCE(last_reported_at, first_seen_at) across its rows (a row never reported since its first
--              sighting counts from that sighting). The column keeps its name, so an application that predates this reads
--              the same shape during a rolling deploy. The audit reads the column only to judge a type no service owns
--              (UnownedTypeOriginSilenceDays); a comparison that still sights the pair's bucket refreshes its
--              last_reported_at, so a pair the origin still reports is never silent.
--
--              No index: the read drops 372's join and is the bounded GROUP BY over the ledger (090 caps it) 370 began
--              with, once per audit cycle.
--
--              Number 799: 798, 800 and 801 are taken by changes in flight.
--
-- Reversal: reversible (the function is restored from 372; it stores nothing)
-- Dependencies: 090 (wh_integrity_ledger), 348 (last_reported_at), 372 (wh_integrity_ledger_origin_types, copied with the
--               delta above)
-- Objects: wh_integrity_ledger_origin_types

-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_ledger_origin_types');

-- The distinct (origin, type) pairs the ledger holds, each with its own last report, for the audit to judge once.
-- <docs>resilience/stream-integrity#a-type-no-service-owns</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerForgetNonOwnerSqlTests.cs:Forget_RemovesEveryRowOfAJudgedPair_AndKeepsTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnownedAgeOutSqlTests.cs:Read_ReportsEachPairsOwnLastReport_NeverTheOriginsCheckpointAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnownedAgeOutSqlTests.cs:Forget_ARowOfAnUnownedTypeReportedTenDaysAgo_GoesThoughItsOriginCheckpointsOtherTypesTodayAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_ledger_origin_types()
RETURNS TABLE (origin_service_id UUID, event_type TEXT, origin_last_reported_at TIMESTAMPTZ)
LANGUAGE sql
STABLE
AS $$
  SELECT l.origin_service_id, l.event_type, MAX(COALESCE(l.last_reported_at, l.first_seen_at))
  FROM __SCHEMA__.wh_integrity_ledger l
  GROUP BY l.origin_service_id, l.event_type
  ORDER BY 1, 2;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_ledger_origin_types() IS
'799: the distinct (origin, event type) pairs the integrity ledger holds, each with the pair''s own last report (the latest last_reported_at, or first_seen_at, across its rows; never the origin''s checkpoint, #2703). The integrity audit forgets the pairs whose origin does not own the type, and the pairs of a type no service owns that have been silent past UnownedTypeOriginSilenceDays (wh_integrity_forget_origin_types).';
