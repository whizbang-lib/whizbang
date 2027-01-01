-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1330_ARecoveredMessageSettlesItsOlderDeadLetters.sql (#3082): drops the trigger and both functions.
-- Copies they settled stay Recovered.
-- Objects: _wh_settle_dead_letters_a_recovery_supersedes, trg_wh_dead_letters_settle_superseded_copies,
--          wh_settle_superseded_dead_letters
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DROP TRIGGER IF EXISTS trg_wh_dead_letters_settle_superseded_copies ON __SCHEMA__.wh_dead_letters;
SELECT __SCHEMA__.drop_all_overloads('_wh_settle_dead_letters_a_recovery_supersedes');
SELECT __SCHEMA__.drop_all_overloads('wh_settle_superseded_dead_letters');
