-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1967_APlacementReleasesTheStreamsHeldForIt.sql (#3416): a placement releases no held stream; one held
-- waits out its backoff. A stream already made due stays due.
-- Objects: _wh_release_cuts_held_for_placement, _wh_release_cuts_held_for_placed, wh_verified_placements_release_cuts_trg

DROP TRIGGER IF EXISTS wh_verified_placements_release_cuts_trg ON __SCHEMA__.wh_verified_placements;
SELECT __SCHEMA__.drop_all_overloads('_wh_release_cuts_held_for_placed');
SELECT __SCHEMA__.drop_all_overloads('_wh_release_cuts_held_for_placement');
