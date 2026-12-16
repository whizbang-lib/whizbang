-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1338_EachLiveInstanceIsCountedByTheIntegrityLevelItAnnounces.sql (#3087): drops the count. The
-- heartbeat's marker is the metadata's, which this migration never changed.
-- Objects: wh_integrity_instances_by_level

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_instances_by_level');
