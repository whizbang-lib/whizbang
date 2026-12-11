-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1303_ALocalRowNoteReadsTheKeysRowsInOneBoundedScan.sql (#3046): restores 1254's
-- _wh_note_local_rows_rewritten.
-- Objects: _wh_note_local_rows_rewritten
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_note_local_rows_rewritten');
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:RedeliveryReconcile_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:SupersedingHistoryWalk_OfEventsAboveTheSealedEnd_RecordsTheirPositionsAndTypeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:ALocalRowNote_LeavesOutWhatIsSealed_AndWhatNoFoldCountsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RewriteWriterTypeScopeSqlTests.AboveTheSealedEnd.cs:ALocalRowNote_OfNoRow_OrWithNothingSealed_RecordsAsMuchAsChangedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_note_local_rows_rewritten(p_event_ids UUID[])
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  v_width BIGINT;
  v_through BIGINT;
  v_sealed_end BIGINT;
  v_froms BIGINT[];
  v_untils BIGINT[];
  v_types TEXT[];
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN;
  END IF;
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  v_sealed_end := CASE WHEN v_width IS NULL THEN 0 ELSE (GREATEST(v_through, -1) + 1) * v_width END;

  WITH given AS (
    SELECT es.stream_id, es.supersede_key, COALESCE(es.supersede_group, es.event_type) AS grp
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND es.supersede_key IS NOT NULL
  ),
  lane_rows AS (
    SELECT es.commit_sequence, es.supersede_slot_at, es.event_type, es.supersede_slot_type
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND es.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(es)
    UNION
    SELECT k.commit_sequence, k.supersede_slot_at, k.event_type, k.supersede_slot_type
    FROM given g
    JOIN __SCHEMA__.wh_event_store k
      ON k.stream_id = g.stream_id AND k.supersede_key = g.supersede_key
     AND COALESCE(k.supersede_group, k.event_type) = g.grp
    WHERE k.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(k)
  ),
  items AS (
    SELECT DISTINCT p.pos, t.ty
    FROM lane_rows r
    CROSS JOIN LATERAL (VALUES (r.commit_sequence), (r.supersede_slot_at)) AS p(pos)
    CROSS JOIN LATERAL (VALUES (r.event_type), (r.supersede_slot_type)) AS t(ty)
    WHERE p.pos IS NOT NULL AND t.ty IS NOT NULL AND p.pos >= v_sealed_end
  )
  SELECT array_agg(i.pos ORDER BY i.ty, i.pos), array_agg(i.pos + 1 ORDER BY i.ty, i.pos), array_agg(i.ty ORDER BY i.ty, i.pos)
    INTO v_froms, v_untils, v_types
  FROM items i;

  PERFORM __SCHEMA__._wh_note_origin_rewrite_ranges(v_froms, v_untils, v_types);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_note_local_rows_rewritten(UUID[]) IS
  'Internal (#3046): notes, for this transaction, the positions above the local lane''s sealed end that a change of the given events reaches: each given row in the local lane the rule counts, and each such row sharing a superseding key with one of them, at its position and its key''s place, for its type and its slot type. Called while the rows are in the lane.';
