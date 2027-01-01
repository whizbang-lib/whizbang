-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 880_AResetThatNamesTheTablesTheEventStoreClearsSucceeds.sql
-- Date: 2026-12-02
-- Description: A TRUNCATE of wh_event_store empties the tables kept beside it with DELETE, so one statement that resets
--              the event store together with those tables succeeds (#2606).
--
--              Two statement triggers on TRUNCATE of wh_event_store empty tables whose rows describe the event store:
--              _wh_clear_unsequenced_digests (452: wh_unsequenced_digest_totals, wh_unsequenced_digest_changes) and
--              _wh_clear_origin_position_unknown (561: wh_origin_position_unknown, wh_origin_position_walk). Both
--              emptied them with TRUNCATE. A statement trigger fires while its statement still holds every table it
--              names open, so a reset that names those tables as well, such as
--              TRUNCATE wh_event_store, ..., wh_origin_position_unknown, ... CASCADE, failed with 55006 ("cannot
--              TRUNCATE ... because it is being used by active queries in this session"). Every new table emptied this
--              way broke such resets again.
--
--              Both functions now empty their tables with DELETE, which a table already open in the statement accepts.
--              The result is the same: the tables are empty when the statement ends, or the whole statement rolls back.
--              DELETE is the better fit besides: it takes ROW EXCLUSIVE rather than ACCESS EXCLUSIVE, so a reader of
--              the held fold is not blocked behind the reset, and it is MVCC-safe. Neither table is partitioned and
--              neither has triggers of its own, so a DELETE does nothing beyond removing the rows. The tables are small
--              whenever the event store is emptied (they describe its rows), so the dead rows cost nothing autovacuum
--              does not already reclaim; wh_unsequenced_digest_changes is vacuumed by a fixed threshold (452).
--
--              The rule is enforced: TruncateTriggerSqlTests fails when any TRUNCATE trigger in the migrated schema runs
--              a function that truncates, so the next table such a trigger empties cannot reintroduce the failure.
--
--              Number 880: after develop's 870.
--
-- Reversal: reversible (both functions go back to their definitions in 452 and 561)
-- Dependencies: 452 (the held fold tables and its truncate trigger), 561 (the unknown and walk tables and its trigger)
-- Objects: _wh_clear_unsequenced_digests, _wh_clear_origin_position_unknown
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Empties the held fold when the event store is truncated: an emptied store holds nothing without a sequence. DELETE,
-- never TRUNCATE: the outer statement may name these tables too, and still holds them open (#2606).
-- <docs>resilience/stream-integrity#the-held-fold-is-maintained-as-rows-change</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedHeldFoldCostSqlTests.cs:ATruncatedEventStore_HoldsNothingWithoutASequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TruncateTriggerSqlTests.cs:OneTruncate_NamingTheEventStoreAndTheTablesItsTriggersClear_SucceedsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TruncateTriggerSqlTests.cs:ATruncateOfTheEventStoreAlone_StillEmptiesTheTablesItsTriggersClearAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_clear_unsequenced_digests() RETURNS TRIGGER AS $$
BEGIN
  DELETE FROM __SCHEMA__.wh_unsequenced_digest_totals;
  DELETE FROM __SCHEMA__.wh_unsequenced_digest_changes;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_clear_unsequenced_digests() IS
'Statement trigger on TRUNCATE of wh_event_store (#2351): an emptied store holds nothing without a sequence. Empties with DELETE, so a reset that names these tables as well succeeds (#2606).';

-- Forgets the unknown answers and the walk cursors when the event store is truncated. DELETE, never TRUNCATE (#2606).
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Unknown_IsForgotten_WhenTheEventStoreIsTruncatedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TruncateTriggerSqlTests.cs:OneTruncate_OfEveryTableInTheSchema_SucceedsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TruncateTriggerSqlTests.cs:NoTruncateTrigger_RunsAFunctionThatTruncatesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_clear_origin_position_unknown() RETURNS TRIGGER AS $$
BEGIN
  DELETE FROM __SCHEMA__.wh_origin_position_unknown;
  DELETE FROM __SCHEMA__.wh_origin_position_walk;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_clear_origin_position_unknown() IS
'Statement trigger on TRUNCATE of wh_event_store (#2544): forgets the unknown answers and the walk cursors. Empties with DELETE, so a reset that names these tables as well succeeds (#2606).';
