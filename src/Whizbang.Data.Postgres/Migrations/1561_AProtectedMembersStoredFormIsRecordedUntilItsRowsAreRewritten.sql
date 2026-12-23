-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1561_AProtectedMembersStoredFormIsRecordedUntilItsRowsAreRewritten.sql
-- Date: 2026-12-22
-- Description: The stored form of each protected member of a perspective table, and whether its rows are settled in
--              it (#3186).
--
--              A protected member of a perspective model is stored as plaintext or as ciphertext (its own Storage,
--              else Whizbang:DataProtection:DefaultProjectionStorage). Changing it changes only what is written next:
--              rows written before still hold the other form until a rebuild rewrites them. A member whose rows may
--              hold the envelope must never be projected, filtered or ordered by the database as plaintext, so the
--              service records the form here and treats a member as ciphertext until its rows are settled.
--
--              1. wh_perspective_protected_forms (new): one row per table and member. form is the form the rows are
--                 being written in (1 plaintext, 2 ciphertext, the ordinals of ProtectedStorage); generation counts
--                 its changes; settled_at is set once a rebuild that began at the current generation rewrote every
--                 row. rebuild_operation_id and rebuild_requested_at name the rebuild the reconcile last queued.
--              2. wh_perspective_protected_form_declarations (new): the form each live instance writes, so a change
--                 waits for a mixed fleet. A row with an empty table and member marks an instance that declares at
--                 all; a live instance without one (an earlier release) holds every rebuild and settlement.
--              3. wh_protected_forms_reconcile (new): records this instance's forms, records or changes each
--                 member's form, and names the tables whose rebuild is to be queued now.
--              4. wh_protected_forms_settle (new): settles the members a whole rebuild rewrote.
--
--              A change toward ciphertext is recorded at once, so every instance that reads the record stops
--              querying the member in the database. A change toward plaintext waits until no other live instance
--              writes ciphertext (or is of an earlier release), and a rebuild is queued, and settles, only while
--              every live instance writes the recorded form.
--
--              Rolling deploys: new tables and functions; an earlier release neither reads nor writes them, and is
--              accounted for by having no declaration.
--
--              Cost: none on any hot path. Each instance calls the reconcile at start and on a slow interval; it
--              reads the live instances once per protected member and probes a table for a row only when it first
--              records a plaintext member.
--
-- Reversal: reversible (the down file drops the functions and tables; a member then follows its storage again)
-- Dependencies: 316 (wh_live_instance_ids), 870 (wh_operations), 626 (wh_new_uuid_v7)
-- Objects: wh_perspective_protected_forms, wh_perspective_protected_form_declarations, _wh_protected_form_agreed, wh_protected_forms_reconcile, wh_protected_forms_settle

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_protected_forms (
  table_name           TEXT        NOT NULL,
  member_name          TEXT        NOT NULL,
  form                 SMALLINT    NOT NULL CHECK (form IN (1, 2)),
  generation           INTEGER     NOT NULL DEFAULT 1,
  changed_at           TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
  settled_at           TIMESTAMPTZ NULL,
  rebuild_operation_id UUID        NULL,
  rebuild_requested_at TIMESTAMPTZ NULL,
  PRIMARY KEY (table_name, member_name)
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_protected_forms IS
'1561 (#3186): the stored form of each protected member of a perspective table (form 1 plaintext, 2 ciphertext) and '
'whether its rows are settled in it. A member not settled is queried as ciphertext until a rebuild that began at its '
'current generation rewrote every row.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_protected_form_declarations (
  instance_id UUID        NOT NULL,
  table_name  TEXT        NOT NULL,
  member_name TEXT        NOT NULL,
  form        SMALLINT    NOT NULL CHECK (form IN (0, 1, 2)),
  declared_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
  PRIMARY KEY (instance_id, table_name, member_name)
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_protected_form_declarations IS
'1561 (#3186): the form each instance writes each protected member in. The row with an empty table and member (form 0) '
'marks an instance that declares; a live instance without it is of an earlier release. Rows of instances gone for an '
'hour are removed by the next reconcile.';

-- Whether every other live instance writes p_form for the member: each has declared, and none declares another form.
-- An instance that declares nothing for the member does not write its table.
-- <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_ALiveInstanceOfAnEarlierRelease_HoldsTheRebuildUntilItIsGoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Settle_WaitsWhileALiveInstanceWritesAnotherFormAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_protected_form_agreed(
  p_self UUID,
  p_table TEXT,
  p_member TEXT,
  p_form SMALLINT
) RETURNS BOOLEAN
LANGUAGE sql
STABLE
AS $$
  SELECT NOT EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_live_instance_ids() l
    WHERE l.instance_id <> p_self
      AND (NOT EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_perspective_protected_form_declarations d
             WHERE d.instance_id = l.instance_id AND d.table_name = '' AND d.member_name = '')
        OR EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_perspective_protected_form_declarations d
             WHERE d.instance_id = l.instance_id AND d.table_name = p_table AND d.member_name = p_member
               AND d.form <> p_form)))
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_protected_form_agreed(UUID, TEXT, TEXT, SMALLINT) IS
'1561 (#3186): whether every live instance other than p_self has declared its forms and none writes the member in a form '
'other than p_form.';

