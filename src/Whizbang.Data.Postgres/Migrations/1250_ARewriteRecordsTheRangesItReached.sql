-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1250_ARewriteRecordsTheRangesItReached.sql
-- Date: 2026-12-10
-- Description: An origin generation bump records the ranges of its own lane each rewrite reached, by type, so a consumer
--              re-verifies those ranges and keeps its verification of the history between and above them (#3024), and a
--              rewrite of sealed history records only the types it changed, whichever path made it (#3046).
--
--              408 records the lowest position a rewrite touched and 1172 that floor per type. A consumer lowers its seal
--              to the floor and re-verifies everything above it, a bounded number of positions per audit. An origin that
--              rewrote one epoch near its start once per audit interval kept every consumer's seal from ever reaching
--              its head, although the rewrite reached a few positions.
--
--                the note       _wh_note_origin_rewrite_range(from, until, types) notes the half-open range
--                               [from, until) of the local lane a rewrite reached (until NULL: no end known), for the
--                               types it names (NULL: types not known, a range that may hold any type). It also notes
--                               408's floor of all and 1172's floor without types or per type, so the answers an older
--                               consumer reads are as before. 408's and 1172's notes keep their arity and become ranges
--                               with no end known, for any caller that names no end.
--                the refold     _wh_fold_digest_epoch (1172's whole) notes the types whose bucket changed over the
--                               epoch's range, [epoch * width, (epoch + 1) * width).
--                the range      _wh_refold_epochs_covering_types (new) is 408's range refold with the types the caller
--                               changed (a name of its own: an overload would leave earlier files' COMMENT ON ambiguous). The
--                               part of the range in sealed epochs is noted by the refold of each epoch, exactly by type;
--                               only the part above the lane's sealed end, which no epoch fold describes, is noted here,
--                               [GREATEST(min, sealed end), max + 1), for the types the caller names or, with none, as a
--                               range of unknown types. 408's _wh_refold_epochs_covering, same arity, names none.
--                the bump       _wh_bump_origin_generation (1172's whole) records the transaction's ranges, merged per
--                               type, in wh_integrity_origin_rewrites.rewritten_ranges, and consumes the note.
--                the answer     wh_integrity_history_rewrite_ranges(since): 1172's answer and, over the same log rows,
--                               the ranges merged per type. A row recorded before this migration has no ranges and
--                               contributes its floors as ranges with no end known, so its consumer re-verifies from
--                               them, as before.
--
--              Ranges are merged per type (overlapping and adjacent ranges join) and kept to 64 per type; past that a
--              type's ranges become their span, which re-verifies more and never less.
--
--              Cost: a note merges the transaction's ranges once more (a few rows of JSON); a refold of a sealed local
--              epoch is otherwise 1172's; the bump writes one more column; the answer reads the same log rows by primary
--              key. None of it is on the emit path.
--
--              Number 1250: 1250 to 1254 are this change's.
--
-- Reversal: lossy (the down file restores 1172's note, fold and bump and 408's range refold, and drops the range note,
--           the merge, the answer and the column; a later answer counts every rewrite from its floor, as before)
-- Dependencies: 408 (_wh_refold_epochs_covering), 1172 (wh_integrity_origin_rewrites' scope, _wh_note_origin_rewrite,
--               _wh_note_origin_rewrite_types, _wh_fold_digest_epoch, _wh_bump_origin_generation,
--               wh_integrity_history_rewrite_scope)
-- Objects: wh_integrity_origin_rewrites, _wh_rewrite_ranges_merge, _wh_note_origin_rewrite_range, _wh_note_origin_rewrite,
--          _wh_note_origin_rewrite_types, _wh_fold_digest_epoch, _wh_refold_epochs_covering_types,
--          _wh_refold_epochs_covering, _wh_bump_origin_generation, wh_integrity_history_rewrite_ranges
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites ADD COLUMN IF NOT EXISTS rewritten_ranges JSONB;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_origin_rewrites.rewritten_ranges IS
  '#3024: the ranges of the local lane the bump''s rewrites reached, as a JSON array of {t, f, u}: the type (null: '
  'types not known), the first position and the end, exclusive (null: no end known). NULL on a row recorded before, which '
  'counts as its floors with no end known.';

-- ===========================================================================================
-- The merge: ranges joined per type
-- ===========================================================================================

-- Overlapping and adjacent ranges of one type join (gaps and islands over the start, with the running end of the ranges
-- before it); an empty range goes. A type with more than 64 ranges left keeps only their span, which covers every one of
-- them. A range with no end is carried as the largest BIGINT inside the merge.
SELECT __SCHEMA__.drop_all_overloads('_wh_rewrite_ranges_merge');
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:TheMerge_JoinsOverlappingAndAdjacentRangesPerType_AndDropsEmptyOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:TheMerge_PastItsLimit_KeepsATypesSpanAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_rewrite_ranges_merge(p_items JSONB) RETURNS JSONB
LANGUAGE sql IMMUTABLE
AS $$
  WITH items AS (
    SELECT i ->> 't' AS t, (i ->> 'f')::bigint AS f, COALESCE((i ->> 'u')::bigint, 9223372036854775807) AS u
    FROM jsonb_array_elements(COALESCE(p_items, '[]'::jsonb)) i
    WHERE i ->> 'f' IS NOT NULL
  ),
  ordered AS (
    SELECT x.t, x.f, x.u,
           MAX(x.u) OVER (PARTITION BY x.t ORDER BY x.f, x.u ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS before_u
    FROM items x
    WHERE x.u > x.f
  ),
  islands AS (
    SELECT o.t, o.f, o.u,
           SUM(CASE WHEN o.before_u IS NULL OR o.f > o.before_u THEN 1 ELSE 0 END)
             OVER (PARTITION BY o.t ORDER BY o.f, o.u ROWS UNBOUNDED PRECEDING) AS island
    FROM ordered o
  ),
  merged AS (
    SELECT s.t, MIN(s.f) AS f, MAX(s.u) AS u, COUNT(*) OVER (PARTITION BY s.t) AS per_type
    FROM islands s
    GROUP BY s.t, s.island
  ),
  kept AS (
    SELECT m.t, m.f, m.u FROM merged m WHERE m.per_type <= 64
    UNION ALL
    SELECT m.t, MIN(m.f), MAX(m.u) FROM merged m WHERE m.per_type > 64 GROUP BY m.t
  )
  SELECT COALESCE(
           jsonb_agg(jsonb_build_object('t', k.t, 'f', k.f, 'u', NULLIF(k.u, 9223372036854775807))
                     ORDER BY k.t NULLS FIRST, k.f),
           '[]'::jsonb)
  FROM kept k;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_rewrite_ranges_merge(JSONB) IS
  'Internal (#3024): rewrite ranges ({t, f, u}) joined per type where they overlap or touch, empty ones dropped, at most 64 per type (past that, their span).';

-- ===========================================================================================
-- The notes: a range, for its types or for types not known
-- ===========================================================================================

-- The floors are 408's and 1172's, noted as before; the range is added to this transaction's ranges and merged. NULL
-- types: a range that may hold any type (1172's floor without types). An empty array: no type changed (408's floor of all
-- only, no range).
SELECT __SCHEMA__.drop_all_overloads('_wh_note_origin_rewrite_range');
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ASealedEpochRefold_RecordsTheEpochsRange_ForTheTypesItChangedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeAboveTheSealedEnd_IsRecordedFromItsStartToItsEnd_WithoutTypesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_ANoteFromARolledBackTransaction_DoesNotCarryOverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_origin_rewrite_range(p_from BIGINT, p_until BIGINT, p_types TEXT[])
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_map JSONB;
  v_items JSONB;
BEGIN
  PERFORM set_config('whizbang.origin_rewritten_from',
    COALESCE(LEAST(NULLIF(current_setting('whizbang.origin_rewritten_from', true), '')::bigint, p_from)::text, ''),
    true);

  IF p_types IS NULL THEN
    PERFORM set_config('whizbang.origin_rewritten_unscoped_from',
      COALESCE(LEAST(NULLIF(current_setting('whizbang.origin_rewritten_unscoped_from', true), '')::bigint, p_from)::text, ''),
      true);
    v_items := jsonb_build_array(jsonb_build_object('t', NULL, 'f', p_from, 'u', p_until));
  ELSE
    SELECT array_agg(DISTINCT u.t) INTO p_types FROM unnest(p_types) AS u(t) WHERE u.t IS NOT NULL;
    IF p_types IS NULL THEN
      RETURN;   -- no type changed: 408's floor of all, and nothing a consumer verified moved.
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
    SELECT jsonb_agg(jsonb_build_object('t', u.t, 'f', p_from, 'u', p_until)) INTO v_items FROM unnest(p_types) AS u(t);
  END IF;

  PERFORM set_config('whizbang.origin_rewritten_ranges',
    __SCHEMA__._wh_rewrite_ranges_merge(
      COALESCE(NULLIF(current_setting('whizbang.origin_rewritten_ranges', true), ''), '[]')::jsonb || v_items)::text,
    true);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_origin_rewrite_range(BIGINT, BIGINT, TEXT[]) IS
  'Internal (#3024): notes, for this transaction, a rewrite of the local lane over [p_from, p_until) (NULL until: no end known) for the types named (NULL: types not known; empty: none changed), beside 408''s and 1172''s floors; the next _wh_bump_origin_generation records and consumes it.';

-- 408's and 1172's note: a range of history from p_from whose end and types are not known.
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ANoteWithNoEnd_IsRecordedAsARangeWithNoEnd_AndLowersAsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterLocalRewrites_RecordsTheLowestPositionTouchedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_origin_rewrite(p_from BIGINT) RETURNS VOID
LANGUAGE sql
AS $$
  SELECT __SCHEMA__._wh_note_origin_rewrite_range(p_from, NULL, NULL);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_origin_rewrite(BIGINT) IS
  'Internal (#2262): notes, for this transaction, the lowest position of the local lane a rewrite touched; the next _wh_bump_origin_generation records and consumes it. 1172 (#2964): also as a rewrite whose types are not known, which lowers every consumer''s seal. #3024: as a range from it with no end known.';

-- 1172's note of a rewrite whose types are known: from p_from with no end known.
-- <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ATypedNoteWithNoEnd_IsRecordedAsARangeWithNoEnd_ForItsTypesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_origin_rewrite_types(p_from BIGINT, p_types TEXT[]) RETURNS VOID
LANGUAGE sql
AS $$
  SELECT __SCHEMA__._wh_note_origin_rewrite_range(p_from, NULL, COALESCE(p_types, ARRAY[]::text[]));
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_origin_rewrite_types(BIGINT, TEXT[]) IS
  'Internal (#2964): notes, for this transaction, a rewrite of the local lane whose types are known: 408''s floor of all, and each named type at p_from; the next _wh_bump_origin_generation records and consumes both. #3024: as ranges from p_from with no end known.';

-- ===========================================================================================
-- The refold: the epoch's range, for the types whose bucket changed
-- ===========================================================================================

-- 1172's definition whole, with the range: the types whose bucket changed are noted over the epoch,
-- [epoch * width, (epoch + 1) * width). No bucket changed notes 408's floor of all only, as before.
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ASealedEpochRefold_RecordsTheEpochsRange_ForTheTypesItChangedAsync</tests>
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

    -- 1250 (#3024): over the epoch's range only; no bucket changed names no type (an empty array, not unknown types).
    PERFORM __SCHEMA__._wh_note_origin_rewrite_range(
      p_epoch * p_width, (p_epoch + 1) * p_width, COALESCE(v_changed, ARRAY[]::text[]));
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
'Internal: (re)writes one epoch''s bucket rows from the canonical fold (_wh_epoch_buckets). 408 (#2262): refolding a sealed epoch of the local lane notes its first position as rewritten. 592 (#2572): clears this transaction''s touch of the epoch, so its commit does not fold it again. 1172 (#2964): and notes the types whose bucket digest the refold changed, at that position. #3024: over the epoch''s range.';

-- ===========================================================================================
-- The range refold: sealed epochs by their refold, the rest as the caller's range
-- ===========================================================================================

-- 408's definition, with the range and the types, under a name of its own (an overload of the range refold would leave
-- 093's and 408's unqualified COMMENT ON ambiguous whenever the ledger re-runs them). A refold of each sealed epoch the
-- range covers notes exactly the types whose bucket changed, over the epoch (above); only the part of the range above the
-- lane's sealed end, which no epoch fold describes, is noted here: for the types the caller changed, or, with none named,
-- as a range of unknown types. p_max NULL is a range with no end known.
SELECT __SCHEMA__.drop_all_overloads('_wh_refold_epochs_covering_types');
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeAboveTheSealedEnd_IsRecordedFromItsStartToItsEnd_WithoutTypesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeAboveTheSealedEnd_IsRecordedForTheTypesTheCallerNamesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeInSealedEpochs_IsRecordedByTheTypesItsRefoldsChangedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeWithNoEndAndNoFrontier_IsRecordedFromItsStartWithNoEndAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refold_epochs_covering_types(
  p_lane    UUID,
  p_min_seq BIGINT,
  p_max_seq BIGINT,
  p_types   TEXT[]
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_width BIGINT;
  v_through BIGINT;
  v_sealed_end BIGINT;
BEGIN
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = p_lane;

  IF p_lane = __EMPTY_UUID__::uuid THEN
    v_sealed_end := CASE WHEN v_width IS NULL THEN 0 ELSE (GREATEST(v_through, -1) + 1) * v_width END;
    IF p_max_seq IS NULL OR p_max_seq >= GREATEST(p_min_seq, v_sealed_end) THEN
      PERFORM __SCHEMA__._wh_note_origin_rewrite_range(GREATEST(p_min_seq, v_sealed_end), p_max_seq + 1, p_types);
    END IF;
  END IF;

  IF v_width IS NULL THEN
    RETURN;
  END IF;
  PERFORM __SCHEMA__.refold_digest_epochs(p_lane, p_min_seq / v_width, COALESCE(p_max_seq / v_width, v_through));
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_refold_epochs_covering_types(UUID, BIGINT, BIGINT, TEXT[]) IS
  'Internal (#3046): refolds the sealed epochs of a lane a rewrite of [p_min_seq, p_max_seq] covered, the sealed part noted through each epoch''s refold, by the types whose bucket changed, and the part above the local lane''s sealed end over its range, for the types the caller changed (NULL: not known).';

-- 408's call, same arity: the caller names no types.
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARangeAboveTheSealedEnd_IsRecordedFromItsStartToItsEnd_WithoutTypesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterARewriteOfAnotherOriginsLaneOnly_LeavesTheGenerationAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Truncate_OfAReceivedStream_LeavesTheGenerationAlone_AndOfALocalStream_RecordsItsFloorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_refold_epochs_covering(
  p_lane    UUID,
  p_min_seq BIGINT,
  p_max_seq BIGINT
) RETURNS VOID
LANGUAGE sql
AS $$
  SELECT __SCHEMA__._wh_refold_epochs_covering_types(p_lane, p_min_seq, p_max_seq, NULL::text[]);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_refold_epochs_covering(UUID, BIGINT, BIGINT) IS
  'Internal: refolds the sealed epochs of a lane a rewrite of [p_min_seq, p_max_seq] covered. 408 (#2262): notes the rewrite of the local lane. #3046: through _wh_refold_epochs_covering_types with no types named: the part above the sealed end is noted as a range of unknown types.';

-- ===========================================================================================
-- The bump: 1172's, recording the ranges
-- ===========================================================================================

-- 1172's definition whole, with the ranges: recorded merged on the generation's row and consumed with the other notes.
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ASealedEpochRefold_RecordsTheEpochsRange_ForTheTypesItChangedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:TheAnswer_MergesTheRangesOfEveryGenerationSince_PerTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync</tests>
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
  v_ranges JSONB := COALESCE(NULLIF(current_setting('whizbang.origin_rewritten_ranges', true), ''), '[]')::jsonb;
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
  PERFORM set_config('whizbang.origin_rewritten_ranges', '', true);

  SELECT COALESCE(array_agg(e.key ORDER BY e.key), ARRAY[]::text[]),
         COALESCE(array_agg(GREATEST(e.value::bigint, 0) ORDER BY e.key), ARRAY[]::bigint[])
  INTO v_types, v_floors
  FROM jsonb_each_text(v_map) e;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = ((setting_value)::bigint + 1)::text
  WHERE setting_key = 'integrity_origin_generation'
  RETURNING (setting_value)::bigint INTO v_generation;

  INSERT INTO __SCHEMA__.wh_integrity_origin_rewrites AS r
    (generation, rewritten_from, rewritten_at, scoped, unscoped_from, rewritten_types, type_floors, rewritten_ranges)
  VALUES (v_generation, GREATEST(v_from, 0), NOW(), true,
          CASE WHEN v_unscoped IS NULL THEN NULL ELSE GREATEST(v_unscoped, 0) END, v_types, v_floors, v_ranges)
  ON CONFLICT (generation) DO UPDATE
    SET rewritten_from = LEAST(r.rewritten_from, EXCLUDED.rewritten_from),
        rewritten_at = EXCLUDED.rewritten_at,
        scoped = r.scoped AND EXCLUDED.scoped,
        unscoped_from = LEAST(r.unscoped_from, EXCLUDED.unscoped_from),
        rewritten_types = COALESCE(r.rewritten_types, ARRAY[]::text[]) || EXCLUDED.rewritten_types,
        type_floors = COALESCE(r.type_floors, ARRAY[]::bigint[]) || EXCLUDED.type_floors,
        -- A row without ranges counts by its floors: what it adds keeps it so.
        rewritten_ranges = CASE WHEN r.rewritten_ranges IS NULL THEN NULL
                                ELSE __SCHEMA__._wh_rewrite_ranges_merge(r.rewritten_ranges || EXCLUDED.rewritten_ranges) END;

  SELECT GREATEST(COALESCE(
    (SELECT s.setting_value::bigint FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_rewrite_log_rows'),
    10000), 1) INTO v_keep;
  DELETE FROM __SCHEMA__.wh_integrity_origin_rewrites r WHERE r.generation <= v_generation - v_keep;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_bump_origin_generation IS
'Internal: advances the origin generation after a legitimate mutation of folded history. 408 (#2262): only when the transaction noted a rewrite of the local lane, recording the lowest position it touched in wh_integrity_origin_rewrites. 1172 (#2964): and, on the same row, the lowest position of the rewrites without types and the floor of each rewritten type. #3024: and the ranges the rewrites reached, per type.';

-- ===========================================================================================
-- The answer: 1172's, and the ranges since
-- ===========================================================================================

-- STABLE, so every read sees the caller's one snapshot. 1172's answer, and over the same log rows the ranges merged per
-- type: a row recorded before 1250 contributes its floors as ranges with no end known (a row before 1172, its floor of
-- all without types), so a consumer re-verifies from them as it did when they were written.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_history_rewrite_ranges');
-- <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:TheAnswer_MergesTheRangesOfEveryGenerationSince_PerTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:ARowRecordedBeforeRangesWereKept_CountsAsItsFloorsWithNoEndAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs:TheAnswer_SinceAGenerationTheLogDoesNotReach_IsNotVouchedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_history_rewrite_ranges(p_since BIGINT)
RETURNS TABLE (vouched BOOLEAN, rewritten_from BIGINT, unscoped_from BIGINT, rewritten_types TEXT[], type_floors BIGINT[],
               range_types TEXT[], range_froms BIGINT[], range_untils BIGINT[])
LANGUAGE sql STABLE
AS $$
  WITH items AS (
    SELECT r.rewritten_ranges AS ranges
    FROM __SCHEMA__.wh_integrity_origin_rewrites r
    WHERE r.generation > p_since AND r.rewritten_ranges IS NOT NULL
    UNION ALL
    SELECT jsonb_build_array(jsonb_build_object('t', NULL, 'f', r.rewritten_from, 'u', NULL))
    FROM __SCHEMA__.wh_integrity_origin_rewrites r
    WHERE r.generation > p_since AND r.rewritten_ranges IS NULL AND NOT r.scoped
    UNION ALL
    SELECT jsonb_build_array(jsonb_build_object('t', NULL, 'f', r.unscoped_from, 'u', NULL))
    FROM __SCHEMA__.wh_integrity_origin_rewrites r
    WHERE r.generation > p_since AND r.rewritten_ranges IS NULL AND r.scoped AND r.unscoped_from IS NOT NULL
    UNION ALL
    SELECT jsonb_build_array(jsonb_build_object('t', t.event_type, 'f', t.floor, 'u', NULL))
    FROM __SCHEMA__.wh_integrity_origin_rewrites r
    CROSS JOIN LATERAL unnest(r.rewritten_types, r.type_floors) AS t(event_type, floor)
    WHERE r.generation > p_since AND r.rewritten_ranges IS NULL AND r.scoped AND t.event_type IS NOT NULL
  ),
  merged AS (
    SELECT __SCHEMA__._wh_rewrite_ranges_merge(
             (SELECT COALESCE(jsonb_agg(e), '[]'::jsonb) FROM items i CROSS JOIN LATERAL jsonb_array_elements(i.ranges) e)) AS m
  ),
  ranges AS (
    SELECT e ->> 't' AS t, (e ->> 'f')::bigint AS f, (e ->> 'u')::bigint AS u, n
    FROM merged CROSS JOIN LATERAL jsonb_array_elements(merged.m) WITH ORDINALITY AS x(e, n)
  )
  SELECT s.vouched, s.rewritten_from, s.unscoped_from, s.rewritten_types, s.type_floors,
         COALESCE((SELECT array_agg(g.t ORDER BY g.n) FROM ranges g), ARRAY[]::text[]),
         COALESCE((SELECT array_agg(g.f ORDER BY g.n) FROM ranges g), ARRAY[]::bigint[]),
         COALESCE((SELECT array_agg(g.u ORDER BY g.n) FROM ranges g), ARRAY[]::bigint[])
  FROM __SCHEMA__.wh_integrity_history_rewrite_scope(p_since) s;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_history_rewrite_ranges(BIGINT) IS
  'Issue #3024: 1172''s answer (vouched, the floor of all, the floor without types, the floor per type) and, over the rewrites after the generation, the ranges they reached merged per type: range_types (NULL: types not known), range_froms and range_untils (exclusive; NULL: no end known), in step.';
