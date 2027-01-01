-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1310_AKeyReencryptionIsAudited.sql
-- Date: 2026-12-12
-- Description: A service keeps an audit record of each eager re-encryption it runs over its own database (#3089).
--
--              After a suspected compromise of a subject key, the key is rotated and every value this service stores
--              under its earlier version (in an event's payload, a read model row or a snapshot) is sealed again under
--              the new version in place, before the earlier version is retired. Each run leaves one record, as an
--              erasure leaves a tombstone, so an auditor reading the service sees that the data was re-encrypted, when,
--              and how much, without asking the key store.
--
--              1. wh_subject_key_reencryptions (new): one row per run, with no personal data: how many subjects the
--                 selector named (never which), the classes and purposes it named (labels), the counts of keys, events,
--                 rows and snapshots re-encrypted, values left unreadable, keys erased during the run, versions
--                 retired, and the times. A dry run writes nothing.
--
--              Rolling deploys: a new table; an earlier release neither reads nor writes it.
--
--              Cost: none on any hot path; a row is written once per run, which an operator starts.
--
-- Reversal: reversible (the down file drops the table; the runs' data stays re-encrypted)
-- Dependencies: none
-- Objects: wh_subject_key_reencryptions

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_subject_key_reencryptions (
  run_id                 UUID        NOT NULL PRIMARY KEY,
  selector_subject_count INTEGER,
  selector_classes       TEXT[],
  selector_purposes      TEXT[],
  keys_reencrypted       INTEGER     NOT NULL,
  events_reencrypted     INTEGER     NOT NULL,
  rows_reencrypted       INTEGER     NOT NULL,
  snapshots_reencrypted  INTEGER     NOT NULL,
  values_unreadable      INTEGER     NOT NULL,
  keys_erased            INTEGER     NOT NULL,
  versions_retired       INTEGER     NOT NULL,
  started_at             TIMESTAMPTZ NOT NULL,
  completed_at           TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_subject_key_reencryptions IS
'1310 (#3089): one audit row per eager re-encryption this service ran over its own events, read model rows and snapshots. No personal data: the selector''s shape (a subject count, never the subjects; class and purpose labels), the counts of what the run did, and the times.';
