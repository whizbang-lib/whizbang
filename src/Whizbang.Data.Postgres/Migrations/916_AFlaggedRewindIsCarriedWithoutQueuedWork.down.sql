-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 916_AFlaggedRewindIsCarriedWithoutQueuedWork.sql (#2811): the carry, the index on the flag and the
-- column that records the last carry go. A row a carry queued stays queued and is drained as any declared rewind's.

SELECT __SCHEMA__.drop_all_overloads('wh_carry_flagged_rewinds');
DROP INDEX IF EXISTS __SCHEMA__.idx_perspective_cursors_rewind_required;
ALTER TABLE __SCHEMA__.wh_perspective_cursors DROP COLUMN IF EXISTS rewind_carried_at;
