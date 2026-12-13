-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1333_AClosedRunWhoseTriggerDeadLetteredIsArmedAgain.sql (#3077): drops the function. Claims it
-- released stay released and dead letters it settled stay settled.
-- Objects: wh_release_dead_lettered_saga_reclaims
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_release_dead_lettered_saga_reclaims');
