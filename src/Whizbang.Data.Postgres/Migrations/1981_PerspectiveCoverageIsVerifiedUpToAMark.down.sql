-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1981_PerspectiveCoverageIsVerifiedUpToAMark.sql (#3496): the coverage audit keeps nothing in the database
-- and reads the whole store every time, as before.
-- Objects: wh_perspective_coverage_mark_seq, wh_perspective_coverage_state, wh_perspective_coverage_listed, wh_perspective_coverage_requests, _wh_commit_sequence_holders, _wh_fence_perspective_coverage, _wh_list_perspective_coverage, _wh_request_perspective_coverage_pass, _wh_record_perspective_coverage, wh_open_perspective_coverage, wh_take_perspective_coverage, wh_listed_perspective_coverage, wh_settle_perspective_coverage, wh_record_perspective_coverage_page, wh_perspective_coverage_status

SELECT __SCHEMA__.drop_all_overloads('wh_perspective_coverage_status');
SELECT __SCHEMA__.drop_all_overloads('wh_record_perspective_coverage_page');
SELECT __SCHEMA__.drop_all_overloads('wh_settle_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('wh_listed_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('wh_take_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('wh_open_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('_wh_record_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('_wh_request_perspective_coverage_pass');
SELECT __SCHEMA__.drop_all_overloads('_wh_list_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('_wh_fence_perspective_coverage');
SELECT __SCHEMA__.drop_all_overloads('_wh_commit_sequence_holders');
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_coverage_requests;
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_coverage_listed;
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_coverage_state;
DROP SEQUENCE IF EXISTS __SCHEMA__.wh_perspective_coverage_mark_seq;
