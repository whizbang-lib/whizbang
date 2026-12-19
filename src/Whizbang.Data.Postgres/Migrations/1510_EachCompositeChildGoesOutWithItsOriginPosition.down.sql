-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1510_EachCompositeChildGoesOutWithItsOriginPosition.sql (#3216), reversible: drops
-- wh_composite_child_positions. A drain of this release then fails its lookup, logs it, and sends composites without their
-- children's positions, as an older release does.
-- Objects: wh_composite_child_positions

DROP FUNCTION IF EXISTS __SCHEMA__.wh_composite_child_positions(UUID[]);
