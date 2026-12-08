-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1111_StandInForTheClaimableCandidates.sql
-- Date: 2026-12-08
-- Description: STAND-IN for _wh_claimable_candidates (#2958), the claim's own row filter, whose definition belongs to the
--              claim redesign's acquisition change. This file exists only so the pull sources (1110) can be built and
--              tested before that definition lands; delete this file and its down file when it does.
--
--              The rows of one queue (0 outbox, 1 inbox, 2 perspective events) the claim could act on, ignoring who
--              owns their partition, at most p_limit of them: pending rows that are unowned and due (scheduled_for
--              NULL or reached), idle-band rows (inbox events and perspective events above priority 399, 167) only when
--              p_idle_admitted, outbox coalesce-pending rows never (115); and pending rows that are due and whose lease
--              ran out (as the acquisitions' expired lanes), the caller's own, or any holder's with p_peer_lapsed_leases. A row held under a live lease is never one.
--
-- Reversal: reversible (the down file drops the stand-in)
-- Dependencies: none
-- Objects: _wh_claimable_candidates

SELECT __SCHEMA__.drop_all_overloads('_wh_claimable_candidates');

-- <docs>fundamentals/work-coordinator/claim-loop#pull-sources</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimableWorkExistsSqlTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_claimable_candidates(
  p_queue SMALLINT,
  p_instance_id UUID,
  p_now TIMESTAMPTZ,
  p_idle_admitted BOOLEAN,
  p_peer_lapsed_leases BOOLEAN,
  p_limit INTEGER
) RETURNS TABLE(partition_number INTEGER, stream_id UUID) AS $$
#variable_conflict use_column
BEGIN
  IF p_queue = 0 THEN
    RETURN QUERY
    SELECT o.partition_number, o.stream_id FROM __SCHEMA__.wh_outbox o
    WHERE o.processed_at IS NULL
      AND o.coalesce_group IS NULL
      AND ((o.instance_id IS NULL AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now))
        OR (o.instance_id IS NOT NULL AND o.lease_expiry < p_now AND (o.scheduled_for IS NULL OR o.scheduled_for <= p_now)
            AND (o.instance_id = p_instance_id OR p_peer_lapsed_leases)))
    LIMIT p_limit;
  ELSIF p_queue = 1 THEN
    RETURN QUERY
    SELECT i.partition_number, i.stream_id FROM __SCHEMA__.wh_inbox_state i
    WHERE i.processed_at IS NULL
      AND (p_idle_admitted OR NOT (i.is_event AND i.priority > 399))
      AND ((i.instance_id IS NULL AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now))
        OR (i.instance_id IS NOT NULL AND i.lease_expiry < p_now AND (i.scheduled_for IS NULL OR i.scheduled_for <= p_now)
            AND (i.instance_id = p_instance_id OR p_peer_lapsed_leases)))
    LIMIT p_limit;
  ELSE
    RETURN QUERY
    SELECT pe.partition_number, pe.stream_id FROM __SCHEMA__.wh_perspective_events pe
    WHERE pe.processed_at IS NULL
      AND (p_idle_admitted OR pe.priority <= 399)
      AND ((pe.instance_id IS NULL AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now))
        OR (pe.instance_id IS NOT NULL AND pe.lease_expiry < p_now AND (pe.scheduled_for IS NULL OR pe.scheduled_for <= p_now)
            AND (pe.instance_id = p_instance_id OR p_peer_lapsed_leases)))
    LIMIT p_limit;
  END IF;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_claimable_candidates(SMALLINT, UUID, TIMESTAMPTZ, BOOLEAN, BOOLEAN, INTEGER) IS
  '1111 STAND-IN (#2958): the claim''s row filter, ownership-blind and bounded: pending rows of one queue that are '
  'unowned and due (idle band only when admitted, no coalesce-pending outbox row), or whose lease ran out (the caller''s, '
  'or any holder''s when asked). Replaced by the claim redesign''s definition.';
