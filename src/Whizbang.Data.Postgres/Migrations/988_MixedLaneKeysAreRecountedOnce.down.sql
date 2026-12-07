-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 988_MixedLaneKeysAreRecountedOnce.sql: the recount function and its setting go. The recounted digests
-- stay; after 987's down file runs, a heal recounts them by the older rule.
SELECT __SCHEMA__.drop_all_overloads('wh_recount_mixed_lane_keys');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'mixed_lane_keys_recounted';
