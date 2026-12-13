-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1351_ADeletedRecordIsArchivedApartFromItsStream.sql (#3063), reversible: every archived deleted
-- record is put back in its table (jsonb_populate_record over the table's current shape), where the release before keeps
-- it until the stream is archived; a record whose table no longer exists is discarded. Then the mover and the archive go.
-- Objects: wh_perspective_archived_lives, wh_archive_deleted_lives
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DO $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_table RECORD;
BEGIN
  IF to_regclass(format('%I.%I', v_schema, 'wh_perspective_archived_lives')) IS NULL THEN
    RETURN;
  END IF;
  FOR v_table IN
    SELECT DISTINCT a.table_name FROM __SCHEMA__.wh_perspective_archived_lives a ORDER BY a.table_name
  LOOP
    CONTINUE WHEN to_regclass(format('%I.%I', v_schema, v_table.table_name)) IS NULL;
    EXECUTE format(
      'INSERT INTO %I.%I SELECT (jsonb_populate_record(NULL::%I.%I, a.row_data)).* '
      'FROM %I.wh_perspective_archived_lives a WHERE a.table_name = %L ON CONFLICT DO NOTHING',
      v_schema, v_table.table_name, v_schema, v_table.table_name, v_schema, v_table.table_name);
  END LOOP;
END $$;

SELECT __SCHEMA__.drop_all_overloads('wh_archive_deleted_lives');
DROP TABLE IF EXISTS __SCHEMA__.wh_perspective_archived_lives;
