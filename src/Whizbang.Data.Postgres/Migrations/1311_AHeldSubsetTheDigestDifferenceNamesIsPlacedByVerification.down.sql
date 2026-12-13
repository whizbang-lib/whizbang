-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1311_AHeldSubsetTheDigestDifferenceNamesIsPlacedByVerification.sql (#3071, #3075): drops the search,
-- the placement and the outcome table; placements it recorded stay, as 1220's do.
-- Objects: wh_verified_placement_subset_outcomes, _wh_held_subset_match, wh_verified_placement_place_subset
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset');
SELECT __SCHEMA__.drop_all_overloads('_wh_held_subset_match');
DROP TABLE IF EXISTS __SCHEMA__.wh_verified_placement_subset_outcomes;
