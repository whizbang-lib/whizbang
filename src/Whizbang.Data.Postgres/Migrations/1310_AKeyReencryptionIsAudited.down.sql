-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1310_AKeyReencryptionIsAudited.sql (#3089): drops the re-encryption audit. The runs' data stays
-- re-encrypted; only their record goes.
-- Objects: wh_subject_key_reencryptions

-- RECLAIM: not required. wh_subject_key_reencryptions holds one small row per run.
DROP TABLE IF EXISTS __SCHEMA__.wh_subject_key_reencryptions;
