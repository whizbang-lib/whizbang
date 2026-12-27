-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1750_ARunThatEndedBeforeClosedClaimsIsFound.sql: drops the function. A release before it does not call it, and
-- leaves a run without a closed claim alone, as it did.
SELECT __SCHEMA__.drop_all_overloads('wh_unclosed_run_candidates');
