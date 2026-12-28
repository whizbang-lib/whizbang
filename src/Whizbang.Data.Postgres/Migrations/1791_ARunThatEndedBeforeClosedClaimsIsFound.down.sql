-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1791_ARunThatEndedBeforeClosedClaimsIsFound.sql: drops the function. A release before it does not call it, and
-- leaves a run without a closed claim alone, as it did. A stream type it corrected stays corrected, as 1790's do.
SELECT __SCHEMA__.drop_all_overloads('wh_unclosed_run_candidates');

COMMENT ON FUNCTION __SCHEMA__._wh_pick_policy_streams(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1790 (#3359): 896''s pick of the streams an end-of-life trigger picks, by their recorded type. Called by '
  'wh_stream_policy_candidates only, which checks that type before it returns a stream.';
