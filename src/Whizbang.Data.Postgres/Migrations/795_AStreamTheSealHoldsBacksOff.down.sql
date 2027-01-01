-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 795_AStreamTheSealHoldsBacksOff.sql (#2666): the record, the holder and the release go, with the
-- index and the columns they wrote. Held rows stay, as 494 kept them; a held stream then retries on the base backoff.

SELECT __SCHEMA__.drop_all_overloads('wh_release_cuts_held_by_seal');
SELECT __SCHEMA__.drop_all_overloads('wh_record_cut_awaiting_seal');
SELECT __SCHEMA__.drop_all_overloads('_wh_cut_seal_holder');
DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_cuts_awaiting_seal_origin;
-- RECLAIM: not required: wh_integrity_cuts_awaiting_seal holds one small row per stream the seal gate holds now.
ALTER TABLE IF EXISTS __SCHEMA__.wh_integrity_cuts_awaiting_seal DROP COLUMN IF EXISTS held_through;
-- RECLAIM: not required: wh_integrity_cuts_awaiting_seal holds one small row per stream the seal gate holds now.
ALTER TABLE IF EXISTS __SCHEMA__.wh_integrity_cuts_awaiting_seal DROP COLUMN IF EXISTS origin_service_id;
-- RECLAIM: not required: wh_integrity_cuts_awaiting_seal holds one small row per stream the seal gate holds now.
ALTER TABLE IF EXISTS __SCHEMA__.wh_integrity_cuts_awaiting_seal DROP COLUMN IF EXISTS refusals;
