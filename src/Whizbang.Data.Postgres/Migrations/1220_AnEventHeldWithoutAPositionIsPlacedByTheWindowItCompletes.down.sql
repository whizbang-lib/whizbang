-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1220_AnEventHeldWithoutAPositionIsPlacedByTheWindowItCompletes.sql (#3014): drops the function. The
-- placements it recorded stay, as 1176's do; an earlier release reads them through the same helper.
-- Objects: wh_verified_placement_place_window
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_verified_placement_place_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, TIMESTAMPTZ);
