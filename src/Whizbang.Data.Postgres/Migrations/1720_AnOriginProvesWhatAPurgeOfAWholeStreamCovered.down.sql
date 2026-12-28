-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1720_AnOriginProvesWhatAPurgeOfAWholeStreamCovered.sql (#3345): drops the function. The origin then
-- proves no purge, and the events wait for an operator.
-- Objects: wh_origin_purged_events

SELECT __SCHEMA__.drop_all_overloads('wh_origin_purged_events');
