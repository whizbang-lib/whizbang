-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1362_AForcedCollectiveLossIsReportedByTheReplay.sql (#3028 D8), reversible: the function, the index
-- and the column go; the loss report keeps its rows.
-- Objects: wh_collective_retention_losses.replay_reported_at, ix_collective_retention_losses_apply,
--          wh_report_forced_collective_losses
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_report_forced_collective_losses(BIGINT[]);
DROP INDEX IF EXISTS __SCHEMA__.ix_collective_retention_losses_apply;
-- RECLAIM: not required: wh_collective_retention_losses holds a row per forced loss, a handful at most.
ALTER TABLE __SCHEMA__.wh_collective_retention_losses DROP COLUMN IF EXISTS replay_reported_at;
