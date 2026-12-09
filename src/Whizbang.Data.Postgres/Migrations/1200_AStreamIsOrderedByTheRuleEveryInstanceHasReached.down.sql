-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1200_AStreamIsOrderedByTheRuleEveryInstanceHasReached.sql (#2994): drops the stream order gate and
-- its latch, so every path reads rule 1 again. Run after the down files of the migrations that read the switch.
-- Objects: _wh_stream_order_version_first, wh_stream_order_rule, wh_open_stream_order_gate

SELECT __SCHEMA__.drop_all_overloads('wh_open_stream_order_gate');
SELECT __SCHEMA__.drop_all_overloads('wh_stream_order_rule');
SELECT __SCHEMA__.drop_all_overloads('_wh_stream_order_version_first');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'stream_order_rule';
