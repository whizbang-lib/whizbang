-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1051_ARoleStatusReadReadsTheTombstonesOnce.sql (#2935): restores 615's wh_role_assignment_status,
-- which asks _role_lapse_reason per role row, and drops 1051's helper.
-- Objects: wh_role_assignment_status, _role_lapse_reason_given_eviction

SELECT __SCHEMA__.drop_all_overloads('wh_role_assignment_status');

-- <docs>operations/startup/capabilities-and-duties#a-lapse-needs-a-successor</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RoleAssignmentSqlTests.cs:Status_ReportsHeldLapsedAndVacant_WithEpochAndElectionCountAsync</tests>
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
                  ELSE __SCHEMA__._role_lapse_reason(r) END AS lapse,
             __SCHEMA__._role_backend_active(r.duty_backend_pid, r.duty_backend_started_at) AS backend_active
        FROM __SCHEMA__.wh_role_assignments r
    ) a
   ORDER BY a.role
$$;

DROP FUNCTION IF EXISTS __SCHEMA__._role_lapse_reason_given_eviction(__SCHEMA__.wh_role_assignments, BOOLEAN);
