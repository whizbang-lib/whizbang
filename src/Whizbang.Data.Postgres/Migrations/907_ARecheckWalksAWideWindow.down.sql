-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 907_ARecheckWalksAWideWindow.sql (#2815): the function 907 added is dropped. It stored nothing of its
-- own; a row whose window start it moved keeps the shorter window, and rows it healed stay healed.

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_prove_recheck_window');
