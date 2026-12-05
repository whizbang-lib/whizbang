-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 931_EachServiceKeepsAConsumerDirectory.sql (#2847): the consumer directory's functions and tables are
-- dropped. A version before 931 neither advertises nor stamps, so nothing it runs reads them. Lossy: the heard entries
-- and the fleet keep set are gone; a later start of a release with 931 re-registers each instance's keep set, and the
-- next advertisements rebuild the directory (until then its publishers broadcast).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_retire_silent_consumer_directory_entries(INTERVAL);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_retire_consumer_directory_entry(TEXT);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_load_consumer_directory();
DROP FUNCTION IF EXISTS __SCHEMA__.wh_record_consumer_directory_advertisement(TEXT, BIGINT, INTEGER, TEXT[], TEXT[], TEXT[], JSONB, BOOLEAN);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_read_keep_set_members(TEXT);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_claim_keep_set_advertisement(TEXT, INTERVAL, INTERVAL, BOOLEAN);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_register_keep_set(UUID, TEXT, TEXT, TEXT[], TEXT[], INTEGER);
DROP TABLE IF EXISTS __SCHEMA__.wh_consumer_directory;
DROP TABLE IF EXISTS __SCHEMA__.wh_keep_set_members;
DROP TABLE IF EXISTS __SCHEMA__.wh_keep_set_advertisers;
DROP TABLE IF EXISTS __SCHEMA__.wh_instance_keep_sets;
DROP TABLE IF EXISTS __SCHEMA__.wh_keep_sets;