-- One instance's reconcile: records the forms it writes, records each member's form or changes it, and names each table
-- whose rebuild is to be queued now with the operation id to queue it under. Serialized across the fleet by a
-- transaction lock, so two instances starting together queue one rebuild.
-- <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_AFirstRecord_OfAPlaintextMemberOnATableWithRows_IsConvertingAndQueuesItsRebuildAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_AFirstRecord_OnAnEmptyTable_OrOfACiphertextMember_IsSettledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_AChangedForm_IsConverting_AndQueuesOneRebuild_HoweverManyInstancesReconcileAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_TowardPlaintext_WaitsForALiveCiphertextWriter_TowardCiphertext_NeverWaitsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_ALiveInstanceOfAnEarlierRelease_HoldsTheRebuildUntilItIsGoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Reconcile_QueuesARebuildAgain_OnlyOnceTheLastIsNoLongerActiveAndTheRetryDelayPassedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_protected_forms_reconcile(
  p_instance UUID,
  p_tables TEXT[],
  p_members TEXT[],
  p_forms SMALLINT[],
  p_retry_after INTERVAL
) RETURNS TABLE(table_name TEXT, operation_id UUID)
LANGUAGE plpgsql
AS $$
DECLARE
  v_schema TEXT := replace('__SCHEMA__', '"', '');
  v_i INTEGER;
  v_table TEXT;
  v_member TEXT;
  v_form SMALLINT;
  v_recorded __SCHEMA__.wh_perspective_protected_forms%ROWTYPE;
  v_has_rows BOOLEAN;
  v_candidate TEXT;
  v_operation UUID;
