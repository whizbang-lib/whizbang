-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 870_EachServiceKeepsALedgerOfItsOperations.sql (#2724): the operations ledger's functions and table
-- are dropped, with every operation they recorded. A version before 870 queues blue-green rebuilds in memory and keeps
-- no record of them, so nothing it runs reads the ledger. Lossy: the recorded operations, queued ones included, are
-- gone; a rebuild still queued is asked for again by whoever needs it.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_last_stream_rebuild(TEXT, UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_read(UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_reap(INTERVAL, INTEGER);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_settle_runs();
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_release(UUID, UUID);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_finish(UUID, UUID, TEXT, TEXT, INTEGER, INTEGER, INTEGER, INTEGER, INTEGER, INTEGER, INTEGER, INTERVAL);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_claim(UUID, INTEGER);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_operation_request(UUID, TEXT, TEXT, SMALLINT, UUID[], UUID, SMALLINT, TEXT, TEXT, UUID);
DROP TABLE IF EXISTS __SCHEMA__.wh_operations;
