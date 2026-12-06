-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 951_AnOriginPlacesAChildByItsLegacyId.sql (#2868): the candidate lookup and its boundary go. An origin
-- then answers a pre-#2266 child id unknown again; positions already filled stay.
-- Objects: wh_legacy_child_id_boundary, wh_legacy_composite_child_candidates

DROP FUNCTION IF EXISTS __SCHEMA__.wh_legacy_composite_child_candidates(UUID[], INTEGER);
-- RECLAIM: not required: a one-row table.
DROP TABLE IF EXISTS __SCHEMA__.wh_legacy_child_id_boundary;
