-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 562_StrongIdsStoredAsUuidStrings.sql
-- Date: 2026-11-24
-- Description: The stored-form rewrite that brings a strongly-typed id inside a perspective document from the object
--              {"Value": "<uuid>"} to the UUID string itself (#2518).
--
--              A [WhizbangId] in a perspective document is now stored as a UUID string, the same as a Guid and as the
--              transport writes it, once the whole fleet reads it (below), by both writers of the document: Entity Framework, whose type mapping makes the id
--              a uuid scalar, and the serializer the atomic upsert writes with. A document written before stores each
--              id as an object. The readers take either form, but a query that compares an id casts the stored text to
--              uuid unless it is told to take either form; so the object form is rewritten, per table, journaled in
--              wh_stored_form_migrations under 'strong-id-scalar:<table>:<shape>' and settled by the first complete
--              pass that converts nothing.
--
--              The rewrite runs a batch at a time, each batch its own transaction under the rewrite's own lock, and records
--              in the journal the last primary key it reached (resume_key) and what the current pass has converted
--              (pass_rows_converted). Startup runs one budgeted slice and the maintenance cycle carries on from the
--              saved key, so a table of any size finishes; a restart redoes nothing.
--
--              _wh_strong_id_scalar converts one value: an object whose Value is a string becomes that string; any
--              other value is returned as it was. wh_strong_id_scalar_at walks one path to it, through nested objects
--              and, at a segment written '[]', every element of a collection.
--
--              Nothing writes the UUID string, and the rewrite does not start, until the whole fleet reads it: a release
--              before #2518 cannot read it through Entity Framework. Each instance of this release says in its heartbeat
--              that it reads the UUID string (strong_id_document_level 1, a marker of its own); wh_strong_id_document_gate latches wh_settings
--              'strong_id_uuid_string_documents' once every live instance does, and each instance then switches its writes
--              and says so (strong_id_document_form). The rewrite runs once every live instance writes the UUID string,
--              under its own advisory lock key, so a starting instance's schema pass never waits on it.
--
--              In the bootstrap region because the stored-form phase runs ahead of the migration pass.
--
--              jsonb_strong_id_containment_set is jsonb_containment_set (152) for an id still in the object form:
--              one document {"<key>": {"Value": <id>}} per value, so "data @> ANY(...)" over a set of ids also
--              matches a row the rewrite has not reached or an earlier release wrote after it settled. Queries call
--              it, so it lives after the bootstrap region.
--
-- Reversal: reversible (the functions are dropped; rows already converted stay converted, and every reader since #2518 reads them)
-- Dependencies: 176 (wh_stored_form_migrations, the journal the rewrite records in)
-- Objects: _wh_strong_id_scalar, wh_strong_id_scalar_at, wh_strong_id_document_status,
--          wh_strong_id_document_unreadable_instances, wh_strong_id_document_gate, jsonb_strong_id_containment_set,
--          wh_stored_form_migrations.resume_key, wh_stored_form_migrations.pass_rows_converted
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- @whizbang:bootstrap-begin
-- Bootstrap: the stored-form rewrite runs before the migration pass and calls these.

-- <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdScalarRewriteIntegrationTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_strong_id_scalar(
  p_value JSONB
) RETURNS JSONB
LANGUAGE sql
IMMUTABLE
AS $$
  SELECT CASE
    WHEN jsonb_typeof(p_value) = 'object' AND jsonb_typeof(p_value -> 'Value') = 'string' THEN p_value -> 'Value'
    ELSE p_value
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_strong_id_scalar(JSONB) IS
  'One stored strongly-typed id as a UUID string: an object whose Value is a string becomes that string; anything '
  'else is returned unchanged.';

-- <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdScalarRewriteIntegrationTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_strong_id_scalar_at(
  p_doc JSONB,
  p_path TEXT[]
) RETURNS JSONB
LANGUAGE plpgsql
IMMUTABLE
AS $$
DECLARE
  v_head TEXT;
  v_rest TEXT[];
  v_out JSONB;
BEGIN
  IF p_doc IS NULL THEN
    RETURN NULL;
  END IF;

  IF coalesce(array_length(p_path, 1), 0) = 0 THEN
    RETURN __SCHEMA__._wh_strong_id_scalar(p_doc);
  END IF;

  v_head := p_path[1];
  v_rest := p_path[2:];

  IF v_head = '[]' THEN
    IF jsonb_typeof(p_doc) <> 'array' THEN
      RETURN p_doc;
    END IF;
    SELECT coalesce(
             jsonb_agg(__SCHEMA__.wh_strong_id_scalar_at(e.value, v_rest) ORDER BY e.ordinality),
             '[]'::JSONB)
      INTO v_out
      FROM jsonb_array_elements(p_doc) WITH ORDINALITY AS e(value, ordinality);
    RETURN v_out;
  END IF;

  IF jsonb_typeof(p_doc) <> 'object' OR NOT (p_doc ? v_head) THEN
    RETURN p_doc;
  END IF;

  RETURN jsonb_set(p_doc, ARRAY[v_head], __SCHEMA__.wh_strong_id_scalar_at(p_doc -> v_head, v_rest), false);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_strong_id_scalar_at(JSONB, TEXT[]) IS
  'Rewrites the strongly-typed id at one path of a perspective document from {"Value": "<uuid>"} to the UUID string. '
  'The path walks nested objects and, at a segment written [], every element of a collection; a missing key or a '
  'value already a string is returned as it was. Idempotent over its own output.';

-- Where a batched rewrite stands: the primary key its last batch reached (as text; null at the start of a pass) and what
-- the current pass has converted, so a run resumes there and a table settles on a complete pass that converts nothing.
ALTER TABLE __SCHEMA__.wh_stored_form_migrations ADD COLUMN IF NOT EXISTS resume_key TEXT NULL;
ALTER TABLE __SCHEMA__.wh_stored_form_migrations ADD COLUMN IF NOT EXISTS pass_rows_converted BIGINT NOT NULL DEFAULT 0;

COMMENT ON COLUMN __SCHEMA__.wh_stored_form_migrations.resume_key IS
  'For a migration run a batch at a time (#2518): the primary key, as text, the last committed batch reached. Null '
  'at the start of a pass. Each run starts from it, so a restart redoes nothing.';
COMMENT ON COLUMN __SCHEMA__.wh_stored_form_migrations.pass_rows_converted IS
  'For a migration run a batch at a time (#2518): the rows the current pass has converted. A pass that reaches the '
  'end with none settles the migration; one with any starts another, which catches rows written meanwhile.';

-- Where a schema's strong-id document stands, read-only: it never latches anything, so an operator can ask it at any time.
-- A release before #2518 maps a strongly-typed id in a document as a complex type, and its Entity Framework reader throws
-- on a UUID string; so the UUID string is written only once every live instance reads it. Each heartbeat of this release
-- says strong_id_document_level 1 in its registry row's metadata (HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL); an earlier
-- release says nothing. The gate reads this marker alone: stored_form_level belongs to other features (#2323, #2625), so
-- whatever it says opens nothing here. Once the gate has latched (wh_strong_id_document_gate) each instance
-- writes the UUID string and says so in its heartbeat (strong_id_document_form = 'uuid-string'); the rewrite starts only
-- once every live instance has.
-- Returns 'closed (n of m live instances read strong ids as UUID strings)' (the next gate check latches it when n = m and
-- m > 0), 'open (n of m live instances write strong ids as UUID strings)', with '; k live instances cannot read them'
-- appended when an instance of an earlier release is live after the latch, or 'ready' (every live instance writes them).
-- plpgsql, so its body is checked when it runs: in the bootstrap region the registry may not exist yet.
-- <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdDocumentGateTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_strong_id_document_status()
RETURNS TEXT AS $$
DECLARE
  v_live BIGINT;
  v_reading BIGINT;
  v_writing BIGINT;
BEGIN
  SELECT count(*),
         count(*) FILTER (WHERE jsonb_typeof(si.metadata -> 'strong_id_document_level') = 'number'
                            AND (si.metadata ->> 'strong_id_document_level')::NUMERIC >= 1),
         count(*) FILTER (WHERE si.metadata ->> 'strong_id_document_form' = 'uuid-string')
    INTO v_live, v_reading, v_writing
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  IF NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_settings s
      WHERE s.setting_key = 'strong_id_uuid_string_documents' AND s.setting_value = 'true') THEN
    RETURN 'closed (' || v_reading || ' of ' || v_live || ' live instances read strong ids as UUID strings)';
  END IF;
  IF v_live = 0 OR v_writing < v_live THEN
    RETURN 'open (' || v_writing || ' of ' || v_live || ' live instances write strong ids as UUID strings)'
      || CASE WHEN v_reading < v_live
           THEN '; ' || (v_live - v_reading) || ' live instances cannot read them'
           ELSE '' END;
  END IF;
  RETURN 'ready';
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_strong_id_document_status() IS
  'Issue #2518, read-only: where the strong-id document gate stands. Returns closed (...), open (...) or ready; never '
  'latches. wh_strong_id_document_gate is the one that latches.';

-- The live instances that cannot read a strongly-typed id stored as its UUID string: without strong_id_document_level 1,
-- including one that announces no marker at all (COALESCE: without it the test is NULL and such an instance is missed). Before
-- the latch they keep the gate closed; after it they are instances of an earlier release that joined a fleet already
-- writing the UUID string, which fail on every converted row, so each check reports them by name.
-- <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdDocumentGateTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_strong_id_document_unreadable_instances()
RETURNS TABLE (instance_id UUID, service_name TEXT, host_name TEXT, strong_id_document_level TEXT) AS $$
BEGIN
  RETURN QUERY
  SELECT si.instance_id, si.service_name::TEXT, si.host_name::TEXT, si.metadata ->> 'strong_id_document_level'
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
    AND NOT COALESCE(jsonb_typeof(si.metadata -> 'strong_id_document_level') = 'number'
                     AND (si.metadata ->> 'strong_id_document_level')::NUMERIC >= 1, FALSE)
  ORDER BY si.service_name, si.host_name, si.instance_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_strong_id_document_unreadable_instances() IS
  'Issue #2518: the live instances without strong_id_document_level 1, which cannot read a strongly-typed id stored as its UUID '
  'string.';

-- The strong-id document gate: latches wh_settings 'strong_id_uuid_string_documents' once at least one instance is live
-- (the one liveness rule, wh_live_instance_ids) and every live instance is at strong_id_document_level 1 or higher, then says
-- where the schema stands. One-way, like the trim gate (537): an instance of an earlier release that starts after it
-- cannot read rows written since, and rolling back below this release is then not supported. Asked by every instance at
-- startup and each maintenance cycle; an operator asks wh_strong_id_document_status, which never latches.
-- Returns 'opened' when this call latched it, otherwise what wh_strong_id_document_status returns.
-- <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdDocumentGateTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_strong_id_document_gate()
RETURNS TEXT AS $$
DECLARE
  v_live BIGINT;
  v_reading BIGINT;
BEGIN
  IF NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_settings s
      WHERE s.setting_key = 'strong_id_uuid_string_documents' AND s.setting_value = 'true') THEN
    SELECT count(*),
           count(*) FILTER (WHERE jsonb_typeof(si.metadata -> 'strong_id_document_level') = 'number'
                              AND (si.metadata ->> 'strong_id_document_level')::NUMERIC >= 1)
      INTO v_live, v_reading
    FROM __SCHEMA__.wh_service_instances si
    WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);
    IF v_live > 0 AND v_reading = v_live THEN
      INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('strong_id_uuid_string_documents', 'true', 'boolean',
              'Migration 562 (#2518): every live instance read a strongly-typed id stored as its UUID string when this '
              'was written, so documents store ids that way. One-way: never cleared.',
              NOW(), 'wh_strong_id_document_gate')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = 'true', updated_at = NOW(), updated_by = EXCLUDED.updated_by
      WHERE __SCHEMA__.wh_settings.setting_value IS DISTINCT FROM 'true';
      RETURN 'opened';
    END IF;
  END IF;
  RETURN __SCHEMA__.wh_strong_id_document_status();
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_strong_id_document_gate() IS
  'Issue #2518: latches wh_settings strong_id_uuid_string_documents once every live instance reads strongly-typed ids '
  'stored as UUID strings (strong_id_document_level 1), then returns opened or what wh_strong_id_document_status returns. '
  'Operators ask wh_strong_id_document_status, which never latches.';

-- @whizbang:bootstrap-end

-- ONE overload only: the sweep force-replays by name and a second signature would be left behind.
SELECT __SCHEMA__.drop_all_overloads('jsonb_strong_id_containment_set');

-- <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/GraphQLWhizbangIdFilterIndexTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.jsonb_strong_id_containment_set(
  p_key TEXT,
  p_values ANYARRAY
) RETURNS JSONB[] AS $$
  SELECT array_agg(jsonb_build_object(p_key, jsonb_build_object('Value', v))) FROM unnest(p_values) AS v;
$$ LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__.jsonb_strong_id_containment_set(TEXT, ANYARRAY) IS
  'Builds one document {"<key>": {"Value": <id>}} per id, for "data @> ANY(...)" over a set of strongly-typed ids '
  'still stored in the object form an earlier release wrote (#2518). IMMUTABLE and SQL-bodied so the planner inlines '
  'it and the GIN index on the data column is still matched.';
