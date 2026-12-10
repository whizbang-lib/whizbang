-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1177_AnErasuresTombstoneRecordsWhyItRan.sql (#3009): drops the tombstone's origin column. The
-- erasures stay recorded, without why they ran; a release that records origins again starts from the next erasure.
-- Objects: wh_subject_erasure_tombstones

-- RECLAIM: not required. wh_subject_erasure_tombstones holds one small row per erasure, so the dropped bytes are negligible.
ALTER TABLE __SCHEMA__.wh_subject_erasure_tombstones DROP COLUMN IF EXISTS origin;
