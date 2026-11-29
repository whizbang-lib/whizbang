-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 770_ASharedVectorFieldStoresEachExactVectorOnce.down.sql
-- Drops the shared vector functions and their record. A wired table keeps its hash column, vector table, trigger and
-- view, so its vectors stay readable; a build of this release wires it again.
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_share_vector_field');
SELECT __SCHEMA__.drop_all_overloads('wh_attach_shared_vectors');
SELECT __SCHEMA__.drop_all_overloads('wh_drop_shared_vector_view');
SELECT __SCHEMA__.drop_all_overloads('wh_define_shared_vector_view');
SELECT __SCHEMA__.drop_all_overloads('wh_define_shared_vector_trigger');
SELECT __SCHEMA__.drop_all_overloads('_wh_shared_vector_trigger_name');
SELECT __SCHEMA__.drop_all_overloads('_wh_vector_extension_schema');
SELECT __SCHEMA__.drop_all_overloads('_wh_shared_vector_schema');
SELECT __SCHEMA__.drop_all_overloads('wh_shared_vector_field_states');
DROP TABLE IF EXISTS __SCHEMA__.wh_shared_vector_fields;
SELECT __SCHEMA__.drop_all_overloads('_wh_number_shared_vector_field_state');
DROP SEQUENCE IF EXISTS __SCHEMA__.wh_shared_vector_field_state_seq;
