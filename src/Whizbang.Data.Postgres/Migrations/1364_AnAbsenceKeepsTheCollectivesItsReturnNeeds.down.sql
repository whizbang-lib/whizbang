-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1364_AnAbsenceKeepsTheCollectivesItsReturnNeeds.sql (#3028), reversible: both absence extension
-- points go back to 1360's (nothing awaits a return, nothing is pruned) and the three absence indexes go.
-- Objects: wh_collective_absences.returned_at, _wh_collective_apply_awaits_return,
--          _wh_prune_collective_absences_of_stream, ix_collective_absences_open_left,
--          ix_collective_absences_open_unfinished, ix_collective_absences_settled
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

DROP INDEX IF EXISTS __SCHEMA__.ix_collective_absences_open_left;
DROP INDEX IF EXISTS __SCHEMA__.ix_collective_absences_open_unfinished;
DROP INDEX IF EXISTS __SCHEMA__.ix_collective_absences_settled;

-- _wh_collective_apply_awaits_return: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_apply_awaits_return');

-- ── EXTENSION POINT (#3028 phase 4) ──────────────────────────────────────────────────────────────────────────────────
-- Whether an absence of the apply's model may still need the apply: a record that left before the apply passed it
-- catches the apply up at its return, which needs the apply's record and its collective's payload. Phase 5 knows no
-- absences, so nothing awaits a return. Phase 4 (wh_collective_absences, keyed by model name) redefines this function
-- WHOLE, with the same signature, as indexed probes of the model's absences (the name is the model_key's row of
-- wh_collective_models): one still open (returned_mark IS NULL) whose left_mark the collective (p_event_id, placed by its
-- commit sequence) was committed after, or whose unfinished list names it; or one returned and still catching up
-- (caught_up_at IS NULL) whose caught_up_through is below p_apply_id. The apply-record sweep (reap_unbounded_ledgers)
-- and the collective-stream gate (wh_collective_stream_dependents) already ask it, so nothing else changes when it does.
-- <docs>fundamentals/messaging/collective-events#a-collective-stream-keeps-its-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveApplyRecordSweepTests.cs:ARecordWithStampsOrAnOpenAbsence_IsNotSweptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRetentionGateTests.cs:APurge_WithLiveStampsOrOpenAbsences_IsRefusedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_apply_awaits_return(p_apply_id BIGINT, p_model_key INTEGER, p_event_id UUID)
RETURNS BOOLEAN AS $$
  SELECT FALSE;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_apply_awaits_return(BIGINT, INTEGER, UUID) IS
  'Issue #3028 (P5): EXTENSION POINT. Whether an open absence of the model may still need the apply at its record''s '
  'return. False until phase 4 redefines it with the absences.';

-- _wh_prune_collective_absences_of_stream: back to its 1360 definition.
SELECT __SCHEMA__.drop_all_overloads('_wh_prune_collective_absences_of_stream');

-- ── EXTENSION POINT (#3028 phase 4) ──────────────────────────────────────────────────────────────────────────────────
-- Deletes at most p_limit absence records of p_stream_id's records that are closed and caught up (returned_mark and
-- caught_up_at set) and whose return the record's replay floor has passed: no re-decision of coverage can look below the
-- floor, so the episode no longer tells anything (#3028 addendum A.7, D4). Phase 5 knows no absences and deletes
-- nothing. Phase 4 (wh_collective_absences) redefines this function WHOLE, with the same signature; the stamp prune's
-- batch (wh_prune_collective_stamps) already calls it for every stream it examines, with the budget its stamps left, so
-- the absences are pruned in the same bounded step.
-- <docs>fundamentals/messaging/collective-events#stamp-retention</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampPruneTests.cs:ThePrune_AsksTheAbsencesExtensionPoint_WithTheBudgetItsStampsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_prune_collective_absences_of_stream(p_stream_id UUID, p_limit INTEGER)
RETURNS BIGINT AS $$
  SELECT 0::BIGINT;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_prune_collective_absences_of_stream(UUID, INTEGER) IS
  'Issue #3028 (P5): EXTENSION POINT. Prunes a stream''s closed, caught-up absence records below its replay floor; '
  'nothing until phase 4 redefines it with the absences.';

ALTER TABLE __SCHEMA__.wh_collective_absences DROP COLUMN IF EXISTS returned_at;
