-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 797_ASealAdvancesBelowAGapRepairGaveUpOn.sql (#2668): the floor reading goes. It stored nothing.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_lowest_unresolved_floor');
