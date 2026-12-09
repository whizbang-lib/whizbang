-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1091_AServiceRemembersTheErasuresItCascaded.sql (#2980): drops the erasure cursor and the tombstones.
-- A release without them follows no erasure feed; the key destroy still erases the data everywhere, and a release that
-- follows the feed again cascades every erasure from the start, each step being idempotent.
-- Objects: wh_subject_erasure_cursor, wh_subject_erasure_tombstones

DROP TABLE IF EXISTS __SCHEMA__.wh_subject_erasure_tombstones;
DROP TABLE IF EXISTS __SCHEMA__.wh_subject_erasure_cursor;
