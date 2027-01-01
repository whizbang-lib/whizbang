-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1334_AnOperatorSettlesAHeldCohort.sql (#3077): drops the function. Rows it settled stay settled.
-- Objects: wh_give_up_held_dead_letter_cohort
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_give_up_held_dead_letter_cohort');
