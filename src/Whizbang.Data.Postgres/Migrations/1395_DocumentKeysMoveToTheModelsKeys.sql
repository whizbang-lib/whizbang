-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1395_DocumentKeysMoveToTheModelsKeys.sql
-- Date: 2026-12-16
-- Description: The stored-form rewrite that moves a perspective document member's key from the name the atomic upsert's
--              serializer wrote it under to the name Entity Framework's model reads, queries and writes it under (#3139).
--
--              A perspective document has two writers. Entity Framework uses the names in its model (HasJsonPropertyName,
--              and [JsonPropertyName], which the Whizbang options extension's convention applies to a nested object or
--              collection too); the atomic upsert serializes the model, which honors [JsonPropertyName] everywhere and
--              never sees a fluent rename. A model whose two writers disagree is aligned by default
--              (DocumentKeyAlignment.AlignWithModel; DocumentKeyAlignment.Refuse opts out): the atomic upsert writes the
--              model's keys from then on, and a document written before under the serializer's
--              keys is moved here. So is a nested member renamed only by [JsonPropertyName] that Entity Framework stored
--              under its C# name before the convention. Per table, journaled in wh_stored_form_migrations under
--              'document-key:<table>:<shape>' and settled by the first complete pass that moves nothing. The keys come
--              from the model at startup (DocumentKeyRewrite.ForModel), never from a list here.
--
--              The rewrite runs a batch at a time on the batched runner (562): each batch its own transaction under the
--              rewrite's own advisory lock, the key it reached recorded in resume_key, so a table of any size finishes
--              across startups and maintenance cycles, and a restart redoes nothing. It waits while an instance of
--              another release is live, so nothing writes the serializer's key behind a settled table.
--
--              wh_rename_json_key_at moves one key at one path: through nested objects and, at a segment written '[]',
--              every element of a collection. An object holding the old key and not the new one gets the value under the
--              new key; an object holding both, or neither, is returned as it was, so the function is idempotent and
--              never overwrites a value.
--
--              In the bootstrap region because the stored-form phase runs ahead of the migration pass.
--
-- Reversal: reversible (the function is dropped; rows already moved stay moved, and the model reads them)
-- Dependencies: 176 (wh_stored_form_migrations), 562 (its resume_key and pass_rows_converted columns)
-- Objects: wh_rename_json_key_at
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- @whizbang:bootstrap-begin
-- Bootstrap: the stored-form rewrite runs before the migration pass and calls this.

-- <docs>fundamentals/perspectives/document-keys</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyRewriteIntegrationTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rename_json_key_at(
  p_doc JSONB,
  p_path TEXT[],
  p_old TEXT,
  p_new TEXT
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
    IF jsonb_typeof(p_doc) = 'object' AND p_doc ? p_old AND NOT (p_doc ? p_new) THEN
      RETURN (p_doc - p_old) || jsonb_build_object(p_new, p_doc -> p_old);
    END IF;
    RETURN p_doc;
  END IF;

  v_head := p_path[1];
  v_rest := p_path[2:];

  IF v_head = '[]' THEN
    IF jsonb_typeof(p_doc) <> 'array' THEN
      RETURN p_doc;
    END IF;
    SELECT coalesce(
             jsonb_agg(__SCHEMA__.wh_rename_json_key_at(e.value, v_rest, p_old, p_new) ORDER BY e.ordinality),
             '[]'::JSONB)
      INTO v_out
      FROM jsonb_array_elements(p_doc) WITH ORDINALITY AS e(value, ordinality);
    RETURN v_out;
  END IF;

  IF jsonb_typeof(p_doc) <> 'object' OR NOT (p_doc ? v_head) THEN
    RETURN p_doc;
  END IF;

  RETURN jsonb_set(p_doc, ARRAY[v_head], __SCHEMA__.wh_rename_json_key_at(p_doc -> v_head, v_rest, p_old, p_new), false);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_rename_json_key_at(JSONB, TEXT[], TEXT, TEXT) IS
  '1395 (#3139): moves the key p_old to p_new in the object at one path of a perspective document. The path walks nested '
  'objects and, at a segment written [], every element of a collection. An object holding both keys, or neither, is '
  'returned as it was. Idempotent over its own output.';

-- @whizbang:bootstrap-end
