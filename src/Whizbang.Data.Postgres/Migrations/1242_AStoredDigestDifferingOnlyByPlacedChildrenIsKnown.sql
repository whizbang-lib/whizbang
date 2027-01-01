-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1242_AStoredDigestDifferingOnlyByPlacedChildrenIsKnown.sql
-- Date: 2026-12-10
-- Description: A stored per-stream digest that differs from its origin's only by composite children placed by
--              correspondence is a known difference, explained by the recorded placements, and the stored-digest heal
--              closes it (#3035).
--
--              Since 1192 (#2991) a placed child's windows fold under its origin's id, but the stored per-stream digest
--              (wh_stream_digests) still folds the legacy id it is held under: it is kept by every writer on the emit and
--              inbox paths, and is never rewritten. The paths that read it (the table-level manifest an older peer asks
--              for, and the stored-digest heal of #2722 and #2742) reported such a stream on every pass and never closed its
--              ledger rows. The digest is not re-keyed and no writer changes (the owner's choice on #3035): the readers name
--              the difference instead, exactly.
--
--                the correction wh_placed_child_stored_corrections (new): per bucket (by stream, or per (tenant, type) under
--                               the empty stream), the XOR that turns each recorded child's four lanes in the stored
--                               digest from its legacy id into its origin's id, count unchanged: a child still stored at
--                               its answered position, counting no superseding key and digest-eligible, and a child a cut
--                               removed and carried (no row, bucket recorded by 1240, no exclusion mark). The comparison
--                               of a table-level manifest reads it for the buckets that differ (C#,
--                               IntegrityPlacementExplanation); the heal below reads it.
--                the heal       _wh_integrity_local_matches_origin (798, read by every ledger heal that compares the stored
--                               digest: the bundle answers, the re-check claim, wh_integrity_stored_digests_match): a
--                               bucket whose stored digest equals the origin's as it is, or once the correction is applied,
--                               matches. The correction is read only when the stored digest alone does not match.
--
--              The explanation is exact: the stored digest with the correction applied must equal the origin's digest in
--              both hash lanes, so a stream whose difference holds anything the placements do not explain (a missing event,
--              an extra one, a child the origin no longer counts) is still reported, repaired and kept open.
--
--              Cost: nothing on the emit, claim or inbox store paths, which never read the record. The heal reads the
--              record's rows of one origin only for a bucket its stored digest does not match; the record holds one row
--              per legacy child placed with its origin's id.
--
--              Rolling deploys: one definition in the database serves every instance; an instance of an earlier release
--              compares a table-level manifest without the correction and reports such a stream, as before.
--
--              Number 1242: 1240 to 1244 are #3035's.
--
-- Reversal: reversible (the down file restores 798's _wh_integrity_local_matches_origin and drops the correction)
-- Dependencies: 798 (_wh_integrity_local_matches_origin, copied with the delta), 1192 (wh_placed_child_origin_ids), 1240
--               (its bucket columns), 663 (wh_integrity_exclusions), 336 (_wh_digest_lane), 087 (wh_stream_digests)
-- Objects: wh_placed_child_stored_corrections, _wh_integrity_local_matches_origin
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_stored_corrections');
-- wh_placed_child_stored_corrections: the stored digest's reader of the record. Per bucket of origin p_origin (by stream,
-- or per (tenant, type) under the empty stream when p_by_stream is false), of the types given (NULL: every type) and the
-- streams given (NULL: every stream): the XOR of each recorded child's four digest lanes under its legacy id and under its
-- origin's id, for the children the stored digest still folds under the legacy id: one stored at its answered position,
-- counting no superseding key and digest-eligible; and one a cut removed (no row is stored under its id), its bucket
-- recorded and no exclusion mark, which the bucket still counts as carried. A bucket with no such child is not returned.
-- <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:TheStoredDigest_DiffersOnlyByThePlacedChildren_AndTheStoredCorrectionSaysExactlyThatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:TheStoredDigestHeal_ProvesAStreamExplainedByItsPlacements_AndNeverOneWithAnotherDifferenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AStreamWithNoPlacement_IsHealedOnlyByItsOwnStoredDigest_AsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildExcludedAfterPlacement_LeavesTheOriginsAnswerUnderTheOriginsId_AndIsCorrectedNoMoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:ARestoredStream_IsCorrectedByItsRowsAgain_AndRefoldsAsBeforeTheCutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyChildPlacementE2ETests.cs:TheNullGapShape_WithAnExcludedDuplicateChild_FoldsTheOriginsIds_AndTheSealPassesThemAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_stored_corrections(
  p_origin      UUID,
  p_event_types TEXT[],
  p_stream_ids  UUID[],
  p_by_stream   BOOLEAN
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, id_lo BIGINT,
                id_hi BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT c.tenant, c.ty, CASE WHEN p_by_stream THEN c.s ELSE __EMPTY_UUID__::uuid END,
         bit_xor(c.l0), bit_xor(c.l1), bit_xor(c.l2), bit_xor(c.l3)
  FROM (
    SELECT COALESCE(es.scope ->> 't', p.scope_tenant) AS tenant, COALESCE(es.event_type, p.event_type) AS ty,
           COALESCE(es.stream_id, p.stream_id) AS s,
           __SCHEMA__._wh_digest_lane(p.event_id, 0) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 0) AS l0,
           __SCHEMA__._wh_digest_lane(p.event_id, 1) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 1) AS l1,
           __SCHEMA__._wh_digest_lane(p.event_id, 2) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 2) AS l2,
           __SCHEMA__._wh_digest_lane(p.event_id, 3) # __SCHEMA__._wh_digest_lane(p.origin_event_id, 3) AS l3
    FROM __SCHEMA__.wh_placed_child_origin_ids p
    LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = p.event_id
    WHERE p.origin_service_id = p_origin
      AND CASE
            WHEN es.event_id IS NULL THEN
              p.event_type IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.event_id = p.event_id)
            ELSE
              es.origin_service_id = p_origin
              AND es.origin_commit_sequence = p.origin_commit_sequence
              AND es.supersede_key IS NULL
              AND es.supersede_slot_at IS NULL
              AND __DIGEST_ELIGIBLE_V2__(es)
          END
  ) c
  WHERE (p_event_types IS NULL OR c.ty = ANY(p_event_types))
    AND (p_stream_ids IS NULL OR c.s = ANY(p_stream_ids))
  GROUP BY 1, 2, 3
  ORDER BY 1, 2, 3;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_stored_corrections(UUID, TEXT[], UUID[], BOOLEAN) IS
'1242 (#3035): per bucket (by stream, or per tenant and type), the XOR that turns the stored digest''s four lanes of each recorded placed child from its legacy id into its origin''s id, count unchanged, for the children the stored digest still folds (stored at the answered position and eligible, or carried by a cut). A stored digest that equals the origin''s once this is applied differs from it only by the placements: a known difference. Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_integrity_local_matches_origin: last word 798, copied whole; 1242 matches a difference the placements explain ──
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_local_matches_origin');

-- Whether this service's stored digest of the bucket (p_stream, or every stream of the (tenant, type) when p_stream is the
-- empty id) equals the origin digest given. An origin digest of zero records no event and matches nothing. A SQL
-- function; each branch reads wh_stream_digests through its primary key or its prefix. 1242 (#3035): or equals it once
-- the stored digest's placed children are read under their origin's ids (wh_placed_child_stored_corrections), read only
-- when the stored digest alone does not match: a known difference, explained exactly by the placements.
-- <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:TheStoredDigestHeal_ProvesAStreamExplainedByItsPlacements_AndNeverOneWithAnotherDifferenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AStreamWithNoPlacement_IsHealedOnlyByItsOwnStoredDigest_AsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LegacyChildPlacementE2ETests.cs:TheNullGapShape_WithAnExcludedDuplicateChild_FoldsTheOriginsIds_AndTheSealPassesThemAsync</tests>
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
     AND CASE
           WHEN s.lo = p_origin_lo AND s.hi = p_origin_hi THEN true
           -- 1242 (#3035): a stored digest that differs only by the placed children it folds under their legacy ids.
           ELSE COALESCE((
             SELECT s.lo # bit_xor(c.digest_lo) = p_origin_lo AND s.hi # bit_xor(c.digest_hi) = p_origin_hi
             FROM __SCHEMA__.wh_placed_child_stored_corrections(
                    p_origin_service_id, ARRAY[p_event_type],
                    CASE WHEN p_stream_id = __EMPTY_UUID__::uuid THEN NULL ELSE ARRAY[p_stream_id] END,
                    p_stream_id <> __EMPTY_UUID__::uuid) c
             WHERE c.tenant_scope = p_tenant_scope AND c.stream_id = p_stream_id), false)
         END
  FROM (
    SELECT COALESCE(bit_xor(x.lo), 0) AS lo, COALESCE(bit_xor(x.hi), 0) AS hi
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
    ) x
  ) s;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_local_matches_origin(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT) IS
'1242 (#3035): or equals it once the placed children it holds are read under their origin''s ids (wh_placed_child_stored_corrections). 798 (#2699): whether this service''s stored digest of a bucket (one stream, or every stream of the (tenant, type) for the empty stream id) equals the origin digest given; an origin digest of zero matches nothing. Reads only.';
