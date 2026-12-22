-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1578_ASurplusInASealedEpochIsAskedAboutAndWhatTheOriginLostIsReported.sql (#3266): drops the surplus
-- checks, their buckets, the functions that record, ask and answer them, and the origin_lost_positioned_events fact's rows.
-- Nothing else was changed: no event was excluded or moved.
-- Objects: wh_origin_surplus_buckets, wh_origin_surplus_checks, idx_origin_surplus_checks_due, _wh_origin_lost_state,
--          wh_origin_surplus_record, wh_origin_surplus_ask, wh_origin_surplus_answer

SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_answer');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_ask');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_record');
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_lost_state');
DROP INDEX IF EXISTS __SCHEMA__.idx_origin_surplus_checks_due;
DROP TABLE IF EXISTS __SCHEMA__.wh_origin_surplus_checks;
DROP TABLE IF EXISTS __SCHEMA__.wh_origin_surplus_buckets;
DELETE FROM __SCHEMA__.wh_integrity_health_facts WHERE fact = 'origin_lost_positioned_events';
