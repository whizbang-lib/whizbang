-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1316_AnOriginThatAnswersUnknownForNearlyEverythingIsNotCaughtUpWith.sql (#3086): drops the two
-- functions and the answer counts; the catch-up then sizes itself as before.
-- Objects: wh_origin_position_answer_stats, wh_origin_position_record_answers, wh_origin_position_unknown_heavy
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_unknown_heavy');
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_record_answers');
DROP TABLE IF EXISTS __SCHEMA__.wh_origin_position_answer_stats;
