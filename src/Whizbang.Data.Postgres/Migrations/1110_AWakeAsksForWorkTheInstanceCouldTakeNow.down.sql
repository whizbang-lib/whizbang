-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1110_AWakeAsksForWorkTheInstanceCouldTakeNow.sql (#2958): drops the helper. A build whose pull
-- sources ask it must not run against the reversed schema: their probe would fail on every tick, and only the doorbell
-- and the claim's own cadence would wake the work.
-- Objects: wh_claimable_work_exists

DROP FUNCTION IF EXISTS __SCHEMA__.wh_claimable_work_exists(SMALLINT, UUID, TIMESTAMPTZ, BOOLEAN, BOOLEAN);
