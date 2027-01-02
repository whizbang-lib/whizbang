-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1970_ThePurgeMarkerBackfillKeepsItsPlace.sql
-- Date: 2027-01-01
-- Description: The purge marker backfill reads the cursors in pages, from a place the store keeps, and records that it
--              finished (#3396).
--
--              wh_backfill_purge_markers (533) bounds the markers written, not the cursors read: with nothing left to mark
--              it reads every cursor of each purging perspective to find that out. Each process did so again after a
--              restart, and on a large store the statement timed out in every cycle and kept no progress.
--
--                wh_backfill_purge_markers_page   (new) reads the next p_page_size cursors in primary key order, marks the
--                       pairs 533 proves were purged, counts the missing rows it leaves unmarked, and keeps its place. One
--                       statement: a page that fails leaves the place where it was.
--
--              The place is the wh_settings row purge_marker_backfill: what the walk covers (a hash of the purging
--              perspective, event type and table triples), the last cursor read, the count so far, and whether it
--              finished. A finished walk reads nothing but that row, in any process, until what it covers changes; then it
--              starts again from the first cursor.
--
--              Cost: a maintenance read of one page of cursors by primary key, one probe of its perspective's table for each,
--              and one event read for each cursor whose row is missing. Nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: 533's functions stay as they are, and an instance of an earlier release goes on calling them.
--              Both write the same markers, and neither writes one that exists.
--
-- Reversal: reversible (the down file drops the function and its settings row; markers already written stay)
-- Dependencies: 533 (the rule for a proven purge), 180 (wh_stream_purge_markers), 211
--               (wh_perspective_registry.perspective_names), 028 (wh_settings)
-- Objects: wh_backfill_purge_markers_page
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_backfill_purge_markers_page');
-- Reads the next page of cursors after the place the store keeps. o_marked: the markers written. o_unmarked: on the page
-- that finishes the walk, the missing rows the whole walk left unmarked; 0 otherwise. o_finished: no cursor is left to read.
-- <docs>fundamentals/perspectives/perspectives-with-actions#purge-marker-backfill</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.Pages.cs:Page_MarksOnlyAProvenPurge_AndCountsTheOtherMissingRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.Pages.cs:Page_GoesOnFromTheLastCursorRead_WhicheverProcessAsksAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.Pages.cs:Page_WhenThePurgingTypesChange_StartsAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgeMarkerBackfillSqlTests.Pages.cs:Page_APerspectiveTwoTablesName_IsNeverMarkedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_backfill_purge_markers_page(
  p_perspectives TEXT[],
  p_event_types TEXT[],
  p_page_size INTEGER
) RETURNS TABLE(o_marked INTEGER, o_unmarked BIGINT, o_finished BOOLEAN) AS $$
DECLARE
  v_perspectives TEXT[];
  v_types        TEXT[];
  v_covers       TEXT;
  v_state        JSONB;
  v_streams      UUID[];
  v_names        TEXT[];
  v_read         INTEGER;
  v_table        RECORD;
  v_marked       INTEGER;
  v_unmarked     BIGINT;
  v_page_marked  INTEGER := 0;
  v_total        BIGINT;
  v_finished     BOOLEAN;
