-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down: 1370_ARecaptureDecidesRecordedCollectivesAgain.sql. An open recapture pass is abandoned; a rewind it flagged folds
-- stamps only.

DROP TABLE IF EXISTS __SCHEMA__.wh_collective_handler_fingerprints;
DROP TABLE IF EXISTS __SCHEMA__.wh_collective_recapture_applies;
DROP TABLE IF EXISTS __SCHEMA__.wh_collective_recaptures;
