-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1830_TheUnusedScheduleDueNotifyIsDropped.sql
-- Date: 2026-12-29
-- Description: notify_schedules_due() is dropped: nothing calls it (#3409).
--
--              066 defined it as the periodic source of the schedule doorbell, a mirror of notify_scheduled_retry_due.
--              The schedule due-poll source (PgScheduleDuePollSource) took that job before any caller of the function
--              was written: it asks whether an Active schedule is due and raises the doorbell in the instance that
--              asked. The other sources of the doorbell are the NOTIFY a schedule's create, update and transition
--              send to its owner. The function was kept alive by its own SQL test alone.
--
--              Rolling deploys: no release ever called it, so an instance of an earlier release is unaffected.
--
--              Cost: none. One function fewer in the catalog.
--
-- Reversal: reversible (the down file restores 066's definition; it holds no data)
-- Dependencies: 066 (notify_schedules_due), 009 (drop_all_overloads)
-- Objects: notify_schedules_due

SELECT __SCHEMA__.drop_all_overloads('notify_schedules_due');
