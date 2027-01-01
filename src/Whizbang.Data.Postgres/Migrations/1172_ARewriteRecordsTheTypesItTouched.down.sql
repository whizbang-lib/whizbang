-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1172_ARewriteRecordsTheTypesItTouched.sql (#2964): restores 592's _wh_fold_digest_epoch and 408's note
-- and bump, drops the scope answer and the typed note, and drops the four columns of the rewrite log. A later answer counts
-- every rewrite for every consumer, as before.
-- Objects: wh_integrity_origin_rewrites, _wh_note_origin_rewrite, _wh_note_origin_rewrite_types, _wh_fold_digest_epoch,
--          _wh_bump_origin_generation, wh_integrity_history_rewrite_scope
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- _wh_fold_digest_epoch: 592's definition, restored verbatim.
-- <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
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
BEGIN
  IF p_lane = __EMPTY_UUID__::uuid
     AND p_epoch <= (SELECT f.closed_through_epoch FROM __SCHEMA__.wh_digest_epoch_frontiers f WHERE f.origin_service_id = p_lane) THEN
    PERFORM __SCHEMA__._wh_note_origin_rewrite(p_epoch * p_width);
  END IF;

  DELETE FROM __SCHEMA__.wh_digest_epochs
  WHERE origin_service_id = p_lane AND epoch_id = p_epoch;

  INSERT INTO __SCHEMA__.wh_digest_epochs
    (origin_service_id, scope_tenant, event_type, epoch_id, digest_lo, digest_hi, event_count, closed_at)
  SELECT p_lane, b.b_tenant, b.b_type, p_epoch, b.b_lo, b.b_hi, b.b_cnt, p_closed_at
  FROM __SCHEMA__._wh_epoch_buckets(p_lane, p_epoch, p_width) b;

  -- 592 (#2572): folded now, after every write of this transaction so far.
  DELETE FROM __SCHEMA__.wh_sealed_epoch_touches t
  WHERE t.txid = txid_current() AND t.origin_service_id = p_lane AND t.epoch_id = p_epoch;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_fold_digest_epoch IS
'Internal: (re)writes one epoch''s bucket rows from the canonical fold (_wh_epoch_buckets). 408 (#2262): refolding a sealed epoch of the local lane notes its first position as rewritten. 592 (#2572): clears this transaction''s touch of the epoch, so its commit does not fold it again.';

-- _wh_note_origin_rewrite: 408's definition, restored verbatim.
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterLocalRewrites_RecordsTheLowestPositionTouchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_ANoteFromARolledBackTransaction_DoesNotCarryOverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_origin_rewrite(p_from BIGINT) RETURNS VOID
LANGUAGE sql
AS $$
  SELECT set_config('whizbang.origin_rewritten_from',
    COALESCE(LEAST(NULLIF(current_setting('whizbang.origin_rewritten_from', true), '')::bigint, p_from)::text, ''),
    true);
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_origin_rewrite(BIGINT) IS
  'Internal (#2262): notes, for this transaction, the lowest position of the local lane a rewrite touched; the next _wh_bump_origin_generation records and consumes it.';

-- _wh_bump_origin_generation: 408's definition, restored verbatim.
-- <docs>resilience/stream-integrity</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_WithNoRewriteNoted_LeavesTheGenerationAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_AfterLocalRewrites_RecordsTheLowestPositionTouchedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:Bump_ConsumesTheNote_SoASecondBumpInTheSameTransactionDoesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs:TheLog_KeepsTheConfiguredNumberOfRewrites_AndTheOldestGoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_bump_origin_generation() RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_from BIGINT := NULLIF(current_setting('whizbang.origin_rewritten_from', true), '')::bigint;
  v_generation BIGINT;
  v_keep BIGINT;
BEGIN
  IF v_from IS NULL THEN
    RETURN;   -- nothing in this origin's own lane was rewritten: nothing a consumer verified changed.
  END IF;
  PERFORM set_config('whizbang.origin_rewritten_from', '', true);

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = ((setting_value)::bigint + 1)::text
  WHERE setting_key = 'integrity_origin_generation'
  RETURNING (setting_value)::bigint INTO v_generation;

  INSERT INTO __SCHEMA__.wh_integrity_origin_rewrites AS r (generation, rewritten_from, rewritten_at)
  VALUES (v_generation, GREATEST(v_from, 0), NOW())
  ON CONFLICT (generation) DO UPDATE
    SET rewritten_from = LEAST(r.rewritten_from, EXCLUDED.rewritten_from),
        rewritten_at = EXCLUDED.rewritten_at;

  SELECT GREATEST(COALESCE(
    (SELECT s.setting_value::bigint FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_rewrite_log_rows'),
    10000), 1) INTO v_keep;
  DELETE FROM __SCHEMA__.wh_integrity_origin_rewrites r WHERE r.generation <= v_generation - v_keep;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_bump_origin_generation IS
'Internal: advances the origin generation after a legitimate mutation of folded history. 408 (#2262): only when the transaction noted a rewrite of the local lane, recording the lowest position it touched in wh_integrity_origin_rewrites.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_history_rewrite_scope');
SELECT __SCHEMA__.drop_all_overloads('_wh_note_origin_rewrite_types');

-- RECLAIM: not required: the rewrite log keeps at most integrity_origin_rewrite_log_rows rows (10,000 by default), and the
--          oldest are deleted as new generations are recorded, so the dropped bytes leave with the rows they sit in.
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites DROP COLUMN IF EXISTS type_floors;
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites DROP COLUMN IF EXISTS rewritten_types;  -- RECLAIM: not required, as above
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites DROP COLUMN IF EXISTS unscoped_from;  -- RECLAIM: not required, as above
ALTER TABLE __SCHEMA__.wh_integrity_origin_rewrites DROP COLUMN IF EXISTS scoped;  -- RECLAIM: not required, as above
