-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1221_AStreamLevelWindowCountsArchivedHistory.sql (#3034): drops the function. An
-- instance that still asks for archived history is answered live history only, without the echo, as by an earlier release.
-- Objects: wh_compute_stream_digests_window_archived
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_compute_stream_digests_window_archived(UUID, TEXT[], BIGINT, BIGINT, UUID, INTEGER, TIMESTAMPTZ, INTEGER);
