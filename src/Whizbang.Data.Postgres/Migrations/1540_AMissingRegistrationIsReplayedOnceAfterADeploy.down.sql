-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1540_AMissingRegistrationIsReplayedOnceAfterADeploy.sql (#3220), reversible: the replay after a
-- deploy is dropped, as nothing on an earlier release calls it. Rows it re-offered are ordinary pending rows.
-- Objects: wh_replay_held_dead_letters_for_generation
-- Constants: none.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_replay_held_dead_letters_for_generation(TEXT, INTEGER[], INTEGER);
