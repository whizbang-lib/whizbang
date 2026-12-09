-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1177_AnErasuresTombstoneRecordsWhyItRan.sql
-- Date: 2026-12-09
-- Description: A service's audit tombstone of an erasure records why the erasure ran (#3009).
--
--              An erasure is asked for directly, fired by a schedule, or swept by a retention policy. The subject key
--              store records which in its erasure feed, and every service that cascades the erasure copies it into the
--              tombstone it writes, so an auditor reading one service's record sees that a subject's data went because a
--              retention period passed, or because a scheduled erasure came due, without asking the key store.
--
--              1. wh_subject_erasure_tombstones.origin (new column): 'on_demand', 'scheduled' or 'retention'. It is a
--                 label, never personal data. NOT NULL with the default 'on_demand': that is what every erasure was
--                 before schedules and retention existed, so the rows already written read correctly.
--
--              Rolling deploys: an earlier release writes tombstones without naming the column and gets the default,
--              which is the only origin an earlier release can cause. Adding a column with a constant default rewrites
--              nothing.
--
--              Cost: none on any hot path; a tombstone is written once per erasure.
--
-- Reversal: lossy (the down file drops the column; the erasures stay recorded, without why they ran)
-- Dependencies: 1176 (wh_subject_erasure_tombstones)
-- Objects: wh_subject_erasure_tombstones

ALTER TABLE __SCHEMA__.wh_subject_erasure_tombstones ADD COLUMN IF NOT EXISTS origin TEXT NOT NULL DEFAULT 'on_demand';

COMMENT ON COLUMN __SCHEMA__.wh_subject_erasure_tombstones.origin IS
  '1177 (#3009): why the erasure ran, as the key store''s erasure feed recorded it: on_demand, scheduled or retention. A label, never personal data; on_demand for a row written before origins were recorded.';
