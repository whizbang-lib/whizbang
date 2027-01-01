-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1950_ASqueezedTablesIndexesAreChecked.sql (#3442): the record of the checked indexes and of the tables
-- no longer squeezed goes. An earlier release reads neither.

DROP TABLE IF EXISTS __SCHEMA__.wh_squeeze_stops;
DROP TABLE IF EXISTS __SCHEMA__.wh_index_checks;