BEGIN
  PERFORM pg_advisory_xact_lock(hashtextextended(v_schema || '.wh_protected_forms_reconcile', 0));

  -- What this instance writes, replacing what it declared before; instances gone for an hour are forgotten.
  DELETE FROM __SCHEMA__.wh_perspective_protected_form_declarations d
  WHERE d.instance_id = p_instance
     OR (d.declared_at < clock_timestamp() - interval '1 hour'
         AND d.instance_id NOT IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l));
  INSERT INTO __SCHEMA__.wh_perspective_protected_form_declarations (instance_id, table_name, member_name, form)
  VALUES (p_instance, '', '', 0);
  INSERT INTO __SCHEMA__.wh_perspective_protected_form_declarations (instance_id, table_name, member_name, form)
  SELECT p_instance, u.t, u.m, u.f FROM unnest(p_tables, p_members, p_forms) AS u(t, m, f)
  ON CONFLICT DO NOTHING;

  FOR v_i IN 1 .. coalesce(array_length(p_tables, 1), 0) LOOP
    v_table := p_tables[v_i];
    v_member := p_members[v_i];
    v_form := p_forms[v_i];
    SELECT * INTO v_recorded FROM __SCHEMA__.wh_perspective_protected_forms f
    WHERE f.table_name = v_table AND f.member_name = v_member;
    IF NOT FOUND THEN
      -- Nothing recorded the form before: a plaintext member on a table that holds rows may have rows an earlier
      -- storage sealed, so it converts; anything else is settled as it stands.
      v_has_rows := false;
      IF v_form = 1 AND to_regclass(format('%I.%I', v_schema, v_table)) IS NOT NULL THEN
        EXECUTE format('SELECT EXISTS (SELECT 1 FROM %I.%I)', v_schema, v_table) INTO v_has_rows;
      END IF;
      INSERT INTO __SCHEMA__.wh_perspective_protected_forms (table_name, member_name, form, settled_at)
      VALUES (v_table, v_member, v_form, CASE WHEN v_has_rows THEN NULL ELSE clock_timestamp() END)
      ON CONFLICT DO NOTHING;
    ELSIF v_recorded.form <> v_form
          AND (v_form = 2 OR __SCHEMA__._wh_protected_form_agreed(p_instance, v_table, v_member, v_form)) THEN
      -- Toward ciphertext at once, so every instance stops querying the member in the database; toward plaintext only
      -- once no other live instance writes ciphertext.
      UPDATE __SCHEMA__.wh_perspective_protected_forms f
      SET form = v_form, generation = f.generation + 1, changed_at = clock_timestamp(), settled_at = NULL,
          rebuild_operation_id = NULL, rebuild_requested_at = NULL
      WHERE f.table_name = v_table AND f.member_name = v_member;
    END IF;
  END LOOP;

  -- A table is rebuilt when each of its unsettled members this instance writes is recorded in that form, every live
  -- instance writes it so, and no rebuild queued for it is still active or newer than the retry delay.
  FOR v_candidate IN
    SELECT f.table_name
    FROM __SCHEMA__.wh_perspective_protected_forms f
    JOIN unnest(p_tables, p_members, p_forms) AS u(t, m, fm) ON u.t = f.table_name AND u.m = f.member_name
    LEFT JOIN __SCHEMA__.wh_operations o ON o.operation_id = f.rebuild_operation_id
    WHERE f.settled_at IS NULL
    GROUP BY f.table_name
    HAVING bool_and(
      f.form = u.fm
      AND __SCHEMA__._wh_protected_form_agreed(p_instance, f.table_name, f.member_name, f.form)
      AND (f.rebuild_operation_id IS NULL
           OR (coalesce(o.state, 'gone') NOT IN ('requested', 'running')
               AND greatest(f.rebuild_requested_at, o.finished_at) < clock_timestamp() - p_retry_after)))
    ORDER BY f.table_name
  LOOP
    v_operation := __SCHEMA__.wh_new_uuid_v7(clock_timestamp());
    UPDATE __SCHEMA__.wh_perspective_protected_forms f
    SET rebuild_operation_id = v_operation, rebuild_requested_at = clock_timestamp()
    WHERE f.table_name = v_candidate AND f.settled_at IS NULL;
    table_name := v_candidate;
    operation_id := v_operation;
    RETURN NEXT;
  END LOOP;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_protected_forms_reconcile(UUID, TEXT[], TEXT[], SMALLINT[], INTERVAL) IS
'1561 (#3186): records the protected forms p_instance writes, records or changes each member''s form (toward ciphertext '
'at once, toward plaintext once no other live instance writes ciphertext), and returns each table whose rebuild to queue '
'now with the operation id to queue it under.';

-- Settles the members of p_table a whole rebuild rewrote: each still at the generation the rebuild began with, recorded
-- in the form the rebuild wrote, with every other live instance writing that form. Returns how many it settled.
-- <docs>fundamentals/security/subject-data-protection#changing-a-members-storage</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Settle_SettlesOnlyTheGenerationTheRebuildBeganWith_InTheFormItWroteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedFormsSqlTests.cs:Settle_WaitsWhileALiveInstanceWritesAnotherFormAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_protected_forms_settle(
  p_instance UUID,
  p_table TEXT,
  p_members TEXT[],
  p_forms SMALLINT[],
  p_generations INTEGER[]
) RETURNS INTEGER
LANGUAGE sql
AS $$
  WITH settled AS (
    UPDATE __SCHEMA__.wh_perspective_protected_forms f
    SET settled_at = clock_timestamp()
    FROM unnest(p_members, p_forms, p_generations) AS u(m, fm, g)
    WHERE f.table_name = p_table AND f.member_name = u.m AND f.settled_at IS NULL
      AND f.form = u.fm AND f.generation = u.g
      AND __SCHEMA__._wh_protected_form_agreed(p_instance, f.table_name, f.member_name, f.form)
    RETURNING 1)
  SELECT count(*)::INTEGER FROM settled
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_protected_forms_settle(UUID, TEXT, TEXT[], SMALLINT[], INTEGER[]) IS
'1561 (#3186): settles the members of a table a whole rebuild rewrote, each at the generation the rebuild began with and '
'in the form it wrote, while every live instance writes that form. Returns how many it settled.';
