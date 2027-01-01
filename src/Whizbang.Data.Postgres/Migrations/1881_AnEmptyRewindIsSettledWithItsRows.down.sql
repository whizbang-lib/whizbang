-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1881_AnEmptyRewindIsSettledWithItsRows.sql (#3464): drops the function. A release before it does not
-- call it.
-- Objects: wh_settle_empty_rewind
SELECT __SCHEMA__.drop_all_overloads('wh_settle_empty_rewind');
