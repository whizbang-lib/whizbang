-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1007_TheFrameworkRemembersItsOwnVacuums.sql (#2914): the record of the framework's vacuums goes; the
-- acquisition reads pg_stat_user_tables alone again.

DROP TABLE IF EXISTS __SCHEMA__.wh_work_table_vacuums;
