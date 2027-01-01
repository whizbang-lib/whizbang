-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1303_ALocalRowNoteReadsTheKeysRowsInOneBoundedScan.sql
-- Date: 2026-12-11
-- Description: The note of a local lane change (#3046) reads the changed rows' superseding keys by primary key, and the
--              rows sharing them in one scan of the superseding group index bounded by their streams.
--
--              _wh_note_local_rows_rewritten (1254) joined the changed rows to the event store on stream, group and key.
--              Planned generically, as a function's statements are and as the history walk and the redelivery reconciles
--              run it, the join read the whole of idx_event_store_superseding_group once per changed row:
--              TypeHistoryWalkSqlTests measured the walk at 2,520 rows fetched against its bound of 2,000. A per-call
--              (custom) plan does not change that choice, since the join's values are the rows the statement reads;
--              a scan of the one table with the keys' streams as an array is planned with them as its index condition.
--
--                _wh_note_local_rows_rewritten   last word 1254, copied whole; the keys are gathered first, by primary
--                                 key, and the rows sharing them read in one scan bounded by stream = ANY(the keys'
--                                 streams) and the partial index's predicate.
--
--              Cost: one primary-key read of the changed rows and one index scan of their streams' superseding rows,
--              per call, as 1254 intended; measured by TypeHistoryWalkSqlTests at its scale and beside 5,000 superseding
--              rows of another type.
--
--              Rolling deploy: the function's signature and result are unchanged.
--
--              Number 1303: after every migration of the round; 1302 was used and reverted on this branch, and is
--              skipped.
--
-- Reversal: reversible (1303_ALocalRowNoteReadsTheKeysRowsInOneBoundedScan.down.sql restores 1254's function)
-- Dependencies: 1254 (_wh_note_local_rows_rewritten, copied with the delta above), 352 (idx_event_store_superseding_group)
-- Objects: _wh_note_local_rows_rewritten
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_note_local_rows_rewritten');
-- ── _wh_note_local_rows_rewritten: last word 1254, copied whole; 1303 reads the keys by primary key and their rows in one scan ──
-- <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:TheWalk_ReadsTheTypeThroughItsIndex_NeverTheStoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeHistoryWalkSqlTests.cs:TheWalk_AmongThousandsOfOtherSupersedingEvents_ReadsTheTypeThroughItsIndexAsync</tests>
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
  v_streams UUID[];   -- 1303: the changed rows' superseding keys, read by primary key
  v_groups TEXT[];
  v_keys TEXT[];
BEGIN
  IF COALESCE(cardinality(p_event_ids), 0) = 0 THEN
    RETURN;
  END IF;
  SELECT f.epoch_width, f.closed_through_epoch INTO v_width, v_through
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = __EMPTY_UUID__::uuid;
  v_sealed_end := CASE WHEN v_width IS NULL THEN 0 ELSE (GREATEST(v_through, -1) + 1) * v_width END;

  -- 1303 (#3046): the changed rows' superseding keys, read by primary key: the filter names no superseding column, so
  -- no plan can answer it from the superseding group index instead.
  SELECT array_agg(es.stream_id) FILTER (WHERE es.supersede_key IS NOT NULL),
         array_agg(COALESCE(es.supersede_group, es.event_type)) FILTER (WHERE es.supersede_key IS NOT NULL),
         array_agg(es.supersede_key) FILTER (WHERE es.supersede_key IS NOT NULL)
    INTO v_streams, v_groups, v_keys
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids);

  WITH lane_rows AS (
    SELECT es.commit_sequence, es.supersede_slot_at, es.event_type, es.supersede_slot_type
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(p_event_ids) AND es.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(es)
    UNION
    -- 1303 (#3046): the rows sharing those keys, in one scan of idx_event_store_superseding_group bounded by the keys'
    -- streams (its leading column) and the partial index's predicate. A join to the keys left a generic plan free to read
    -- the whole index once per changed row.
    SELECT k.commit_sequence, k.supersede_slot_at, k.event_type, k.supersede_slot_type
    FROM __SCHEMA__.wh_event_store k
    WHERE k.stream_id = ANY(v_streams)
      AND k.supersede_key IS NOT NULL
      AND (k.stream_id, COALESCE(k.supersede_group, k.event_type), k.supersede_key)
          IN (SELECT g.s, g.grp, g.k FROM unnest(v_streams, v_groups, v_keys) AS g(s, grp, k))
      AND k.origin_service_id IS NULL AND __DIGEST_ELIGIBLE_V2__(k)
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
  'Internal (#3046): notes, for this transaction, the positions above the local lane''s sealed end that a change of the given events reaches: each given row in the local lane the rule counts, and each such row sharing a superseding key with one of them, at its position and its key''s place, for its type and its slot type. Called while the rows are in the lane. 1303: the keys are read by primary key, and the rows sharing them in one bounded scan of idx_event_store_superseding_group.';
