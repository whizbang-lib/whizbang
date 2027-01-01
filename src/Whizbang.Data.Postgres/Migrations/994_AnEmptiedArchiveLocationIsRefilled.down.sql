-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 994_AnEmptiedArchiveLocationIsRefilled.sql (#2899): the reset function goes. Copies it already marked
-- unverified stay so, and the repair step re-copies them as before.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_reset_emptied_archive_location(TEXT, TEXT, TEXT, TEXT, BOOLEAN);
