-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1317_AnOriginTheFillCannotAskIsNotCountedAsAsked.sql (#3084): the two new functions go; 1206's
-- wh_origin_version_ask was never changed.
-- Objects: wh_origin_version_ask_among, wh_origin_version_unaskable
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_unaskable');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_ask_among');
