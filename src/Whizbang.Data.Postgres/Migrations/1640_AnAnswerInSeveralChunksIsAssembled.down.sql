-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1640_AnAnswerInSeveralChunksIsAssembled.sql (#3293): drops the answer chunk record and the function
-- that keeps it, and clears the epoch_answer_over_one_chunk seal stops, a reason an earlier release does not name (it would
-- read it as an unknown health fact). An answer still coming in is forgotten: its window is asked again by the next audit.
-- Objects: wh_integrity_answer_chunks, wh_integrity_record_answer_chunk

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_answer_chunk');
DROP TABLE IF EXISTS __SCHEMA__.wh_integrity_answer_chunks;
UPDATE __SCHEMA__.wh_integrity_seal_stops
SET reason = NULL, stop_from = NULL, stop_until = NULL, recorded_at = NULL
WHERE reason = 'epoch_answer_over_one_chunk' AND pinned_since IS NOT NULL;
DELETE FROM __SCHEMA__.wh_integrity_seal_stops WHERE reason = 'epoch_answer_over_one_chunk';
