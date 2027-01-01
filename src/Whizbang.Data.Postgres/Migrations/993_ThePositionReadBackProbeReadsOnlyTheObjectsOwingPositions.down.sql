-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 993_ThePositionReadBackProbeReadsOnlyTheObjectsOwingPositions.sql (#2893): the probe's index goes; the
-- probe reads 908's walk index again.

DROP INDEX IF EXISTS __SCHEMA__.idx_archive_manifest_positions_owed;
