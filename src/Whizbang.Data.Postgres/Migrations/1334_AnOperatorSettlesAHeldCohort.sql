-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1334_AnOperatorSettlesAHeldCohort.sql
-- Date: 2026-12-12
-- Description: An operator settles every held dead letter of a cohort in one call, with a note, through the operator API
--              (POST /whizbang/dlq/cohorts/{fingerprint}/give-up), never hand-written SQL (#3077).
--
--              The need. Some held cohorts will never be retried: a stranded saga's reclaim triggers stored with no
--              security context are refused the same way on every re-drive, and every service that stored a copy holds
--              one. Settling them took one give-up call per row, or SQL written against the dead-letter table by hand.
--
--                wh_give_up_held_dead_letter_cohort   marks every dead letter of the cohort (error fingerprint) that is
--                                   held for review and not recovered as PermanentlyFailed, with the operator's
--                                   MarkPermanentlyFailed disposition and the note appended to operator_notes. Rows recovery
--                                   is still working on (Pending, Recovering) are left alone. Returns how many it settled.
--
--              Cost. One update of the cohort's held rows, on an operator's call only.
--
--              Rolling deploys. New function only.
--
--              Number 1334: 1306 to 1329 are taken by the round's other branches, 1330 to 1333 by this branch.
--
-- Dependencies: 127 (the cohort, by error fingerprint), 050 (wh_dead_letters)
-- Objects: wh_give_up_held_dead_letter_cohort
-- Reversal: reversible (the down file drops the function; rows it settled stay settled)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_give_up_held_dead_letter_cohort');

-- <docs>operations/dead-letter-queue/operator-api</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:GiveUpHeldCohort_SettlesOnlyItsHeldRows_WithTheNoteAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_give_up_held_dead_letter_cohort(
  p_fingerprint VARCHAR(16),
  p_note TEXT
) RETURNS INTEGER
LANGUAGE plpgsql AS $$
DECLARE
  v_settled INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 4,                 -- PermanentlyFailed
      operator_disposition = 3,            -- MarkPermanentlyFailed: the operator's decision
      next_recovery_at = NULL,
      operator_notes = COALESCE(dl.operator_notes || E'\n', '') || COALESCE(p_note, 'given up by an operator')
  WHERE dl.error_fingerprint = p_fingerprint
    AND dl.recovery_status = 2              -- held for review
    AND dl.recovered_at IS NULL;
  GET DIAGNOSTICS v_settled = ROW_COUNT;
  RETURN v_settled;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_give_up_held_dead_letter_cohort(VARCHAR, TEXT) IS
'1334 (#3077): an operator settles every held, unrecovered dead letter of a cohort as PermanentlyFailed (disposition MarkPermanentlyFailed) with a note. Returns how many.';
