-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Convergence snapshot export (#3010). Docs: resilience/integrity-convergence-harness#exporting-a-snapshot
--
-- Read-only. Run by Export-ConvergenceSnapshot.ps1 through psql, in a session set read-only, with three psql variables:
--   spec  the contents of convergence-snapshot-tables.json (which tables, how each column is scrubbed)
--   salt  a secret shared by every database exported into one snapshot, so equal values map equally on every side
--   mode  'anonymized' (a file that may be committed) or 'raw' (local diagnosis only, never committed)
-- The harness runs the same generator through its own connection (ConvergenceSnapshot.ExportAsync), so the export an
-- operator runs is the export the tests prove.
--
-- How it works: the generator query below reads the specification and the database's own catalog and produces one SELECT
-- per exported table; psql's \gexec runs each, and every row comes out as one line of JSON:
--   {"table": "wh_event_store", "row": {...scrubbed columns...}}
-- The first line is the manifest: {"manifest": {"formatVersion": 1, "anonymized": ..., "serviceId": ..., ...}}.
--
-- Both modes: payload bodies are never exported, and names (types, tenants, services, keys, free text) are aliased. A text
-- or document column the specification does not classify stops the export with an error naming it.
--
-- Anonymized (owner's decision on #3010): every id is remapped through one mapping derived from the salt, every timestamp
-- (and the time inside each id) moves by one offset derived from the salt, and every stream digest is recomputed over the
-- remapped ids, so the file does not resemble its source and replays to the same verdict. A value that folds ids the
-- snapshot does not hold cannot be recomputed under a remap; the export then REFUSES, naming what blocked it: carried
-- folds of cut, purged or archived history, stream buckets that fold events not held, sealed epochs, removed-history
-- folds, derived composite-child ids, and every other fold the export does not recompute.

\set ON_ERROR_STOP on
\pset format unaligned
\pset tuples_only on
\pset pager off

WITH spec AS (
  SELECT :'spec'::jsonb AS doc, :'salt'::text AS salt, :'mode'::text = 'anonymized' AS anonymized,
         -- Between one and three years back, the same for every database of the snapshot.
         -((365::bigint * 86400000) + (abs(hashtextextended(:'salt'::text, 7)) % (730::bigint * 86400000))) AS shift_ms
),
-- The id mapping, as a template over # (the uuid expression): the empty uuid (a lane sentinel) stays; any other id keeps
-- the shape of a version-7 id, its time moved by the shift, and the rest drawn from the salt and the id.
idmap AS (
  SELECT replace(replace(
    'CASE WHEN # IS NULL THEN NULL WHEN # = ''00000000-0000-0000-0000-000000000000''::uuid THEN # ELSE ('
    || 'lpad(to_hex(GREATEST((''x'' || substr(replace(#::text, ''-'', ''''), 1, 12))::bit(48)::bigint + %SHIFT%, 0)), 12, ''0'') '
    || '|| ''7'' || substr(md5(%SALT% || ''|u|'' || #::text), 1, 3) '
    || '|| substr(''89ab'', ((''x'' || substr(md5(%SALT% || ''|u|'' || #::text), 4, 1))::bit(4)::int % 4) + 1, 1) '
    || '|| substr(md5(%SALT% || ''|u|'' || #::text), 5, 15))::uuid END',
    '%SALT%', quote_literal(salt)), '%SHIFT%', shift_ms::text) AS f
  FROM spec
),
tables AS (
  SELECT t.value AS def, t.value ->> 'name' AS name, t.ordinality AS ord
  FROM spec, jsonb_array_elements(spec.doc -> 'tables') WITH ORDINALITY AS t(value, ordinality)
  WHERE EXISTS (SELECT 1 FROM pg_tables p WHERE p.schemaname = current_schema() AND p.tablename = t.value ->> 'name')
),
columns AS (
  SELECT tb.name, tb.ord, c.column_name, c.ordinal_position, c.udt_name,
         CASE
           WHEN tb.def -> 'scrub' ->> c.column_name IS NOT NULL THEN tb.def -> 'scrub' ->> c.column_name
           WHEN NOT (SELECT anonymized FROM spec) THEN 'keep'
           WHEN tb.name = 'wh_stream_digests' AND c.column_name IN ('digest_lo', 'digest_hi', 'id_lo', 'id_hi') THEN 'refold'
           WHEN c.udt_name = 'uuid' THEN 'id'
           WHEN c.udt_name = '_uuid' THEN 'idArray'
           WHEN c.udt_name = 'timestamptz' THEN 'time'
           ELSE 'keep'
         END AS kind,
         tb.def -> 'scrub' ->> c.column_name IS NULL
           AND c.udt_name IN ('text', 'varchar', 'bpchar', 'jsonb', 'json', '_text', '_varchar') AS unclassified_text
  FROM tables tb
  JOIN information_schema.columns c ON c.table_schema = current_schema() AND c.table_name = tb.name
),
unclassified AS (
  SELECT string_agg(name || '.' || column_name, ', ' ORDER BY name, column_name) AS names
  FROM columns WHERE unclassified_text
),
-- What blocks an anonymized export: every value that folds ids the snapshot cannot remap.
fold_tables AS (
  -- Tables the specification marks as folds or derived ids the export does not recompute, and every other exported table
  -- with a fold column (a 64-bit lane named *_lo or *_hi, digest_* or fold_*): non-empty, they block.
  SELECT DISTINCT tb.name
  FROM tables tb
  JOIN information_schema.columns c ON c.table_schema = current_schema() AND c.table_name = tb.name
  WHERE tb.name <> 'wh_stream_digests'
    AND (tb.def ->> 'anonymize' = 'refuseIfAny'
         OR (c.udt_name = 'int8' AND (c.column_name ~ '_(lo|hi)$' OR c.column_name ~ '^(digest|fold)_')))
),
blocked AS (
  SELECT
    'SELECT (''refusing an anonymized export, these values cannot be recomputed under a remap: '' || string_agg(reason, ''; '' ORDER BY reason))::int '
    || 'FROM (' || string_agg(check_sql, ' UNION ALL ') || ') b(reason) HAVING count(*) > 0' AS stmt
  FROM (
    SELECT format('SELECT %L || count(*) || '' row(s)'' AS reason FROM %I HAVING count(*) > 0',
                  name || ': a fold or derived id the export does not recompute, ', name) AS check_sql
    FROM fold_tables
    UNION ALL
    SELECT 'SELECT ''wh_stream_digests: carried folds of cut, purged or archived history, '' || count(*) || '' bucket(s), e.g. stream '' '
           || '|| min(stream_id::text) FROM wh_stream_digests WHERE COALESCE(carried_count, 0) <> 0 OR COALESCE(carried_lo, 0) <> 0 OR COALESCE(carried_hi, 0) <> 0 '
           || 'OR COALESCE(carried_id_lo, 0) <> 0 OR COALESCE(carried_id_hi, 0) <> 0 HAVING count(*) > 0'
    UNION ALL
    SELECT 'SELECT ''wh_stream_digests: buckets that fold events the snapshot does not hold, '' || count(*) || '', e.g. stream '' '
           || '|| min(d.stream_id::text) FROM wh_stream_digests d WHERE ROW(d.digest_lo, d.digest_hi) IS DISTINCT FROM ('
           || 'SELECT ROW(bit_xor(hashtextextended(e.event_id::text, 0)), bit_xor(hashtextextended(e.event_id::text, 1))) FROM wh_event_store e '
           || 'WHERE COALESCE(e.origin_service_id, ''00000000-0000-0000-0000-000000000000''::uuid) = d.origin_service_id '
           || 'AND COALESCE(e.scope ->> ''t'', '''') = d.scope_tenant AND e.event_type = d.event_type AND e.stream_id = d.stream_id) '
           || 'HAVING count(*) > 0'
    UNION ALL
    SELECT 'SELECT ''derived composite-child ids (events sharing the first 80 bits of their id): '' || count(*) || '' prefix(es)'' '
           || 'FROM (SELECT left(replace(event_id::text, ''-'', ''''), 20) FROM (SELECT event_id FROM wh_event_store '
           || 'UNION SELECT event_id FROM wh_event_archive) x GROUP BY 1 HAVING count(*) > 1) y HAVING count(*) > 0'
  ) checks(check_sql)
),
expressions AS (
  -- Each kind is a template over @ (the column), %SALT% (the salt, quoted) and %SHIFT% (the time shift in milliseconds);
  -- the id mapping is applied by putting the column in place of its #.
  SELECT c.name, c.ord, c.ordinal_position, c.column_name,
         replace(replace(replace(
           CASE c.kind
             WHEN 'keep' THEN '@'
             WHEN 'type' THEN
               'CASE WHEN @ IS NULL THEN NULL WHEN position('','' in @) = 0 '
               || 'THEN ''Scrubbed.T'' || substr(md5(%SALT% || ''|t|'' || @), 1, 16) '
               || 'ELSE ''Scrubbed.T'' || substr(md5(%SALT% || ''|t|'' || split_part(@, '','', 1) || '','' || btrim(split_part(@, '','', 2))), 1, 16) '
               || '|| '', Scrubbed'' || COALESCE(substring(@ from ''^[^,]*,[^,]*(,.*)$''), '''') END'
             WHEN 'typeArray' THEN
               'CASE WHEN @ IS NULL THEN NULL ELSE ARRAY(SELECT CASE WHEN x IS NULL THEN NULL WHEN position('','' in x) = 0 '
               || 'THEN ''Scrubbed.T'' || substr(md5(%SALT% || ''|t|'' || x), 1, 16) '
               || 'ELSE ''Scrubbed.T'' || substr(md5(%SALT% || ''|t|'' || split_part(x, '','', 1) || '','' || btrim(split_part(x, '','', 2))), 1, 16) '
               || '|| '', Scrubbed'' || COALESCE(substring(x from ''^[^,]*,[^,]*(,.*)$''), '''') END FROM unnest(@) AS u(x)) END'
             WHEN 'typeRanges' THEN
               'CASE WHEN @ IS NULL OR jsonb_typeof(@) <> ''array'' THEN @ ELSE (SELECT COALESCE(jsonb_agg(CASE '
               || 'WHEN x ->> ''t'' IS NULL THEN x WHEN position('','' in (x ->> ''t'')) = 0 '
               || 'THEN jsonb_set(x, ''{t}'', to_jsonb(''Scrubbed.T'' || substr(md5(%SALT% || ''|t|'' || (x ->> ''t'')), 1, 16))) '
               || 'ELSE jsonb_set(x, ''{t}'', to_jsonb(''Scrubbed.T'' || substr(md5(%SALT% || ''|t|'' || split_part((x ->> ''t''), '','', 1) '
               || '|| '','' || btrim(split_part((x ->> ''t''), '','', 2))), 1, 16) || '', Scrubbed'' '
               || '|| COALESCE(substring((x ->> ''t'') from ''^[^,]*,[^,]*(,.*)$''), ''''))) END ORDER BY o), ''[]''::jsonb) '
               || 'FROM jsonb_array_elements(@) WITH ORDINALITY AS u(x, o)) END'
             WHEN 'tenant' THEN
               'CASE WHEN @ IS NULL THEN NULL WHEN @ = '''' THEN '''' ELSE ''t-'' || substr(md5(%SALT% || ''|n|'' || @), 1, 16) END'
             WHEN 'tenantArray' THEN
               'CASE WHEN @ IS NULL THEN NULL ELSE ARRAY(SELECT CASE WHEN x IS NULL THEN NULL WHEN x = '''' THEN '''' '
               || 'ELSE ''t-'' || substr(md5(%SALT% || ''|n|'' || x), 1, 16) END FROM unnest(@) AS u(x)) END'
             WHEN 'scope' THEN
               'CASE WHEN @ IS NULL OR jsonb_typeof(@) <> ''object'' THEN @ '
               || 'ELSE jsonb_strip_nulls(jsonb_build_object(''t'', CASE WHEN @ ->> ''t'' IS NULL THEN NULL WHEN @ ->> ''t'' = '''' THEN '''' '
               || 'ELSE ''t-'' || substr(md5(%SALT% || ''|n|'' || (@ ->> ''t'')), 1, 16) END)) END'
             WHEN 'service' THEN 'CASE WHEN @ IS NULL THEN NULL ELSE ''s-'' || substr(md5(%SALT% || ''|s|'' || @), 1, 12) END'
             WHEN 'key' THEN 'CASE WHEN @ IS NULL THEN NULL ELSE ''k-'' || substr(md5(%SALT% || ''|k|'' || @), 1, 20) END'
             WHEN 'payload' THEN 'CASE WHEN @ IS NULL THEN NULL ELSE ''{}''::jsonb END'
             WHEN 'hopCause' THEN
               CASE WHEN (SELECT anonymized FROM spec)
                 THEN 'CASE WHEN @ IS NULL THEN NULL WHEN NOT COALESCE(@ -> ''Hops'' -> 0 ->> ''ca'' ~* ''^[0-9a-f-]{36}$'', false) THEN ''{}''::jsonb '
                      || 'ELSE jsonb_build_object(''Hops'', jsonb_build_array(jsonb_build_object(''ca'', '
                      || replace((SELECT f FROM idmap), '#', '((@ -> ''Hops'' -> 0 ->> ''ca'')::uuid)') || '))) END'
                 ELSE 'CASE WHEN @ IS NULL THEN NULL WHEN @ -> ''Hops'' -> 0 ->> ''ca'' IS NULL THEN ''{}''::jsonb '
                      || 'ELSE jsonb_build_object(''Hops'', jsonb_build_array(jsonb_build_object(''ca'', @ -> ''Hops'' -> 0 ->> ''ca''))) END'
               END
             WHEN 'redact' THEN 'CASE WHEN @ IS NULL THEN NULL ELSE ''redacted'' END'
             WHEN 'null' THEN 'NULL'
             WHEN 'id' THEN replace((SELECT f FROM idmap), '#', '@')
             WHEN 'idArray' THEN 'CASE WHEN @ IS NULL THEN NULL ELSE ARRAY(SELECT ' || replace((SELECT f FROM idmap), '#', 'x') || ' FROM unnest(@) AS u(x)) END'
             WHEN 'time' THEN '@ + (%SHIFT% * interval ''1 millisecond'')'
             WHEN 'refold' THEN
               -- A stream bucket, recomputed over the remapped ids of exactly the events it folds (the refusal above
               -- guarantees it folds nothing else); an id lane left unkept stays unkept.
               'CASE WHEN @ IS NULL THEN NULL ELSE (SELECT bit_xor('
               || CASE c.column_name
                    WHEN 'digest_lo' THEN 'hashtextextended(' || replace((SELECT f FROM idmap), '#', 'e.event_id') || '::text, 0)'
                    WHEN 'digest_hi' THEN 'hashtextextended(' || replace((SELECT f FROM idmap), '#', 'e.event_id') || '::text, 1)'
                    WHEN 'id_lo' THEN '(''x'' || encode(substring(uuid_send(' || replace((SELECT f FROM idmap), '#', 'e.event_id') || ') FROM 1 FOR 8), ''hex''))::bit(64)::bigint'
                    ELSE '(''x'' || encode(substring(uuid_send(' || replace((SELECT f FROM idmap), '#', 'e.event_id') || ') FROM 9 FOR 8), ''hex''))::bit(64)::bigint'
                  END
               || ') FROM wh_event_store e WHERE COALESCE(e.origin_service_id, ''00000000-0000-0000-0000-000000000000''::uuid) = src.origin_service_id '
               || 'AND COALESCE(e.scope ->> ''t'', '''') = src.scope_tenant AND e.event_type = src.event_type AND e.stream_id = src.stream_id) END'
             ELSE format('%L::int', 'unknown scrub kind ' || c.kind)
           END,
           '%SALT%', (SELECT quote_literal(salt) FROM spec)),
           '%SHIFT%', (SELECT shift_ms::text FROM spec)),
           '@', 'src.' || quote_ident(c.column_name)) AS expr
  FROM columns c
)
SELECT stmt FROM (
  -- A column nobody classified stops the export here, naming it.
  SELECT 0 AS ord, format('SELECT %L::int', 'refusing to export, unclassified text columns: ' || u.names) AS stmt
  FROM unclassified u WHERE u.names IS NOT NULL
  UNION ALL
  -- An anonymized export of values it cannot recompute stops here, naming them.
  SELECT 0, b.stmt FROM blocked b WHERE (SELECT anonymized FROM spec)
  UNION ALL
  SELECT 1, format(
    'SELECT jsonb_build_object(''manifest'', jsonb_build_object(''formatVersion'', %s, ''anonymized'', %s, ''notice'', %L, '
    || '''serviceId'', (SELECT %s FROM wh_service_config src LIMIT 1), '
    || '''saltCheck'', substr(md5(%L), 1, 8), ''migration'', (SELECT file_name FROM wh_schema_migrations WHERE file_name ~ ''^[0-9]+_'' ORDER BY substring(file_name from ''^([0-9]+)_'')::int DESC LIMIT 1)))::text',
    (SELECT (doc ->> 'formatVersion')::int FROM spec),
    CASE WHEN (SELECT anonymized FROM spec) THEN 'true' ELSE 'false' END,
    CASE WHEN (SELECT anonymized FROM spec)
      THEN 'Anonymized: ids, names and times remapped, payloads dropped, digests recomputed. It may be committed.'
      ELSE 'RAW: holds the source database''s ids and times. For local diagnosis only: never commit it, never copy it into a repository.'
    END,
    CASE WHEN (SELECT anonymized FROM spec) THEN replace((SELECT f FROM idmap), '#', 'src.service_id') ELSE 'src.service_id' END,
    (SELECT salt FROM spec) || '|check')
  UNION ALL
  SELECT 1 + tb.ord, format(
    'SELECT jsonb_build_object(''table'', %L, ''row'', to_jsonb(r))::text FROM (SELECT %s FROM %I src%s ORDER BY %s) r',
    tb.name,
    (SELECT string_agg(e.expr || ' AS ' || quote_ident(e.column_name), ', ' ORDER BY e.ordinal_position) FROM expressions e WHERE e.name = tb.name),
    tb.name,
    CASE WHEN tb.def ->> 'where' IS NULL THEN '' ELSE ' WHERE ' || (tb.def ->> 'where') END,
    tb.def ->> 'order')
  FROM tables tb
) generated
CROSS JOIN spec
ORDER BY ord
\gexec
