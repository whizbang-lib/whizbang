-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 796_ASealRepairGaveUpOnIsNamed.sql (#2667): the per-origin count and the pins go. They stored nothing.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_pins');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_cuts_held_by_origin');
