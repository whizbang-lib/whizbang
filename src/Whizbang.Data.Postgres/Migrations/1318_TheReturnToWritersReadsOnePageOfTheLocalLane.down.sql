-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1318_TheReturnToWritersReadsOnePageOfTheLocalLane.sql (#3069): drops the paged return and its cursor;
-- an earlier release's step calls 1276's return, which stays.
-- Objects: wh_integrity_return_to_writers_page; wh_settings row integrity_returned_to_writers_cursor
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_return_to_writers_page');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'integrity_returned_to_writers_cursor';
