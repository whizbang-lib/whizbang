-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1221_AStreamLevelWindowCountsArchivedHistory.sql (#3034): drops the function and its indexes. An
-- instance that still asks for archived history is answered live history only, without the echo, as by an earlier release.
-- Objects: wh_compute_stream_digests_window_archived, idx_event_archive_local_position, idx_event_archive_received_position,
--          idx_archived_event_positions_position
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_compute_stream_digests_window_archived(UUID, TEXT[], BIGINT, BIGINT, UUID, INTEGER, TIMESTAMPTZ, INTEGER);
DROP INDEX IF EXISTS __SCHEMA__.idx_event_archive_local_position;
DROP INDEX IF EXISTS __SCHEMA__.idx_event_archive_received_position;
DROP INDEX IF EXISTS __SCHEMA__.idx_archived_event_positions_position;
