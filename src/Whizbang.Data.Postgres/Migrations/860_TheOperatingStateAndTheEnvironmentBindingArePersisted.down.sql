-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 860_TheOperatingStateAndTheEnvironmentBindingArePersisted.sql (#2712): the operating state's runtime
-- row, its history and the environment binding go, with their functions. Lossy: the history and the binding are gone,
-- so the next start of a release that has them binds the database again where it runs then.

SELECT __SCHEMA__.drop_all_overloads('wh_request_operating_mode');
SELECT __SCHEMA__.drop_all_overloads('wh_record_operating_state_history');
SELECT __SCHEMA__.drop_all_overloads('wh_bind_environment');
SELECT __SCHEMA__.drop_all_overloads('wh_rebind_environment');
SELECT __SCHEMA__.drop_all_overloads('wh_record_provisional_binding');
DROP TABLE IF EXISTS __SCHEMA__.wh_environment_binding;
DROP TABLE IF EXISTS __SCHEMA__.wh_operating_state_history;
DROP TABLE IF EXISTS __SCHEMA__.wh_operating_state;
