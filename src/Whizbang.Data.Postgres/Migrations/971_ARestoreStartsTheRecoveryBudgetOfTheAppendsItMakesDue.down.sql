-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 971_ARestoreStartsTheRecoveryBudgetOfTheAppendsItMakesDue.sql (#2860): _wh_complete_archive_restore goes
-- back to its 900 definition, which leaves a dead letter's recovery attempts as they are, and the revival of waiting
-- appends held by a budget spent before their restore is dropped, with the operator's hold and the two columns that say
-- who held a dead letter and when a stream was restored. A dead letter already given a fresh budget keeps it. The hold
-- endpoint of a version before 971 holds through mark_dead_letter_holding and never calls the operator's hold.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_revive_restored_awaiting_dead_letters(INTEGER, INTEGER, INTEGER, TIMESTAMPTZ);
DROP FUNCTION IF EXISTS __SCHEMA__.mark_dead_letter_held_by_operator(UUID);

-- ── _wh_complete_archive_restore: its last word before 971 (900), whole ──
SELECT __SCHEMA__.drop_all_overloads('_wh_complete_archive_restore');

-- Called by every restore of a stream (wh_restore_archived_stream), whoever asked for it: the stream's request is
-- Restored, its AwaitingRestore dead letters are made due for the dead-letter recovery worker (recovery_status Pending,
-- operator_disposition None, next_recovery_at now), and its snapshots' archive marks are cleared. 900 (#2802): only the
-- newest dead letter of each waiting append is made due; an older copy of the same append, which an earlier version
-- added each time the append was refused again, stays held, so one restore never replays an append twice.
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:Restore_MarksTheRequestRestored_AndMakesItsDeadLettersDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:Restore_ClearsEverySnapshotsArchiveMarkAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestore_MakesDueOnlyTheNewestDeadLetterOfEachWaitingAppendAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_complete_archive_restore(p_stream_id UUID)
RETURNS VOID AS $$
DECLARE
  c_reason_awaiting CONSTANT INTEGER := 27;   -- MessageFailureReason.AwaitingRestore
BEGIN
  UPDATE __SCHEMA__.wh_archive_restore_requests r
  SET state = 'Restored', updated_at = NOW(), error = NULL
  WHERE r.stream_id = p_stream_id
    AND r.state <> 'Restored';

  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 0,          -- Pending
      operator_disposition = 0,     -- None
      next_recovery_at = NOW()
  WHERE dl.stream_id = p_stream_id
    AND dl.failure_reason = c_reason_awaiting
    AND dl.recovered_at IS NULL
    AND dl.recovery_status = 2      -- held, as the refusal left it
    AND dl.operator_disposition IN (0, 2)
    -- 900 (#2802): the append's newest dead letter only (wh_dead_letters_source_lookup_idx).
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_dead_letters n
      WHERE n.source_table = dl.source_table
        AND n.source_id = dl.source_id
        AND (n.dead_lettered_at, n.dead_letter_id) > (dl.dead_lettered_at, dl.dead_letter_id));

  UPDATE __SCHEMA__.wh_perspective_snapshots sn
  SET archived_through_version = NULL
  WHERE sn.stream_id = p_stream_id
    AND sn.archived_through_version IS NOT NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_complete_archive_restore(UUID) IS
  'Completes a restore of a stream (#1738): its restore request Restored, its AwaitingRestore dead letters due for the '
  'recovery worker, its snapshots'' archive marks cleared. Called by wh_restore_archived_stream. 900 (#2802): only the newest dead letter of each waiting append is made due.';

-- RECLAIM: not required: a boolean with a constant default, one byte per dead letter, on a table whose rows the
--          retention purge removes.
ALTER TABLE __SCHEMA__.wh_dead_letters DROP COLUMN IF EXISTS held_by_operator;
-- RECLAIM: not required: a nullable timestamp, set only on a stream that was restored.
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS restored_at;
