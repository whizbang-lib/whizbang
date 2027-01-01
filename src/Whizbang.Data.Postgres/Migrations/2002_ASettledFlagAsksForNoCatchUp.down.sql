-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 2002_ASettledFlagAsksForNoCatchUp.sql (#3478): drops the trigger and its function.
-- Objects: trg_wh_settled_flag_asks_for_no_catch_up, _wh_settled_flag_asks_for_no_catch_up
DROP TRIGGER IF EXISTS trg_wh_settled_flag_asks_for_no_catch_up ON __SCHEMA__.wh_perspective_cursors;
DROP FUNCTION IF EXISTS __SCHEMA__._wh_settled_flag_asks_for_no_catch_up();
