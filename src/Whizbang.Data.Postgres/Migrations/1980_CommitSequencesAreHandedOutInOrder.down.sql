-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1980_CommitSequencesAreHandedOutInOrder.sql (#3496): each session takes a block of 100 values again (046).
-- Objects: wh_commit_seq

ALTER SEQUENCE __SCHEMA__.wh_commit_seq CACHE 100;
