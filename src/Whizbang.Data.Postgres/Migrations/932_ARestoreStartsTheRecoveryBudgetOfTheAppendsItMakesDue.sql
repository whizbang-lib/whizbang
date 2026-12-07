-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 932_ARestoreStartsTheRecoveryBudgetOfTheAppendsItMakesDue.sql
-- Date: 2026-12-05
-- Description: A restore that makes a waiting append's dead letter due starts its recovery budget again, and a waiting
--              append an earlier version held because its budget was spent before its restore is made due again, once
--              (#2860).
--
--              The failure. An append refused for its restore (AwaitingRestore, 27) is replayed by the dead-letter
--              recovery worker once the restore makes its dead letter due, under the AfterRestore budget (3 attempts).
--              The budget is the message's (#518): a new dead letter of the same message starts from the attempts of
--              every earlier copy, and each replay a restore/archive loop refused added one. So the newest copy of an
--              append the loop had turned over carried attempts far above the budget, the restore made it due, and the
--              worker, which checks exhaustion before it tries, held it for review without ever trying it against the
--              restored stream. The appends never landed, and nothing after them could happen.
--
--              1. The budget starts again at the restore (_wh_complete_archive_restore). The dead letter a restore makes
--                 due has recovery_attempts 0: the restore is what the append waited for, so its replay against the
--                 restored stream is a new chance, as a new build is (generation-scoped budgets, #518). Counting the
--                 attempts since the last restore instead would need the restore's time on every row and a read of it
--                 on the worker's exhaustion check; resetting the one row the restore already updates costs nothing.
--
--                 The loop guard keeps its count. wh_hold_looping_restore_requests counts the refusals after each
--                 restore (failure_count, which the refusal fold adds to and the reset never touches), so a stream
--                 restored StreamLifecycleOptions.MaxRestoresForWaitingAppends times for the same waiting appends is
--                 still held for review. Each restore gives at most the AfterRestore budget of attempts, and the guard
--                 bounds the restores: the replays of one append are bounded by their product.
--
--              2. What an earlier version left (wh_revive_restored_awaiting_dead_letters). The restore step calls it each
--                 cycle before it claims. It makes due again, with recovery_attempts 0, at most p_limit dead letters that
--                 are the newest copy of an AwaitingRestore append, held for review with no operator disposition, not held
--                 by an operator, and with attempts at or above the budget, whose stream is Active and was restored after
--                 the append was last tried, and that were refused fewer times than the limit of restores. A replay sets
--                 last_recovery_at, so the revival happens once per restore: a row tried against the restored stream and
--                 held again stays held.
--
--                 When the stream was restored. The stream ledger keeps it (wh_stream_lifecycle.restored_at, written by
--                 every restore here), so a restore request rolled off under the Queues retention does not take the
--                 answer with it. A stream restored by a version before this one has none, and its restore request, while
--                 it lasts (Restored, updated_at), says when: the revival runs on the first cycle after an upgrade.
--
--              3. An operator's hold is never overridden (held_by_operator). The recovery worker and an operator both hold
--                 a dead letter for review (recovery_status 2); the operator's hold endpoint now records that it was the
--                 operator's (mark_dead_letter_held_by_operator). The revival skips such a row, and a restore leaves it
--                 held for review: released from the request's hold (operator_disposition 0) with its budget started, so
--                 an operator who wants it replayed retries it and the recovery worker picks the retry up. A row held for
--                 review is not one the stream waits for (_wh_stream_awaits_replay reads only due and replaying rows), so
--                 the stream may be archived again before the retry, which then queues its restore as any refused append
--                 does.
--
--              Cost. No new write on the claim, inbox, outbox or recovery paths. The restore's reset is one more column
--              in the UPDATE it already makes, and the restore's time one primary-key UPDATE of the stream's ledger row,
--              once per restore. The operator's hold writes one more column of the row it already updates. The revival
--              runs on the maintenance path, once per cycle: a scan of the held AwaitingRestore dead letters with a
--              primary-key probe of the stream's ledger row and of its restore request each, and a probe of
--              wh_dead_letters_source_lookup_idx for the newest-copy check, bounded by p_limit rows written.
--
--              Rolling deploys. _wh_complete_archive_restore keeps its signature, and the two columns have defaults, so
--              an instance before this version writes and reads as before. It never calls the revival, and a row its
--              worker holds after a restore of this version was given a fresh budget by the restore, so it is held only
--              after attempts against the restored stream. Its operator hold endpoint holds a row without recording the
--              operator; such a row, with attempts spent, can be revived once.
--
--              Number 932: 930 is the highest on develop.
--
-- Dependencies: 900 (last word of _wh_complete_archive_restore; failure_count; wh_hold_looping_restore_requests),
--               271 (wh_archive_restore_requests), 260 (wh_stream_lifecycle), 120 (wh_dead_letters_source_lookup_idx),
--               051 (mark_dead_letter_holding, beside which the operator's hold is defined)
-- Objects: held_by_operator, restored_at, _wh_complete_archive_restore, mark_dead_letter_held_by_operator,
--          wh_revive_restored_awaiting_dead_letters
-- Reversal: lossy (the down file restores 900's _wh_complete_archive_restore and drops the revival, the operator's hold
--           and the two columns; a dead letter already given a fresh budget keeps it, and who held a row and when a stream
--           was restored go with the columns)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ===========================================================================================
-- Who held a dead letter, and when a stream was restored
-- ===========================================================================================

ALTER TABLE __SCHEMA__.wh_dead_letters ADD COLUMN IF NOT EXISTS held_by_operator BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS restored_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_dead_letters.held_by_operator IS
  '932 (#2860): an operator held this dead letter for review (the hold endpoint); nothing automatic makes it due again.';
COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.restored_at IS
  '932 (#2860): when the stream was last restored from its archive (_wh_complete_archive_restore); null for a stream '
  'never restored, or restored by a version before 932.';

-- ── _wh_complete_archive_restore: last word 900, copied whole; 932 starts the budget of each dead letter it makes due ──
SELECT __SCHEMA__.drop_all_overloads('_wh_complete_archive_restore');

-- Called by every restore of a stream (wh_restore_archived_stream), whoever asked for it: the stream's request is
-- Restored, its AwaitingRestore dead letters are made due for the dead-letter recovery worker (recovery_status Pending,
-- operator_disposition None, next_recovery_at now), and its snapshots' archive marks are cleared. 900 (#2802): only the
-- newest dead letter of each waiting append is made due; an older copy of the same append, which an earlier version
-- added each time the append was refused again, stays held, so one restore never replays an append twice. 932 (#2860):
-- the dead letter made due starts its recovery budget again (recovery_attempts 0), one an operator held stays held for
-- review (released from the request's hold, so the operator's retry is fetched), and the stream ledger keeps the
-- restore's time (restored_at).
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRestoreRequestSqlTests.cs:Restore_MarksTheRequestRestored_AndMakesItsDeadLettersDueAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchiveRulesSqlTests.cs:Restore_ClearsEverySnapshotsArchiveMarkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestore_MakesDueOnlyTheNewestDeadLetterOfEachWaitingAppendAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestore_StartsTheRecoveryBudgetOfTheDeadLetterItMakesDue_AndItsAppendLandsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestoreThatStartsTheBudgetAgain_LeavesTheLoopGuardItsCount_AndAHeldAppendKeepsItsAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARestore_LeavesAWaitingAppendAnOperatorHeld_Held_AndTheOperatorsRetryLandsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_complete_archive_restore(p_stream_id UUID)
RETURNS VOID AS $$
DECLARE
  c_reason_awaiting CONSTANT INTEGER := 27;   -- MessageFailureReason.AwaitingRestore
BEGIN
  UPDATE __SCHEMA__.wh_archive_restore_requests r
  SET state = 'Restored', updated_at = NOW(), error = NULL
  WHERE r.stream_id = p_stream_id
    AND r.state <> 'Restored';

  -- 932 (#2860): an operator's hold (held_by_operator) stays a hold for review, released from the request's hold so the
  -- operator's retry is fetched; every row the restore releases starts its budget again.
  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = CASE WHEN dl.held_by_operator THEN 2 ELSE 0 END,   -- held for review, or Pending
      operator_disposition = 0,     -- None
      next_recovery_at = CASE WHEN dl.held_by_operator THEN NULL ELSE NOW() END,
      recovery_attempts = 0         -- 932 (#2860): the restore it waited for starts its budget again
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

  -- 932 (#2860): when the stream was restored, kept where the restore request's retention cannot take it.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET restored_at = NOW()
  WHERE l.stream_id = p_stream_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_complete_archive_restore(UUID) IS
  'Completes a restore of a stream (#1738): its restore request Restored, its AwaitingRestore dead letters due for the '
  'recovery worker, its snapshots'' archive marks cleared. Called by wh_restore_archived_stream. 900 (#2802): only the '
  'newest dead letter of each waiting append is made due. 932 (#2860): each starts its recovery budget again, one an '
  'operator held stays held for review, and the stream ledger keeps the restore''s time.';

-- ── mark_dead_letter_held_by_operator: new in 932 ──
SELECT __SCHEMA__.drop_all_overloads('mark_dead_letter_held_by_operator');

-- An operator's hold (the dead-letter hold endpoint): HoldForReview, as mark_dead_letter_holding holds a row, and recorded
-- as the operator's (held_by_operator), so the restore step's revival never makes it due again.
-- <docs>operations/dead-letter-queue/operator-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendAnOperatorHeld_IsNeverRevived_AndOneTheWorkerHeldIsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.mark_dead_letter_held_by_operator(
  p_dead_letter_id UUID
) RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_dead_letters
  SET recovery_status = 2,                          -- HoldForReview
      next_recovery_at = NULL,
      held_by_operator = TRUE
  WHERE dead_letter_id = p_dead_letter_id
    AND recovered_at IS NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.mark_dead_letter_held_by_operator(UUID) IS
  '932 (#2860): an operator''s hold: HoldForReview, recorded as the operator''s (held_by_operator), which nothing '
  'automatic overrides.';

-- ── wh_revive_restored_awaiting_dead_letters: new in 932 ──
SELECT __SCHEMA__.drop_all_overloads('wh_revive_restored_awaiting_dead_letters');

-- The restore step calls this each cycle before it claims requests. Makes due again, with recovery_attempts 0, at most
-- p_limit waiting appends an earlier version held for review because a budget spent before their restore ran out: the
-- newest AwaitingRestore dead letter of its message, held with no operator disposition, not by an operator, and with at
-- least p_budget attempts, whose stream is Active and was restored (the ledger's restored_at, or for a restore before
-- 932 its Restored request's time) after the append was last tried, refused fewer than p_max_restores times after a
-- restore (the loop guard's count; a limit below 1 reads as 1). Oldest first, rows held by another session skipped.
-- Returns how many it made due.
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendHeldBecauseItsBudgetWasSpentBeforeItsRestore_IsDueAgainOnTheNextCycle_AndLandsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:OnlyAWaitingAppendHeldByABudgetSpentBeforeItsRestore_IsDueAgain_OnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:WithTheHostsRecoveryOptions_TheBudgetTheWorkerAppliesDecidesWhatIsHeldByTheBudgetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendAnOperatorHeld_IsNeverRevived_AndOneTheWorkerHeldIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendWhoseRestoreRequestRolledOff_IsStillRevived_FromItsStreamsRestoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendRestoredBeforeTheLedgerKeptTheRestoreTime_IsRevivedFromItsRestoreRequestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_revive_restored_awaiting_dead_letters(
  p_limit INTEGER,
  p_budget INTEGER,
  p_max_restores INTEGER,
  p_now TIMESTAMPTZ
) RETURNS INTEGER AS $$
DECLARE
  c_reason_awaiting CONSTANT INTEGER := 27;   -- MessageFailureReason.AwaitingRestore
  v_revived INTEGER;
BEGIN
  WITH held AS (
    SELECT dl.dead_letter_id
    FROM __SCHEMA__.wh_dead_letters dl
    JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = dl.stream_id AND l.state = 'Active'
    -- A restore before 932 left no restored_at; its request says when, while it lasts.
    LEFT JOIN __SCHEMA__.wh_archive_restore_requests r ON r.stream_id = dl.stream_id AND r.state = 'Restored'
    CROSS JOIN LATERAL (SELECT COALESCE(l.restored_at, r.updated_at) AS at) restored
    WHERE dl.failure_reason = c_reason_awaiting
      AND dl.recovered_at IS NULL
      AND dl.recovery_status = 2                     -- HoldForReview
      AND dl.operator_disposition = 0                -- None: an operator's choice is left alone
      AND NOT dl.held_by_operator                    -- nor an operator's hold
      AND dl.recovery_attempts >= p_budget           -- held by the budget, not with budget to spare
      AND restored.at IS NOT NULL
      AND (dl.last_recovery_at IS NULL OR dl.last_recovery_at < restored.at)  -- not tried since the restore
      AND dl.failure_count - 1 < GREATEST(p_max_restores, 1)                    -- the loop guard's count
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_dead_letters n
        WHERE n.source_table = dl.source_table
          AND n.source_id = dl.source_id
          AND (n.dead_lettered_at, n.dead_letter_id) > (dl.dead_lettered_at, dl.dead_letter_id))
    ORDER BY dl.dead_lettered_at, dl.dead_letter_id
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE OF dl SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 0,          -- Pending
      recovery_attempts = 0,
      next_recovery_at = p_now
  FROM held h
  WHERE dl.dead_letter_id = h.dead_letter_id;
  GET DIAGNOSTICS v_revived = ROW_COUNT;
  RETURN v_revived;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_revive_restored_awaiting_dead_letters(INTEGER, INTEGER, INTEGER, TIMESTAMPTZ) IS
  '932 (#2860): makes due again, with a fresh budget, up to p_limit waiting appends held for review because a budget '
  'spent before their restore ran out (newest copy, no operator disposition, not an operator''s hold, attempts >= '
  'p_budget, stream Active and restored, by the ledger or its Restored request, after it was last tried, under the loop '
  'guard''s limit). Once per restore. Returns how many.';
