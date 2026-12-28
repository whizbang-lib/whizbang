-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1780_AKeptPerspectiveTableHasATimeLimit.sql: the record goes, the kept tables stay. A release before it keeps
-- them until the next rebuild of their perspective, as it did.
-- Objects: wh_kept_perspective_tables
DROP TABLE IF EXISTS __SCHEMA__.wh_kept_perspective_tables;
