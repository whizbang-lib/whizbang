-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 881_ARepairGivenUpOnIsAskedAgainOnABackOff.sql (#2742): the five functions 881 added are dropped, and
-- the re-arm count with them. A version before 881 calls 404's wh_integrity_claim_ledger_recheck and 856's
-- wh_integrity_claim_type_lane_recheck, which 881 left in place, and reads no re-arm count. Lossy: how often each row was
-- re-armed is gone. Rows already re-armed or healed stay so, and the upgrade's marker (integrity_given_up_rows_rearmed)
-- is kept, so applying 881 again does not give every given-up row another attempt.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_integrity_claim_type_lane_recheck_rearming(UUID[], TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, INTERVAL, INTERVAL);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(UUID[], TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_integrity_archived_stream_heals(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_integrity_rearm_due(TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL, TIMESTAMPTZ);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_integrity_gave_up(TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER);
-- RECLAIM: not required: the column is four bytes per row of a capped table (090), and every report, repair and
--          re-check writes a new version of its row, which stores the dropped column as null.
ALTER TABLE __SCHEMA__.wh_integrity_ledger DROP COLUMN IF EXISTS given_up_rearms;
