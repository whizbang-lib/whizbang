-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 917_AReadModelOutOfReplayOrderIsRewoundOnce.sql
-- Date: 2026-12-04
-- Description: TRANSITIONAL (#2810): remove before 1.0. The objects of the one-time replay-order catch-up pass, which finds
--              read models whose cursor applied its stream in an order other than the replay order and declares a rewind
--              for each.
--
--              Read models applied before the ordering fixes (#2551, #2788 and earlier) can hold rows built in arrival
--              order. Nothing revisits them: a rewind is declared only when a new event arrives for the stream. The pass
--              walks the cursors once, by key, in bounded batches, each its own transaction:
--
--                wh_replay_order_catch_up            the walk's durable progress: the mode it runs in, the last cursor
--                                 walked, its counts (in total and per perspective) and when it completed. A different
--                                 mode restarts it, so a dry run's walk is followed by a declaring one.
--                wh_replay_order_catch_up_begin      holds the progress row for the caller's transaction (a second
--                                 instance waits), restarts the walk for a new mode (counting the cursors it will walk),
--                                 and says whether it has completed
--                wh_replay_order_catch_up_cursors    the next cursors after the mark, each with the version of its last
--                                 applied event: every cursor but the collective sink's and one whose origin marks are
--                                 complete (903, #2788: its history was replayed, or straggler-checked, under the current
--                                 rule)
--                wh_replay_order_catch_up_events     each cursor's applied events, of the types its perspective reads, in
--                                 stream order, with their origin and origin positions (the commit sequence, and 912's
--                                 origin stream version, which the replay places an unstamped event by, #2800): the caller
--                                 computes the replay order
--                                 (ReplayEventOrder, the rule the rewind folds by) and finds the earliest out-of-place event
--                wh_replay_order_catch_up_advance    moves the mark and adds the batch's counts
--
--              The caller declares each rewind through _wh_rewind_perspectives_from (600): the flag the straggler
--              declaration sets (status | 32, the trigger min-merged with any held, rewind_flagged_at), the snapshots from
--              the trigger dropped, the replay frontier cleared and the trigger queued.
--
--              Cost: one read of the cursor table's count when a walk starts; then per batch, a keyset range of the cursor
--              primary key, and per cursor one range of its stream's events by (stream_id, version). Nothing on any hot
--              path.
--
--              Number 917: 906-915 are taken by changes in flight, 916 by #2811.
--
-- Reversal: reversible (the down file drops the functions and the progress table)
-- Dependencies: 600 (_wh_rewind_perspectives_from), 903 (marks_complete), 912 (wh_event_store.origin_stream_version)
-- Objects: wh_replay_order_catch_up, wh_replay_order_catch_up_begin, wh_replay_order_catch_up_cursors,
--          wh_replay_order_catch_up_events, wh_replay_order_catch_up_advance
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Transitional (#2810): remove before 1.0.
CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_replay_order_catch_up (
  singleton               BOOLEAN     NOT NULL DEFAULT true PRIMARY KEY CHECK (singleton),
  mode                    TEXT        NOT NULL DEFAULT '',
  after_stream_id         UUID,
  after_perspective_name  TEXT,
  cursors_total           BIGINT      NOT NULL DEFAULT 0,
  cursors_walked          BIGINT      NOT NULL DEFAULT 0,
  out_of_order            BIGINT      NOT NULL DEFAULT 0,
  declared                BIGINT      NOT NULL DEFAULT 0,
  by_perspective          JSONB       NOT NULL DEFAULT '{}'::JSONB,
  started_at              TIMESTAMPTZ,
  completed_at            TIMESTAMPTZ,
  updated_at              TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_replay_order_catch_up IS
'917 (#2810), TRANSITIONAL, remove before 1.0: the replay-order catch-up walk''s progress: its mode, the last cursor '
'walked, its counts in total and per perspective, and when it completed. A different mode restarts the walk.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_begin');
-- <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:DryRun_CountsAndLogsPerPerspective_WritesNothing_AndCompletesOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:Declare_AfterADryRun_RewalksAndDeclaresARewindAtTheEarliestOutOfPlaceEventAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_order_catch_up_begin(p_mode TEXT)
RETURNS TABLE(completed BOOLEAN, cursors_total BIGINT, cursors_walked BIGINT) AS $$
#variable_conflict use_column
BEGIN
  INSERT INTO __SCHEMA__.wh_replay_order_catch_up (singleton) VALUES (true) ON CONFLICT (singleton) DO NOTHING;

  -- FOR UPDATE: the progress row is held to the end of the caller's transaction, so a second pass waits here and the
  -- batch the caller walks and advances in the same transaction always starts where this read the mark.
  PERFORM 1 FROM __SCHEMA__.wh_replay_order_catch_up p WHERE p.singleton FOR UPDATE;

  UPDATE __SCHEMA__.wh_replay_order_catch_up p
  SET mode = p_mode, after_stream_id = NULL, after_perspective_name = NULL,
      cursors_total = (
        SELECT count(*) FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.perspective_name <> '__collective__' AND NOT COALESCE(c.marks_complete, FALSE)),
      cursors_walked = 0, out_of_order = 0, declared = 0, by_perspective = '{}'::JSONB,
      started_at = now(), completed_at = NULL, updated_at = now()
  WHERE p.singleton AND p.mode IS DISTINCT FROM p_mode;

  RETURN QUERY
  SELECT p.completed_at IS NOT NULL, p.cursors_total, p.cursors_walked
  FROM __SCHEMA__.wh_replay_order_catch_up p WHERE p.singleton;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_replay_order_catch_up_begin(TEXT) IS
'917 (#2810), TRANSITIONAL, remove before 1.0: holds the catch-up''s progress row for the caller''s transaction, restarts '
'the walk when p_mode differs from the recorded one (counting the cursors it will walk), and says whether it completed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_cursors');
-- <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:DryRun_CountsAndLogsPerPerspective_WritesNothing_AndCompletesOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:TheWalk_SkipsTheCollectiveSink_ACursorWithCompleteMarks_AndReadsNothingForOneWithoutAPositionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_order_catch_up_cursors(p_max_cursors INTEGER)
RETURNS TABLE(stream_id UUID, perspective_name TEXT, through_version BIGINT) AS $$
#variable_conflict use_column
DECLARE
  v_after_stream UUID;
  v_after_name TEXT;
BEGIN
  -- The mark, or the least key when the walk starts: no cursor has the empty stream id and an empty name.
  SELECT COALESCE(p.after_stream_id, __EMPTY_UUID__::UUID), COALESCE(p.after_perspective_name, '')
  INTO v_after_stream, v_after_name
  FROM __SCHEMA__.wh_replay_order_catch_up p WHERE p.singleton;

  RETURN QUERY
  SELECT c.stream_id, c.perspective_name::TEXT, e.version::BIGINT
  FROM __SCHEMA__.wh_perspective_cursors c
  LEFT JOIN __SCHEMA__.wh_event_store e ON e.event_id = c.last_event_id AND e.stream_id = c.stream_id
  WHERE (c.stream_id, c.perspective_name) > (v_after_stream, v_after_name::VARCHAR)
    AND c.perspective_name <> '__collective__'
    AND NOT COALESCE(c.marks_complete, FALSE)
  ORDER BY c.stream_id, c.perspective_name
  LIMIT GREATEST(p_max_cursors, 1);
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_replay_order_catch_up_cursors(INTEGER) IS
'917 (#2810), TRANSITIONAL, remove before 1.0: the next cursors after the catch-up''s mark, by key, each with the version '
'of its last applied event (NULL when it has none); the collective sink''s and those with complete origin '
'marks are left out.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_events');
-- <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:Declare_AfterADryRun_RewalksAndDeclaresARewindAtTheEarliestOutOfPlaceEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:TheOrder_IsReadFromThePerspectivesOwnTypes_AtOrBelowTheCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:AnOriginsEventsPublishedBeforeTheirStamp_AreJudgedByTheirOriginStreamVersion_AsTheReplayPlacesThemAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_order_catch_up_events(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_through_versions BIGINT[]
) RETURNS TABLE(cursor_ordinal INTEGER, event_id UUID, origin_service_id UUID, origin_commit_sequence BIGINT,
                 origin_stream_version BIGINT) AS $$
  SELECT r.ord::INTEGER, es.event_id, es.origin_service_id, es.origin_commit_sequence, es.origin_stream_version
  FROM unnest(p_stream_ids, p_perspective_names, p_through_versions) WITH ORDINALITY AS r(sid, pname, through, ord)
  JOIN __SCHEMA__.wh_event_store es ON es.stream_id = r.sid AND es.version <= r.through
  WHERE EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_message_associations ma
    WHERE ma.target_name = r.pname AND ma.association_type = __CATEGORY_PERSPECTIVE__
      AND ma.normalized_message_type = es.event_type)
  ORDER BY r.ord, es.version
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_replay_order_catch_up_events(UUID[], TEXT[], BIGINT[]) IS
'917 (#2810), TRANSITIONAL, remove before 1.0: for each (stream, perspective, version) triple, numbered from 1, the '
'stream''s events at or below the version of the types the perspective''s association rows name (a perspective with none reads nothing, as 660 rules), in stream '
'order, with their origin and their origin positions (commit sequence, and the stream version of 912, #2800).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_replay_order_catch_up_advance');
-- <docs>fundamentals/perspectives/rewind#replay-order-catch-up</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:DryRun_CountsAndLogsPerPerspective_WritesNothing_AndCompletesOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReplayOrderCatchUpStepTests.cs:Declare_StopsAtTheRewindCap_AndTheNextPassResumesAtTheCursorItStoppedAtAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_replay_order_catch_up_advance(
  p_after_stream_id UUID,
  p_after_perspective_name TEXT,
  p_walked INTEGER,
  p_out_of_order INTEGER,
  p_declared INTEGER,
  p_by_perspective JSONB,
  p_completed BOOLEAN
) RETURNS VOID AS $$
  UPDATE __SCHEMA__.wh_replay_order_catch_up p
  SET after_stream_id = COALESCE(p_after_stream_id, p.after_stream_id),
      after_perspective_name = CASE WHEN p_after_stream_id IS NULL THEN p.after_perspective_name ELSE p_after_perspective_name END,
      cursors_walked = p.cursors_walked + p_walked,
      out_of_order = p.out_of_order + p_out_of_order,
      declared = p.declared + p_declared,
      by_perspective = p.by_perspective || COALESCE((
        SELECT jsonb_object_agg(n.key, COALESCE((p.by_perspective ->> n.key)::BIGINT, 0) + (n.value #>> '{}')::BIGINT)
        FROM jsonb_each(COALESCE(p_by_perspective, '{}'::JSONB)) n), '{}'::JSONB),
      completed_at = CASE WHEN p_completed THEN now() ELSE p.completed_at END,
      updated_at = now()
  WHERE p.singleton
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_replay_order_catch_up_advance(UUID, TEXT, INTEGER, INTEGER, INTEGER, JSONB, BOOLEAN) IS
'917 (#2810), TRANSITIONAL, remove before 1.0: moves the catch-up''s mark to the last cursor a batch walked (kept when none '
'is given), adds the batch''s counts (per perspective merged by sum) and, when p_completed, records the walk complete.';
