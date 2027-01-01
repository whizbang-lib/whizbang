-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 2005_AnInstanceSaysWhichMessageContractsItHas.sql (#3375), reversible: the column and the function are
-- dropped. Each start of a release that has them records the value again.
-- Objects: wh_service_instances.message_contracts, wh_record_message_contracts
-- Constants: none.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_record_message_contracts(UUID, TEXT);
-- RECLAIM: not needed. The table has one row an instance, which goes with the instance.
ALTER TABLE __SCHEMA__.wh_service_instances DROP COLUMN IF EXISTS message_contracts;
