-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1008_TheReapScansReadInBatches.sql (#2916): the scans' cursors go; a scan reads from the floor alone.

DROP TABLE IF EXISTS __SCHEMA__.wh_ephemeral_reap_scan_cursors;
