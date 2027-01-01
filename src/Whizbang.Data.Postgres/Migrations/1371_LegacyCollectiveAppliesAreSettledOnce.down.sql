-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down: 1371_LegacyCollectiveAppliesAreSettledOnce.sql. An open settling pass is abandoned; its applies stay legacy, and the
-- stamps it wrote are not folded while their apply is not recorded stamped.

DROP TABLE IF EXISTS __SCHEMA__.wh_collective_legacy_settles;
