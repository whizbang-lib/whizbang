-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1980_CommitSequencesAreHandedOutInOrder.sql
-- Date: 2027-01-01
-- Description: A commit sequence drawn later is always the higher one, whichever session draws it (#3496).
--
--              wh_commit_seq handed each session a private block of 100 values (046). A session that stamped again after
--              another session had stamped went on from the rest of its own block, so an event could be stamped below
--              events stamped before it. The stamper is one instance at a time, but its role moves, and a session returned
--              to a pool keeps its block unless the pool resets it. The coverage audit reads the events above the last
--              position it judged (1981), so an event stamped below that position would never be read.
--
--              The sequence now has a cache of one, as the insert order (197) and the collective stamp order (1352) have.
--              PostgreSQL gives an altered sequence new storage, and a session that finds new storage drops the rest of
--              its block, so no value of a block handed out before this file is stamped after it.
--
--              Cost: about 0.2 microseconds an event. Drawing a value takes 0.5 microseconds instead of 0.3, in a stamp that
--              takes about 68 microseconds an event, and the log written per event does not change (both measured over
--              80,000 events each way, in batches of 1,000). Nothing on the append path draws from this sequence. This
--              statement waits for the stamp in progress, and the next stamp waits for it to commit.
--
--              Idempotent: a sequence that already has a cache of one is not altered again.
--
-- Reversal: reversible (the down file gives the sequence its block of 100 again)
-- Dependencies: 046 (wh_commit_seq)
-- Objects: wh_commit_seq
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DO $$
BEGIN
  IF (SELECT s.seqcache FROM pg_catalog.pg_sequence s WHERE s.seqrelid = '__SCHEMA__.wh_commit_seq'::regclass) <> 1 THEN
    ALTER SEQUENCE __SCHEMA__.wh_commit_seq CACHE 1;
  END IF;
END;
$$;

COMMENT ON SEQUENCE __SCHEMA__.wh_commit_seq IS
  'Supplies the commit sequence the stamper gives each event row. CACHE 1 since 1980 (#3496): a value drawn later is always '
  'higher, whichever session draws it, so a reader that has read up to a position finds every later stamp above it.';
