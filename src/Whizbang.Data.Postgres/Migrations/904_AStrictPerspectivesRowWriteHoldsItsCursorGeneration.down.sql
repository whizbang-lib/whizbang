-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 904_AStrictPerspectivesRowWriteHoldsItsCursorGeneration.sql (#2788): the two hold functions go. A strict
-- perspective's writes then fail until the worker that names them is rolled back too. It holds no data.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_held_cursor(UUID, TEXT, BIGINT, UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_hold_cursor_generation(UUID, TEXT, BIGINT, UUID);
