-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 910_AnEventTheOriginNeverStoredIsResolved.sql (#2818): the resolution function and the answer count go.
-- Marks it made stay; they are reversed like any other integrity exclusion (wh_integrity_unexclude).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_resolve_unknown');
-- The count of unknown answers is derived state; an older release never reads it.
-- RECLAIM: not required: wh_origin_position_unknown holds one small row per unresolved event, a few thousand at most.
ALTER TABLE __SCHEMA__.wh_origin_position_unknown DROP COLUMN IF EXISTS answers;
