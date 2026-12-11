-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1302_ALocalRowNoteReadsEachKeyThroughItsIndex.sql
-- Date: 2026-12-11
-- Description: The note of a local lane change (#3046) reads each changed row by its primary key, and the rows sharing its
--              superseding key through the superseding group index by stream, group and key, never the whole index.
--
--              _wh_note_local_rows_rewritten (1254) read the changed rows by a filter over their ids, and joined them to the
--              event store on stream, group and key.
--              Planned generically (as a function's statements are, and the history walk runs them), either could read the
--              whole of idx_event_store_superseding_group, the small partial index, instead: every superseding event of
--              the store, for each call a walk batch or a redelivery reconcile made. TypeHistoryWalkSqlTests measures the walk at 2,520
--              rows fetched where it read under 2,000 before 1254.
--
--                _wh_note_local_rows_rewritten   last word 1254, copied whole; each changed row is read by its primary key,
--                                 and the rows sharing its key by a lateral probe of the superseding group index on its
--                                 leading columns, with the partial index's predicate stated.
--
--              Cost: one index probe per changed row with a superseding key, as 1254 intended; nothing else changes.
--
--              Rolling deploy: the function's signature and result are unchanged.
--
--              Number 1302: after every migration of the round.
--
-- Reversal: reversible (1302_ALocalRowNoteReadsEachKeyThroughItsIndex.down.sql restores 1254's function)
-- Dependencies: 1254 (_wh_note_local_rows_rewritten, copied with the delta above), 352 (idx_event_store_superseding_group)
-- Objects: _wh_note_local_rows_rewritten
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_note_local_rows_rewritten');
-- ── _wh_note_local_rows_rewritten: last word 1254, copied whole; 1302 reads each key through its index ──
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:TheWalk_ReadsTheTypeThroughItsIndex_NeverTheStoreAsync</tests>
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
    -- 1302 (#3046): each given row by its primary key. Read as one filter over the ids, a generic plan could take the
    -- small partial superseding index whole instead, and read every superseding event of the store per call.
    SELECT es.stream_id, es.supersede_key, COALESCE(es.supersede_group, es.event_type) AS grp
    FROM unnest(p_event_ids) AS ids(event_id)
    CROSS JOIN LATERAL (
      SELECT x.stream_id, x.supersede_key, x.supersede_group, x.event_type
      FROM __SCHEMA__.wh_event_store x
      WHERE x.event_id = ids.event_id
    ) es
    WHERE es.supersede_key IS NOT NULL
  ),
  lane_rows AS (
    SELECT es.commit_sequence, es.supersede_slot_at, es.event_type, es.supersede_slot_type
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND es.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(es)
    UNION
    -- 1302 (#3046): each given row's key, read through idx_event_store_superseding_group by its stream, group and key. A
    -- join left the planner free to read the whole partial index once per given row (a generic plan), every superseding
    -- event of the store each time; the lateral probe binds the index's columns, and the partial index's predicate is
    -- stated so it is provably usable.
    SELECT k.commit_sequence, k.supersede_slot_at, k.event_type, k.supersede_slot_type
    FROM given g
    CROSS JOIN LATERAL (
      SELECT k.commit_sequence, k.supersede_slot_at, k.event_type, k.supersede_slot_type
      FROM __SCHEMA__.wh_event_store k
      WHERE k.stream_id = g.stream_id
        AND COALESCE(k.supersede_group, k.event_type) = g.grp
        AND k.supersede_key = g.supersede_key
        AND k.supersede_key IS NOT NULL
        AND k.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(k)
    ) k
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
  'Internal (#3046): notes, for this transaction, the positions above the local lane''s sealed end that a change of the given events reaches: each given row in the local lane the rule counts, and each such row sharing a superseding key with one of them, at its position and its key''s place, for its type and its slot type. Called while the rows are in the lane. 1302: each key is read through idx_event_store_superseding_group.';
