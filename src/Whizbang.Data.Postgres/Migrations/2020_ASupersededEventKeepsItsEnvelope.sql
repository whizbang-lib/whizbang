-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2020_ASupersededEventKeepsItsEnvelope.sql
-- Date: 2027-01-02
-- Description: The event body locator, with its first two kinds: Inline and Superseded (#2435).
--
--              A superseding (latest-wins) type's older copy was deleted, row and body, once a newer copy of its key was
--              stored and every gate had passed. The stream was left with a hole where the event had been: a gap in its
--              versions, and a causation that named nothing. Space is now saved by changing what the body row holds,
--              never by removing the event: every event keeps its envelope row, and its body row says where the content
--              is.
--
--                the locator    wh_event_body.locator_kind and locator_target. A NULL kind is Inline, which is every row
--                               stored before this migration and every row stored whole, so nothing is rewritten and an
--                               inline row stores no byte for either column. Kind 3 is Superseded: event_data is NULL,
--                               the metadata (hops, causation, correlation) stays, and locator_target names the newer
--                               copy that replaced it. The kind is a number with no CHECK over its values, so a later
--                               kind (a layered body, an archived one, a shredded one, a shared one, a thinned or expired
--                               archive capture) is a new number and never a constraint to drop.
--                the flag       EventFlags.BodyNotInline (1024) on the envelope row of an event whose body is not inline,
--                               so a reader that holds the envelope knows without reading the body row. No digest,
--                               eligibility rule or trigger reads the bit.
--                event_data     is nullable now, under ck_event_body_inline_or_located: a row with no content must say
--                               where it went. The constraint is added NOT VALID and stays so: the column was NOT NULL
--                               for every row stored until now, so they satisfy it, and validating it would read the
--                               whole table to prove what the dropped constraint already proved. It is enforced for every
--                               row written from here on.
--                the layouts    wh_supersede_layouts holds each superseding type's resolved layout (SupersedeLayout, as
--                               its number), written by the service from its declarations and configuration
--                               (wh_set_supersede_layouts, which writes only the rows that differ). A type with no row,
--                               or with a layout the reaper does not act on, keeps its older copies whole and queued.
--                the reaper     wh_reap_superseded_events acts by the older copy's layout, past the same gates as before:
--                               EnvelopeOnly (3) turns the copy into a Superseded locator and keeps its envelope;
--                               RemoveOlder (5) deletes row and body, as every type did until now. It reads only the
--                               queued copies of types one of those two layouts names, and returns without reading the
--                               queue when no type has one. A copy queued before this migration is converted by its
--                               type's layout on the next cycle, never deleted unless that layout is RemoveOlder.
--                the queue      _wh_queue_superseded_events no longer queues a copy that is already a Superseded locator.
--
--              Integrity: the digest counts a key's slot by its anchor, the oldest copy the lane holds (461, 987). A
--              converted copy keeps its row, so it stays the anchor where it always was: nothing is handed on, folded or
--              bumped, and a service that converts compares equal with one that removes and with one that keeps every
--              copy whole. The rule-semantics version does not move.
--
--              Cost: an inline row pays nothing on a read or a write. A conversion is two updates by primary key where a
--              removal was two deletes. The emit chain's queue reads the key's copies as before and now filters the
--              converted ones; a key with many converted copies is read in full by each new copy of it, which a removal
--              never left behind (measured follow-up: an index over the copies still inline).
--
--              Rolling deploys: an instance of an earlier release reads a converted copy as an event with no body, which
--              it passes over exactly as it passed over the hole a removal left. Its maintenance runs this reaper.
--
-- Reversal: lossy (the down file restores 987's reaper and queue and drops the locator columns, their constraint and the
--           layouts table; a copy already converted keeps its envelope and loses its locator, so the earlier release
--           reads it as an event with no body)
-- Dependencies: 072 (wh_event_body), 295 (wh_superseded_events), 454 (_wh_supersedes), 538 (_wh_hand_on_cursors,
--               _wh_keep_stream_start), 987 (the last word of both functions redefined below)
-- Objects: locator_kind, locator_target, ck_event_body_inline_or_located, wh_supersede_layouts, wh_set_supersede_layouts,
--          _wh_queue_superseded_events, wh_reap_superseded_events
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── The locator ──
-- No default on either column (README rule 15): NULL is Inline, for the rows already stored and for every row stored whole.
ALTER TABLE __SCHEMA__.wh_event_body ADD COLUMN IF NOT EXISTS locator_kind SMALLINT NULL;
ALTER TABLE __SCHEMA__.wh_event_body ADD COLUMN IF NOT EXISTS locator_target UUID NULL;

