-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1830_TheStreamsPastTheirPolicyAreCounted.sql: drops the function. A release before it does not call it.
SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_backlog');
