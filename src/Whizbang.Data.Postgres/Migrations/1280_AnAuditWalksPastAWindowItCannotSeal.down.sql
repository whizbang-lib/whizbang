-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1280_AnAuditWalksPastAWindowItCannotSeal.sql (#3051): drops the keep, the walk's start and its
-- cursor, and the two cursor columns. A walk then starts from the seal on every audit; the ranges already kept stay in
-- 1251's columns, for an advance to take.
-- Objects: wh_integrity_seals, wh_integrity_keep_verified, wh_integrity_walk_from, wh_integrity_walk_stopped
-- Constants: none.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_keep_verified');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_walk_from');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_walk_stopped');

-- RECLAIM: not required: wh_integrity_seals holds one row per origin this service audits.
ALTER TABLE __SCHEMA__.wh_integrity_seals DROP COLUMN IF EXISTS walk_resume_from;
-- RECLAIM: not required: wh_integrity_seals holds one row per origin this service audits.
ALTER TABLE __SCHEMA__.wh_integrity_seals DROP COLUMN IF EXISTS walk_resume_generation;