COMMENT ON COLUMN __SCHEMA__.wh_event_body.locator_kind IS
  '2020 (#2435): where the event''s content is. NULL: inline, in event_data. 3: superseded, no content, locator_target '
  'names the newer copy of its key. Other numbers are kinds of a later release; a reader that does not know one refuses it.';
COMMENT ON COLUMN __SCHEMA__.wh_event_body.locator_target IS
  '2020 (#2435): the event a locator points at. Superseded: the newer copy that replaced this one when it was converted.';

-- A row with no content says where it went. Added before the column constraint is dropped, so no row is ever written
-- under neither; NOT VALID, and left so (see the description).
DO $$
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM pg_constraint c
    WHERE c.conrelid = to_regclass('__SCHEMA__.wh_event_body') AND c.conname = 'ck_event_body_inline_or_located'
  ) THEN
    ALTER TABLE __SCHEMA__.wh_event_body
      ADD CONSTRAINT ck_event_body_inline_or_located CHECK (event_data IS NOT NULL OR locator_kind IS NOT NULL) NOT VALID;
  END IF;
END $$;

ALTER TABLE __SCHEMA__.wh_event_body ALTER COLUMN event_data DROP NOT NULL;

-- ── The layouts ──
CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_supersede_layouts (
  event_type TEXT        NOT NULL PRIMARY KEY,
  layout     SMALLINT    NOT NULL,
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_supersede_layouts IS
  '2020 (#2435): each superseding event type''s resolved layout (SupersedeLayout as its number: 3 EnvelopeOnly, 5 '
  'RemoveOlder; any other number, or no row, keeps older copies whole). Written by the service from its declarations and '
  'configuration; read by wh_reap_superseded_events.';

SELECT __SCHEMA__.drop_all_overloads('wh_set_supersede_layouts');
-- Makes wh_supersede_layouts hold exactly the given types with the given layouts, writing only the rows that differ:
-- a cycle that finds the table as the service resolved it writes nothing. Returns the rows it wrote or removed.
-- <docs>fundamentals/events/superseding-events#layouts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.Layouts.cs:SetLayouts_WritesOnlyTheRowsThatDiffer_AndRemovesATypeNoLongerGivenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_set_supersede_layouts(p_event_types TEXT[], p_layouts SMALLINT[])
RETURNS INTEGER AS $$
DECLARE
  v_changed INTEGER;
BEGIN
  IF COALESCE(cardinality(p_event_types), 0) <> COALESCE(cardinality(p_layouts), 0) THEN
    RAISE EXCEPTION 'The superseding layouts do not pair: % event types but % layouts',
      COALESCE(cardinality(p_event_types), 0), COALESCE(cardinality(p_layouts), 0);
  END IF;
  WITH wanted AS (
    SELECT DISTINCT ON (w.event_type) w.event_type, w.layout
    FROM unnest(p_event_types, p_layouts) AS w(event_type, layout)
    ORDER BY w.event_type
  ),
  written AS (
    INSERT INTO __SCHEMA__.wh_supersede_layouts AS l (event_type, layout, updated_at)
    SELECT w.event_type, w.layout, NOW() FROM wanted w
    ON CONFLICT (event_type) DO UPDATE SET layout = EXCLUDED.layout, updated_at = EXCLUDED.updated_at
      WHERE l.layout IS DISTINCT FROM EXCLUDED.layout
    RETURNING 1
  ),
  removed AS (
    DELETE FROM __SCHEMA__.wh_supersede_layouts l
    WHERE l.event_type <> ALL(COALESCE(p_event_types, ARRAY[]::TEXT[]))
    RETURNING 1
  )
  SELECT (SELECT COUNT(*) FROM written) + (SELECT COUNT(*) FROM removed) INTO v_changed;
  RETURN v_changed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_set_supersede_layouts(TEXT[], SMALLINT[]) IS
  '2020 (#2435): makes wh_supersede_layouts hold exactly the given superseding types and layouts, writing only the rows '
  'that differ. Returns the rows written or removed.';

-- ── _wh_queue_superseded_events: last word 987, copied whole; 2020: never a copy already converted ──
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheReaper_RemovesACopyOnlyForANewerOneOfItsOwnLane_AndNeitherLanesCountMovesAsync</tests>
-- <docs>fundamentals/events/body-locator#superseded</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.Layouts.cs:Emit_AThirdCopyOfAKey_QueuesTheCopyStillInline_NeverTheOneAlreadyConvertedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_queue_superseded_events(p_event_ids UUID[], p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  -- 454 (#2350): in both directions, as the history walk queues: the older copies of each stored event's key, and each
  -- stored event an already-stored copy supersedes. The second is a restored older copy: stored above the newest by
  -- version, it is older in its origin's order (_wh_supersedes), so it is queued itself and the newest is not.
  INSERT INTO __SCHEMA__.wh_superseded_events (event_id, stream_id, queued_at)
  SELECT DISTINCT q.event_id, q.stream_id, p_now
  FROM (
    SELECT older.event_id, older.stream_id
    FROM __SCHEMA__.wh_event_store newer
    JOIN __SCHEMA__.wh_event_store older
      ON older.stream_id = newer.stream_id
     AND COALESCE(older.supersede_group, older.event_type) = COALESCE(newer.supersede_group, newer.event_type)
     AND older.supersede_key = newer.supersede_key
     -- 987: within a lane only; each lane keeps its own copy of a key.
     AND older.origin_service_id IS NOT DISTINCT FROM newer.origin_service_id
     -- 2020 (#2435): a copy already converted to a Superseded locator has nothing left to reap (1024: BodyNotInline).
     AND COALESCE(older.flags, 0) & 1024 = 0
     AND __SCHEMA__._wh_supersedes(newer.origin_service_id, newer.origin_commit_sequence, newer.version,
                               older.origin_service_id, older.origin_commit_sequence, older.version)
    WHERE newer.event_id = ANY(p_event_ids)
      AND newer.supersede_key IS NOT NULL
    UNION ALL
    SELECT stored.event_id, stored.stream_id
    FROM __SCHEMA__.wh_event_store stored
    WHERE stored.event_id = ANY(p_event_ids)
      AND stored.supersede_key IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store n
        WHERE n.stream_id = stored.stream_id
          AND COALESCE(n.supersede_group, n.event_type) = COALESCE(stored.supersede_group, stored.event_type)
          AND n.supersede_key = stored.supersede_key
          AND n.origin_service_id IS NOT DISTINCT FROM stored.origin_service_id
          AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                 stored.origin_service_id, stored.origin_commit_sequence, stored.version))
  ) q
  ON CONFLICT DO NOTHING;
