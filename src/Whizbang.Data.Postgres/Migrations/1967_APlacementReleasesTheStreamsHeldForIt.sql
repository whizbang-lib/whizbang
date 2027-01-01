-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1967_APlacementReleasesTheStreamsHeldForIt.sql
-- Date: 2026-12-31
-- Description: A stream whose cut waits for a position is due at once when verification places its event, and the streams
--              held for an event placed before this release are due after the upgrade (#3416).
--
--              A filled position makes the stream it held due at the time it was first held (801), instead of leaving it to
--              its backoff. A verified placement settles the same wait since 1966, so it does the same.
--
--              _wh_release_cuts_held_for_placement   (new) makes the given streams due at the time they were first held,
--                       those only whose cut waits for a position. Their rows are locked in stream order.
--              wh_verified_placements_release_cuts_trg   (new) calls it for the streams of every placement made, whichever
--                       function makes it: the settled ask, the window, the held-subset search, a restore.
--              The last statement calls it once for the streams already held.
--
--              That statement needs no wh_settings marker: it moves only the due time of a stream still recorded as held for
--              a position, and run again it finds the stream released, cut, or recorded as waiting for something else.
--
--              Cost: one statement per batch of placements, a read of the few held cuts by primary key. Nothing on the
--              emit, claim, inbox or apply path.
--
--              Rolling deploys: an instance of an earlier release places through the same table, so its placements release
--              too.
--
-- Reversal: reversible (the down file drops the trigger and both functions; a stream made due stays due)
-- Dependencies: 1177 (wh_verified_placements), 801 (position_origin_service_id), 1966
-- Objects: _wh_release_cuts_held_for_placement, _wh_release_cuts_held_for_placed, wh_verified_placements_release_cuts_trg
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_release_cuts_held_for_placement');
-- Makes each stream given whose cut waits for a position due at the time it was first held, so the next run of the
-- end-of-life step retries it instead of waiting out its backoff. Returns the streams made due.
-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:APlacement_MakesTheStreamHeldForItDue_AndLeavesTheOthersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:AStreamHeldBeforeTheUpgrade_IsDueAfterIt_WithNoOperator_AndIsCutAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:AnEventPlacedByVerification_IsArchivedInItsEpoch_AndRestoredIntoItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_release_cuts_held_for_placement(p_stream_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_released INTEGER;
BEGIN
  WITH held AS MATERIALIZED (
    SELECT l.stream_id, c.since
    FROM __SCHEMA__.wh_integrity_cuts_awaiting_seal c
    JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = c.stream_id
    WHERE c.stream_id = ANY(p_stream_ids)
      AND c.position_origin_service_id IS NOT NULL
      AND l.disposition_due_at > c.since
    ORDER BY l.stream_id
    FOR UPDATE OF l
  )
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET disposition_due_at = h.since
  FROM held h
  WHERE l.stream_id = h.stream_id;
  GET DIAGNOSTICS v_released = ROW_COUNT;
  RETURN v_released;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_release_cuts_held_for_placement(UUID[]) IS
  'Internal (1967, #3416): makes each of these streams whose cut waits for a position due at the time it was first held, as a filled position does (801). Returns the streams made due.';

-- <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Cut.cs:APlacement_MakesTheStreamHeldForItDue_AndLeavesTheOthersAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:AnEventPlacedByVerification_IsArchivedInItsEpoch_AndRestoredIntoItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_release_cuts_held_for_placed() RETURNS TRIGGER AS $$
BEGIN
  PERFORM __SCHEMA__._wh_release_cuts_held_for_placement(ARRAY(SELECT DISTINCT p.stream_id FROM placed p));
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_release_cuts_held_for_placed() IS
  'Internal (1967, #3416): the statement trigger on wh_verified_placements that makes the streams of the placements just made due, when their cuts waited for a position.';

DROP TRIGGER IF EXISTS wh_verified_placements_release_cuts_trg ON __SCHEMA__.wh_verified_placements;
CREATE TRIGGER wh_verified_placements_release_cuts_trg
  AFTER INSERT ON __SCHEMA__.wh_verified_placements
  REFERENCING NEW TABLE AS placed
  FOR EACH STATEMENT
  EXECUTE FUNCTION __SCHEMA__._wh_release_cuts_held_for_placed();

-- The streams held for an event placed before this release.
SELECT __SCHEMA__._wh_release_cuts_held_for_placement(ARRAY(SELECT DISTINCT p.stream_id FROM __SCHEMA__.wh_verified_placements p));
