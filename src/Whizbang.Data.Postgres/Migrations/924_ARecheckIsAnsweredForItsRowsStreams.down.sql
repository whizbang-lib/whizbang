-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 924_ARecheckIsAnsweredForItsRowsStreams.sql (#2815): the by-stream window fold goes. It stored nothing.

SELECT __SCHEMA__.drop_all_overloads('wh_compute_stream_digests_window_streams');
