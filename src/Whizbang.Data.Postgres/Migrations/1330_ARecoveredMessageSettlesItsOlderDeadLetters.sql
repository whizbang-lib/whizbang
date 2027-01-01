-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1330_ARecoveredMessageSettlesItsOlderDeadLetters.sql
-- Date: 2026-12-12
-- Description: When a dead letter of a message recovers, its older unrecovered copies are settled as superseded, and a
--              held append whose event is already stored is settled the same way (#3082).
--
--              The failure. An append refused for its restore (AwaitingRestore, 27) while its first dead letter was held
--              wrote a second row: 900's fold folds a second refusal only into a Recovering prior. A restore makes due only
--              the newest copy of a message (_wh_complete_archive_restore, 900 and 971), so that copy recovered and its
--              event was stored, and the older copy stayed held for review forever. It counted as held work, and any manual
--              release of the cohort would have re-driven a message that had already landed.
--
--              1. A recovery settles the older copies (_wh_settle_dead_letters_a_recovery_supersedes, an AFTER UPDATE
--                 trigger on recovered_at). When a dead letter becomes recovered (recovered_at set), each older copy of the
--                 same message that is not recovered, not being replayed (Pending or held for review) and not held by an
--                 operator is settled: Recovered, at the same time, operator disposition None, with a note naming the dead
--                 letter whose recovery superseded it. A copy of the same message is the same source row (source_table,
--                 source_id, and for a perspective dead letter the same perspective), or the broker's import of the message
--                 an inbox copy recovered (the relation 241's settle trigger reads). Every path that settles a recovery
--                 sets recovered_at, so every path inherits it.
--              2. What earlier versions left (wh_settle_superseded_dead_letters). The archive restore step calls it each
--                 cycle, bounded: it settles the same older copies whose newer copy recovered before this version, and an
--                 append refused for its stream's archive (StreamArchived 26, AwaitingRestore 27) still held or due whose
--                 event is in the event store, which another path stored. Oldest first, rows held by another session
--                 skipped. An operator's hold is never overridden.
--
--              Cost. The trigger fires only on the update that sets recovered_at (recovery, never the claim, inbox or
--              outbox paths) and probes wh_dead_letters_source_lookup_idx once. The residue settle runs once per
--              maintenance cycle on the restore step: a scan of the unrecovered dead letters, with a probe of the same
--              index and of the event store's primary key each, bounded by p_limit rows written.
--
--              Rolling deploys. Nothing changes a signature. An instance before this version settles a recovery as before;
--              the trigger settles the older copies under it, and the restore step settles what it left.
--
--              Number 1330: 1306 to 1329 are taken by the round's other branches.
--
-- Dependencies: 971 (held_by_operator), 900 (the fold trigger), 241 (the broker relation of the settle trigger), 120
--               (wh_dead_letters_source_lookup_idx), 050 (wh_dead_letters)
-- Objects: _wh_settle_dead_letters_a_recovery_supersedes, trg_wh_dead_letters_settle_superseded_copies,
--          wh_settle_superseded_dead_letters
-- Reversal: reversible (the down file drops the trigger and both functions; copies they settled stay Recovered)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ===========================================================================================
-- A recovery settles the older copies of its message
-- ===========================================================================================

SELECT __SCHEMA__.drop_all_overloads('_wh_settle_dead_letters_a_recovery_supersedes');

-- AFTER UPDATE OF recovered_at on wh_dead_letters, when a row becomes recovered (the trigger's WHEN). Settles each older
-- copy of the same message that is not recovered, is Pending or held for review, and is not an operator's hold:
-- Recovered at NEW's time, operator disposition None, no next attempt, and a note naming NEW. The rows it settles set
-- recovered_at themselves, so a nested firing returns at once (pg_trigger_depth).
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ARecoveredAppend_SettlesItsOlderHeldDeadLettersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AnOlderCopyAnOperatorHeld_StaysHeld_WhenANewerCopyRecoversAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_settle_dead_letters_a_recovery_supersedes() RETURNS TRIGGER AS $$
BEGIN
  IF pg_trigger_depth() > 1 THEN
    RETURN NEW;
  END IF;
  UPDATE __SCHEMA__.wh_dead_letters prior
  SET recovery_status = 3,                 -- Recovered: the message it holds was processed
      recovered_at = NEW.recovered_at,
      operator_disposition = 0,            -- None
      next_recovery_at = NULL,
      operator_notes = COALESCE(prior.operator_notes || E'\n', '')
        || format('superseded: dead letter %s of the same message recovered at %s', NEW.dead_letter_id, NEW.recovered_at)
  WHERE prior.source_id = NEW.source_id
    AND (prior.source_table = NEW.source_table
         OR (prior.source_table = 'broker' AND NEW.source_table NOT IN ('wh_outbox', 'wh_perspective_events')))
    AND prior.perspective_name IS NOT DISTINCT FROM NEW.perspective_name
    AND prior.dead_letter_id <> NEW.dead_letter_id
    AND (prior.dead_lettered_at, prior.dead_letter_id) < (NEW.dead_lettered_at, NEW.dead_letter_id)
    AND prior.recovered_at IS NULL
    AND prior.recovery_status IN (0, 2)    -- Pending or held for review; a replay in flight settles itself
    AND NOT prior.held_by_operator;        -- an operator's hold is never overridden (971)
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_settle_dead_letters_a_recovery_supersedes() IS
  '1330 (#3082): AFTER UPDATE OF recovered_at trigger fn on wh_dead_letters: a dead letter that becomes recovered settles '
  'the older unrecovered copies of its message (Pending or held, not an operator''s hold) as Recovered, naming itself in '
  'their notes.';

DROP TRIGGER IF EXISTS trg_wh_dead_letters_settle_superseded_copies ON __SCHEMA__.wh_dead_letters;
CREATE TRIGGER trg_wh_dead_letters_settle_superseded_copies
  AFTER UPDATE OF recovered_at ON __SCHEMA__.wh_dead_letters
  FOR EACH ROW
  WHEN (OLD.recovered_at IS NULL AND NEW.recovered_at IS NOT NULL)
  EXECUTE FUNCTION __SCHEMA__._wh_settle_dead_letters_a_recovery_supersedes();

-- ===========================================================================================
-- What earlier versions left
-- ===========================================================================================

SELECT __SCHEMA__.drop_all_overloads('wh_settle_superseded_dead_letters');

-- The archive restore step calls this each cycle. Settles, as the trigger settles a copy, at most p_limit dead letters
-- that are not recovered, are Pending or held for review and are not an operator's hold, and that either have a newer
-- copy of the same message already recovered (a recovery before 1330 settled none), or are an append refused for its
-- stream's archive (StreamArchived 26, AwaitingRestore 27) whose event is in the event store. Oldest first, rows held by
-- another session skipped. Returns how many it settled.
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AHeldCopyWhoseNewerCopyRecoveredBeforeThisVersion_IsSettledByTheRestoreStepAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AHeldWaitingAppendWhoseEventIsStored_IsSettledByTheRestoreStep_AndOneWhoseEventIsNotStaysHeldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_settle_superseded_dead_letters(
  p_limit INTEGER,
  p_now TIMESTAMPTZ
) RETURNS INTEGER AS $$
DECLARE
  v_settled INTEGER;
BEGIN
  WITH superseded AS (
    SELECT dl.dead_letter_id, why.note
    FROM __SCHEMA__.wh_dead_letters dl
    CROSS JOIN LATERAL (
      SELECT format('superseded: dead letter %s of the same message recovered at %s', n.dead_letter_id, n.recovered_at) AS note
      FROM __SCHEMA__.wh_dead_letters n
      WHERE n.source_id = dl.source_id
        AND (n.source_table = dl.source_table
             OR (dl.source_table = 'broker' AND n.source_table NOT IN ('wh_outbox', 'wh_perspective_events')))
        AND n.perspective_name IS NOT DISTINCT FROM dl.perspective_name
        AND n.recovered_at IS NOT NULL
        AND (n.dead_lettered_at, n.dead_letter_id) > (dl.dead_lettered_at, dl.dead_letter_id)
      UNION ALL
      SELECT 'superseded: its event is in the event store'
      WHERE dl.failure_reason IN (26, 27)    -- StreamArchived, AwaitingRestore: an append refused for its archive
        AND dl.source_table IN ('wh_outbox', 'wh_inbox')
        AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = dl.source_id)
      LIMIT 1
    ) why
    WHERE dl.recovered_at IS NULL
      AND dl.recovery_status IN (0, 2)
      AND NOT dl.held_by_operator
    ORDER BY dl.dead_lettered_at, dl.dead_letter_id
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE OF dl SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 3,
      recovered_at = p_now,
      operator_disposition = 0,
      next_recovery_at = NULL,
      operator_notes = COALESCE(dl.operator_notes || E'\n', '') || s.note
  FROM superseded s
  WHERE dl.dead_letter_id = s.dead_letter_id;
  GET DIAGNOSTICS v_settled = ROW_COUNT;
  RETURN v_settled;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_settle_superseded_dead_letters(INTEGER, TIMESTAMPTZ) IS
  '1330 (#3082): settles as Recovered up to p_limit unrecovered dead letters (Pending or held, not an operator''s hold) '
  'whose newer copy of the same message already recovered, or that are an append refused for its archive (26, 27) whose '
  'event is in the event store. Called by the archive restore step each cycle. Returns how many.';
