-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 904_EveryClosedSagaRunIsFoundFromItsClosedClaim.sql (#2762): the closed-run scan and the index it reads
-- are dropped. A version before 904 never calls the scan; the closed and reclaim claims stay as they are.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_scan_closed_saga_runs(TEXT, INTEGER, TEXT);
DROP INDEX IF EXISTS __SCHEMA__.idx_wh_unique_emission_claims_saga_closed;
