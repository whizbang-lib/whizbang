-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1122_AnUnownedOutboxRowIsFoundByWhenItIsDue.sql
-- Date: 2026-12-08
-- Description: Whether an unowned outbox row is due is answered from the first entry of an index (#2958).
--
--              The claim's outbox guard asks _wh_claimable_candidates (1120) for an unowned pending row that is due. No
--              index orders the unowned rows by when they are due, so the read walked them by arrival and filtered on
--              scheduled_for: on a service whose batch strategy writes saga timers unowned, scheduled up to a week ahead,
--              every claim walked about 1,240 of them (1,313 index entries and 247 buffers an execution, measured on a
--              development fleet) to learn that none was due.
--
--                idx_outbox_unowned_due  the unowned pending outbox singles by when they are due, scheduled_for with an
--                                       unscheduled row first (COALESCE to -infinity, the expression the read compares).
--                                       Partial on processed_at IS NULL AND coalesce_group IS NULL AND instance_id IS NULL,
--                                       so an entry is written only for a row inserted or released unowned; a claim that
--                                       leases a row writes a version outside the predicate and adds no entry.
--
--              Adopted by the owner (2026-12-08). It replaces no index: nothing else orders unowned rows by due time, and
--              the one candidate considered, idx_outbox_scheduled_for, belongs to the base schema and is read by other
--              statements. Cost: one index entry per outbox row written unowned (the batch strategy, saga timers, a
--              release), none for a row written with its writer's lease. Built in the migration's transaction, as the
--              outbox's other indexes are (158, 166): the outbox holds pending rows only, which their completion deletes.
--
-- Reversal: reversible (the down file drops the index)
-- Dependencies: 1120 (_wh_claimable_candidates, the read it serves), 115 (coalesce_group)
-- Objects: idx_outbox_unowned_due

CREATE INDEX IF NOT EXISTS idx_outbox_unowned_due
  ON __SCHEMA__.wh_outbox ((COALESCE(scheduled_for, '-infinity'::TIMESTAMPTZ)))
  WHERE processed_at IS NULL AND coalesce_group IS NULL AND instance_id IS NULL;

COMMENT ON INDEX __SCHEMA__.idx_outbox_unowned_due IS
  '1122 (#2958): unowned pending outbox singles by when they are due (unscheduled first). _wh_claimable_candidates reads '
  'its head to learn whether one is due, instead of walking every timer scheduled ahead. Written only for a row stored or '
  'released unowned.';
