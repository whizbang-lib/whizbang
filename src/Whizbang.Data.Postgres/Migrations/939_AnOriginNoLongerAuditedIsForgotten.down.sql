-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 939_AnOriginNoLongerAuditedIsForgotten.sql (#2866): the function goes, so an origin this service no
-- longer audits is kept, as before. State already forgotten stays forgotten.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_unaudited_origins');
