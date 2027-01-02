-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1983_AMovedOrRenamedEventIsBackInTheCoverageAudit.sql
-- Date: 2027-01-01
-- Description: An event moved to another stream, or given another type, is back in the coverage audit (#3496).
--
--              An event keeps its commit sequence when it is refiled (wh_refile_events) or renamed (the event type rename
--              tool), so it stays below the audit's mark (1981), while the perspectives that owe its stream a row can
--              change.
--
--                wh_event_store_lists_moved_coverage_trg      lists the stream an event moved to, for every perspective.
--                                                  The stream it left keeps its cursors, or lists the one removed (1982).
--                wh_event_store_rechecks_renamed_coverage_trg asks for a full pass: a rename touches any number of streams,
--                                                  and its statement names only the types.
--
--              Cost: nothing for any other write. Both triggers name their column, so an UPDATE that does not set it never
--              calls them; no append, stamp, claim or completion sets either. The CREATE TRIGGER waits for the writers of
--              this one table.
--
--              A new way to open a gap without an event needs a trigger like these, and a line in
--              PerspectiveCoverageOpeningsGuardTests: ai-docs/quiet-when-idle.md, "What an audit reads".
--
-- Reversal: reversible (the down file drops the triggers and their functions)
-- Dependencies: 1981 (_wh_list_perspective_coverage, _wh_request_perspective_coverage_pass)
-- Objects: _wh_list_coverage_of_moved_event, _wh_recheck_coverage_of_renamed_events, wh_event_store_lists_moved_coverage_trg, wh_event_store_rechecks_renamed_coverage_trg
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ARefiledEvent_ListsTheStreamItMovedToAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_list_coverage_of_moved_event() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_list_perspective_coverage(ARRAY[NEW.stream_id], ARRAY['']);
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_list_coverage_of_moved_event() IS
  '#3496: row trigger on wh_event_store: the stream an event moved to goes on the coverage audit''s open list.';

CREATE OR REPLACE TRIGGER wh_event_store_lists_moved_coverage_trg
  AFTER UPDATE OF stream_id ON __SCHEMA__.wh_event_store
  FOR EACH ROW WHEN (OLD.stream_id IS DISTINCT FROM NEW.stream_id)
  EXECUTE FUNCTION __SCHEMA__._wh_list_coverage_of_moved_event();

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ARenamedEventType_AsksForAFullPassAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_recheck_coverage_of_renamed_events() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_request_perspective_coverage_pass('stored events were given another type');
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_recheck_coverage_of_renamed_events() IS
  '#3496: statement trigger on wh_event_store: a statement that sets event_type asks for a full pass of the coverage audit.';

CREATE OR REPLACE TRIGGER wh_event_store_rechecks_renamed_coverage_trg
  AFTER UPDATE OF event_type ON __SCHEMA__.wh_event_store
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_recheck_coverage_of_renamed_events();
