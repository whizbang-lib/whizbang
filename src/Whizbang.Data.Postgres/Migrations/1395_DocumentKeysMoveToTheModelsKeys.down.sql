-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1395_DocumentKeysMoveToTheModelsKeys.sql (#3139): drops the key-move function. Rows already moved
-- stay under the model's keys, which the model reads.
-- Objects: wh_rename_json_key_at

-- RECLAIM: not required. A function holds no rows.
DROP FUNCTION IF EXISTS __SCHEMA__.wh_rename_json_key_at(JSONB, TEXT[], TEXT, TEXT);
