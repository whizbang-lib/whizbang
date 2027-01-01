-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 2000_ARefusedRewindIsSettledWithItsRows.sql (#3478): drops the function. A release before it does not
-- call it.
-- Objects: wh_settle_refused_rewind
SELECT __SCHEMA__.drop_all_overloads('wh_settle_refused_rewind');
