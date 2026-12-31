-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1882_RewindsWithNothingToReplayAreSettled.sql (#3464): drops the repair and its setting. The cursors it
-- settled stay settled: each was a rewind that could apply nothing.
-- Objects: _wh_settle_rewinds_with_nothing_to_replay
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).
SELECT __SCHEMA__.drop_all_overloads('_wh_settle_rewinds_with_nothing_to_replay');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'empty_rewinds_settled';
