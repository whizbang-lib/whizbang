-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 906_AStrictPerspectiveHoldsItsCursorOnEveryWriteAndRebuild.sql (#2788): the five functions go. A strict
-- perspective's writes then fail until the worker that names them is rolled back too; a hold left on a cursor lapses at
-- its deadline. It holds no data.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_release_rebuild_holds(TEXT, UUID[], UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_complete_held_rebuilt_cursors(UUID[], TEXT[], UUID[], SMALLINT[], BIGINT[], UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_take_rebuild_holds(TEXT, UUID[], UUID, DOUBLE PRECISION);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_held_cursor(UUID, TEXT, BIGINT, UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_hold_cursor_generation(UUID, TEXT, BIGINT, UUID);
