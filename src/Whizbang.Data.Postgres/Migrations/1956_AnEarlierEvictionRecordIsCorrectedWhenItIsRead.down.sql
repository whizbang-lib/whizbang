-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1956_AnEarlierEvictionRecordIsCorrectedWhenItIsRead.sql (#3444): the correction goes. Records already
-- corrected stay: each names an event the evicted row had folded.
-- Objects: _wh_correct_eviction_records

SELECT __SCHEMA__.drop_all_overloads('_wh_correct_eviction_records');
