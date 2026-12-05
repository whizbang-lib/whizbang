-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 906_APairHaltKeepsTheVersionsThePeerSupports.sql (#2615): wh_integrity_pair_halt_record_with_range
-- and the peer's version range columns go. 535's wh_integrity_pair_halt_record is untouched and keeps working.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_integrity_pair_halt_record_with_range(TEXT, SMALLINT, SMALLINT, TEXT[], INTEGER, INTEGER, TEXT, INTEGER, INTEGER, TEXT, TIMESTAMPTZ, INTEGER, INTEGER, INTEGER, INTEGER);

-- RECLAIM: not required: wh_integrity_pair_halts holds one row per halted service pair (a handful at most) plus
--          its rolling halt history, so the dropped SMALLINT/INTEGER bytes are negligible.
ALTER TABLE __SCHEMA__.wh_integrity_pair_halts
  DROP COLUMN IF EXISTS peer_min_semantics_version,
  DROP COLUMN IF EXISTS peer_max_semantics_version,
  DROP COLUMN IF EXISTS peer_min_eligibility_sql_version,
  DROP COLUMN IF EXISTS peer_max_eligibility_sql_version;
