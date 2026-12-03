-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 895_AnOpenRunIsNotEndedAndItsRefusedWritesRestore.sql (#2765): the run-aware overload of
-- wh_stream_policy_candidates and the requeue of refused writes are dropped. The 7-argument candidates function a version
-- before 895 calls is untouched. Dead letters already moved to AwaitingRestore stay where they are, and a version before
-- 895 restores and redrives them like any other.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[]);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_requeue_archived_dead_letters(INTEGER, TIMESTAMPTZ);
