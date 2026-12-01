-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 811_ATypeLaneIsAskedForTheWindowItIsShortIn.down.sql
-- Drops the two functions 811 added. Rows already re-armed or healed stay so.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_integrity_rearm_type_lanes_for_window(UUID, TEXT[], TEXT[], BIGINT, BIGINT, INTEGER, TIMESTAMPTZ);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_integrity_claim_type_lane_recheck(UUID[], TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER);
