-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 931_EachServiceKeepsAConsumerDirectory.sql (#2847): the consumer directory's functions and tables are
-- dropped. A version before 931 takes no part in the handshake and does not stamp, so nothing it runs reads them.
-- Lossy: the heard entries and the service's own set are gone; a later start of a release with 931 re-registers each
-- instance's keep set, and the next handshake rebuilds the directory (until then its publishers broadcast).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_retire_consumer_directory_entry(TEXT);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_load_consumer_directory();
DROP FUNCTION IF EXISTS __SCHEMA__.wh_note_consumer_directory_heard(TEXT, TEXT, TEXT, INTEGER);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_record_consumer_directory_entry(TEXT, TEXT, BIGINT, TEXT, INTEGER, TEXT[], TEXT[], BOOLEAN);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_read_keep_set_members(TEXT);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_build_service_keep_set(TEXT, INTERVAL);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_register_keep_set(UUID, TEXT, TEXT, TEXT[], TEXT[], INTEGER);
DROP TABLE IF EXISTS __SCHEMA__.wh_consumer_directory;
DROP TABLE IF EXISTS __SCHEMA__.wh_keep_set_members;
DROP TABLE IF EXISTS __SCHEMA__.wh_service_keep_sets;
DROP TABLE IF EXISTS __SCHEMA__.wh_instance_keep_sets;
DROP TABLE IF EXISTS __SCHEMA__.wh_keep_sets;
