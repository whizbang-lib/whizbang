-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 916_AFlaggedRewindIsCarriedWithoutQueuedWork.sql (#2811): the carry, the index on the flag and the
-- column that records the last carry go. A row a carry queued stays queued and is drained as any declared rewind's.

SELECT __SCHEMA__.drop_all_overloads('wh_carry_flagged_rewinds');
DROP INDEX IF EXISTS __SCHEMA__.idx_perspective_cursors_rewind_required;
-- RECLAIM: a timestamp per existing cursor row (8 bytes, NULL on every cursor never carried) persists until the table is
--          rewritten; it is narrow and mostly NULL, so a rewrite is not worth scheduling for it alone.
ALTER TABLE __SCHEMA__.wh_perspective_cursors DROP COLUMN IF EXISTS flag_carried_at;
