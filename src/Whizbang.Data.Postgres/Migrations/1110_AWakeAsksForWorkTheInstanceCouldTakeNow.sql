-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1110_AWakeAsksForWorkTheInstanceCouldTakeNow.sql
-- Date: 2026-12-08
-- Description: One answer to "is there work this instance could take now?" (#2958), asked by the pull sources that
--              back up the doorbell.
--
--              Each pull source asked whether any unprocessed row sat on a stream the ledger assigns to the instance.
--              That counted rows the instance already holds under a live lease, which every claim re-offers anyway,
--              and rows not due for days (a saga timer), so on a service holding either the source was true on every
--              tick: a permanent "new work" wake that also cut the claim loop's spacing nap. With ownership by map it
--              missed the opposite way: a stored row names no owner in the ledger (567), so new work in the
--              instance's own partitions was invisible to it. The perspective source asked whether any event anywhere
--              was unowned or expired, so every instance woke for every other instance's work.
--
--              wh_claimable_work_exists answers for one queue (0 outbox, 1 inbox, 2 perspective events):
--                * an unowned pending row that is due (scheduled_for NULL or reached): with ownership by map, in a
--                  partition the instance owns (wh_i_own); otherwise on a stream no other live instance holds
--                  under a live ledger lease (the acquisition's others_live: a dead or lapsed ledger owner holds
--                  nothing). This may answer yes where the acquisition takes nothing (the partition is another
--                  instance's share, or an earlier row blocks the stream); it never answers no where the
--                  acquisition would take a row: an extra wake costs one claim, a missed one costs latency. The outbox skips coalesce-pending rows (115). Idle-band rows (167: inbox events and
--                  perspective events above priority 399) count only when the band is admitted: p_idle_admitted, or,
--                  when it is NULL, the band's time bound (its oldest row the instance may take has waited 30 minutes,
--                  the claim's default trickle bound);
--                * a pending row of the instance's own whose lease ran out (the claim takes it again, or renews it,
--                  462); with ownership by map only in a partition it still owns;
--                * with p_peer_lapsed_leases, also another holder's lapsed lease: in a partition the instance owns
--                  with ownership by map, anywhere otherwise. The claim's acquisitions take those today; the pull
--                  sources leave them to the release paths and the claim's own cadence (D4).
--              A row the instance holds under a live lease is never counted.
--
--              The rows are found by _wh_claimable_candidates (the claim's own row filter: pending, due, idle-band
--              rows only when admitted, unowned or lapsed, ownership-blind, bounded); this function decides whether
--              any of those same rows is the instance's to take. It examines at most 500 candidates and answers yes
--              when that many were examined without one of its own, so a peer's backlog never makes a tick expensive:
--              a bounded answer may be broader than the claim, never narrower. It is asked once per pull tick (5 to 60
--              seconds) and writes nothing.
--
-- Reversal: reversible (the down file drops the helper)
-- Dependencies: 565 (wh_i_own, wh_partition_ownership_by_map), 317 (wh_instance_liveness), 1016 (_wh_claim_idle_oldest),
--               1120 (_wh_claimable_candidates, the claim's row filter; created after this file, resolved when called)
-- Objects: wh_claimable_work_exists

SELECT __SCHEMA__.drop_all_overloads('wh_claimable_work_exists');

-- <docs>fundamentals/work-coordinator/claim-loop#pull-sources</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs:Outbox_OnlyRowsTheInstanceHolds_DoesNotRaiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs:Outbox_OnlyRowsNotYetDue_DoesNotRaiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs:Inbox_OnlyIdleBandEventsWhileTheBandIsWithheld_DoesNotRaiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs:Perspective_InMapMode_AnUnownedEventInAPeersPartition_DoesNotRaiseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs:Outbox_AnUnownedRowOnTheStreamOfADeadOwner_RaisesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PgWorkAvailablePollSourceClaimableWorkTests.cs:Inbox_AnUnownedRowOnAStreamWhoseLedgerLeaseRanOut_RaisesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimableWorkExistsSqlTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_claimable_work_exists(
  p_queue SMALLINT,
  p_instance_id UUID,
  p_now TIMESTAMPTZ,
  p_idle_admitted BOOLEAN DEFAULT NULL,
  p_peer_lapsed_leases BOOLEAN DEFAULT FALSE
) RETURNS BOOLEAN AS $$
DECLARE
  -- Candidates examined for one that is the instance's before the answer is taken as yes.
  c_window CONSTANT INTEGER := 500;
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 167: the idle band is admitted by the caller, or, unsaid, by its time bound alone (the claim's default trickle
  -- bound), since a caller outside the claim cannot know whether the service reads settled. The outbox has no idle band.
  v_idle BOOLEAN := CASE
    WHEN p_idle_admitted IS NOT NULL THEN p_idle_admitted
    WHEN p_queue = 0 THEN TRUE
    ELSE COALESCE(__SCHEMA__._wh_claim_idle_oldest(p_instance_id, p_now) >= INTERVAL '30 minutes', FALSE)
  END;
  v_examined INTEGER;
  v_found BOOLEAN;
BEGIN
  -- Ownership, decided on the candidates themselves. By map: the partition's owner (wh_i_own; work without a partition
  -- is anyone's). Otherwise: a stream no other LIVE instance holds under a LIVE ledger lease, the acquisition's
  -- others_live (a dead or lapsed ledger owner holds nothing). Liveness is judged without the alive-lock, which can only
  -- call a live direct instance dead: broader, never narrower.
  SELECT count(*)::INTEGER,
         COALESCE(bool_or(CASE WHEN v_map
           THEN __SCHEMA__.wh_i_own(c.partition_number, p_instance_id) IS NOT NULL
           ELSE NOT EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_active_streams s
             JOIN __SCHEMA__.wh_service_instances si ON si.instance_id = s.assigned_instance_id
             WHERE s.stream_id = c.stream_id
               AND s.assigned_instance_id <> p_instance_id
               AND s.lease_expiry > p_now
               AND __SCHEMA__.wh_instance_liveness(si, FALSE))
         END), FALSE)
  INTO v_examined, v_found
  FROM __SCHEMA__._wh_claimable_candidates(p_queue, p_instance_id, p_now, v_idle, p_peer_lapsed_leases, c_window) c;
  RETURN v_found OR v_examined >= c_window;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_claimable_work_exists(SMALLINT, UUID, TIMESTAMPTZ, BOOLEAN, BOOLEAN) IS
  '1110 (#2958): whether p_instance_id could take work of one queue now (0 outbox, 1 inbox, 2 perspective events). The '
  'claim''s row filter (_wh_claimable_candidates: pending, due, idle-band rows only when admitted, unowned or lapsed) '
  'finds the rows; this decides ownership on those same rows: by map, the partition''s owner (wh_i_own); otherwise a '
  'stream no other live instance holds under a live ledger lease. p_idle_admitted NULL admits the idle band by its '
  '30-minute trickle bound; p_peer_lapsed_leases also counts another holder''s lapsed lease. At most 500 candidates are '
  'examined, then yes. Asked by the work-available pull sources; writes nothing.';
