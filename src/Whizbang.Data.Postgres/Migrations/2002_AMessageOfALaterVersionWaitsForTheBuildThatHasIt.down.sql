-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 2002_AMessageOfALaterVersionWaitsForTheBuildThatHasIt.sql (#3375), reversible: the release is dropped, as
-- nothing on an earlier release calls it. Rows it released are ordinary pending rows, and one still held waits for an operator.
-- Objects: wh_release_readable_dead_letters
-- Constants: none.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_release_readable_dead_letters(TEXT, INTEGER, TEXT[], INTEGER[], INTEGER);
