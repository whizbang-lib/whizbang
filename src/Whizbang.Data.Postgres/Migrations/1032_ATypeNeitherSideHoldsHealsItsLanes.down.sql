-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1032_ATypeNeitherSideHoldsHealsItsLanes.sql (#2928): drops
-- wh_integrity_heal_types_absent_on_both_sides. A release that calls it logs the failure and keeps the rows, as when the
-- ledger is unavailable.
-- Objects: wh_integrity_heal_types_absent_on_both_sides

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_heal_types_absent_on_both_sides');
