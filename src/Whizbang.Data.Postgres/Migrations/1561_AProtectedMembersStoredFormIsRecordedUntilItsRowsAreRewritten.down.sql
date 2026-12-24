-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1561_AProtectedMembersStoredFormIsRecordedUntilItsRowsAreRewritten.sql (#3186): drops the record of
-- each protected member's stored form. A member then follows its storage again, as before 1561.
-- Objects: wh_perspective_protected_forms, wh_perspective_protected_form_declarations, _wh_protected_form_agreed, wh_protected_forms_reconcile, wh_protected_forms_settle

DROP FUNCTION IF EXISTS __SCHEMA__.wh_protected_forms_settle(UUID, TEXT, TEXT[], SMALLINT[], INTEGER[]);
DROP FUNCTION IF EXISTS __SCHEMA__.wh_protected_forms_reconcile(UUID, TEXT[], TEXT[], SMALLINT[], INTERVAL);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_protected_form_agreed(UUID, TEXT, TEXT, SMALLINT);

-- RECLAIM: not required. Both tables hold one small row per protected member (and per instance).
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_protected_form_declarations;
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_protected_forms;
