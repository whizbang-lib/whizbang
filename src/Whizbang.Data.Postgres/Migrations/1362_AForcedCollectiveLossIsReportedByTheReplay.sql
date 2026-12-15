-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1362_AForcedCollectiveLossIsReportedByTheReplay.sql
-- Date: 2026-12-15
-- Description: A replay that meets a stamped collective whose stream an operator purged anyway
--              (StreamPurgeRequest.ForceCollectiveLoss, #3028 D8) handles it as a lost legacy collective (#3031, the
--              owner's decision 2 of 2026-12-14): it leaves the collective out, records the loss naming it, alerts once per
--              collective and counts it, and a rebuild reports CompletedWithRecordedLosses. The forced purge wrote the loss
--              report; the first replay that meets the loss marks it reported, so only that replay alerts and counts.
--
--                wh_collective_retention_losses.replay_reported_at   (new column) when a replay first reported the loss
--                ix_collective_retention_losses_apply   (new) the loss report by apply
--                wh_report_forced_collective_losses   the forced losses among the given applies, each with whether this
--                                 call reported it first
--
--              Cost: nothing on a write path; a replay asks only when a stamp names a collective it cannot read.
--
-- Reversal: reversible (the down file drops the function, the index and the column).
-- Dependencies: 1360 (wh_collective_retention_losses)
-- Objects: wh_collective_retention_losses.replay_reported_at, ix_collective_retention_losses_apply,
--          wh_report_forced_collective_losses
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

ALTER TABLE __SCHEMA__.wh_collective_retention_losses
  ADD COLUMN IF NOT EXISTS replay_reported_at TIMESTAMPTZ;

CREATE INDEX IF NOT EXISTS ix_collective_retention_losses_apply
  ON __SCHEMA__.wh_collective_retention_losses (apply_id);

SELECT __SCHEMA__.drop_all_overloads('wh_report_forced_collective_losses');

-- The applies among p_apply_ids whose collective's stream a forced purge took (the loss report), one row each: the
-- collective, the handler and the tenant the report names, and whether this call reported the loss first. The first
-- caller marks replay_reported_at, under the report row's lock, so one replay in the fleet alerts and counts each loss.
-- <docs>fundamentals/messaging/collective-events#forcing-a-purge</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectivePayloadLossTests.cs:AStampedCollectiveWhoseStreamWasForcedAway_IsLeftOut_RecordedOnceNamingIt_AlertedAndCounted_AndTheRebuildReportsItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_report_forced_collective_losses(p_apply_ids BIGINT[])
RETURNS TABLE(
  apply_id BIGINT,
  collective_id UUID,
  entry_key TEXT,
  tenant TEXT,
  reported_now BOOLEAN
) AS $$
  WITH lost AS (
    SELECT DISTINCT ON (l.apply_id) l.loss_id, l.apply_id, l.collective_id, l.entry_key, l.tenant
    FROM __SCHEMA__.wh_collective_retention_losses l
    WHERE l.apply_id = ANY(p_apply_ids)
    ORDER BY l.apply_id, l.loss_id
  ), marked AS (
    UPDATE __SCHEMA__.wh_collective_retention_losses r
    SET replay_reported_at = NOW()
    FROM lost
    WHERE r.loss_id = lost.loss_id AND r.replay_reported_at IS NULL
    RETURNING r.apply_id
  )
  SELECT lost.apply_id, lost.collective_id, lost.entry_key, lost.tenant,
         EXISTS (SELECT 1 FROM marked m WHERE m.apply_id = lost.apply_id)
  FROM lost
  ORDER BY lost.apply_id;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_report_forced_collective_losses(BIGINT[]) IS
  'Issue #3028 D8 (P5): the forced collective losses among the given applies, marking each reported by its first replay.';
