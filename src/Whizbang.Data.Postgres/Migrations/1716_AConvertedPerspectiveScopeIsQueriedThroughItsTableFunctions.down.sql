-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1716_AConvertedPerspectiveScopeIsQueriedThroughItsTableFunctions.sql (#3297): drops the two scope
-- table functions. Nothing else was changed.
-- Objects: wh_scope_extensions, wh_scope_allowed_principals

SELECT __SCHEMA__.drop_all_overloads('wh_scope_allowed_principals');
SELECT __SCHEMA__.drop_all_overloads('wh_scope_extensions');
