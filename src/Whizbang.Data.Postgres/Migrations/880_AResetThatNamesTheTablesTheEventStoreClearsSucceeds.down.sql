-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 880_AResetThatNamesTheTablesTheEventStoreClearsSucceeds.sql (#2606): both truncate trigger functions go
-- back to their definitions in 452 and 561, which empty their tables with TRUNCATE. A reset that names those tables
-- together with wh_event_store fails again (55006).

-- ── _wh_clear_unsequenced_digests: back to its definition in 452 ──
-- <docs>resilience/stream-integrity#the-held-fold-is-maintained-as-rows-change</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedHeldFoldCostSqlTests.cs:ATruncatedEventStore_HoldsNothingWithoutASequenceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_clear_unsequenced_digests() RETURNS TRIGGER AS $$
BEGIN
  TRUNCATE __SCHEMA__.wh_unsequenced_digest_totals, __SCHEMA__.wh_unsequenced_digest_changes;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_clear_unsequenced_digests() IS
'Statement trigger on TRUNCATE of wh_event_store (#2351): an emptied store holds nothing without a sequence.';

-- ── _wh_clear_origin_position_unknown: back to its definition in 561 ──
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Unknown_IsForgotten_WhenTheEventStoreIsTruncatedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_clear_origin_position_unknown() RETURNS TRIGGER AS $$
BEGIN
  TRUNCATE __SCHEMA__.wh_origin_position_unknown;
  DELETE FROM __SCHEMA__.wh_origin_position_walk;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_clear_origin_position_unknown() IS NULL;
