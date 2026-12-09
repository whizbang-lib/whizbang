-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1160_AnOriginPlacesALegacyChildByItsOrdinalAndType.sql (#2962): the correspondence reads go. An origin
-- then answers a pre-#2266 child id only through the 984 hash, as before; positions already filled stay.
-- Objects: wh_legacy_child_copies, wh_legacy_held_children

DROP FUNCTION IF EXISTS __SCHEMA__.wh_legacy_held_children(UUID, UUID[], INTEGER);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_legacy_child_copies(UUID[], INTEGER);
