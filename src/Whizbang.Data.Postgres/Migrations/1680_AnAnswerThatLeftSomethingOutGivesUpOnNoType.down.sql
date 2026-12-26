-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1680_AnAnswerThatLeftSomethingOutGivesUpOnNoType.sql (#2977): drops the function. An answer still
-- coming in keeps its progress row, which an earlier release reads as it always did.
-- Objects: wh_integrity_answer_left_something_out

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_answer_left_something_out');
