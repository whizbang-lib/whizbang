-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 771_UnreferencedSharedVectorsAreReclaimed.sql
-- Date: 2026-11-28
-- Description: The maintenance tick reclaims the shared vectors no row references any more (#2630, V7 of the vector
--              storage plan, #2333).
--
--              A shared vector (770) loses its last reference when its rows are purged, deleted or rewritten with
--              another vector. wh_reclaim_shared_vectors(table, column, batch) is one batch of a walk over the field's
--              vector table in key order:
--                the window    the next p_batch keys after the field's cursor (wh_shared_vector_fields.reclaim_after)
--                the lock      of those, the ones no row references, locked FOR UPDATE SKIP LOCKED: a vector a writer
--                              holds under FOR KEY SHARE (the sharing trigger's lock, taken from the moment it found the
--                              vector until its row commits) conflicts with FOR UPDATE, so it is skipped and kept
--                the delete    the locked ones, each checked again for a reference in a statement of its own, which
--                              sees every row committed before the lock was granted: a writer that took its lock first
--                              has committed by then, and one that comes after waits on the lock, finds the vector gone,
--                              and inserts it again
--                the cursor    advanced to the window's last key, or cleared when the window was the vector table's
--                              last, so the next batch resumes after this one and a finished walk starts again
--              "References" are every foreign key on the vector table, read from pg_constraint: the live table's, and a
--              rebuild's kept previous table's, whose rows still name their vectors. The foreign key's ON DELETE
--              RESTRICT stays the backstop: a delete the walk got wrong fails rather than leaving a dangling reference.
--
--              Hot paths: none. The walk is a maintenance call; it never runs on a write or read path.
--
--              Number 771: the reclaim slice of the shared vector range (770 to 789).
--
-- Reversal: reversible (the down file drops the function and the cursor column; the vectors stay)
-- Dependencies: 770 (wh_shared_vector_fields, _wh_shared_vector_schema)
-- Objects: wh_shared_vector_fields, wh_reclaim_shared_vectors
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_reclaim_shared_vectors');

ALTER TABLE __SCHEMA__.wh_shared_vector_fields ADD COLUMN IF NOT EXISTS reclaim_after BYTEA NULL;

COMMENT ON COLUMN __SCHEMA__.wh_shared_vector_fields.reclaim_after IS
  'Issue #2630: the last vector key the reclaim walk read, or null when the walk starts at the beginning.';

-- One batch of the reclaim walk over a shared field's vector table: the next p_batch keys after the field's cursor,
-- of which those no row references are locked (SKIP LOCKED, so a vector a writer holds is kept) and deleted.
-- <docs>fundamentals/perspectives/vector-fields#reclaiming-shared-vectors</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorReclaimSqlTests.cs:AVectorNoRowReferences_IsDeleted_AndOneARowReferences_IsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorReclaimSqlTests.cs:AVectorAWriterHoldsUnderItsKeyShareLock_IsKept_AndItsRowCommitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorReclaimSqlTests.cs:AWalkInterruptedAfterOneBatch_ResumesAfterIt_AndStartsAgainOnceFinishedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorReclaimSqlTests.cs:AVectorAKeptPreviousTableReferences_IsKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reclaim_shared_vectors(p_table TEXT, p_column TEXT, p_batch INTEGER)
RETURNS TABLE(vectors_scanned BIGINT, vectors_deleted BIGINT, finished BOOLEAN) AS $$
DECLARE
  v_schema TEXT := __SCHEMA__._wh_shared_vector_schema();
  v_vectors TEXT;
  v_after BYTEA;
  v_window BYTEA[];
  v_locked BYTEA[];
  v_unreferenced TEXT := '';
  v_deleted BIGINT := 0;
  v_reference RECORD;
BEGIN
  SELECT f.vector_table, f.reclaim_after INTO v_vectors, v_after
  FROM __SCHEMA__.wh_shared_vector_fields f WHERE f.table_name = p_table AND f.column_name = p_column
  FOR UPDATE;
  IF v_vectors IS NULL THEN
    RETURN QUERY SELECT 0::BIGINT, 0::BIGINT, TRUE;
    RETURN;
  END IF;

  FOR v_reference IN
    SELECT c.conrelid::regclass::text AS referencing, a.attname AS reference
    FROM pg_constraint c
    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
    WHERE c.contype = 'f' AND c.confrelid = format('%I.%I', v_schema, v_vectors)::regclass
    ORDER BY 1, 2
  LOOP
    v_unreferenced := v_unreferenced || format(' AND NOT EXISTS (SELECT 1 FROM %s r WHERE r.%I = v.vector_hash)',
      v_reference.referencing, v_reference.reference);
  END LOOP;

  EXECUTE format('SELECT array_agg(w.vector_hash ORDER BY w.vector_hash) FROM (SELECT v.vector_hash FROM %I.%I v '
    || 'WHERE $1 IS NULL OR v.vector_hash > $1 ORDER BY v.vector_hash LIMIT $2) w', v_schema, v_vectors)
    INTO v_window USING v_after, p_batch;

  IF v_window IS NOT NULL THEN
    EXECUTE format('SELECT array_agg(l.vector_hash) FROM (SELECT v.vector_hash FROM %I.%I v WHERE v.vector_hash = ANY($1)%s '
      || 'FOR UPDATE OF v SKIP LOCKED) l', v_schema, v_vectors, v_unreferenced)
      INTO v_locked USING v_window;
    IF v_locked IS NOT NULL THEN
      -- A statement of its own, so it sees every row committed before the locks were granted.
      EXECUTE format('DELETE FROM %I.%I v WHERE v.vector_hash = ANY($1)%s', v_schema, v_vectors, v_unreferenced)
        USING v_locked;
      GET DIAGNOSTICS v_deleted = ROW_COUNT;
    END IF;
  END IF;

  UPDATE __SCHEMA__.wh_shared_vector_fields f
  SET reclaim_after = CASE WHEN COALESCE(cardinality(v_window), 0) < p_batch THEN NULL ELSE v_window[cardinality(v_window)] END
  WHERE f.table_name = p_table AND f.column_name = p_column;

  RETURN QUERY SELECT COALESCE(cardinality(v_window), 0)::BIGINT, v_deleted, COALESCE(cardinality(v_window), 0) < p_batch;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_reclaim_shared_vectors(TEXT, TEXT, INTEGER) IS
  'Issue #2630: one batch of the walk that deletes the shared vectors no row references; a vector a writer holds is kept.';
