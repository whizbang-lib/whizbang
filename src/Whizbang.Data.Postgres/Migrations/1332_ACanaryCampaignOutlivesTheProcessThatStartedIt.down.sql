-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1332_ACanaryCampaignOutlivesTheProcessThatStartedIt.sql (#3080): drops both functions. An abandoned
-- campaign keeps verdict 4, which the retention and every earlier reader treat as finished.
-- Objects: wh_unresolved_canary_campaigns, wh_abandon_canary_campaign
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_unresolved_canary_campaigns');
SELECT __SCHEMA__.drop_all_overloads('wh_abandon_canary_campaign');
