-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1275_AnEventAnotherServiceWroteStaysInItsLane.sql
-- Date: 2026-12-10
-- Description: The lane return never takes for this service's own an event whose first hop names another known service
--              (#3047).
--
--              792 (#2657) and 1036 (#2943) return to the local lane events held under an origin that the origin holds
--              as received from this service: named by the origin (wh_integrity_held_as_received_from), or folding to the
--              bucket it keeps under this service's lane (wh_integrity_restore_written_here_by_lane). Both end in
--              wh_restore_proven_written_here. The proof assumed that an event the origin holds under this service's lane
--              was written here. It is not always so: a release before #2032 answered a repair with every event it held
--              of a stream, its own and those it had only received, all named as its own. A consumer that held the
--              origin's events under ids the origin never wrote as its own (a composite's children under the ids a
--              receiver derived before #2266) shipped them back that way, and the origin stored them under the
--              consumer's lane. The consumer's lane return then took the origin's own events for its own: it moved them
--              into its local lane, beside their siblings held under the origin, inside epochs it had sealed. Each move
--              refolded those epochs and recorded a rewrite of the consumer's own history, one type per answer, so its
--              consumers re-verified from far below the head.
--
--              The event records who wrote it: its first hop, read wherever it is kept (_wh_first_hop_known_origin: the
--              row, its route, its staged form; a fan-out child's only when it was caused by the composite it derives
--              from). An event whose first hop names a known service other than this one was written there, whatever
--              lane another store keeps it in: the return now leaves it where it is. An event whose first hop names this
--              service, or no known service, is returned as before.
--
--              Cost: one primary-key probe of the event's body per named event, on the lane return's path only (a
--              re-check's answer, a few events). Not on the emit, claim or inbox paths.
--
--              Rolling deploy: the function keeps its name, arity and result, so a release before this one calling it
--              moves only what this one would.
--
--              Number 1275: 1275 to 1279 are this change's.
--
-- Reversal: reversible (the down file restores 792's wh_restore_proven_written_here; events left in place stay where they
--           are)
-- Dependencies: 792 (wh_restore_proven_written_here, copied with the delta above; _wh_return_to_local_lane), 985
--               (_wh_first_hop_known_origin)
-- Objects: wh_restore_proven_written_here
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- 792's definition whole, with the delta: an event whose first hop names a known service other than this one stays.
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <docs>resilience/stream-integrity#another-services-events-are-never-taken-for-this-ones</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ReturnsTheNamedRows_WithTheirBookkeeping_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ARowUnderAnotherOrigin_OrAlreadyLocal_IsLeftAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.cs:RestoreProven_AnEventWhoseFirstHopNamesTheOrigin_StaysUnderItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceLaneSplitRealShapeTests.cs:CopiesOfTheOriginsEvents_ItHoldsUnderTheConsumersLane_StayUnderTheOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_restore_proven_written_here(
  p_origin_service_id UUID,
  p_event_ids UUID[]
) RETURNS INTEGER AS $$
DECLARE
  v_local_service_id UUID;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_digested BOOLEAN[];
BEGIN
  -- The emit chain's normalization (087): the local service and the empty id are already "locally originated".
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;
  IF p_origin_service_id IS NULL OR p_origin_service_id = __EMPTY_UUID__::uuid
     OR p_origin_service_id IS NOT DISTINCT FROM v_local_service_id THEN
    RETURN 0;
  END IF;

  SELECT array_agg(es.event_id), array_agg(es.stream_id), array_agg(COALESCE(es.scope ->> 't', '')),
         array_agg(es.event_type), array_agg(es.origin_service_id), array_agg(__DIGEST_ELIGIBLE_V2__(es))
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_digested
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_origin_service_id
    -- 1275 (#3047): the service its first hop names wrote it; the other store's lane does not make it this one's.
    AND COALESCE(__SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags, es.origin_service_id),
                 v_local_service_id) IS NOT DISTINCT FROM v_local_service_id;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;
  PERFORM __SCHEMA__._wh_return_to_local_lane(v_ids, v_streams, v_tenants, v_types, v_from, v_digested);
  RETURN cardinality(v_ids);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_restore_proven_written_here(UUID, UUID[]) IS
  '1275 (#3047): never an event whose first hop names a known service other than this one; that service wrote it. 792 '
  '(#2657): returns to the local lane exactly the p_event_ids still stored under p_origin_service_id, the origin that '
  'answered it holds them as received from this service, through _wh_return_to_local_lane (the move and bookkeeping 599''s '
  'walk uses). Nothing else moves. Returns the rows moved.';
