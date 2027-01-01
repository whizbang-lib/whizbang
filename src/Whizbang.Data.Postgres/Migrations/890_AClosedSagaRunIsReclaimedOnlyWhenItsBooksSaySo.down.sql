-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 890_AClosedSagaRunIsReclaimedOnlyWhenItsBooksSaySo.sql (#2695): the closed-run reclaim is dropped. A
-- version before 890 schedules no reclaim and never calls it. Runs already reclaimed stay reclaimed; their closed claims and
-- closing events remain, so nothing a version before 890 reads is missing.

DROP FUNCTION IF EXISTS __SCHEMA__.wh_reclaim_closed_saga_run(TEXT, INTERVAL, UUID, TEXT, UUID[], TEXT, INTEGER);
