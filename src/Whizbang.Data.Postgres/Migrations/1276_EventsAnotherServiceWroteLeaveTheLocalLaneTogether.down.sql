-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1276_EventsAnotherServiceWroteLeaveTheLocalLaneTogether.sql (#3047): drops
-- wh_integrity_return_to_writers. A release that calls it logs the failure and returns nothing; rows already returned stay
-- with their writer.
-- Objects: wh_integrity_return_to_writers

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_return_to_writers');
