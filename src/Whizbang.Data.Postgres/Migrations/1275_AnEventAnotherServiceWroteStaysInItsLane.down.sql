-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1275_AnEventAnotherServiceWroteStaysInItsLane.sql (#3047): restores 792's
-- wh_restore_proven_written_here, copied verbatim, which returns every named event held under the origin whatever its first
-- hop names. Events 1275 left in place stay where they are.
-- Objects: wh_restore_proven_written_here
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_restore_proven_written_here');
-- <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ReturnsTheNamedRows_WithTheirBookkeeping_AndNoOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WrittenHereProofSqlTests.cs:RestoreProven_ARowUnderAnotherOrigin_OrAlreadyLocal_IsLeftAsync</tests>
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
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id = p_origin_service_id;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;
  PERFORM __SCHEMA__._wh_return_to_local_lane(v_ids, v_streams, v_tenants, v_types, v_from, v_digested);
  RETURN cardinality(v_ids);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_restore_proven_written_here(UUID, UUID[]) IS
  '792 (#2657): returns to the local lane exactly the p_event_ids still stored under p_origin_service_id, the origin '
  'that answered it holds them as received from this service, through _wh_return_to_local_lane (the move and '
  'bookkeeping 599''s walk uses). Nothing else moves. Returns the rows moved.';
