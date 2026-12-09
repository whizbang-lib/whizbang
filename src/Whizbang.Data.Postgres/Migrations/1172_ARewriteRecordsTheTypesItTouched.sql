-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1172_ARewriteRecordsTheTypesItTouched.sql
-- Date: 2026-12-09
-- Description: An origin generation bump records which event types its rewrite touched, when it knows them, so a
--              consumer lowers its seal only for a rewrite of a type it consumes (#2964).
--
--              #2262 (408) lowers a consumer's seal to the lowest position a rewrite of the origin's own lane touched,
--              instead of resetting it to 0. The floor named a position only, so a rewrite of one event type lowered every
--              consumer's seal, whatever it consumes: one correction of a few dozen events of one type, inside two sealed
--              epochs far below the head, dropped every consumer of that origin to the first epoch's start, about ten
--              hours of re-verification each, and every cut waiting for consumer seals waited as long.
--
--                the note       a refold of a sealed epoch of the local lane (_wh_fold_digest_epoch, every path that
--                               rewrites sealed history ends there) now compares the epoch's rows before and after and
--                               notes, beside 408's floor, the event types whose bucket digest changed, each at the
--                               epoch's first position. That is exact: a consumer's comparison of the epoch reads those
--                               buckets and nothing else. Every other note (_wh_note_origin_rewrite: a range of history,
--                               whatever it held, as the truncate, reclassification and re-attribution paths note it) is
--                               noted without types too. The bump itself is unchanged: when it moves and the floor it
--                               records (rewritten_from) are 408's.
--                the log        wh_integrity_origin_rewrites gains scoped, unscoped_from, rewritten_types and
--                               type_floors. A row recorded before this migration has scoped false and counts as a
--                               rewrite without types from its floor.
--                the answer     wh_integrity_history_rewrite_scope(since): 408's answer (vouched, rewritten_from) and,
--                               over the same log rows, the lowest floor of the rewrites without types and the lowest
--                               floor per type. wh_integrity_history_rewrite keeps its name, arity and result for a
--                               release that calls it during a rolling deploy.
--                the consumer   (C#) lowers its seal to the lowest of the floor without types and the floors of the
--                               types it consumes; with none of them it adopts the generation and keeps the seal. An
--                               answer without the scope (an older origin) is read as before: the whole floor.
--
--              Cost: the refold of a sealed local epoch reads the rows it deletes and inserts once more (RETURNING, no
--              second fold), and compares them in memory; it is not on the emit path. The bump writes the same one row
--              with four more columns. The answer reads the same log rows 408's does, by primary key range.
--
--              Number 1172: 1170 to 1189 are this change's.
--
-- Reversal: lossy (the down file restores 592's _wh_fold_digest_epoch and 408's note and bump, drops the scope answer and
--           the helper, and drops the four columns; a later answer counts every rewrite for every consumer, as before)
-- Dependencies: 408 (wh_integrity_origin_rewrites, _wh_note_origin_rewrite, _wh_bump_origin_generation,
--               wh_integrity_history_rewrite), 592 (_wh_fold_digest_epoch, copied with the delta above)
-- Objects: wh_integrity_origin_rewrites, _wh_note_origin_rewrite, _wh_note_origin_rewrite_types, _wh_fold_digest_epoch,
--          _wh_bump_origin_generation, wh_integrity_history_rewrite_scope
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites ADD COLUMN IF NOT EXISTS scoped BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites ADD COLUMN IF NOT EXISTS unscoped_from BIGINT;
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites ADD COLUMN IF NOT EXISTS rewritten_types TEXT[];
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites ADD COLUMN IF NOT EXISTS type_floors BIGINT[];

COMMENT ON COLUMN __SCHEMA__.wh_integrity_origin_rewrites.scoped IS
  '1172 (#2964): true when the bump recorded what it touched by type (unscoped_from, rewritten_types, type_floors); false on a row recorded before, which counts as a rewrite without types from rewritten_from.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_origin_rewrites.unscoped_from IS
  '1172 (#2964): the lowest position a rewrite whose types are not known touched (a range of history); NULL when every rewrite of the bump named its types.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_origin_rewrites.rewritten_types IS
  '1172 (#2964): the event types whose sealed bucket digest the bump''s refolds changed, paired by position with type_floors.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_origin_rewrites.type_floors IS
  '1172 (#2964): per rewritten type, the lowest position a rewrite of it touched (the refolded epoch''s first position).';

-- ===========================================================================================
-- The notes: 408's floor of all, the floor of the rewrites without types, and the floor per type
-- ===========================================================================================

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

-- The note of a rewrite whose types are known: 408's floor of all, and each named type at p_from, kept as a JSON object
-- of type to floor in a transaction-local setting (a rollback leaves nothing). No types notes the floor of all only.
SELECT __SCHEMA__.drop_all_overloads('_wh_note_origin_rewrite_types');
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

-- ===========================================================================================
-- The refold: names the types whose bucket changed
-- ===========================================================================================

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

-- ===========================================================================================
-- The bump: 408's, recording the notes by type
-- ===========================================================================================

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

-- ===========================================================================================
-- The answer: 408's, and the rewrites since by type
-- ===========================================================================================

-- STABLE, so every read sees the caller's one snapshot. 408's answer over the same rows, with the lowest floor of the
-- rewrites without types (a row recorded before 1172 is one, from its floor) and the lowest floor per type.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_history_rewrite_scope');
-- <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:TheAnswer_IsTheLowestFloorPerType_AndOfTheRewritesWithoutTypes_AcrossGenerationsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs:ARewriteRecordedBeforeTypesWereKept_CountsAsARewriteWithoutTypesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:HistoryRewrite_SinceAGenerationTheLogReaches_IsTheLowestFloorAfterItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:HistoryRewrite_SinceAGenerationOlderThanTheLog_CannotBeVouchedForAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_history_rewrite_scope(p_since BIGINT)
RETURNS TABLE (vouched BOOLEAN, rewritten_from BIGINT, unscoped_from BIGINT, rewritten_types TEXT[], type_floors BIGINT[])
LANGUAGE sql STABLE
AS $$
  WITH log AS (
    SELECT r.scoped, r.rewritten_from, r.unscoped_from, r.rewritten_types, r.type_floors
    FROM __SCHEMA__.wh_integrity_origin_rewrites r
    WHERE r.generation > p_since
  ),
  typed AS (
    SELECT t.event_type, MIN(t.floor) AS floor
    FROM log l
    CROSS JOIN LATERAL unnest(l.rewritten_types, l.type_floors) AS t(event_type, floor)
    WHERE l.scoped AND t.event_type IS NOT NULL
    GROUP BY t.event_type
  )
  SELECT h.vouched, h.rewritten_from,
         (SELECT MIN(CASE WHEN l.scoped THEN l.unscoped_from ELSE l.rewritten_from END) FROM log l),
         (SELECT array_agg(t.event_type ORDER BY t.event_type) FROM typed t),
         (SELECT array_agg(t.floor ORDER BY t.event_type) FROM typed t)
  FROM __SCHEMA__.wh_integrity_history_rewrite(p_since) h;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_history_rewrite_scope(BIGINT) IS
  'Issue #2964: 408''s answer (vouched, rewritten_from) and, over the rewrites after the generation, the lowest position a rewrite without types touched (a row recorded before 1172 counts as one) and the lowest position per rewritten type.';
