-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 905_ARebuildOfAStrictPerspectiveHoldsTheStreamsItRewrites.sql (#2788): the three hold functions go. A
-- hold left on a cursor lapses at its deadline; it holds no other data.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_release_rebuild_holds(TEXT, UUID[], UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_complete_held_rebuilt_cursors(UUID[], TEXT[], UUID[], SMALLINT[], BIGINT[], UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_take_rebuild_holds(TEXT, UUID[], UUID, DOUBLE PRECISION);