END;
$$ LANGUAGE plpgsql;

-- ── wh_reap_superseded_events: last word 987, copied whole; 2020: by the older copy's layout ──
-- Returns one row: the copies converted plus the copies removed.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:TheReaper_RemovesACopyOnlyForANewerOneOfItsOwnLane_AndNeitherLanesCountMovesAsync</tests>
-- <docs>fundamentals/events/superseding-events#layouts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.Layouts.cs:Reap_EnvelopeOnly_KeepsTheEnvelopeWithItsVersionTimestampAndCausation_AndPointsAtTheNewerCopyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.Layouts.cs:Reap_EnvelopeOnly_LeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.Layouts.cs:Reap_ATypeWithNoLayout_KeepsTheOlderCopyWholeAndQueued_AndConvertsItOnceItsTypeHasOneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.Layouts.cs:Reap_RemoveOlder_DeletesTheOlderCopy_RowAndBodyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.Layouts.cs:Reap_EnvelopeOnly_WaitsAtTheSameGates_APendingPerspectiveKeepsTheBodyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reap_superseded_events(p_batch_size INTEGER DEFAULT 5000)
RETURNS TABLE(task_name TEXT, rows_affected BIGINT, duration_ms DOUBLE PRECISION, status TEXT) AS $$
DECLARE
  v_start TIMESTAMPTZ := clock_timestamp();
  v_debug BOOLEAN;
  v_candidates UUID[];
  v_streams UUID[];
  v_victims UUID[];
  v_remove UUID[];
  v_convert UUID[];
  v_deleted BIGINT := 0;
  v_converted BIGINT := 0;
  c_task CONSTANT TEXT := 'reap_superseded_events';
  c_flag_superseding CONSTANT INTEGER := 128;  -- EventFlags.Superseding (1 << 7)
  c_flags_state_based CONSTANT INTEGER := 24;  -- EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4)
  c_flag_body_not_inline CONSTANT INTEGER := 1024;  -- EventFlags.BodyNotInline (1 << 10)
  c_locator_superseded CONSTANT SMALLINT := 3;  -- EventBodyLocatorKind.Superseded
  c_layout_envelope_only CONSTANT SMALLINT := 3;  -- SupersedeLayout.EnvelopeOnly
  c_layout_remove_older CONSTANT SMALLINT := 5;  -- SupersedeLayout.RemoveOlder
