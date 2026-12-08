-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1111_StandInForTheClaimableCandidates.sql (#2958): drops the stand-in.
-- Objects: _wh_claimable_candidates

DROP FUNCTION IF EXISTS __SCHEMA__._wh_claimable_candidates(SMALLINT, UUID, TIMESTAMPTZ, BOOLEAN, BOOLEAN, INTEGER);
