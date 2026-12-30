-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1860_AFiredOccurrenceCanBeAddressedAndRunAsTheSystem.sql: drops the trigger that addresses a fired
-- occurrence, the two functions and the three columns. Every schedule fires occurrences with no destination again, and a
-- schedule that ran as the system names no principal, so its occurrences run as no one.

DROP TRIGGER IF EXISTS trg_wh_schedule_runs_address_fired_occurrence ON __SCHEMA__.wh_schedule_runs;
SELECT __SCHEMA__.drop_all_overloads('_wh_address_fired_occurrence');
SELECT __SCHEMA__.drop_all_overloads('wh_set_schedule_delivery');

-- RECLAIM: not required: wh_schedules holds one row per schedule (a registry, not a queue); the few bytes a dropped
--          column leaves in each existing row are left.
ALTER TABLE __SCHEMA__.wh_schedules DROP COLUMN IF EXISTS destination;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_schedules DROP COLUMN IF EXISTS target;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_schedules DROP COLUMN IF EXISTS run_as;
