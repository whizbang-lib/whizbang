-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 798_AGapAlreadyClosedIsHealed.sql (#2699, #2702): the four functions 798 added are dropped. They
-- stored nothing, and 530's wh_integrity_record_bundle_answer, which an older release calls, was left as it was. Rows
-- already healed stay healed.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_heal_absent_buckets');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_heal_type_lanes_through');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_bundle_answer_with_heals');
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_local_matches_origin');
