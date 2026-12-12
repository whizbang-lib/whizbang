-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1278_AStreamTheOriginCannotCompareIsRecordedOnce.sql (#3054): drops the three functions, the learned
-- windows and lost_reason. A release that names uncomparable streams calls the origin's function, logs the failure and
-- names none; rows already recorded stay unhealable and lost, and are judged as 1258's purged rows.
-- Objects: wh_integrity_ledger.lost_reason, wh_integrity_uncomparable_windows, wh_integrity_unplaceable_archived_streams,
--          wh_integrity_record_uncomparable_streams, wh_integrity_window_mismatch_is_uncomparable

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_window_mismatch_is_uncomparable');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_uncomparable_streams');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_unplaceable_archived_streams');
DROP TABLE IF EXISTS __SCHEMA__.wh_integrity_uncomparable_windows;
-- RECLAIM: not required: lost_reason is NULL on every row but the few a stream the origin cannot compare records.
ALTER TABLE __SCHEMA__.wh_integrity_ledger DROP COLUMN IF EXISTS lost_reason;
