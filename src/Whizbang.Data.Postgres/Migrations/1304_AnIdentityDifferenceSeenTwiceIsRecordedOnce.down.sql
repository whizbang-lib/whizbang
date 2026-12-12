-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1304_AnIdentityDifferenceSeenTwiceIsRecordedOnce.sql (#3010): drops the function. Rows it marked stay
-- unhealable and lost, and are judged as 1278's.
-- Objects: wh_integrity_record_settled_identity_differences
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_settled_identity_differences');
