-- Convergence snapshot export (#3010). Docs: resilience/integrity-convergence-harness#exporting-a-snapshot
--
-- Read-only. Run by Export-ConvergenceSnapshot.ps1 through psql, in a session set read-only, with two psql variables:
--   spec  the contents of convergence-snapshot-tables.json (which tables, how each column is scrubbed)
--   salt  a secret shared by every database exported into one snapshot, so equal names alias equally on every side
-- The harness runs the same generator through its own connection (ConvergenceSnapshot.ExportAsync), so the export an
-- operator runs is the export the tests prove.
--
-- How it works: the generator query below reads the specification and the database's own catalog and produces one SELECT
-- per exported table; psql's \gexec runs each, and every row comes out as one line of JSON:
--   {"table": "wh_event_store", "row": {...scrubbed columns...}}
-- The first line is the manifest: {"manifest": {"formatVersion": 1, "serviceId": ..., "saltCheck": ..., "migration": ...}}.
--
-- Safety: a text or document column the specification does not classify stops the export with an error naming it, so a
-- column added by a later release can never leak a name. Payload bodies are never exported.

\set ON_ERROR_STOP on
\pset format unaligned
\pset tuples_only on
\pset pager off

WITH spec AS (
  SELECT :'spec'::jsonb AS doc, :'salt'::text AS salt
),
tables AS (
  SELECT t.value AS def, t.value ->> 'name' AS name, t.ordinality AS ord
  FROM spec, jsonb_array_elements(spec.doc -> 'tables') WITH ORDINALITY AS t(value, ordinality)
  WHERE EXISTS (SELECT 1 FROM pg_tables p WHERE p.schemaname = current_schema() AND p.tablename = t.value ->> 'name')
),
columns AS (
  SELECT tb.name, tb.ord, c.column_name, c.ordinal_position, c.udt_name,
         tb.def -> 'scrub' ->> c.column_name AS kind,
         c.udt_name IN ('text', 'varchar', 'bpchar', 'jsonb', 'json', '_text', '_varchar') AS is_text
  FROM tables tb
  JOIN information_schema.columns c ON c.table_schema = current_schema() AND c.table_name = tb.name
),
unclassified AS (
  SELECT string_agg(name || '.' || column_name, ', ' ORDER BY name, column_name) AS names
  FROM columns WHERE is_text AND kind IS NULL
),
expressions AS (
  -- Each kind is a template over @ (the column) and %SALT% (the salt, quoted): equal values alias equally on every
  -- database exported with the same salt, and an alias cannot be turned back into the name without it.
  SELECT c.name, c.ord, c.ordinal_position, c.column_name,
         replace(replace(
           CASE COALESCE(c.kind, 'keep')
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
               'CASE WHEN @ IS NULL THEN NULL WHEN @ -> ''Hops'' -> 0 ->> ''ca'' IS NULL THEN ''{}''::jsonb '
               || 'ELSE jsonb_build_object(''Hops'', jsonb_build_array(jsonb_build_object(''ca'', @ -> ''Hops'' -> 0 ->> ''ca''))) END'
             WHEN 'redact' THEN 'CASE WHEN @ IS NULL THEN NULL ELSE ''redacted'' END'
             WHEN 'null' THEN 'NULL'
             ELSE format('%L::int', 'unknown scrub kind ' || c.kind)
           END,
           '%SALT%', (SELECT quote_literal(salt) FROM spec)),
           '@', 'src.' || quote_ident(c.column_name)) AS expr
  FROM columns c
)
SELECT stmt FROM (
  -- A column nobody classified stops the export here, naming it.
  SELECT 0 AS ord, format('SELECT %L::int', 'refusing to export, unclassified text columns: ' || u.names) AS stmt
  FROM unclassified u WHERE u.names IS NOT NULL
  UNION ALL
  SELECT 1, format(
    'SELECT jsonb_build_object(''manifest'', jsonb_build_object(''formatVersion'', %s, ''serviceId'', (SELECT service_id FROM wh_service_config LIMIT 1), '
    || '''saltCheck'', substr(md5(%L), 1, 8), ''migration'', (SELECT file_name FROM wh_schema_migrations WHERE file_name ~ ''^[0-9]+_'' ORDER BY substring(file_name from ''^([0-9]+)_'')::int DESC LIMIT 1)))::text',
    (SELECT (doc ->> 'formatVersion')::int FROM spec), (SELECT salt FROM spec) || '|check')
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
