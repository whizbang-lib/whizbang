-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1600_StorageChangesAreCheckpointedAndDeduplicated.sql
-- Date: 2026-12-20
-- Description: Storage changes are dispatched once (#3241): one call saves the events of a batch of changes, the provider
--              ids of those changes and the source's new position, in one transaction, and only while the position is the
--              one the batch was read from. So a crash at any point, a change delivered again and two callers at once
--              neither lose a change nor dispatch it twice, whichever instance reads.
--
--                wh_storage_change_cursors      new: one row per source, its saved position.
--                wh_storage_change_dispatched   new: one row per dispatched change, by source and provider id, kept for
--                                 the deduplication window and then forgotten.
--                wh_save_storage_changes        new: the save. It moves the position if it is still the one read, claims the
--                                 provider ids, and stores the messages through store_outbox_messages, so an event reaches
--                                 the outbox and the event store as any published event does, and the events this service
--                                 handles itself through store_inbox_messages, so none is saved without its handling. It answers 'saved',
--                                 'position_moved' (another reader saved first; nothing of this call is kept) or
--                                 'already_dispatched' with the ids another caller dispatched (nothing is kept, and the
--                                 caller saves again without them).
--                wh_read_storage_change_cursor, wh_find_dispatched_storage_changes, wh_forget_dispatched_storage_changes
--                                 new: a source's position, which of some ids were dispatched, and the forgetting of old ids.
--
--              Locking: the source's position row first, then the ids in id order, then store_outbox_messages' and
--              store_inbox_messages' own order, so two saves of one source take turns. A save waits for another that claims one of its ids, and reads its outcome:
--              committed, the id is already dispatched; rolled back, it is free.
--
--              Cost: one row per dispatched change and one position per read that moved it; never on the claim, inbox or
--              commit path. A lookup is by primary key; the forget is by wh_storage_change_dispatched_age_idx, at most once
--              an hour per source and instance.
--
--              Rolling deploys: new tables and functions; an instance on an earlier release reads no storage changes and
--              never touches them.
--
--              Number 1600: the range above the one reserved for the parallel round (1550 to 1569).
--
-- Reversal: reversible (the down file drops the functions and the tables, and with them the saved positions: each
--           source is then read again from its beginning)
-- Dependencies: 000 (drop_all_overloads), 927 (store_outbox_messages), 1264 (store_inbox_messages)
-- Objects: wh_storage_change_cursors, wh_storage_change_dispatched, wh_storage_change_dispatched_age_idx,
--          wh_read_storage_change_cursor, wh_find_dispatched_storage_changes, wh_save_storage_changes,
--          wh_forget_dispatched_storage_changes
-- Constants: none.

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_storage_change_cursors (
  source_name TEXT PRIMARY KEY,
  position TEXT NOT NULL,
  saved_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_storage_change_cursors IS
'1600 (#3241): the position each storage change source is read from next, moved by wh_save_storage_changes with the changes read up to it, so a restart or another reader resumes there.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_storage_change_dispatched (
  source_name TEXT NOT NULL,
  provider_event_id TEXT NOT NULL,
  dispatched_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (source_name, provider_event_id)
);

COMMENT ON TABLE __SCHEMA__.wh_storage_change_dispatched IS
'1600 (#3241): the provider ids of the storage changes dispatched from each source, saved with their events, so a change delivered again is not dispatched again; forgotten once older than the deduplication window.';

CREATE INDEX IF NOT EXISTS wh_storage_change_dispatched_age_idx
  ON __SCHEMA__.wh_storage_change_dispatched (source_name, dispatched_at);

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Position_IsSavedPerSource_AndOnlyFromTheOneReadAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_read_storage_change_cursor(p_source TEXT)
RETURNS TEXT AS $$
  SELECT c.position FROM __SCHEMA__.wh_storage_change_cursors c WHERE c.source_name = p_source;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_read_storage_change_cursor(TEXT) IS
'1600 (#3241): the saved position of a storage change source, or NULL when none was saved.';

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_find_dispatched_storage_changes(p_source TEXT, p_provider_event_ids TEXT[])
RETURNS SETOF TEXT AS $$
  SELECT d.provider_event_id
  FROM __SCHEMA__.wh_storage_change_dispatched d
  WHERE d.source_name = p_source AND d.provider_event_id = ANY(p_provider_event_ids);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_find_dispatched_storage_changes(TEXT, TEXT[]) IS
'1600 (#3241): which of the given provider ids were dispatched from a storage change source and are still remembered.';

-- <docs>fundamentals/storage/storage-change-events#one-save</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangeSaveTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_save_storage_changes(
  p_source TEXT,
  p_read_position TEXT,
  p_next_position TEXT,
  p_provider_event_ids TEXT[],
  p_dispatched_at TIMESTAMPTZ,
  p_messages JSONB,
  p_inbox_messages JSONB,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER
) RETURNS TABLE(outcome TEXT, already_dispatched TEXT[]) AS $$
DECLARE
  v_moved INTEGER;
  v_claimed TEXT[];
  v_already TEXT[];
