-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1250_ARewriteRecordsTheRangesItReached.sql (#3024, #3046): restores 1172's notes, fold and bump and
-- 408's range refold, and drops the range note, the merge, the ranges answer and the ranges column. A later answer counts
-- every rewrite from its floor, as before.
-- Objects: wh_integrity_origin_rewrites, _wh_rewrite_ranges_merge, _wh_note_origin_rewrite_range, _wh_note_origin_rewrite,
--          _wh_note_origin_rewrite_types, _wh_fold_digest_epoch, _wh_refold_epochs_covering_types,
--          _wh_refold_epochs_covering, _wh_bump_origin_generation, wh_integrity_history_rewrite_ranges
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_history_rewrite_ranges');

-- _wh_note_origin_rewrite: 1172's definition, restored verbatim.
-- 408's definition whole, plus the floor without types: a range of history may hold any type. Same arity, so every
-- caller (the range refold, the re-attribution step) notes as before.
-- <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:ARangeRewrite_IsRecordedWithoutTypes_AndLowersEveryConsumerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterLocalRewrites_RecordsTheLowestPositionTouchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_ANoteFromARolledBackTransaction_DoesNotCarryOverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_origin_rewrite(p_from BIGINT) RETURNS VOID
LANGUAGE sql
AS $$
  SELECT set_config('whizbang.origin_rewritten_from',
           COALESCE(LEAST(NULLIF(current_setting('whizbang.origin_rewritten_from', true), '')::bigint, p_from)::text, ''),
           true),
         set_config('whizbang.origin_rewritten_unscoped_from',
           COALESCE(LEAST(NULLIF(current_setting('whizbang.origin_rewritten_unscoped_from', true), '')::bigint, p_from)::text, ''),
           true);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_origin_rewrite(BIGINT) IS
  'Internal (#2262): notes, for this transaction, the lowest position of the local lane a rewrite touched; the next _wh_bump_origin_generation records and consumes it. 1172 (#2964): also as a rewrite whose types are not known, which lowers every consumer''s seal.';

-- _wh_note_origin_rewrite_types: 1172's definition, restored verbatim.
-- <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:TheAnswer_IsTheLowestFloorPerType_AndOfTheRewritesWithoutTypes_AcrossGenerationsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:ARefoldThatChangesNoBucket_NamesNoTypeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_origin_rewrite_types(p_from BIGINT, p_types TEXT[]) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_map JSONB;
BEGIN
  PERFORM set_config('whizbang.origin_rewritten_from',
    COALESCE(LEAST(NULLIF(current_setting('whizbang.origin_rewritten_from', true), '')::bigint, p_from)::text, ''),
    true);
  IF COALESCE(cardinality(p_types), 0) = 0 THEN
    RETURN;
  END IF;
  SELECT jsonb_object_agg(m.t, m.f) INTO v_map
  FROM (
    SELECT a.t, MIN(a.f) AS f
    FROM (
      SELECT e.key AS t, e.value::bigint AS f
      FROM jsonb_each_text(COALESCE(NULLIF(current_setting('whizbang.origin_rewritten_types', true), ''), '{}')::jsonb) e
      UNION ALL
      SELECT u.t, p_from FROM unnest(p_types) AS u(t) WHERE u.t IS NOT NULL
    ) a
    GROUP BY a.t
  ) m;
  PERFORM set_config('whizbang.origin_rewritten_types', v_map::text, true);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_origin_rewrite_types(BIGINT, TEXT[]) IS
  'Internal (#2964): notes, for this transaction, a rewrite of the local lane whose types are known: 408''s floor of all, and each named type at p_from; the next _wh_bump_origin_generation records and consumes both.';

-- _wh_fold_digest_epoch: 1172's definition, restored verbatim.
-- 592's definition whole, with the note made exact: a refold of a sealed epoch of the local lane reads the rows it
-- removes and the rows it writes (RETURNING, so the epoch is folded once), and notes the types whose bucket differs,
-- at the epoch's first position. 408's floor of all is noted as before, even when no bucket changed. Every other lane and
-- an epoch above the frontier (closing a new epoch, which is no rewrite) is folded as before and notes nothing.
-- <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:ARefoldThatChangesNoBucket_NamesNoTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealedEpochLateWriteSqlTests.cs:AnExplicitRefoldAfterTheChange_LeavesNothingForTheCommitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Refold_OfASealedLocalEpoch_NotesTheEpochsStartAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:ClosingANewEpoch_IsNoRewrite_AndNotesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_fold_digest_epoch(
  p_lane      UUID,
  p_epoch     BIGINT,
  p_width     BIGINT,
  p_closed_at TIMESTAMPTZ
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_old_rows  TEXT[];
  v_old_types TEXT[];
  v_new_rows  TEXT[];
  v_new_types TEXT[];
  v_changed   TEXT[];
BEGIN
  IF p_lane = __EMPTY_UUID__::uuid
     AND p_epoch <= (SELECT f.closed_through_epoch FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_lane) THEN
    -- 1172 (#2964): the rows before and after, compared bucket for bucket.
    WITH gone AS (
      DELETE FROM __SCHEMA__.wh_digest_epochs
      WHERE origin_service_id = p_lane AND epoch_id = p_epoch
      RETURNING scope_tenant, event_type, digest_lo, digest_hi, event_count
    )
    SELECT array_agg((g.scope_tenant, g.event_type, g.digest_lo, g.digest_hi, g.event_count)::text), array_agg(g.event_type)
    INTO v_old_rows, v_old_types
    FROM gone g;

    WITH put AS (
      INSERT INTO __SCHEMA__.wh_digest_epochs
        (origin_service_id, scope_tenant, event_type, epoch_id, digest_lo, digest_hi, event_count, closed_at)
      SELECT p_lane, b.b_tenant, b.b_type, p_epoch, b.b_lo, b.b_hi, b.b_cnt, p_closed_at
      FROM __SCHEMA__._wh_epoch_buckets(p_lane, p_epoch, p_width) b
      RETURNING scope_tenant, event_type, digest_lo, digest_hi, event_count
    )
    SELECT array_agg((p.scope_tenant, p.event_type, p.digest_lo, p.digest_hi, p.event_count)::text), array_agg(p.event_type)
    INTO v_new_rows, v_new_types
    FROM put p;

    SELECT array_agg(DISTINCT d.t ORDER BY d.t) INTO v_changed
    FROM (
      (SELECT o.r, o.t FROM unnest(v_old_rows, v_old_types) AS o(r, t)
       EXCEPT SELECT n.r, n.t FROM unnest(v_new_rows, v_new_types) AS n(r, t))
      UNION
      (SELECT n.r, n.t FROM unnest(v_new_rows, v_new_types) AS n(r, t)
       EXCEPT SELECT o.r, o.t FROM unnest(v_old_rows, v_old_types) AS o(r, t))
    ) d;

    PERFORM __SCHEMA__._wh_note_origin_rewrite_types(p_epoch * p_width, v_changed);
  ELSE
    DELETE FROM __SCHEMA__.wh_digest_epochs
    WHERE origin_service_id = p_lane AND epoch_id = p_epoch;

    INSERT INTO __SCHEMA__.wh_digest_epochs
      (origin_service_id, scope_tenant, event_type, epoch_id, digest_lo, digest_hi, event_count, closed_at)
    SELECT p_lane, b.b_tenant, b.b_type, p_epoch, b.b_lo, b.b_hi, b.b_cnt, p_closed_at
    FROM __SCHEMA__._wh_epoch_buckets(p_lane, p_epoch, p_width) b;
  END IF;

  -- 592 (#2572): folded now, after every write of this transaction so far.
  DELETE FROM __SCHEMA__.wh_sealed_epoch_touches t
  WHERE t.txid = txid_current() AND t.origin_service_id = p_lane AND t.epoch_id = p_epoch;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_fold_digest_epoch IS
'Internal: (re)writes one epoch''s bucket rows from the canonical fold (_wh_epoch_buckets). 408 (#2262): refolding a sealed epoch of the local lane notes its first position as rewritten. 592 (#2572): clears this transaction''s touch of the epoch, so its commit does not fold it again. 1172 (#2964): and notes the types whose bucket digest the refold changed, at that position.';

-- _wh_bump_origin_generation: 1172's definition, restored verbatim.
-- 408's definition whole, with the scope: when it moves and the floor of all it records are 408's; it also records the
-- floor without types and the floor per type, and consumes all three notes.
-- <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:TheAnswer_IsTheLowestFloorPerType_AndOfTheRewritesWithoutTypes_AcrossGenerationsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_WithNoRewriteNoted_LeavesTheGenerationAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterLocalRewrites_RecordsTheLowestPositionTouchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_ConsumesTheNote_SoASecondBumpInTheSameTransactionDoesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:TheLog_KeepsTheConfiguredNumberOfRewrites_AndTheOldestGoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_bump_origin_generation() RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_from BIGINT := NULLIF(current_setting('whizbang.origin_rewritten_from', true), '')::bigint;
  v_unscoped BIGINT := NULLIF(current_setting('whizbang.origin_rewritten_unscoped_from', true), '')::bigint;
  v_map JSONB := COALESCE(NULLIF(current_setting('whizbang.origin_rewritten_types', true), ''), '{}')::jsonb;
  v_types TEXT[];
  v_floors BIGINT[];
  v_generation BIGINT;
  v_keep BIGINT;
BEGIN
  IF v_from IS NULL THEN
    RETURN;   -- nothing in this origin's own lane was rewritten: nothing a consumer verified changed.
  END IF;
  PERFORM set_config('whizbang.origin_rewritten_from', '', true);
  PERFORM set_config('whizbang.origin_rewritten_unscoped_from', '', true);
  PERFORM set_config('whizbang.origin_rewritten_types', '', true);

  SELECT COALESCE(array_agg(e.key ORDER BY e.key), ARRAY[]::text[]),
         COALESCE(array_agg(GREATEST(e.value::bigint, 0) ORDER BY e.key), ARRAY[]::bigint[])
  INTO v_types, v_floors
  FROM jsonb_each_text(v_map) e;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = ((setting_value)::bigint + 1)::text
  WHERE setting_key = 'integrity_origin_generation'
  RETURNING (setting_value)::bigint INTO v_generation;

  INSERT INTO __SCHEMA__.wh_integrity_origin_rewrites AS r
    (generation, rewritten_from, rewritten_at, scoped, unscoped_from, rewritten_types, type_floors)
  VALUES (v_generation, GREATEST(v_from, 0), NOW(), true,
          CASE WHEN v_unscoped IS NULL THEN NULL ELSE GREATEST(v_unscoped, 0) END, v_types, v_floors)
  ON CONFLICT (generation) DO UPDATE
    SET rewritten_from = LEAST(r.rewritten_from, EXCLUDED.rewritten_from),
        rewritten_at = EXCLUDED.rewritten_at,
        scoped = r.scoped AND EXCLUDED.scoped,
        unscoped_from = LEAST(r.unscoped_from, EXCLUDED.unscoped_from),
        rewritten_types = COALESCE(r.rewritten_types, ARRAY[]::text[]) || EXCLUDED.rewritten_types,
        type_floors = COALESCE(r.type_floors, ARRAY[]::bigint[]) || EXCLUDED.type_floors;

  SELECT GREATEST(COALESCE(
    (SELECT s.setting_value::bigint FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_rewrite_log_rows'),
    10000), 1) INTO v_keep;
  DELETE FROM __SCHEMA__.wh_integrity_origin_rewrites r WHERE r.generation <= v_generation - v_keep;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_bump_origin_generation IS
'Internal: advances the origin generation after a legitimate mutation of folded history. 408 (#2262): only when the transaction noted a rewrite of the local lane, recording the lowest position it touched in wh_integrity_origin_rewrites. 1172 (#2964): and, on the same row, the lowest position of the rewrites without types and the floor of each rewritten type.';

-- _wh_refold_epochs_covering: 408's definition, restored verbatim.
-- 093's definition whole, plus the note: the range's minimum, before the early return, because a rewrite above the
-- frontier (nothing sealed to refold) can still lie below a consumer's seal.
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterLocalRewrites_RecordsTheLowestPositionTouchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterARewriteOfAnotherOriginsLaneOnly_LeavesTheGenerationAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Truncate_OfAReceivedStream_LeavesTheGenerationAlone_AndOfALocalStream_RecordsItsFloorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refold_epochs_covering(
  p_lane    UUID,
  p_min_seq BIGINT,
  p_max_seq BIGINT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_width BIGINT;
BEGIN
  IF p_lane = __EMPTY_UUID__::uuid THEN
    PERFORM __SCHEMA__._wh_note_origin_rewrite(p_min_seq);
  END IF;

  SELECT f.epoch_width INTO v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = p_lane;
  IF v_width IS NULL THEN
    RETURN;
  END IF;
  PERFORM __SCHEMA__.refold_digest_epochs(p_lane, p_min_seq / v_width, p_max_seq / v_width);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_refold_epochs_covering IS
'Internal: refolds the sealed epochs whose sequence ranges a legitimate mutation touched. 408 (#2262): a range of the local lane notes its minimum as rewritten.';

SELECT __SCHEMA__.drop_all_overloads('_wh_refold_epochs_covering_types');
SELECT __SCHEMA__.drop_all_overloads('_wh_note_origin_rewrite_range');
SELECT __SCHEMA__.drop_all_overloads('_wh_rewrite_ranges_merge');

-- RECLAIM: not required: the rewrite log keeps at most integrity_origin_rewrite_log_rows rows (10,000 by default), and the
--          oldest are deleted as new generations are recorded, so the dropped bytes leave with the rows they sit in.
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites DROP COLUMN IF EXISTS rewritten_ranges;