BEGIN
  -- debug_mode keeps every event for forensics, as every other reaper does.
  SELECT COALESCE(
    (SELECT s.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'debug_mode'),
    FALSE
  ) INTO v_debug;
  IF v_debug THEN
    RETURN QUERY SELECT c_task, 0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'skipped (debug_mode=true)'::TEXT;
    RETURN;
  END IF;

  -- A queued event something else already removed (a prefix truncate, an archive, a purge) is forgotten.
  DELETE FROM __SCHEMA__.wh_superseded_events q
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = q.event_id);

  -- 2020 (#2435): the layout of a copy's type says what happens to it. With no type whose layout converts or removes,
  -- every queued copy is kept whole, so the queue is not read at all.
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_supersede_layouts l WHERE l.layout IN (c_layout_envelope_only, c_layout_remove_older)
  ) THEN
    RETURN QUERY SELECT c_task, 0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'ok'::TEXT;
    RETURN;
  END IF;

  -- The batch, oldest queued first, and its streams in lock order. 2020: only the copies of a type whose layout converts
  -- or removes; a copy of any other type stays queued and whole, for the layout its type is given later.
  SELECT array_agg(b.event_id), array_agg(DISTINCT b.stream_id)
  INTO v_candidates, v_streams
  FROM (
    SELECT q.event_id, q.stream_id
    FROM __SCHEMA__.wh_superseded_events q
    WHERE EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_event_store t
      JOIN __SCHEMA__.wh_supersede_layouts l ON l.event_type = t.event_type
      WHERE t.event_id = q.event_id AND l.layout IN (c_layout_envelope_only, c_layout_remove_older))
    ORDER BY q.queued_at, q.event_id
    LIMIT p_batch_size
  ) b;
  IF v_candidates IS NULL THEN
    RETURN QUERY SELECT c_task, 0::BIGINT,
      EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'ok'::TEXT;
    RETURN;
  END IF;

  -- The emit chains' per-stream locks, in stream id order (array_agg DISTINCT sorts), so nothing is appended to,
  -- truncated from or archived out of these streams while their events are judged and removed.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || u.sid::text))
  FROM unnest(v_streams) AS u(sid)
  ORDER BY u.sid;

  -- 532 (#2433): a cursor resting on a queued copy whose key's newest copy its perspective has applied moves on, as the
  -- key's slot is handed on, so a lagging pointer no longer holds the copy forever. 538 (#2329): through the one hand-on
  -- every removal of a perspective's applied events shares.
  PERFORM __SCHEMA__._wh_hand_on_cursors(v_candidates, v_streams, TRUE);

  -- The gates, read under the locks.
  SELECT array_agg(es.event_id) INTO v_victims
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(v_candidates)
    AND es.supersede_key IS NOT NULL
    AND COALESCE(es.flags, 0) & c_flag_superseding <> 0
    AND COALESCE(es.flags, 0) & c_flags_state_based = 0
    -- Never the newest of its key: a newer event of the same stream, group and key is stored. 352 (#2124): the group is
    -- the stored supersede_group, or the event type for an ungrouped row, so an ungrouped type is its own group.
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store n
      WHERE n.stream_id = es.stream_id
        AND COALESCE(n.supersede_group, n.event_type) = COALESCE(es.supersede_group, es.event_type)
        AND n.supersede_key = es.supersede_key
        -- 987: of its own lane. A copy whose newer copies are all of other lanes is its lane's last: each lane counts its
        -- own copy of a key (rule semantics 4), so removing it would take the key out of its lane's digest.
        AND n.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
        -- 454 (#2350): newer in the origin's order where both copies carry it, so a restored older copy stored above
        -- the newest is the one reaped, and the newest never is
        AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                  es.origin_service_id, es.origin_commit_sequence, es.version))
    -- The commit-sequence stamper has reached it, so nothing that walks the stamped order still owes it a place.
    AND es.commit_sequence IS NOT NULL
    -- Every perspective that consumes it has processed it.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.event_id = es.event_id AND pe.processed_at IS NULL)
    -- No cursor rests on it (fk_perspective_cursors_event is RESTRICT on the EF Core schema).
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
      WHERE c.stream_id = es.stream_id AND c.last_event_id = es.event_id)
    -- No snapshot rests on it: a rewind restores a snapshot and moves the cursor onto its event.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_snapshots s
      WHERE s.stream_id = es.stream_id AND s.snapshot_event_id = es.event_id)
    -- A PreDestruction hook's Cancel or Defer is honored, as by every other path that removes an event.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
      WHERE h.event_id = es.event_id AND h.hold_until > NOW());

  -- 987: a copy queued before rule semantics 4 that no newer copy of its own lane supersedes is never reaped now, so it
  -- leaves the queue instead of holding its head.
  DELETE FROM __SCHEMA__.wh_superseded_events q
  USING __SCHEMA__.wh_event_store es
  WHERE q.event_id = ANY(v_candidates) AND es.event_id = q.event_id
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store n
      WHERE n.stream_id = es.stream_id
        AND COALESCE(n.supersede_group, n.event_type) = COALESCE(es.supersede_group, es.event_type)
        AND n.supersede_key = es.supersede_key
        AND n.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
        AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                  es.origin_service_id, es.origin_commit_sequence, es.version));

  -- 2020 (#2435): a candidate that is already a Superseded locator, of a type whose layout keeps the envelope, has
  -- nothing left to give up: it leaves the queue. (A history walk or an earlier release may have queued it again.)
  DELETE FROM __SCHEMA__.wh_superseded_events q
  USING __SCHEMA__.wh_event_store es
  JOIN __SCHEMA__.wh_supersede_layouts l ON l.event_type = es.event_type
  WHERE q.event_id = ANY(v_candidates) AND es.event_id = q.event_id
    AND l.layout = c_layout_envelope_only
    AND COALESCE(es.flags, 0) & c_flag_body_not_inline <> 0;

  IF v_victims IS NOT NULL THEN
    -- 2020 (#2435): by the layout of each victim's own type. RemoveOlder removes the row, as every type did before;
    -- EnvelopeOnly keeps the envelope and gives up the body.
    SELECT array_agg(es.event_id) FILTER (WHERE l.layout = c_layout_remove_older),
           array_agg(es.event_id) FILTER (WHERE l.layout = c_layout_envelope_only
                                            AND COALESCE(es.flags, 0) & c_flag_body_not_inline = 0)
    INTO v_remove, v_convert
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_supersede_layouts l ON l.event_type = es.event_type
    WHERE es.event_id = ANY(v_victims);
  END IF;

  IF v_convert IS NOT NULL THEN
    -- The converted copy keeps its row, so it stays its key's anchor where it always was (461, 987): nothing is handed
    -- on, subtracted, refolded or bumped, and the stream keeps its first event. Lapsed holds go; the gates proved no
    -- active one remains.
    DELETE FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = ANY(v_convert);

    -- The body becomes a Superseded locator: the content goes, the metadata stays, and the target is the newest copy of
    -- the key in the victim's lane that is still whole (_wh_supersedes decides newer, never the stored version). The
    -- gates proved a newer copy of the lane is stored; the newest of a lane is never a victim and never converted.
    UPDATE __SCHEMA__.wh_event_body eb
    SET event_data = NULL,
        locator_kind = c_locator_superseded,
        locator_target = (
          SELECT n.event_id
          FROM __SCHEMA__.wh_event_store n
          WHERE n.stream_id = es.stream_id
            AND COALESCE(n.supersede_group, n.event_type) = COALESCE(es.supersede_group, es.event_type)
            AND n.supersede_key = es.supersede_key
            AND n.origin_service_id IS NOT DISTINCT FROM es.origin_service_id
            AND COALESCE(n.flags, 0) & c_flag_body_not_inline = 0
            AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                      es.origin_service_id, es.origin_commit_sequence, es.version)
            AND NOT EXISTS (
              SELECT 1 FROM __SCHEMA__.wh_event_store m
              WHERE m.stream_id = n.stream_id
                AND COALESCE(m.supersede_group, m.event_type) = COALESCE(n.supersede_group, n.event_type)
                AND m.supersede_key = n.supersede_key
                AND m.origin_service_id IS NOT DISTINCT FROM n.origin_service_id
                AND __SCHEMA__._wh_supersedes(m.origin_service_id, m.origin_commit_sequence, m.version,
                                          n.origin_service_id, n.origin_commit_sequence, n.version))
          LIMIT 1)
    FROM __SCHEMA__.wh_event_store es
    WHERE eb.event_id = ANY(v_convert) AND es.event_id = eb.event_id;

    UPDATE __SCHEMA__.wh_event_store es
    SET flags = COALESCE(es.flags, 0) | c_flag_body_not_inline
    WHERE es.event_id = ANY(v_convert);
    GET DIAGNOSTICS v_converted = ROW_COUNT;

    DELETE FROM __SCHEMA__.wh_superseded_events q WHERE q.event_id = ANY(v_convert);
  END IF;

  IF v_remove IS NOT NULL THEN
    -- 461 (#2364): the digest counts a key's slot, not its copies, and a newer copy of every victim's key stays, so
    -- nothing is subtracted, refolded or bumped: physical deletion is timing, and the digest does not follow it. The
    -- copies left behind inherit a victim anchor's place first, so the slot is still counted where its first copy sat.
    PERFORM __SCHEMA__._wh_hand_on_slots(v_remove);

    -- 358 (#2152): a victim that is its stream's first event leaves its business time on the stream's ledger row. 538
    -- (#2329): through the helper every removal of a stream's first event shares.
    PERFORM __SCHEMA__._wh_keep_stream_start(v_remove);

    -- Lapsed holds of the victims go with them; the gates proved no active one remains. Their processed perspective
    -- work rows are left to Task 3's purge: this task runs after the work tables were visited in their canonical order,
    -- and touching one again here would break that order.
    DELETE FROM __SCHEMA__.wh_event_destruction_hold h WHERE h.event_id = ANY(v_remove);

    -- Bodies first, then pointers (rows that reference an event cascade from it on the EF Core schema).
    DELETE FROM __SCHEMA__.wh_event_body eb WHERE eb.event_id = ANY(v_remove);
    DELETE FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(v_remove);
    GET DIAGNOSTICS v_deleted = ROW_COUNT;

    DELETE FROM __SCHEMA__.wh_superseded_events q WHERE q.event_id = ANY(v_remove);
  END IF;

  RETURN QUERY SELECT c_task, v_deleted + v_converted,
    EXTRACT(MILLISECONDS FROM clock_timestamp() - v_start)::DOUBLE PRECISION, 'ok'::TEXT;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_reap_superseded_events(INTEGER) IS
  '2020 (#2435): acts on a queued older copy by its type''s layout (wh_supersede_layouts), past the same gates: '
  'EnvelopeOnly turns its body into a Superseded locator and keeps its envelope; RemoveOlder deletes row and body. A '
  'type with neither keeps its copies whole and queued. Returns the copies converted plus the copies removed.';
