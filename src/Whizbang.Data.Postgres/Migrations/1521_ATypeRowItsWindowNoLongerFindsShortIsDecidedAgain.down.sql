-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1521 (#3223): drops wh_integrity_redecide_type_lanes. Rows it decided again stay as decided: each records what
-- its window held when it was compared, and the next comparison that finds the type short records a deficit again.
-- Objects: wh_integrity_redecide_type_lanes
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_redecide_type_lanes');
