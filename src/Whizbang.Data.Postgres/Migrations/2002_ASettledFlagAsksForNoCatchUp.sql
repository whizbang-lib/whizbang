-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2002_ASettledFlagAsksForNoCatchUp.sql
-- Date: 2027-01-01
-- Description: A cursor whose rewind flag is cleared no longer asks for a catch-up (#3478).
--
--              A record that returns from an absence flags its cursor with catch_up_pending (1353), and every completion
--              keeps the flag until the catch-up has run. Every path that settles a flag cleared the flag and its trigger
--              (664) and left catch_up_pending set: the empty rewind's settle (1881), the refused one's (2000), the carry
--              (916) and _wh_settle_rewind_flags (374). The next ordinary completion then raised the flag again, with no
--              trigger. Every rewind path and the carry pass over such a flag, so nothing ever cleared it, and a startup
--              in Blocking mode waited on it to its cap.
--
--                trg_wh_settled_flag_asks_for_no_catch_up  new: clears catch_up_pending in the write that clears the flag,
--                                 so every path that settles one (and any later one) settles all of it.
--                the repair       cursors already left so (catch_up_pending with no trigger) are cleared once, here; with
--                                 the trigger in place a rerun finds none.
--
--              What the record missed is not forgotten: its absence stays open (wh_collective_absences), and the next
--              rewind that can replay the record catches it up.
--
--              Cost: one test of two status bits and a boolean per cursor update; the function runs only when a flag with a
--              catch-up pending is cleared. The repair reads the cursor table once.
--
-- Reversal: reversible (the down file drops the trigger and its function)
-- Dependencies: 664 (the trigger columns of a cleared flag), 1353 (catch_up_pending)
-- Objects: _wh_settled_flag_asks_for_no_catch_up, trg_wh_settled_flag_asks_for_no_catch_up
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>fundamentals/perspectives/rewind#a-settled-flag-names-no-trigger</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EmptyRewindSettleSqlTests.RefusedRewind.cs:Settle_ACursorWithACatchUpPending_IsNotFlaggedAgainByTheNextCompletionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_settled_flag_asks_for_no_catch_up()
RETURNS TRIGGER AS $$
BEGIN
  NEW.catch_up_pending := FALSE;
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_settled_flag_asks_for_no_catch_up() IS
'Trigger (2002, #3478): the write that clears a cursor''s RewindRequired flag (status bit 32) clears catch_up_pending too, so no later completion raises the flag again with no trigger.';

DROP TRIGGER IF EXISTS trg_wh_settled_flag_asks_for_no_catch_up ON __SCHEMA__.wh_perspective_cursors;
CREATE TRIGGER trg_wh_settled_flag_asks_for_no_catch_up
  BEFORE UPDATE ON __SCHEMA__.wh_perspective_cursors
  FOR EACH ROW
  WHEN ((OLD.status & 32) = 32 AND (NEW.status & 32) = 0 AND NEW.catch_up_pending)
  EXECUTE FUNCTION __SCHEMA__._wh_settled_flag_asks_for_no_catch_up();

-- Locked in (stream, perspective) order, as every writer of several cursors locks them.
UPDATE __SCHEMA__.wh_perspective_cursors c
SET status = c.status & ~32,  -- RewindRequired flag (1 << 5) cleared
    catch_up_pending = FALSE
FROM (
  SELECT l.stream_id, l.perspective_name
  FROM __SCHEMA__.wh_perspective_cursors l
  WHERE l.catch_up_pending AND l.rewind_trigger_event_id IS NULL
  ORDER BY l.stream_id, l.perspective_name
  FOR UPDATE OF l
) stale
WHERE c.stream_id = stale.stream_id AND c.perspective_name = stale.perspective_name;
