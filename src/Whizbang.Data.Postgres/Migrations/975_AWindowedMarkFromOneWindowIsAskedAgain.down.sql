-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 975_AWindowedMarkFromOneWindowIsAskedAgain.sql (#2861): the one-time correction's function is dropped.
-- Rows it re-armed stay re-armed, and its wh_settings marker is kept, so a later upgrade does not run it again.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_rearm_windowed_marks');
