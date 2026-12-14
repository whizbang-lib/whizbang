-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1352_ACollectiveApplyStampsTheRecordsItReaches.sql: drops the stamps, the model keys, the stamp sequence, the
-- recorded options and fingerprints, the snapshots' stamp mark and the stamping gate. Every apply is legacy afterwards,
-- and a replay folds it by the rule before stamping.

SELECT __SCHEMA__.drop_all_overloads('wh_open_collective_stamping_gate');
SELECT __SCHEMA__.drop_all_overloads('_wh_record_collective_stamping');
SELECT __SCHEMA__.drop_all_overloads('wh_collective_model_key');
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_stamping_in_force');

DROP TABLE IF EXISTS __SCHEMA__.wh_collective_stamps;
DROP TABLE IF EXISTS __SCHEMA__.wh_collective_models;
DROP SEQUENCE IF EXISTS __SCHEMA__.wh_collective_stamp_seq;

DROP INDEX IF EXISTS __SCHEMA__.ix_collective_apply_progress_model_tenant;
DROP INDEX IF EXISTS __SCHEMA__.ux_collective_apply_progress_apply_id;

ALTER TABLE __SCHEMA__.wh_collective_apply_progress
  DROP COLUMN IF EXISTS stamped_through_id,
  DROP COLUMN IF EXISTS stamped,
  DROP COLUMN IF EXISTS stamps,
  DROP COLUMN IF EXISTS setters_fp,
  DROP COLUMN IF EXISTS predicate_fp,
  DROP COLUMN IF EXISTS options_fp,
  DROP COLUMN IF EXISTS options,
  DROP COLUMN IF EXISTS coverage,
  DROP COLUMN IF EXISTS tenant,
  DROP COLUMN IF EXISTS model_key,
  DROP COLUMN IF EXISTS apply_id;

ALTER TABLE __SCHEMA__.wh_perspective_snapshots DROP COLUMN IF EXISTS stamp_mark;

DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_stamping';
