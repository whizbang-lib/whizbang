-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1660_AConvertedPerspectiveScopeIsQueriedThroughItsTableFunctions.sql
-- Date: 2026-12-25
-- Description: The rows of a perspective row's scope collections, as table functions a query over the scope reads
--              (#3297, dotnet/efcore#40026).
--
--              A perspective row's scope is one converted jsonb value in the EF Core driver, on every build, because
--              EF Core before 12 cannot read a JSON complex collection in a native AOT executable. A converted value
--              cannot be navigated, so a predicate or a projection over the scope's extensions or allowed principals
--              is read through these two functions instead, mapped by the driver as table functions; the complex
--              mapping compiled the same queries to jsonb_to_recordset and jsonb_array_elements_text over the same keys.
--              Both are SQL functions of one SELECT, IMMUTABLE, so the planner inlines them into the calling query.
--
--                wh_scope_extensions (new): the scope's extensions, one row per element of "ex": its key, its value and
--                  its position in the array (from 1), which the driver keys the row by and orders it by.
--                wh_scope_allowed_principals (new): the scope's allowed principals, one row per element of "ap", with its
--                  position.
--
--              A key that is absent or not an array yields no rows, as the complex mapping read it.
--
--              Rolling deploys: new objects only. A service on an earlier release never calls them.
--
--              Number 1660: in the range reserved for #3297 (1660 to 1669).
--
-- Reversal: reversible (1660_AConvertedPerspectiveScopeIsQueriedThroughItsTableFunctions.down.sql drops the two functions;
--           nothing else was changed)
-- Dependencies: none
-- Objects: wh_scope_extensions, wh_scope_allowed_principals

-- <docs>operations/deployment/native-aot</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs:AnyExtensionPredicate_SelectsTheSameRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ScopeTableFunctionsSqlTests.cs:TheExtensionsFunction_ReturnsEachElementAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ScopeTableFunctionsSqlTests.cs:TheExtensionsFunction_OfAScopeWithoutAnArray_ReturnsNoRowsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_scope_extensions(p_scope jsonb)
RETURNS TABLE (k text, v text, ord bigint)
LANGUAGE sql
IMMUTABLE
PARALLEL SAFE
AS $$
  SELECT e.k, e.v, e.ord
  FROM ROWS FROM (jsonb_to_recordset(
    CASE WHEN jsonb_typeof(p_scope -> 'ex') = 'array' THEN p_scope -> 'ex' ELSE '[]'::jsonb END
  ) AS (k text, v text)) WITH ORDINALITY AS e(k, v, ord)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_scope_extensions(jsonb) IS
  'The extensions of a perspective row''s scope, one row per element of its "ex" array (#3297).';

-- <docs>operations/deployment/native-aot</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs:AnyPrincipalPredicate_SelectsTheSameRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ScopeTableFunctionsSqlTests.cs:TheAllowedPrincipalsFunction_ReturnsEachElementAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ScopeTableFunctionsSqlTests.cs:TheAllowedPrincipalsFunction_OfAScopeWithoutAnArray_ReturnsNoRowsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_scope_allowed_principals(p_scope jsonb)
RETURNS TABLE (value text, ord bigint)
LANGUAGE sql
IMMUTABLE
PARALLEL SAFE
AS $$
  SELECT a.value, a.ord
  FROM jsonb_array_elements_text(
    CASE WHEN jsonb_typeof(p_scope -> 'ap') = 'array' THEN p_scope -> 'ap' ELSE '[]'::jsonb END
  ) WITH ORDINALITY AS a(value, ord)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_scope_allowed_principals(jsonb) IS
  'The allowed principals of a perspective row''s scope, one row per element of its "ap" array (#3297).';
