-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1122_AnUnownedOutboxRowIsFoundByWhenItIsDue.sql: drops the index.

DROP INDEX IF EXISTS __SCHEMA__.idx_outbox_unowned_due;
