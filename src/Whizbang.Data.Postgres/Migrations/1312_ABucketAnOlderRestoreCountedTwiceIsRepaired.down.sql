-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1312_ABucketAnOlderRestoreCountedTwiceIsRepaired.sql (#3072): drops the walk, the repair, the
-- gauge's reading, the marked-bucket table and the walk's settings. Buckets it repaired stay repaired: each is what its
-- events fold to.
-- Objects: wh_doubled_digest_buckets, wh_unreturned_removed_events, _wh_stream_is_wholly_live, wh_mark_doubled_digest_buckets,
--          wh_repair_doubled_digest_buckets, wh_doubled_digest_bucket_counts; wh_settings rows
--          doubled_digest_scan_version and doubled_digest_scan_cursor
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_doubled_digest_bucket_counts');
SELECT __SCHEMA__.drop_all_overloads('wh_repair_doubled_digest_buckets');
SELECT __SCHEMA__.drop_all_overloads('wh_mark_doubled_digest_buckets');
SELECT __SCHEMA__.drop_all_overloads('_wh_stream_is_wholly_live');
DROP TABLE IF EXISTS __SCHEMA__.wh_doubled_digest_buckets;
DROP TABLE IF EXISTS __SCHEMA__.wh_unreturned_removed_events;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key IN ('doubled_digest_scan_version', 'doubled_digest_scan_cursor');
