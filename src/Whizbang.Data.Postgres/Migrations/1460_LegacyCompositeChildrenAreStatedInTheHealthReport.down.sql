-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1460_LegacyCompositeChildrenAreStatedInTheHealthReport.sql (#3184, #3164): the replacement of a
-- per-origin health fact goes. The facts it recorded stay in wh_integrity_health_facts (1420), which a version before 1460
-- reads as any other fact; the counts stand until something records them again.
-- Objects: wh_integrity_replace_health_fact
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_replace_health_fact');
