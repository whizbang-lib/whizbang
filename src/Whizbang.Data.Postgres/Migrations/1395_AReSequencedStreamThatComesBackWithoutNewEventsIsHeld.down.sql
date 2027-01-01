-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1395_AReSequencedStreamThatComesBackWithoutNewEventsIsHeld.sql (#3133), lossy: the guard's read and
-- write go, with the five ledger columns they kept. What the columns recorded goes with them; a version before 1395 never
-- reads them, re-sequences as it did, and holds nothing.
-- Objects: resequenced_at, resequence_moved, resequence_received_events, resequence_repeats, resequence_held_at,
--          wh_received_stream_resequence_guard, wh_record_received_stream_resequences
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_record_received_stream_resequences(UUID[], INTEGER[], BIGINT[], INTEGER[], UUID[], TIMESTAMPTZ);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_received_stream_resequence_guard(UUID[]);

-- RECLAIM: not required: five nullable columns with no default, set only on a stream the re-sequence re-sequenced or
--          held (a few bytes on those rows alone; every other row carries them as null bits it already has).
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS resequence_held_at;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS resequence_repeats;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS resequence_received_events;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS resequence_moved;
-- RECLAIM: not required: as above.
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS resequenced_at;
