-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1318_TheReturnToWritersReadsOnePageOfTheLocalLane.sql
-- Date: 2026-12-13
-- Description: The return of other services' events from the local lane reads one page of the lane per call, from a
--              cursor, and says when it has read the lane through (#3069).
--
--              1276's wh_integrity_return_to_writers read every local row of the returned types on each call and
--              evaluated each one's first hop (a read of its metadata) before taking the lowest p_limit, so its cost grew
--              with the lane, not with its page. On a consumer of about 17 M events it passed the command timeout on every
--              maintenance pass, and the return never finished.
--
--                wh_integrity_return_to_writers_page   (new) the next p_max_read rows of the local commit order after its
--                                 cursor (idx_event_store_commit_sequence, one range read), of which the local rows of
--                                 p_event_types whose first hop names a known service other than this one move to that
--                                 service's lane, at most p_limit, lowest position first, through
--                                 _wh_integrity_move_origins, as 1276's do. The cursor (setting
--                                 integrity_returned_to_writers_cursor) is kept with the ownership map's fingerprint: a
--                                 new map starts from the lane's start. Each row it answers says whether the call read the
--                                 lane through; one with no type says so when nothing moved.
--
--              1276's function stays, for an instance of an earlier release; this release's step calls the page.
--
--              Cost: at most p_max_read rows read and first hops evaluated per call, whatever the lane's size. The
--              function turns off sequential and bitmap scans, so the page is a range read of the commit sequence index
--              whatever the planner estimates for a small lane: a lane read in full and sorted is the cost it removes.
--
-- Reversal: reversible (the down file drops the function and the cursor)
-- Dependencies: 1276 (_wh_integrity_move_origins, _wh_first_hop_known_origin, the return)
-- Objects: wh_integrity_return_to_writers_page; wh_settings row integrity_returned_to_writers_cursor
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_return_to_writers_page');
-- <docs>resilience/stream-integrity#another-services-events-leave-the-local-lane-together</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.Page.cs:ReturnToWriters_OnALargeLane_ReadsAtMostItsPagePerCallAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.Page.cs:ReturnToWriters_ByPage_StopsAtItsLimit_AndResumesThere_AndANewMapStartsAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_return_to_writers_page(
  p_event_types TEXT[],
  p_limit INTEGER,
  p_max_read INTEGER,
  p_fingerprint TEXT
) RETURNS TABLE(event_type TEXT, writer_service_id UUID, returned_count INTEGER, read_through BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  c_cursor_key CONSTANT TEXT := 'integrity_returned_to_writers_cursor';
  v_local_service_id UUID;
  v_cursor TEXT;
  v_after BIGINT := 0;
  v_read INTEGER;
  v_page_end BIGINT;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_writers UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  v_marks BOOLEAN[];
  v_last_moved BIGINT;
  v_moved INTEGER;
  v_through BOOLEAN;
BEGIN
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  SELECT s.setting_value INTO v_cursor FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key FOR UPDATE;
  IF v_cursor IS NOT NULL AND split_part(v_cursor, '|', 1) = COALESCE(p_fingerprint, '') THEN
    v_after := split_part(v_cursor, '|', 2)::bigint;
  END IF;

  -- One page of the local commit order: a range read of the commit sequence index, whatever the lane's size.
  WITH page AS (
    SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type, es.flags,
           es.commit_sequence, es.origin_service_id, __DIGEST_ELIGIBLE_V2__(es) AS digested
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence > v_after
    ORDER BY es.commit_sequence
    LIMIT GREATEST(p_max_read, 1)
  ),
  candidates AS (
    SELECT p.event_id, p.stream_id, p.tenant_scope, p.event_type, p.digested, p.commit_sequence,
           COALESCE(p.flags, 0) & 4 <> 0 AS mark,
           __SCHEMA__._wh_first_hop_known_origin(p.event_id, eb.metadata, p.flags, NULL) AS writer
    FROM page p
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = p.event_id
    WHERE p.origin_service_id IS NULL AND p.event_type = ANY(COALESCE(p_event_types, ARRAY[]::TEXT[]))
  ),
  taken AS (
    SELECT c.* FROM candidates c
    WHERE c.writer IS NOT NULL AND c.writer IS DISTINCT FROM v_local_service_id
    ORDER BY c.commit_sequence
    LIMIT GREATEST(p_limit, 0)
  )
  SELECT (SELECT count(*)::int FROM page), (SELECT max(pg.commit_sequence) FROM page pg),
         array_agg(t.event_id ORDER BY t.commit_sequence), array_agg(t.stream_id ORDER BY t.commit_sequence),
         array_agg(t.tenant_scope ORDER BY t.commit_sequence), array_agg(t.event_type ORDER BY t.commit_sequence),
         array_agg(__EMPTY_UUID__::uuid ORDER BY t.commit_sequence), array_agg(t.writer ORDER BY t.commit_sequence),
         array_agg(NULL::bigint ORDER BY t.commit_sequence), array_agg(t.digested ORDER BY t.commit_sequence),
         array_agg(t.mark ORDER BY t.commit_sequence), max(t.commit_sequence), count(t.event_id)::int
    INTO v_read, v_page_end, v_ids, v_streams, v_tenants, v_types, v_from, v_writers, v_sequences, v_digested, v_marks,
         v_last_moved, v_moved
  FROM (SELECT 1) one
  LEFT JOIN taken t ON TRUE;

  -- Stopped at its limit, the next call resumes after the last row it moved; otherwise after the page. A page shorter than
  -- asked reached the lane's end.
  v_through := v_read < GREATEST(p_max_read, 1) AND v_moved < GREATEST(p_limit, 0);
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES (c_cursor_key,
          COALESCE(p_fingerprint, '') || '|' ||
            (CASE WHEN v_moved >= GREATEST(p_limit, 0) THEN COALESCE(v_last_moved, v_after) ELSE COALESCE(v_page_end, v_after) END)::text,
          'string', 'The ownership map and local commit sequence the return of other services'' events reached (#3069, migration 1318).',
          NOW(), 'wh_integrity_return_to_writers_page')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = EXCLUDED.updated_at;

  IF v_moved = 0 THEN
    RETURN QUERY SELECT NULL::text, NULL::uuid, 0, v_through;
    RETURN;
  END IF;

  -- No sequences: the local epochs the rows leave are refolded by the store's triggers at commit, with one bump.
  PERFORM __SCHEMA__._wh_integrity_move_origins(v_ids, v_streams, v_tenants, v_types, v_from, v_writers, v_sequences,
                                                v_digested, v_marks);

  RETURN QUERY
  SELECT m.event_type, m.writer, COUNT(*)::int, v_through
  FROM unnest(v_types, v_writers) AS m(event_type, writer)
  GROUP BY m.event_type, m.writer
  ORDER BY m.event_type, m.writer;
END;
$$ LANGUAGE plpgsql SET enable_seqscan = off SET enable_bitmapscan = off;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_return_to_writers_page(TEXT[], INTEGER, INTEGER, TEXT) IS
  '1318 (#3069): reads the next p_max_read rows of the local commit order after the cursor kept for p_fingerprint, and moves to its writer''s lane each local row of p_event_types whose first hop names a known service other than this one, at most p_limit, lowest position first, as 1276 does. Each answered row says whether the call read the lane through (one with no type when nothing moved).';
