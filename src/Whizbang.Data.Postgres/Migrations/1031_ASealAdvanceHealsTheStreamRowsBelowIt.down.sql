-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1031_ASealAdvanceHealsTheStreamRowsBelowIt.sql (#2930): drops wh_integrity_heal_stream_rows_through.
-- A release that calls it logs the failure and keeps the rows, as when the ledger is unavailable.
-- Objects: wh_integrity_heal_stream_rows_through

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_heal_stream_rows_through');
