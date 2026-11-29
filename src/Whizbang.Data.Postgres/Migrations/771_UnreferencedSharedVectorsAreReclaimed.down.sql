-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 771_UnreferencedSharedVectorsAreReclaimed.down.sql
-- Drops the reclaim walk and its cursor. Unreferenced shared vectors stay until a build of this release reclaims them.
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_reclaim_shared_vectors');
-- RECLAIM: not required: wh_shared_vector_fields holds one small row per shared vector field.
ALTER TABLE IF EXISTS __SCHEMA__.wh_shared_vector_fields DROP COLUMN IF EXISTS reclaim_after;
