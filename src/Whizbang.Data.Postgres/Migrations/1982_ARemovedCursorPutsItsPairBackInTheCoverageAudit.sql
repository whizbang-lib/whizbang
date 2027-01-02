-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1982_ARemovedCursorPutsItsPairBackInTheCoverageAudit.sql
-- Date: 2027-01-01
-- Description: A cursor removed from a stream puts the (stream, perspective) pair back in the coverage audit (#3496).
--
--              A pair with a cursor is covered, and the audit's mark (1981) passes its events. Once the cursor is gone the
--              pair can be a gap, with no new event for the audit to read. Seven paths remove cursors: the eviction of a
--              row, the cleanup of a purged row, an archive, a purge, a refile, the removal of a perspective's leftover
--              cursors, and an operator's own statement. A trigger on the table sees them all, those of an earlier release
--              too, so no path can forget.
--
--                wh_perspective_cursors_list_removed_trg     lists each removed cursor's pair.
--                wh_perspective_cursors_cleared_trg          asks for a full pass when the table is truncated.
--
--              A pair whose perspective folds nothing any more is not listed: if the perspective comes back, its
--              associations ask for a full pass (1984). A pair that owes nothing (evicted, purged, archived) is judged once
--              by the next audit and leaves the list.
--
--              Cost: one list row per removed cursor, in the transaction that removes it. No append, receive, claim or
--              completion removes a cursor. The CREATE TRIGGER waits for the writers of this one table; each table's
--              triggers have a file of their own, so no file holds one table while it waits for another.
--
--              A new way to open a gap without an event needs a trigger like these, and a line in
--              PerspectiveCoverageOpeningsGuardTests: ai-docs/quiet-when-idle.md, "What an audit reads".
--
-- Reversal: reversible (the down file drops the triggers and their functions)
-- Dependencies: 1981 (_wh_list_perspective_coverage, _wh_request_perspective_coverage_pass)
-- Objects: _wh_list_coverage_of_removed_cursors, _wh_recheck_coverage_of_cleared_cursors, wh_perspective_cursors_list_removed_trg, wh_perspective_cursors_cleared_trg
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ARemovedCursor_ListsItsPairAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ACursorOfAPerspectiveThatFoldsNothing_IsNotListedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_list_coverage_of_removed_cursors() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_list_perspective_coverage(array_agg(g.stream_id), array_agg(g.perspective_name::TEXT))
  FROM gone g
  WHERE g.perspective_name IN (
    SELECT ma.target_name FROM __SCHEMA__.wh_message_associations ma WHERE ma.association_type = __CATEGORY_PERSPECTIVE__)
    AND g.perspective_name <> '__collective__';
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_list_coverage_of_removed_cursors() IS
  '#3496: statement trigger on wh_perspective_cursors: every removed cursor''s pair goes on the coverage audit''s open list.';

CREATE OR REPLACE TRIGGER wh_perspective_cursors_list_removed_trg
  AFTER DELETE ON __SCHEMA__.wh_perspective_cursors
  REFERENCING OLD TABLE AS gone
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_list_coverage_of_removed_cursors();

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:TruncatedCursors_AskForAFullPassAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_recheck_coverage_of_cleared_cursors() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_request_perspective_coverage_pass('the perspective cursors were truncated');
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_recheck_coverage_of_cleared_cursors() IS
  '#3496: statement trigger on wh_perspective_cursors: a truncate removes cursors without naming them, so the whole store is checked.';

CREATE OR REPLACE TRIGGER wh_perspective_cursors_cleared_trg
  AFTER TRUNCATE ON __SCHEMA__.wh_perspective_cursors
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_recheck_coverage_of_cleared_cursors();
