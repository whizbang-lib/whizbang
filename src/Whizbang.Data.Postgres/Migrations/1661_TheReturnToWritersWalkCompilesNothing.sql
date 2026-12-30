-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1661_TheReturnToWritersWalkCompilesNothing.sql
-- Date: 2026-12-25
-- Description: The return of other services' events from the local lane runs its statements without JIT compilation (#3148).
--
--              1345's walk turns sequential and bitmap scans off, so it reads its page through the commit sequence index.
--              PostgreSQL prices a scan it was told not to use at 10,000,000,000, so a statement that reads any small table
--              with no usable index costs far more than jit_above_cost on paper, and every call of the walk compiled its
--              statements: hundreds of milliseconds of compilation for a page read of about 31 buffers.
--
--                wh_integrity_return_to_writers_page   1345's definition copied whole, with SET jit = off beside the
--                                 scan settings that cause the price. The setting holds for the functions the walk
--                                 calls and ends with the call.
--
--              Cost: what the walk reads and writes is unchanged; it no longer compiles.
--
--              Rolling deploys: the signature is unchanged, so an instance of an earlier release calls this definition.
--
-- Reversal: reversible (the down file restores 1345's page)
-- Dependencies: 1345 (wh_integrity_return_to_writers_page)
-- Objects: wh_integrity_return_to_writers_page
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── wh_integrity_return_to_writers_page: last word 1345, copied whole; 1661 turns JIT off for its statements ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_return_to_writers_page');
-- <docs>resilience/stream-integrity#another-services-events-leave-the-local-lane-together</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.Page.cs:ReturnToWriters_OnALargeLane_ReadsAtMostItsPagePerCallAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.Page.cs:ReturnToWriters_ByPage_StopsAtItsLimit_AndResumesThere_AndANewMapStartsAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.ReturnWalk.cs:ReturnWalk_OnALargeLocalLaneTheOriginWroteNoneOf_ReadsOnePagePerCall_UnderAPassOverTheTableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.ReturnWalk.cs:ReturnWalk_ResumesWhereItStopped_AcrossCallsAndANewStepAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.ReturnWalk.cs:ReturnWalk_AMisattributedRowAnywhereInTheLane_IsReturnedWithinOnePassOfPagesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.ReturnWalk.cs:ReturnWalk_ParkedAtTheLanesEnd_ReadsOnlyTheRowsWrittenSinceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.cs:Step_ReturnsAnotherServicesEventsFromTheLocalLane_AndThenOnlyThoseWrittenSinceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MisattributedOriginCorrectionSqlTests.ReturnWalkJit.cs:ReturnWalk_WithJitOnAtItsDefaults_CompilesNoneOfItsStatementsAsync</tests>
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
  -- 1345: the page's local rows of the listed types, in commit order, with their stored metadata.
  v_page_ids UUID[];
  v_page_streams UUID[];
  v_page_tenants TEXT[];
  v_page_types TEXT[];
  v_page_flags INTEGER[];
  v_page_origins UUID[];
  v_page_digested BOOLEAN[];
  v_page_commits BIGINT[];
  v_page_metadata JSONB[];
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

  -- One page of the local commit order: a range read of the commit sequence index, whatever the lane's size. 1345: the
  -- page's local rows of the listed types and their bodies, each read once; the listed types filter inside the page.
  WITH page AS MATERIALIZED (
    SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type, es.flags,
           es.commit_sequence, __DIGEST_ELIGIBLE_V2__(es) AS digested,
           (es.origin_service_id IS NULL AND es.event_type = ANY(COALESCE(p_event_types, ARRAY[]::TEXT[]))) AS listed
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence > v_after
    ORDER BY es.commit_sequence
    LIMIT GREATEST(p_max_read, 1)
  ),
  bodies AS MATERIALIZED (
    SELECT eb.event_id, eb.metadata
    FROM __SCHEMA__.wh_event_body eb
    WHERE eb.event_id = ANY(ARRAY(SELECT p.event_id FROM page p WHERE p.listed))
  )
  SELECT count(*)::int, max(p.commit_sequence),
         array_agg(p.event_id ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(p.stream_id ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(p.tenant_scope ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(p.event_type ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(p.flags ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(NULL::uuid ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(p.digested ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(p.commit_sequence ORDER BY p.commit_sequence) FILTER (WHERE p.listed),
         array_agg(bd.metadata ORDER BY p.commit_sequence) FILTER (WHERE p.listed)
    INTO v_read, v_page_end, v_page_ids, v_page_streams, v_page_tenants, v_page_types, v_page_flags, v_page_origins,
         v_page_digested, v_page_commits, v_page_metadata
  FROM page p
  LEFT JOIN bodies bd ON bd.event_id = p.event_id;

  -- 1345: the listed rows whose first hop names a known service other than this one, through 1325's rule for every row at
  -- once (the rows have no origin, as 1318 asked the one-row rule with none), at most p_limit, lowest position first.
  SELECT array_agg(t.event_id ORDER BY t.commit_sequence), array_agg(t.stream_id ORDER BY t.commit_sequence),
         array_agg(t.tenant_scope ORDER BY t.commit_sequence), array_agg(t.event_type ORDER BY t.commit_sequence),
         array_agg(__EMPTY_UUID__::uuid ORDER BY t.commit_sequence), array_agg(t.writer ORDER BY t.commit_sequence),
         array_agg(NULL::bigint ORDER BY t.commit_sequence), array_agg(t.digested ORDER BY t.commit_sequence),
         array_agg(t.mark ORDER BY t.commit_sequence), max(t.commit_sequence), count(*)::int
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_writers, v_sequences, v_digested, v_marks, v_last_moved, v_moved
  FROM (
    SELECT r.event_id, r.stream_id, r.tenant_scope, r.event_type, r.digested, r.commit_sequence,
           COALESCE(r.flags, 0) & 4 <> 0 AS mark, fh.origin_service_id AS writer
    FROM unnest(v_page_ids, v_page_streams, v_page_tenants, v_page_types, v_page_flags, v_page_digested, v_page_commits)
      AS r(event_id, stream_id, tenant_scope, event_type, flags, digested, commit_sequence)
    JOIN __SCHEMA__._wh_first_hop_known_origins(v_page_ids, v_page_metadata, v_page_flags, v_page_origins) fh
      ON fh.event_id = r.event_id
    WHERE fh.origin_service_id IS DISTINCT FROM v_local_service_id
    ORDER BY r.commit_sequence
    LIMIT GREATEST(p_limit, 0)
  ) t;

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
-- 1661 (#3148): jit off, because the scan settings beside it price a read of a few buffers past jit_above_cost.
$$ LANGUAGE plpgsql SET enable_seqscan = off SET enable_bitmapscan = off SET jit = off;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_return_to_writers_page(TEXT[], INTEGER, INTEGER, TEXT) IS
  '1318 (#3069): reads the next p_max_read rows of the local commit order after the cursor kept for p_fingerprint, and moves to its writer''s lane each local row of p_event_types whose first hop names a known service other than this one, at most p_limit, lowest position first, as 1276 does. Each answered row says whether the call read the lane through (one with no type when nothing moved). '
  '1345 (#3087): the page''s bodies are read once and its first hops together (_wh_first_hop_known_origins); at the lane''s end the cursor parks at the high-water and a later call reads only the rows above it. '
  '1661 (#3148): JIT is off for the walk''s statements.';
