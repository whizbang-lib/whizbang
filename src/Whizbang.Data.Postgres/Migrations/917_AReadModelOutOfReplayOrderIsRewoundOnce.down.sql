-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 917_AReadModelOutOfReplayOrderIsRewoundOnce.sql (#2810, transitional): the catch-up's functions and its
-- progress table go. A rewind it declared stays declared and is carried out as any other.

SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_advance');
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_events');
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_cursors');
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_begin');
DROP TABLE IF EXISTS __SCHEMA__.wh_replay_order_catch_up;
