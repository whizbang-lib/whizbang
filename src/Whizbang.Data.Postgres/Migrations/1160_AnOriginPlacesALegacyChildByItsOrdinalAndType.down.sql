-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1160_AnOriginPlacesALegacyChildByItsOrdinalAndType.sql (#2962): the lookup by ordinal and type goes. An
-- origin then answers a pre-#2266 child id only through the 984 hash, as before; positions already filled stay.
-- Objects: wh_legacy_child_copies

DROP FUNCTION IF EXISTS __SCHEMA__.wh_legacy_child_copies(UUID[], INTEGER);
