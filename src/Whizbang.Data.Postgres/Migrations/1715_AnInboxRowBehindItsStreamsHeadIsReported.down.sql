-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1715_AnInboxRowBehindItsStreamsHeadIsReported.sql: drops the report. Nothing else reads it.
SELECT __SCHEMA__.drop_all_overloads('wh_report_inbox_rows_awaiting_head');