BEGIN
  SELECT COALESCE(array_agg(p.pname), '{}'), COALESCE(array_agg(p.etype), '{}')
    INTO v_perspectives, v_types
    FROM (SELECT DISTINCT g.pname, __SCHEMA__.normalize_event_type(g.etype) AS etype
            FROM unnest(p_perspectives, p_event_types) AS g(pname, etype)) p;

  SELECT md5(COALESCE(string_agg(x.triple, E'\n' ORDER BY x.triple COLLATE "C"), ''))
    INTO v_covers
    FROM (SELECT DISTINCT concat_ws(E'\t', r.table_name, p.pname, p.etype) AS triple
            FROM unnest(v_perspectives, v_types) AS p(pname, etype)
            JOIN __SCHEMA__.wh_perspective_registry r ON p.pname = ANY(r.perspective_names)) x;

  SELECT s.setting_value::jsonb INTO v_state
    FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'purge_marker_backfill';
  IF v_state ->> 'covers' = v_covers AND (v_state ->> 'finished')::BOOLEAN THEN
    RETURN QUERY SELECT 0, 0::BIGINT, TRUE;
    RETURN;
  END IF;

  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('purge_marker_backfill', '{}', 'json',
          '1970 (#3396): what the purge marker backfill covers, the last cursor it read, and whether it finished.',
          NOW(), 'wh_backfill_purge_markers_page')
  ON CONFLICT (setting_key) DO NOTHING;
  -- Two instances never read one page: the second waits here and goes on from the first one's place.
  SELECT s.setting_value::jsonb INTO v_state
    FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'purge_marker_backfill' FOR UPDATE;
  IF v_state ->> 'covers' IS DISTINCT FROM v_covers THEN
    v_state := '{}'::JSONB;
  ELSIF (v_state ->> 'finished')::BOOLEAN THEN
    RETURN QUERY SELECT 0, 0::BIGINT, TRUE;
    RETURN;
  END IF;
  v_total := COALESCE((v_state ->> 'unmarked')::BIGINT, 0);

  SELECT array_agg(c.stream_id ORDER BY c.stream_id, c.perspective_name),
         array_agg(c.perspective_name ORDER BY c.stream_id, c.perspective_name)
    INTO v_streams, v_names
    FROM (SELECT k.stream_id, k.perspective_name
            FROM __SCHEMA__.wh_perspective_cursors k
           WHERE (k.stream_id, k.perspective_name) >
                 (COALESCE((v_state ->> 'stream')::UUID, __EMPTY_UUID__::UUID), COALESCE(v_state ->> 'name', ''))
           ORDER BY k.stream_id, k.perspective_name
           LIMIT GREATEST(p_page_size, 1)) c;
  v_read := COALESCE(cardinality(v_streams), 0);
  v_finished := v_read < GREATEST(p_page_size, 1);

  -- Each existing table the registry names, with the page's perspectives that fold into it. Only one that folds into no
  -- other table is marked (533): a row missing from one table of two proves nothing.
  FOR v_table IN
    SELECT r.table_name, array_agg(DISTINCT n.perspective_name) AS names,
           COALESCE(array_agg(DISTINCT n.perspective_name) FILTER (WHERE NOT EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_perspective_registry o
              WHERE o.table_name <> r.table_name AND n.perspective_name = ANY(o.perspective_names))), '{}') AS sole_names
      FROM __SCHEMA__.wh_perspective_registry r
     CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
     WHERE n.perspective_name = ANY(v_names)
       AND EXISTS (SELECT 1 FROM information_schema.tables t
                    WHERE t.table_schema = replace('__SCHEMA__', '"', '')
                      AND t.table_name = r.table_name)
     GROUP BY r.table_name
     ORDER BY r.table_name
  LOOP
    EXECUTE format(
      'WITH rowless AS MATERIALIZED (
         SELECT c.stream_id, c.perspective_name, c.last_event_id, c.processed_at
           FROM unnest($1, $2) AS g(sid, pname)
           JOIN __SCHEMA__.wh_perspective_cursors c ON c.stream_id = g.sid AND c.perspective_name = g.pname
          WHERE g.pname = ANY($3)
            AND NOT EXISTS (SELECT 1 FROM %1$I.%2$I t WHERE t.id = c.stream_id)
            AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers m
                             WHERE m.stream_id = c.stream_id AND m.perspective_name IN (c.perspective_name, ''*''))
            AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
                             WHERE pe.stream_id = c.stream_id AND pe.perspective_name = c.perspective_name
                               AND pe.processed_at IS NULL)
       ), judged AS MATERIALIZED (
         SELECT r.*, r.perspective_name = ANY($4) AND EXISTS (
                  SELECT 1 FROM __SCHEMA__.wh_event_store e
                    JOIN unnest($5, $6) AS p(pname, etype) ON p.etype = e.event_type
                   WHERE e.event_id = r.last_event_id AND e.stream_id = r.stream_id
                     AND p.pname = r.perspective_name) AS proven
           FROM rowless r
       ), marked AS (
         INSERT INTO __SCHEMA__.wh_stream_purge_markers (stream_id, perspective_name, purged_at, purge_event_id)
         SELECT j.stream_id, j.perspective_name, COALESCE(j.processed_at, NOW()), j.last_event_id
           FROM judged j WHERE j.proven
         ON CONFLICT (stream_id, perspective_name) DO NOTHING
         RETURNING 1
       )
       SELECT (SELECT count(*) FROM marked)::INTEGER, (SELECT count(*) FROM judged j WHERE NOT j.proven)',
      replace('__SCHEMA__', '"', ''), v_table.table_name)
      INTO v_marked, v_unmarked
      USING v_streams, v_names, v_table.names, v_table.sole_names, v_perspectives, v_types;
    v_page_marked := v_page_marked + v_marked;
    v_total := v_total + v_unmarked;
  END LOOP;

  UPDATE __SCHEMA__.wh_settings s
     SET setting_value = jsonb_build_object(
           'covers', v_covers,
           'stream', COALESCE(v_streams[v_read]::TEXT, v_state ->> 'stream'),
           'name', COALESCE(v_names[v_read], v_state ->> 'name'),
           'unmarked', v_total,
           'finished', v_finished)::TEXT,
         updated_at = NOW(), updated_by = 'wh_backfill_purge_markers_page'
   WHERE s.setting_key = 'purge_marker_backfill';

  RETURN QUERY SELECT v_page_marked, CASE WHEN v_finished THEN v_total ELSE 0 END, v_finished;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_backfill_purge_markers_page(TEXT[], TEXT[], INTEGER) IS
  '1970 (#3396): the next page of the purge marker backfill: reads p_page_size cursors after the place kept in the '
  'wh_settings row purge_marker_backfill, writes the markers 533''s rule proves, and keeps its place. Once finished it '
  'reads nothing until the purging perspectives, event types or tables it covers change.';
