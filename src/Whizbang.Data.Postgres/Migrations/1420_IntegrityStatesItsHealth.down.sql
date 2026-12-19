-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1420_IntegrityStatesItsHealth.sql (#3164), lossy: the health findings, the operator's report and the
-- two writers go, with the two tables they kept. What the tables recorded (why each seal last stopped, the health facts)
-- goes with them; a version before 1420 never reads it.
-- Objects: wh_integrity_health_report, wh_integrity_health_findings, wh_integrity_record_health_fact, wh_integrity_record_seal_stop, wh_integrity_health_facts, wh_integrity_seal_stops
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_report');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_health_findings');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_health_fact');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_seal_stop');

-- RECLAIM: not required: a dropped table returns its storage at once; it holds at most one row per origin and fact.
DROP TABLE IF EXISTS __SCHEMA__.wh_integrity_health_facts;
-- RECLAIM: not required: as above, one row per origin.
DROP TABLE IF EXISTS __SCHEMA__.wh_integrity_seal_stops;
