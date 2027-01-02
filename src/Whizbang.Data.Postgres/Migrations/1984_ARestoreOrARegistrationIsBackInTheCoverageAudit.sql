-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1984_ARestoreOrARegistrationIsBackInTheCoverageAudit.sql
-- Date: 2027-01-01
-- Description: A restored stream, a purge marker lifted and a perspective added or changed are back in the coverage audit
--              (#3496).
--
--              Each can open a gap with no new event above the audit's mark (1981):
--
--                wh_event_archive_lists_restored_coverage_trg     a restore gives events back their own commit sequences,
--                                                  below the mark, and removes them from the archive last. The pairs of
--                                                  the removed types that have no cursor on a stream still in the store
--                                                  are listed. A purge or a deleted archive lists nothing: the store
--                                                  holds no event of it.
--                wh_stream_purge_markers_list_cleared_coverage_trg   a stream purged for a perspective owes it no row;
--                                                  once the marker is lifted, it can.
--                wh_message_associations_recheck_added_coverage_trg, wh_message_associations_recheck_changed_coverage_trg
--                                                  a perspective that folds a type it did not fold before owes a row to
--                                                  every stream that holds one, so a full pass is asked for. The
--                                                  registration a host repeats at every start changes nothing and asks
--                                                  for nothing.
--
--              Cost: one list row per pair of a restored stream or a lifted marker, and one request per registration that
--              changed something. The registration is the only one on a path every start runs, and compares its own rows.
--
--              A new way to open a gap without an event needs a trigger like these, and a line in
--              PerspectiveCoverageOpeningsGuardTests: ai-docs/quiet-when-idle.md, "What an audit reads".
--
-- Reversal: reversible (the down file drops the triggers and their functions)
-- Dependencies: 1981 (_wh_list_perspective_coverage, _wh_request_perspective_coverage_pass), 1390 (the restore)
-- Objects: _wh_list_coverage_of_restored_events, _wh_list_coverage_of_cleared_marker, _wh_recheck_coverage_of_added_associations, _wh_recheck_coverage_of_changed_associations, wh_event_archive_lists_restored_coverage_trg, wh_stream_purge_markers_list_cleared_coverage_trg, wh_message_associations_recheck_added_coverage_trg, wh_message_associations_recheck_changed_coverage_trg
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ARestoredStream_ListsThePairsItsCursorsDoNotCoverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_list_coverage_of_restored_events() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_list_perspective_coverage(array_agg(p.stream_id), array_agg(p.target_name))
  FROM (
    SELECT DISTINCT g.stream_id, ma.target_name::TEXT AS target_name
    FROM (SELECT DISTINCT a.stream_id, a.event_type::TEXT AS event_type FROM gone a) g
    JOIN __SCHEMA__.wh_message_associations ma
      ON ma.normalized_message_type = g.event_type AND ma.association_type = __CATEGORY_PERSPECTIVE__
    WHERE ma.target_name <> '__collective__'
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = g.stream_id)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = g.stream_id AND c.perspective_name = ma.target_name)) p;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_list_coverage_of_restored_events() IS
  '#3496: statement trigger on wh_event_archive: the pairs of a restored stream that no cursor covers go on the coverage audit''s open list.';

CREATE OR REPLACE TRIGGER wh_event_archive_lists_restored_coverage_trg
  AFTER DELETE ON __SCHEMA__.wh_event_archive
  REFERENCING OLD TABLE AS gone
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_list_coverage_of_restored_events();

-- The marker for every perspective ('*') lists the stream for every perspective. A row trigger: lifting a marker that is not
-- there, which a runner does for any stream it resurrects, calls nothing.
-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ALiftedPurgeMarker_ListsWhatItCoveredAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_list_coverage_of_cleared_marker() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_list_perspective_coverage(
    ARRAY[OLD.stream_id], ARRAY[CASE WHEN OLD.perspective_name = '*' THEN '' ELSE OLD.perspective_name::TEXT END]);
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_list_coverage_of_cleared_marker() IS
  '#3496: row trigger on wh_stream_purge_markers: what a lifted purge marker covered goes on the coverage audit''s open list.';

CREATE OR REPLACE TRIGGER wh_stream_purge_markers_list_cleared_coverage_trg
  AFTER DELETE ON __SCHEMA__.wh_stream_purge_markers
  FOR EACH ROW EXECUTE FUNCTION __SCHEMA__._wh_list_coverage_of_cleared_marker();

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:APerspectiveAddedToAStoreWithHistory_HasAWholePassAfterItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ARegistrationThatChangesNothing_AsksForNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_recheck_coverage_of_added_associations() RETURNS TRIGGER AS $$
BEGIN
  IF EXISTS (
    SELECT 1 FROM added a WHERE a.association_type = __CATEGORY_PERSPECTIVE__ AND a.target_name <> '__collective__') THEN
    PERFORM __SCHEMA__._wh_request_perspective_coverage_pass('a perspective was added or folds another event type');
  END IF;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_recheck_coverage_of_added_associations() IS
  '#3496: statement trigger on wh_message_associations: a new perspective association asks for a full pass of the coverage audit.';

CREATE OR REPLACE TRIGGER wh_message_associations_recheck_added_coverage_trg
  AFTER INSERT ON __SCHEMA__.wh_message_associations
  REFERENCING NEW TABLE AS added
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_recheck_coverage_of_added_associations();

-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:AnAssociationMatchedToAnotherType_AsksForAFullPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:ARegistrationThatChangesNothing_AsksForNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_recheck_coverage_of_changed_associations() RETURNS TRIGGER AS $$
BEGIN
  IF EXISTS (
    SELECT n.target_name, n.normalized_message_type FROM after_change n
    WHERE n.association_type = __CATEGORY_PERSPECTIVE__ AND n.target_name <> '__collective__'
    EXCEPT
    SELECT o.target_name, o.normalized_message_type FROM before_change o
    WHERE o.association_type = __CATEGORY_PERSPECTIVE__) THEN
    PERFORM __SCHEMA__._wh_request_perspective_coverage_pass('a perspective was added or folds another event type');
  END IF;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_recheck_coverage_of_changed_associations() IS
  '#3496: statement trigger on wh_message_associations: an association that names another perspective or type asks for a full pass.';

CREATE OR REPLACE TRIGGER wh_message_associations_recheck_changed_coverage_trg
  AFTER UPDATE ON __SCHEMA__.wh_message_associations
  REFERENCING OLD TABLE AS before_change NEW TABLE AS after_change
  FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__._wh_recheck_coverage_of_changed_associations();
