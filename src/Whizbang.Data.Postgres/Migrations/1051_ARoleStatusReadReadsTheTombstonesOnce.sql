-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1051_ARoleStatusReadReadsTheTombstonesOnce.sql
-- Date: 2026-12-07
-- Description: One role status read reads the instance tombstones once, not once per role (#2935).
--
--              wh_role_assignment_status (615) judged each role row through _role_lapse_reason, a STABLE SQL function
--              whose first test is an EXISTS on wh_instance_evictions. A function with a sub-select is not inlined, so
--              the eviction table was read once per role row on every status read, and the roles health component read
--              the status on every probe: on a busy fleet the status read and its nested eviction check were the two
--              largest statements by database time.
--
--                _role_lapse_reason_given_eviction  615's _role_lapse_reason with the tombstone test taken as an argument;
--                                                   every other test, and their order, unchanged.
--                wh_role_assignment_status          615's definition copied: the tombstones are read once into a
--                                                   materialized set, and each row's lapse reason is asked with whether
--                                                   its holder is in it. Same signature, same columns, same answers.
--
--              _role_lapse_reason itself is unchanged: the vote and the fence judge one row and keep calling it, and it
--              sits in 615's bootstrap region.
--
--              Rolling deploys: every release reads the status through this function, so old and new instances get
--              the same answers. No caller changes.
--
--              Cost: one read of the tombstone table per status read (it holds one row per instance reaped and not yet
--              purged), against one per role row before. Nothing is written.
--
-- Reversal: reversible (the down file restores 615's wh_role_assignment_status and drops the helper)
-- Dependencies: 615 (_role_lapse_reason, wh_role_assignment_status), 106 (wh_instance_evictions)
-- Objects: _role_lapse_reason_given_eviction, wh_role_assignment_status
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ============================================================================
-- _role_lapse_reason_given_eviction: _role_lapse_reason (615) for a caller
-- that has already read whether the holder is tombstoned (p_evicted), so a
-- read over many rows reads the tombstones once.
--
-- <docs>operations/startup/capabilities-and-duties#a-lapse-needs-a-successor</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleAssignmentStatusEvictionScansSqlTests.cs:OneStatusRead_OverEightHeldRoles_ReadsTheEvictionTableAtMostOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleAssignmentStatusEvictionScansSqlTests.cs:TheStatus_GivesEachRoleTheLapseReasonTheVoteGivesItAsync</tests>
-- ============================================================================
CREATE OR REPLACE FUNCTION __SCHEMA__._role_lapse_reason_given_eviction(p_row __SCHEMA__.wh_role_assignments, p_evicted BOOLEAN)
RETURNS TEXT
LANGUAGE sql
STABLE
AS $$
  SELECT CASE
    WHEN p_evicted THEN 'evicted'
    WHEN NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances s WHERE s.instance_id = p_row.holder_instance_id) THEN 'unregistered'
    WHEN (p_row.lease_expires_at IS NULL OR p_row.lease_expires_at <= now())
         AND NOT __SCHEMA__._role_backend_active(p_row.duty_backend_pid, p_row.duty_backend_started_at)
         AND NOT __SCHEMA__._role_holder_kept_live(p_row, now()) THEN
      -- A nested CASE, so the successor is asked only here, after every cheaper check said the holder is past them.
      CASE
        WHEN __SCHEMA__.wh_instance_is_live(p_row.holder_instance_id)
             AND NOT __SCHEMA__._role_has_successor(p_row.role, p_row.holder_instance_id, p_row.lease, now()) THEN NULL
        ELSE 'lapsed'
      END
    ELSE NULL
  END
$$;

COMMENT ON FUNCTION __SCHEMA__._role_lapse_reason_given_eviction(__SCHEMA__.wh_role_assignments, BOOLEAN) IS
  '1051 (#2935): _role_lapse_reason (615) with the tombstone test passed in, so wh_role_assignment_status reads the '
  'tombstones once per call instead of once per role row.';

-- Same signature and columns as 615's; the guard keeps exactly one overload.
SELECT __SCHEMA__.drop_all_overloads('wh_role_assignment_status');

-- ============================================================================
-- wh_role_assignment_status: one row per role, for health, metrics and the
-- operator (see 184, 615). Reads the tombstones once for the call (1051).
--
-- <docs>operations/startup/capabilities-and-duties#a-lapse-needs-a-successor</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleAssignmentStatusEvictionScansSqlTests.cs:OneStatusRead_OverEightHeldRoles_ReadsTheEvictionTableAtMostOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleAssignmentStatusEvictionScansSqlTests.cs:TheStatus_GivesEachRoleTheLapseReasonTheVoteGivesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleLapseNeedsASuccessorSqlTests.cs:Status_ReportsAStalledSoleHolder_AsHeld_AndStalledWithoutSuccessorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleAssignmentSqlTests.cs:Status_ReportsHeldLapsedAndVacant_WithEpochAndElectionCountAsync</tests>
-- ============================================================================
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_role_assignment_status()
RETURNS TABLE(
  role TEXT,
  state TEXT,
  holder_instance_id UUID,
  epoch BIGINT,
  assigned_at TIMESTAMPTZ,
  renewed_at TIMESTAMPTZ,
  lease_expires_at TIMESTAMPTZ,
  lease_remaining INTERVAL,
  election_count BIGINT,
  void_reason TEXT,
  last_holder_instance_id UUID,
  last_vacated_at TIMESTAMPTZ,
  last_vacated_reason TEXT,
  pending_work BIGINT,
  drain_requested_at TIMESTAMPTZ,
  duty_backend_active BOOLEAN,
  stalled_without_successor BOOLEAN
)
LANGUAGE sql
STABLE
AS $$
  -- 1051 (#2935): the tombstones are read once for the call, not once per role row.
  WITH evicted AS MATERIALIZED (
    SELECT e.instance_id FROM __SCHEMA__.wh_instance_evictions e
  )
  SELECT a.role,
         CASE
           WHEN a.holder_instance_id IS NULL THEN 'vacant'
           WHEN a.lapse IS NULL THEN 'held'
           ELSE 'lapsed'
         END,
         a.holder_instance_id,
         a.epoch,
         a.assigned_at,
         a.renewed_at,
         a.lease_expires_at,
         CASE WHEN a.holder_instance_id IS NULL OR a.lapse IS NOT NULL THEN NULL
              ELSE a.lease_expires_at - now() END,
         a.election_count,
         a.lapse,
         a.last_holder_instance_id,
         a.last_vacated_at,
         a.last_vacated_reason,
         (SELECT count(*) FROM __SCHEMA__.wh_role_pending_work w WHERE w.role = a.role),
         a.drain_requested_at,
         a.backend_active,
         -- Held, and past everything that keeps a holder but the missing successor.
         a.holder_instance_id IS NOT NULL
           AND a.lapse IS NULL
           AND (a.lease_expires_at IS NULL OR a.lease_expires_at <= now())
           AND NOT a.backend_active
           AND NOT __SCHEMA__._role_holder_kept_live(a.r, now())
    FROM (
      SELECT r.*,
             r AS r,
             CASE WHEN r.holder_instance_id IS NULL THEN NULL
                  ELSE __SCHEMA__._role_lapse_reason_given_eviction(
                    r, EXISTS (SELECT 1 FROM evicted e WHERE e.instance_id = r.holder_instance_id)) END AS lapse,
             __SCHEMA__._role_backend_active(r.duty_backend_pid, r.duty_backend_started_at) AS backend_active
        FROM __SCHEMA__.wh_role_assignments r
    ) a
   ORDER BY a.role
$$;
