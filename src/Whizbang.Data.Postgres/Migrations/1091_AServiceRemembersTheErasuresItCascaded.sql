-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1091_AServiceRemembersTheErasuresItCascaded.sql
-- Date: 2026-12-09
-- Description: A service keeps its own cursor into the subject key store's erasure feed and an audit tombstone of each
--              erasure it cascaded (#2980).
--
--              Erasing a data subject destroys their keys in the shared key store, which appends the erasure to an
--              ordered feed. Every service follows the feed and clears what it holds itself: cached keys, projections
--              that hold a protected member in plaintext, hashed lookups, snapshots, ephemeral rows. A service that was
--              down resumes from its cursor when it starts, so nothing is lost when a notification is missed.
--
--              1. wh_subject_erasure_cursor (new): one row, the last feed sequence this service cascaded. The instance
--                 that cascades holds the row (FOR UPDATE SKIP LOCKED) in an open transaction, so exactly one instance
--                 cascades each erasure and the claim ends with its connection; the tombstone and the cursor's move
--                 commit in that transaction.
--              2. wh_subject_erasure_tombstones (new): one row per erasure cascaded, with no personal data: how many
--                 subjects the selector named (never which), the classes and purposes it named (labels), the counts of
--                 keys, subjects, streams, rebuilds, purged and redacted rows, cleared hashes and redacted snapshots, and the
--                 times. Kept: it is the service's record that the erasure reached it.
--
--              Rolling deploys: new tables only; an instance of an earlier release neither reads nor writes them.
--
--              Cost: the cursor is one row; a tombstone is written once per erasure.
--
-- Reversal: reversible (the down file drops both tables)
-- Dependencies: none
-- Objects: wh_subject_erasure_cursor, wh_subject_erasure_tombstones
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_subject_erasure_cursor (
  id         BOOLEAN     NOT NULL PRIMARY KEY DEFAULT TRUE,
  sequence   BIGINT      NOT NULL DEFAULT 0,
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  CONSTRAINT ck_subject_erasure_cursor_single CHECK (id),
  CONSTRAINT ck_subject_erasure_cursor_sequence CHECK (sequence >= 0)
);

INSERT INTO __SCHEMA__.wh_subject_erasure_cursor (id, sequence) VALUES (TRUE, 0) ON CONFLICT (id) DO NOTHING;

COMMENT ON TABLE __SCHEMA__.wh_subject_erasure_cursor IS
'1091 (#2980): the last sequence of the subject key store''s erasure feed this service has cascaded; one row. The cascading instance holds it FOR UPDATE SKIP LOCKED in an open transaction, which commits the tombstone and the move together.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_subject_erasure_tombstones (
  sequence               BIGINT      NOT NULL PRIMARY KEY,
  selector_subject_count INTEGER,
  selector_classes       TEXT[],
  selector_purposes      TEXT[],
  keys_removed           INTEGER     NOT NULL,
  subjects_removed       INTEGER     NOT NULL,
  streams_located        INTEGER     NOT NULL,
  streams_rebuilt        INTEGER     NOT NULL,
  rows_purged            INTEGER     NOT NULL,
  rows_redacted          INTEGER     NOT NULL,
  hashes_cleared         INTEGER     NOT NULL,
  snapshots_redacted     INTEGER     NOT NULL,
  erased_at              TIMESTAMPTZ NOT NULL,
  cascaded_at            TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_subject_erasure_tombstones IS
'1091 (#2980): one audit row per erasure this service cascaded, keyed by its feed sequence. No personal data: the selector''s shape (a subject count, never the subjects; class and purpose labels), the counts of what the cascade did, and the times.';
