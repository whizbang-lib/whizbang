-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1971_TheLegacyChildrenHealthStepReadsOneOriginAtATime.sql (#3388): the list of origins and the position kept
-- in it go.
-- Objects: wh_legacy_composite_child_origins

SELECT __SCHEMA__.drop_all_overloads('wh_legacy_composite_child_origins');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'legacy_child_health_position';
