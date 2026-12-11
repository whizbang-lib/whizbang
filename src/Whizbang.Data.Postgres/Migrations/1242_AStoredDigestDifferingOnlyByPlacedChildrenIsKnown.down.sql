-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1242_AStoredDigestDifferingOnlyByPlacedChildrenIsKnown.sql (#3035): restores 798's
-- _wh_integrity_local_matches_origin, which compares the stored digest as it is, and drops the correction.
-- Objects: wh_placed_child_stored_corrections, _wh_integrity_local_matches_origin
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_local_matches_origin: this service's stored digest of a bucket against an origin digest (#2699).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_local_matches_origin');

-- Whether this service's stored digest of the bucket (p_stream, or every stream of the (tenant, type) when p_stream is the
-- empty id) equals the origin digest given. An origin digest of zero records no event and matches nothing. A SQL
-- function the planner inlines; each branch reads wh_stream_digests through its primary key or its prefix.
-- <docs>resilience/stream-integrity#an-answer-heals-a-gap-already-closed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_AWholeTypeRowWhoseEventsAreStoredHere_IsHealedByAnAnswerThatBringsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_AWholeTypeRowWhoseLocalFoldDiffers_IsStillMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_APerStreamRowComparedOverTheWholeHistory_IsHealedWhenItsFoldMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:LocalMatchesOrigin_AnOriginDigestOfZero_MatchesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_local_matches_origin(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT NOT (p_origin_lo = 0 AND p_origin_hi = 0)
     AND COALESCE(bit_xor(x.lo), 0) = p_origin_lo
     AND COALESCE(bit_xor(x.hi), 0) = p_origin_hi
  FROM (
    SELECT d.digest_lo AS lo, d.digest_hi AS hi
    FROM __SCHEMA__.wh_stream_digests d
    WHERE p_stream_id <> __EMPTY_UUID__::uuid
      AND d.origin_service_id = p_origin_service_id AND d.scope_tenant = p_tenant_scope
      AND d.event_type = p_event_type AND d.stream_id = p_stream_id
    UNION ALL
    SELECT d.digest_lo, d.digest_hi
    FROM __SCHEMA__.wh_stream_digests d
    WHERE p_stream_id = __EMPTY_UUID__::uuid
      AND d.origin_service_id = p_origin_service_id AND d.scope_tenant = p_tenant_scope
      AND d.event_type = p_event_type
  ) x;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_local_matches_origin(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT) IS
'798 (#2699): whether this service''s stored digest of a bucket (one stream, or every stream of the (tenant, type) for the empty stream id) equals the origin digest given; an origin digest of zero matches nothing. Reads only.';

SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_stored_corrections');