BEGIN
  -- The position and the ids, in a block of their own: when an id turns out to be dispatched already, the block is undone
  -- and nothing of this call is kept.
  BEGIN
    -- A source with no position to resume from (one that pushes) names none; its ids alone protect it.
    IF p_next_position IS NOT NULL THEN
      IF p_read_position IS NULL THEN
        INSERT INTO __SCHEMA__.wh_storage_change_cursors AS c (source_name, position, saved_at)
        VALUES (p_source, p_next_position, p_now)
        ON CONFLICT (source_name) DO NOTHING;
      ELSE
        UPDATE __SCHEMA__.wh_storage_change_cursors c
        SET position = p_next_position, saved_at = p_now
        WHERE c.source_name = p_source AND c.position = p_read_position;
      END IF;
      GET DIAGNOSTICS v_moved = ROW_COUNT;
      IF v_moved = 0 THEN
        RETURN QUERY SELECT 'position_moved'::TEXT, ARRAY[]::TEXT[];
        RETURN;
      END IF;
    END IF;

    -- In id order, so two saves that share ids never wait for each other in a circle. The insert waits for a save in
    -- progress that claims the same id, then takes the id if that save rolled back.
    WITH claimed AS (
      INSERT INTO __SCHEMA__.wh_storage_change_dispatched AS d (source_name, provider_event_id, dispatched_at)
      SELECT p_source, wanted.id, p_dispatched_at
      FROM (SELECT DISTINCT u.id FROM unnest(p_provider_event_ids) AS u(id)) AS wanted
      ORDER BY wanted.id
      ON CONFLICT (source_name, provider_event_id) DO NOTHING
      RETURNING d.provider_event_id
    )
    SELECT COALESCE(array_agg(claimed.provider_event_id), ARRAY[]::TEXT[]) INTO v_claimed FROM claimed;

    v_already := ARRAY(SELECT DISTINCT u.id FROM unnest(p_provider_event_ids) AS u(id) WHERE u.id <> ALL(v_claimed) ORDER BY u.id);
    IF cardinality(v_already) > 0 THEN
      RAISE EXCEPTION USING ERRCODE = 'WHC00', MESSAGE = 'already_dispatched';
    END IF;
  EXCEPTION WHEN SQLSTATE 'WHC00' THEN
    RETURN QUERY SELECT 'already_dispatched'::TEXT, v_already;
    RETURN;
  END;

  PERFORM __SCHEMA__.store_outbox_messages(p_messages, NULL::UUID, NULL::TIMESTAMPTZ, p_now, p_partition_count);
  -- The same events, for this service's own handlers: under the same ids, so the inbox takes the copy that comes back from a
  -- transport for the duplicate it is. After the outbox, as commit_handler_result stores the two.
  PERFORM __SCHEMA__.store_inbox_messages(p_inbox_messages, NULL::UUID, NULL::TIMESTAMPTZ, p_now, p_partition_count);
  RETURN QUERY SELECT 'saved'::TEXT, ARRAY[]::TEXT[];
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_save_storage_changes(TEXT, TEXT, TEXT, TEXT[], TIMESTAMPTZ, JSONB, JSONB, TIMESTAMPTZ, INTEGER) IS
'1600 (#3241): saves a batch of storage changes in one transaction: their messages (store_outbox_messages), the same events in this service''s inbox for its own handlers (store_inbox_messages), their provider ids and the source''s position, only while the position is the one the batch was read from. Answers saved, position_moved or already_dispatched (with the ids); on the last two nothing is kept.';

-- <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChangeLedgerSqlTests.cs:Dispatched_IsFoundPerSource_AndForgottenBeforeTheCutoffAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_forget_dispatched_storage_changes(p_source TEXT, p_before TIMESTAMPTZ)
RETURNS INTEGER AS $$
  WITH forgotten AS (
    DELETE FROM __SCHEMA__.wh_storage_change_dispatched d
    WHERE d.source_name = p_source AND d.dispatched_at < p_before
    RETURNING 1
  )
  SELECT count(*)::integer FROM forgotten;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_forget_dispatched_storage_changes(TEXT, TIMESTAMPTZ) IS
'1600 (#3241): forgets the storage changes of a source dispatched before the cutoff (the deduplication window), and returns how many.';
