-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1770_AVersionCapTakesTheSnapshotsItNeeds.sql: drops both functions. A release before it calls neither; the
-- snapshots already taken stay, as any other.
SELECT __SCHEMA__.drop_all_overloads('wh_prefix_cut_snapshots');
SELECT __SCHEMA__.drop_all_overloads('wh_keep_prefix_cut_snapshot');
