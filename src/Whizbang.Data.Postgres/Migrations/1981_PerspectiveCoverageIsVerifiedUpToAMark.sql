-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1981_PerspectiveCoverageIsVerifiedUpToAMark.sql
-- Date: 2027-01-01
-- Description: The perspective coverage audit reads what changed, and remembers what it verified (#3496).
--
--              The audit read the whole event store every time. It now keeps three things, all in the database, so a
--              restart or another instance goes on from them:
--
--              1. A mark on the service's commit sequence (judged_through). Every event at or below it has been judged:
--                 each perspective that folds it has a cursor on its stream, or the pair is on the open list.
--              2. The open list (wh_perspective_coverage_listed): the pairs the audit is not done with. A pair is a gap
--                 (event_count is set) or is waiting for its work, its events or its first judgement. The mark and the
--                 pairs it passes are written by one statement, so the mark never passes a pair that is not recorded.
--              3. The full pass over the whole store: where it is, when it started, and its last clean result.
--
--              Tables
--                wh_perspective_coverage_state      one row, written by the first audit. No row: nothing is verified, and
--                                                   nothing is listed, so a host that runs no audit collects no rows.
--                wh_perspective_coverage_listed     the open list. mark changes each time a pair is listed, and a pair is
--                                                   removed only under the mark it was judged with, so a pair listed again
--                                                   while it was being judged stays.
--                wh_perspective_coverage_requests   asks for a full pass at once. The pass takes them, and then reads every
--                                                   stream again from where it is, round to there.
--              Functions
--                _wh_commit_sequence_holders        the transactions that may still commit a stamp.
--                _wh_fence_perspective_coverage     how far the audit may read: a stamp commits after it draws its
--                                                   sequence, so a higher one can be visible before a lower one.
--                _wh_list_perspective_coverage      puts pairs on the open list.
--                _wh_request_perspective_coverage_pass   asks for a full pass.
--                _wh_record_perspective_coverage    records pairs judged as gaps or as waiting.
--                wh_open_perspective_coverage       starts the verification, and a full pass when one is due or asked for.
--                wh_take_perspective_coverage       judges one page of new events and moves the mark past it.
--                wh_listed_perspective_coverage     one page of the open list, without the pairs that have a cursor now.
--                wh_settle_perspective_coverage     records what a page of the list was judged to be.
--                wh_record_perspective_coverage_page     records a page of the full pass and moves the pass past it.
--                wh_perspective_coverage_status     what is verified, what is open, and how far the full pass is.
--
--              Cost: nothing on the append, receive, claim or completion path. An audit reads the events stamped since the
--              last one by idx_event_store_commit_sequence, one page a call, and writes one list row for each pair of them
--              with no cursor.
--
--              Rolling deploys: an instance of an earlier release reads the whole store as before, and uses none of this.
--
-- Reversal: reversible (the down file drops the functions, the tables and the sequence; the next upgrade verifies again
--           from the start)
-- Dependencies: 1980 (a sequence drawn later is higher), 1441 (wh_arrived_unsettled), 046 (commit_sequence and its index), 008 (wh_message_associations)
-- Why: ai-docs/quiet-when-idle.md, "What an audit reads", and ai-docs/perspective-coverage-audit.md.
-- Objects: wh_perspective_coverage_mark_seq, wh_perspective_coverage_state, wh_perspective_coverage_listed, wh_perspective_coverage_requests, _wh_commit_sequence_holders, _wh_fence_perspective_coverage, _wh_list_perspective_coverage, _wh_request_perspective_coverage_pass, _wh_record_perspective_coverage, wh_open_perspective_coverage, wh_take_perspective_coverage, wh_listed_perspective_coverage, wh_settle_perspective_coverage, wh_record_perspective_coverage_page, wh_perspective_coverage_status
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE SEQUENCE IF NOT EXISTS __SCHEMA__.wh_perspective_coverage_mark_seq CACHE 1;

COMMENT ON SEQUENCE __SCHEMA__.wh_perspective_coverage_mark_seq IS
  '#3496: the marks of wh_perspective_coverage_listed. Never reused, so a pair listed again never looks like the one judged.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_coverage_state (
  only_row               BOOLEAN     NOT NULL DEFAULT TRUE PRIMARY KEY CHECK (only_row),
  judged_through         BIGINT,
  fenced_through         BIGINT,
  noted_through          BIGINT,
  noted_holders          TEXT[],
  pass_step              BIGINT      NOT NULL DEFAULT 0,
  pass_started_at        TIMESTAMPTZ,
  pass_urgent            BOOLEAN     NOT NULL DEFAULT FALSE,
  pass_began_at_stream   UUID        NOT NULL DEFAULT __EMPTY_UUID__,
  pass_wrapped           BOOLEAN     NOT NULL DEFAULT FALSE,
  next_stream_id         UUID        NOT NULL DEFAULT __EMPTY_UUID__,
  next_after_version     INTEGER,
  held_types             TEXT[]      NOT NULL DEFAULT '{}',
  held_counts            BIGINT[]    NOT NULL DEFAULT '{}',
  held_through           BIGINT[]    NOT NULL DEFAULT '{}',
  pass_events            BIGINT      NOT NULL DEFAULT 0,
  pass_pairs_found       BIGINT      NOT NULL DEFAULT 0,
  last_pass_started_at   TIMESTAMPTZ,
  last_pass_completed_at TIMESTAMPTZ,
  last_pass_pairs_found  BIGINT,
  last_clean_pass_at     TIMESTAMPTZ
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_coverage_state IS
  '#3496: what the perspective coverage audit has verified. Every event at or below judged_through is judged. The service is '
  'verified once a full pass has completed (last_pass_completed_at); before that the mark says only what new events were judged.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_coverage_listed (
  stream_id        UUID        NOT NULL,
  perspective_name TEXT        NOT NULL,
  mark             BIGINT      NOT NULL DEFAULT nextval('__SCHEMA__.wh_perspective_coverage_mark_seq'),
  listed_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  event_count      BIGINT,
  found_at         TIMESTAMPTZ,
  PRIMARY KEY (stream_id, perspective_name)
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_coverage_listed IS
  '#3496: the (stream, perspective) pairs the coverage audit judges again at every audit until they are covered. event_count '
  'is set while the pair is a gap; otherwise the pair waits. An empty perspective_name stands for every perspective of the stream.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_perspective_coverage_requests (
  request_id   BIGINT      GENERATED ALWAYS AS IDENTITY (CACHE 1) PRIMARY KEY,
  reason       TEXT        NOT NULL,
  requested_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_perspective_coverage_requests IS
  '#3496: asks for a full pass of the coverage audit at once, each with its reason; removed when a pass takes them.';

-- The transactions that drew a commit sequence and have not ended. A session that draws from a sequence holds a lock on it
-- until its transaction ends, and that lock goes only after the transaction's rows are visible.
-- <docs>resilience/stream-integrity#coverage-mark-and-late-stamps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AStampThatCommitsAfterAHigherOne_IsNeverPassedByTheMarkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_commit_sequence_holders() RETURNS TEXT[] AS $$
  SELECT COALESCE(array_agg(DISTINCT l.virtualtransaction), '{}'::TEXT[])
  FROM pg_catalog.pg_locks l
  WHERE l.locktype = 'relation'
    AND l.database = (SELECT d.oid FROM pg_catalog.pg_database d WHERE d.datname = current_database())
    AND l.relation = '__SCHEMA__.wh_commit_seq'::regclass
    AND l.mode = 'RowExclusiveLock'
    AND l.granted
    AND l.pid IS DISTINCT FROM pg_backend_pid();
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__._wh_commit_sequence_holders() IS
  '#3496: the transactions in flight that drew a commit sequence, so may still commit a stamp at or below the last one drawn.';

-- Moves fenced_through to a position no stamp can still appear at or below. It notes the last sequence handed out, then who
-- was drawing at that moment; once those transactions have ended, every stamp up to the noted position is visible. With
-- nobody drawing it moves there at once. Otherwise the note is kept for the next call, and never replaced by a newer one,
-- so a store that is always being stamped still moves on. Call it with the state row locked.
-- <docs>resilience/stream-integrity#coverage-mark-and-late-stamps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AStampThatCommitsAfterAHigherOne_IsNeverPassedByTheMarkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AStoreThatIsAlwaysBeingStamped_StillMovesTheMarkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_fence_perspective_coverage() RETURNS BIGINT AS $$
DECLARE
  v_fenced  BIGINT;
  v_noted   BIGINT;
  v_holders TEXT[];
BEGIN
  SELECT s.fenced_through, s.noted_through, s.noted_holders INTO v_fenced, v_noted, v_holders
  FROM __SCHEMA__.wh_perspective_coverage_state s;

  IF v_noted IS NOT NULL AND NOT (__SCHEMA__._wh_commit_sequence_holders() && v_holders) THEN
    v_fenced := v_noted;
    v_noted := NULL;
  END IF;
  IF v_noted IS NULL THEN
    -- The position first and the holders after it, as two statements: whoever drew a value up to it is a holder, or has ended.
    SELECT CASE WHEN q.is_called THEN q.last_value ELSE q.last_value - 1 END INTO v_noted FROM __SCHEMA__.wh_commit_seq q;
    v_holders := __SCHEMA__._wh_commit_sequence_holders();
    IF cardinality(v_holders) = 0 THEN
      v_fenced := v_noted;
      v_noted := NULL;
    END IF;
  END IF;

  UPDATE __SCHEMA__.wh_perspective_coverage_state s
  SET fenced_through = v_fenced, noted_through = v_noted, noted_holders = CASE WHEN v_noted IS NULL THEN NULL ELSE v_holders END
  WHERE (s.fenced_through, s.noted_through) IS DISTINCT FROM (v_fenced, v_noted);
  RETURN v_fenced;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__._wh_fence_perspective_coverage() IS
  '#3496: the highest commit sequence the coverage audit may read to: no stamp at or below it can still become visible.';

-- Puts pairs on the open list, so the next audit judges them. A pair already there gets a new mark, and whoever is judging
-- it now leaves it there. Before the first audit there is nothing to list: the first full pass reads every stream. The lock,
-- shared by every writer of the list, is what the first audit waits for, so it sees every removal made before it.
-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:BeforeTheFirstAudit_NothingIsListedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:APairListedAgainWhileItIsJudged_StaysOnTheListAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_list_perspective_coverage(p_streams UUID[], p_names TEXT[]) RETURNS INTEGER AS $$
DECLARE
  v_listed INTEGER;
BEGIN
  IF COALESCE(cardinality(p_streams), 0) = 0 THEN
    RETURN 0;
  END IF;
  PERFORM pg_advisory_xact_lock_shared(hashtext('wh_perspective_coverage'), '__SCHEMA__.wh_perspective_coverage_state'::regclass::oid::integer);
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_coverage_state) THEN
    RETURN 0;
  END IF;
  INSERT INTO __SCHEMA__.wh_perspective_coverage_listed AS l (stream_id, perspective_name)
  SELECT DISTINCT p.sid, p.pname
  FROM unnest(p_streams, p_names) AS p(sid, pname)
  ORDER BY p.sid, p.pname
  ON CONFLICT (stream_id, perspective_name) DO UPDATE SET mark = nextval('__SCHEMA__.wh_perspective_coverage_mark_seq');
  GET DIAGNOSTICS v_listed = ROW_COUNT;
  RETURN v_listed;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__._wh_list_perspective_coverage(UUID[], TEXT[]) IS
  '#3496: puts (stream, perspective) pairs on the coverage audit''s open list; an empty perspective name stands for them all.';

-- Asks for a full pass of the store at the next audit, for a change no list of streams can describe cheaply.
-- <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageOpeningsSqlTests.cs:APerspectiveAddedToAStoreWithHistory_HasAWholePassAfterItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_request_perspective_coverage_pass(p_reason TEXT) RETURNS VOID AS $$
BEGIN
  PERFORM pg_advisory_xact_lock_shared(hashtext('wh_perspective_coverage'), '__SCHEMA__.wh_perspective_coverage_state'::regclass::oid::integer);
  INSERT INTO __SCHEMA__.wh_perspective_coverage_requests (reason)
  SELECT p_reason FROM __SCHEMA__.wh_perspective_coverage_state;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__._wh_request_perspective_coverage_pass(TEXT) IS
  '#3496: asks for a full pass of the coverage audit, with the reason. Nothing is asked before the first audit, which runs one.';

-- Records pairs as judged: a count makes the pair a gap, and no count makes it one that waits. A pair given twice is a gap
-- when either says so.
-- <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AGapFoundByAPage_IsOnTheListBeforeThePassMovesPastItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_perspective_coverage(
  p_streams UUID[], p_names TEXT[], p_counts BIGINT[], p_now TIMESTAMPTZ) RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_perspective_coverage_listed AS l (stream_id, perspective_name, event_count, found_at)
  SELECT DISTINCT ON (f.sid, f.pname) f.sid, f.pname, f.events, CASE WHEN f.events IS NOT NULL THEN p_now END
  FROM unnest(p_streams, p_names, p_counts) AS f(sid, pname, events)
  ORDER BY f.sid, f.pname, f.events NULLS LAST
  ON CONFLICT (stream_id, perspective_name) DO UPDATE
    SET event_count = EXCLUDED.event_count,
        found_at = CASE WHEN EXCLUDED.event_count IS NOT NULL THEN COALESCE(l.found_at, EXCLUDED.found_at) END
    WHERE l.event_count IS DISTINCT FROM EXCLUDED.event_count;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__._wh_record_perspective_coverage(UUID[], TEXT[], BIGINT[], TIMESTAMPTZ) IS
  '#3496: records judged pairs on the open list: a gap with its event count, or a pair that waits, with none.';

-- Starts the verification if this is the first audit, and a full pass when one is due: none has completed yet, one was asked
-- for, or the last began p_period ago (p_grace is how early an audit may begin the next, since audits are not on the second).
-- A pass asked for while one runs goes on from where it is and round the store to there, so it reads every stream after the
-- ask and is never started over. Returns no row while the verification cannot start: somebody is removing a cursor now, or
-- a stamp that may lie below the first mark has not ended.
-- <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:TheFirstAudit_WaitsForARemovalInProgressAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AFullPass_IsDueAPeriodAfterTheLastBeganAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:APassAskedForMidPass_ReadsEveryStreamAfterTheAskAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_open_perspective_coverage(
  p_now TIMESTAMPTZ, p_period INTERVAL, p_grace INTERVAL, p_request BOOLEAN)
RETURNS TABLE(
  judged_through BIGINT, pass_step BIGINT, pass_started_at TIMESTAMPTZ, pass_urgent BOOLEAN, next_stream_id UUID,
  next_after_version INTEGER, held_types TEXT[], held_counts BIGINT[], held_through BIGINT[], pass_events BIGINT,
  estimated_events BIGINT) AS $$
DECLARE
  v_state  __SCHEMA__.wh_perspective_coverage_state%ROWTYPE;
  v_fenced BIGINT;
  v_asked  BOOLEAN;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_perspective_coverage_state) THEN
    IF NOT pg_try_advisory_xact_lock(hashtext('wh_perspective_coverage'), '__SCHEMA__.wh_perspective_coverage_state'::regclass::oid::integer) THEN
      RETURN;
    END IF;
    INSERT INTO __SCHEMA__.wh_perspective_coverage_state (only_row) VALUES (TRUE) ON CONFLICT (only_row) DO NOTHING;
  END IF;

  -- One audit at a time past this point: two instances that open together start one pass.
  PERFORM 1 FROM __SCHEMA__.wh_perspective_coverage_state s FOR UPDATE;
  v_fenced := __SCHEMA__._wh_fence_perspective_coverage();
  SELECT s.* INTO v_state FROM __SCHEMA__.wh_perspective_coverage_state s;
  v_state.judged_through := COALESCE(v_state.judged_through, v_fenced);
  IF v_state.judged_through IS NULL THEN
    RETURN;
  END IF;

  WITH taken AS (DELETE FROM __SCHEMA__.wh_perspective_coverage_requests RETURNING 1)
  SELECT p_request OR EXISTS (SELECT 1 FROM taken) INTO v_asked;

  IF v_state.pass_started_at IS NULL THEN
    IF v_asked OR v_state.last_pass_completed_at IS NULL OR v_state.last_pass_started_at + p_period - p_grace <= p_now THEN
      v_state.pass_step := v_state.pass_step + 1;
      v_state.pass_started_at := p_now;
      v_state.pass_urgent := v_asked OR v_state.last_pass_completed_at IS NULL;
      v_state.pass_began_at_stream := __EMPTY_UUID__;
      v_state.pass_wrapped := FALSE;
      v_state.next_stream_id := __EMPTY_UUID__;
      v_state.next_after_version := NULL;
      v_state.held_types := '{}';
      v_state.held_counts := '{}';
      v_state.held_through := '{}';
      v_state.pass_events := 0;
      v_state.pass_pairs_found := 0;
    END IF;
  ELSIF v_asked THEN
    -- The stream the pass is inside of is read again from its start: what it read there was read before the ask.
    v_state.pass_step := v_state.pass_step + 1;
    v_state.pass_urgent := TRUE;
    v_state.pass_began_at_stream := v_state.next_stream_id;
    v_state.pass_wrapped := FALSE;
    v_state.next_after_version := NULL;
    v_state.held_types := '{}';
    v_state.held_counts := '{}';
    v_state.held_through := '{}';
  END IF;

  UPDATE __SCHEMA__.wh_perspective_coverage_state s
  SET judged_through = v_state.judged_through,
      pass_step = v_state.pass_step,
      pass_started_at = v_state.pass_started_at,
      pass_urgent = v_state.pass_urgent,
      pass_began_at_stream = v_state.pass_began_at_stream,
      pass_wrapped = v_state.pass_wrapped,
      next_stream_id = v_state.next_stream_id,
      next_after_version = v_state.next_after_version,
      held_types = v_state.held_types,
      held_counts = v_state.held_counts,
      held_through = v_state.held_through,
      pass_events = v_state.pass_events,
      pass_pairs_found = v_state.pass_pairs_found;

  RETURN QUERY
  SELECT v_state.judged_through, v_state.pass_step, v_state.pass_started_at, v_state.pass_urgent, v_state.next_stream_id,
         v_state.next_after_version, v_state.held_types, v_state.held_counts, v_state.held_through, v_state.pass_events,
         GREATEST(c.reltuples, 0)::BIGINT
  FROM pg_catalog.pg_class c WHERE c.oid = '__SCHEMA__.wh_event_store'::regclass;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_open_perspective_coverage(TIMESTAMPTZ, INTERVAL, INTERVAL, BOOLEAN) IS
  '#3496: opens an audit of perspective coverage: where the mark is, and the full pass that runs, started if one is due.';

-- Judges one page of the events above the mark and moves the mark past them. It reads in commit sequence order, up to the
-- fence, and stops below the first event still inside the settle window. Each perspective that folds one of the events and
-- has no cursor on its stream goes on the open list, in the same transaction as the mark. An event that is ephemeral owes no
-- perspective a row. Returns what it read, the pairs it listed, the mark, and whether there is more to read now.
-- A mark never passes a problem it has not written down: ai-docs/quiet-when-idle.md, rule 6.
-- <docs>resilience/stream-integrity#the-coverage-mark</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AnEventInsideTheSettleWindow_StopsTheMark_AndIsJudgedOnceItSettlesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AnEventStampedLate_IsJudgedByTheNextAuditAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:TheMark_NeverPassesAPairThatIsNotListedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_take_perspective_coverage(p_settle_seconds INTEGER, p_max_events INTEGER)
RETURNS TABLE(events_read INTEGER, pairs_listed INTEGER, judged_through BIGINT, more BOOLEAN) AS $$
DECLARE
  v_from    BIGINT;
  v_to      BIGINT;
  v_unsettled_from TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(NOW(), p_settle_seconds);
  v_read    INTEGER;
  v_last    BIGINT;
  v_cut     BIGINT;
  v_streams UUID[];
  v_names   TEXT[];
  v_listed  INTEGER;
BEGIN
  SELECT s.judged_through INTO v_from FROM __SCHEMA__.wh_perspective_coverage_state s FOR UPDATE;
  IF v_from IS NULL THEN
    RETURN;
  END IF;
  v_to := __SCHEMA__._wh_fence_perspective_coverage();

  WITH page AS MATERIALIZED (
    SELECT es.commit_sequence, es.stream_id, es.event_type, es.flags,
           __SCHEMA__.wh_arrived_unsettled(es.created_at, v_unsettled_from) AS unsettled
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence > v_from AND es.commit_sequence <= v_to
    ORDER BY es.commit_sequence
    LIMIT p_max_events
  ),
  cut AS MATERIALIZED (
    SELECT MIN(p.commit_sequence) AS at FROM page p WHERE p.unsettled
  ),
  judged AS MATERIALIZED (
    SELECT DISTINCT p.stream_id, p.event_type
    FROM page p
    WHERE p.commit_sequence < COALESCE((SELECT c.at FROM cut c), v_to + 1)
      -- not the digest rule: an ephemeral event owes no perspective a row
      AND COALESCE(p.flags, 0) & 8 = 0
  ),
  uncovered AS MATERIALIZED (
    SELECT DISTINCT j.stream_id, ma.target_name::TEXT AS target_name
    FROM judged j
    JOIN __SCHEMA__.wh_message_associations ma
      ON ma.normalized_message_type = j.event_type AND ma.association_type = __CATEGORY_PERSPECTIVE__
    WHERE ma.target_name <> '__collective__'
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = j.stream_id AND c.perspective_name = ma.target_name)
  )
  SELECT (SELECT COUNT(*) FROM page)::INTEGER, (SELECT MAX(p.commit_sequence) FROM page p), (SELECT c.at FROM cut c),
         (SELECT array_agg(u.stream_id ORDER BY u.stream_id, u.target_name) FROM uncovered u),
         (SELECT array_agg(u.target_name ORDER BY u.stream_id, u.target_name) FROM uncovered u)
  INTO v_read, v_last, v_cut, v_streams, v_names;

  v_listed := __SCHEMA__._wh_list_perspective_coverage(v_streams, v_names);
  more := v_read >= p_max_events AND v_cut IS NULL;
  -- Past the last event read when the page was full, below the first unsettled one, and to the fence when nothing is left.
  judged_through := GREATEST(v_from, CASE WHEN v_cut IS NOT NULL THEN v_cut - 1 WHEN more THEN v_last ELSE v_to END);
  UPDATE __SCHEMA__.wh_perspective_coverage_state s SET judged_through = wh_take_perspective_coverage.judged_through
  WHERE s.judged_through <> wh_take_perspective_coverage.judged_through;
  events_read := v_read;
  pairs_listed := v_listed;
  RETURN NEXT;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_take_perspective_coverage(INTEGER, INTEGER) IS
  '#3496: judges one page of the events above the coverage mark, lists the pairs with no cursor, and moves the mark past them.';

-- One page of the open list, in stream order from p_from: the pairs of at most p_max_streams streams, each with its mark,
-- and the stream the next page starts at (on every row; alone on a row when the page kept no pair). A pair whose perspective
-- has a cursor on the stream now is covered, and leaves the list here. A row another transaction is writing is left to it.
-- <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:TheList_IsReadAPageAtATime_WithoutThePairsCoveredSinceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_listed_perspective_coverage(p_from UUID, p_max_streams INTEGER)
RETURNS TABLE(stream_id UUID, perspective_name TEXT, mark BIGINT, next_stream_id UUID) AS $$
DECLARE
  v_streams UUID[];
  v_next    UUID;
BEGIN
  SELECT array_agg(d.stream_id ORDER BY d.stream_id) INTO v_streams
  FROM (
    SELECT DISTINCT l.stream_id FROM __SCHEMA__.wh_perspective_coverage_listed l
    WHERE l.stream_id >= p_from ORDER BY l.stream_id LIMIT p_max_streams + 1) d;
  v_next := v_streams[p_max_streams + 1];
  v_streams := v_streams[1:p_max_streams];

  WITH covered AS MATERIALIZED (
    SELECT l.stream_id, l.perspective_name
    FROM __SCHEMA__.wh_perspective_coverage_listed l
    WHERE l.stream_id = ANY(v_streams)
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_cursors c
        WHERE c.stream_id = l.stream_id AND c.perspective_name = l.perspective_name)
    ORDER BY l.stream_id, l.perspective_name
    FOR UPDATE OF l SKIP LOCKED
  )
  DELETE FROM __SCHEMA__.wh_perspective_coverage_listed g
  USING covered c
  WHERE g.stream_id = c.stream_id AND g.perspective_name = c.perspective_name;

  RETURN QUERY
  SELECT l.stream_id, l.perspective_name, l.mark, v_next
  FROM __SCHEMA__.wh_perspective_coverage_listed l
  WHERE l.stream_id = ANY(v_streams)
  ORDER BY l.stream_id, l.perspective_name;
  IF NOT FOUND AND v_next IS NOT NULL THEN
    RETURN QUERY SELECT NULL::UUID, NULL::TEXT, NULL::BIGINT, v_next;
  END IF;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_listed_perspective_coverage(UUID, INTEGER) IS
  '#3496: one page of the coverage audit''s open list, after the pairs that have a cursor now have left it.';

-- Records what a page of the list was judged to be: the gaps and the pairs that wait (p_found_*), and the pairs judged
-- (p_judged_*). A judged pair that is neither leaves the list, unless it was listed again since its mark was read.
-- <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:APairListedAgainWhileItIsJudged_StaysOnTheListAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_settle_perspective_coverage(
  p_found_streams UUID[], p_found_names TEXT[], p_found_counts BIGINT[],
  p_judged_streams UUID[], p_judged_names TEXT[], p_judged_marks BIGINT[], p_now TIMESTAMPTZ) RETURNS INTEGER AS $$
DECLARE
  v_removed INTEGER;
BEGIN
  PERFORM __SCHEMA__._wh_record_perspective_coverage(p_found_streams, p_found_names, p_found_counts, p_now);
  WITH done AS MATERIALIZED (
    SELECT l.stream_id, l.perspective_name
    FROM unnest(p_judged_streams, p_judged_names, p_judged_marks) AS j(sid, pname, seen)
    JOIN __SCHEMA__.wh_perspective_coverage_listed l
      ON l.stream_id = j.sid AND l.perspective_name = j.pname AND l.mark = j.seen
    WHERE NOT EXISTS (
      SELECT 1 FROM unnest(p_found_streams, p_found_names) AS f(sid, pname) WHERE f.sid = j.sid AND f.pname = j.pname)
    ORDER BY l.stream_id, l.perspective_name
    FOR UPDATE OF l SKIP LOCKED
  )
  DELETE FROM __SCHEMA__.wh_perspective_coverage_listed g
  USING done d
  WHERE g.stream_id = d.stream_id AND g.perspective_name = d.perspective_name;
  GET DIAGNOSTICS v_removed = ROW_COUNT;
  RETURN v_removed;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_settle_perspective_coverage(UUID[], TEXT[], BIGINT[], UUID[], TEXT[], BIGINT[], TIMESTAMPTZ) IS
  '#3496: records what a page of the open list was judged to be, and removes the judged pairs that are covered.';

-- Records one page of the full pass: what it found goes on the open list, and the pass moves to where the page ended, in one
-- transaction, so a stop between two pages repeats at most one. Only the page the pass was at counts (p_step): of two
-- instances that read the same page, one moves the pass. Requests made since are taken here as wh_open_perspective_coverage
-- takes them. p_next_stream is NULL at the end of the store. Returns where to go on, or that the pass is complete.
-- <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:AGapFoundByAPage_IsOnTheListBeforeThePassMovesPastItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:OfTwoInstancesOnOnePage_OneMovesThePassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:APassAskedForMidPass_ReadsEveryStreamAfterTheAskAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_perspective_coverage_page(
  p_step BIGINT, p_found_streams UUID[], p_found_names TEXT[], p_found_counts BIGINT[], p_next_stream UUID,
  p_next_after_version INTEGER, p_held_types TEXT[], p_held_counts BIGINT[], p_held_through BIGINT[], p_events BIGINT,
  p_now TIMESTAMPTZ)
RETURNS TABLE(
  recorded BOOLEAN, completed BOOLEAN, pass_step BIGINT, next_stream_id UUID, next_after_version INTEGER,
  held_types TEXT[], held_counts BIGINT[], held_through BIGINT[], pairs_found BIGINT) AS $$
DECLARE
  v_state __SCHEMA__.wh_perspective_coverage_state%ROWTYPE;
  v_asked BOOLEAN;
  v_done  BOOLEAN := FALSE;
BEGIN
  PERFORM __SCHEMA__._wh_record_perspective_coverage(p_found_streams, p_found_names, p_found_counts, p_now);

  SELECT s.* INTO v_state FROM __SCHEMA__.wh_perspective_coverage_state s FOR UPDATE;
  IF v_state.pass_started_at IS NULL OR v_state.pass_step <> p_step THEN
    RETURN QUERY SELECT FALSE, FALSE, v_state.pass_step, v_state.next_stream_id, v_state.next_after_version,
      v_state.held_types, v_state.held_counts, v_state.held_through, v_state.pass_pairs_found;
    RETURN;
  END IF;

  WITH taken AS (DELETE FROM __SCHEMA__.wh_perspective_coverage_requests RETURNING 1)
  SELECT EXISTS (SELECT 1 FROM taken) INTO v_asked;

  v_state.pass_step := v_state.pass_step + 1;
  v_state.pass_events := v_state.pass_events + p_events;
  v_state.pass_pairs_found := v_state.pass_pairs_found
    + (SELECT COUNT(*) FROM unnest(p_found_counts) AS f(events) WHERE f.events IS NOT NULL);
  v_state.next_stream_id := COALESCE(p_next_stream, __EMPTY_UUID__);
  v_state.next_after_version := p_next_after_version;
  v_state.held_types := COALESCE(p_held_types, '{}');
  v_state.held_counts := COALESCE(p_held_counts, '{}');
  v_state.held_through := COALESCE(p_held_through, '{}');
  IF v_asked THEN
    v_state.pass_urgent := TRUE;
    v_state.pass_began_at_stream := v_state.next_stream_id;
    v_state.pass_wrapped := FALSE;
    v_state.next_after_version := NULL;
    v_state.held_types := '{}';
    v_state.held_counts := '{}';
    v_state.held_through := '{}';
  ELSIF p_next_stream IS NULL THEN
    v_done := v_state.pass_wrapped OR v_state.pass_began_at_stream = __EMPTY_UUID__;
    v_state.pass_wrapped := TRUE;
  ELSE
    v_done := v_state.pass_wrapped AND p_next_stream >= v_state.pass_began_at_stream;
  END IF;

  UPDATE __SCHEMA__.wh_perspective_coverage_state s
  SET pass_step = v_state.pass_step,
      pass_started_at = CASE WHEN v_done THEN NULL ELSE v_state.pass_started_at END,
      pass_urgent = v_state.pass_urgent AND NOT v_done,
      pass_began_at_stream = v_state.pass_began_at_stream,
      pass_wrapped = v_state.pass_wrapped,
      next_stream_id = v_state.next_stream_id,
      next_after_version = v_state.next_after_version,
      held_types = v_state.held_types,
      held_counts = v_state.held_counts,
      held_through = v_state.held_through,
      pass_events = v_state.pass_events,
      pass_pairs_found = v_state.pass_pairs_found,
      last_pass_started_at = CASE WHEN v_done THEN v_state.pass_started_at ELSE s.last_pass_started_at END,
      last_pass_completed_at = CASE WHEN v_done THEN p_now ELSE s.last_pass_completed_at END,
      last_pass_pairs_found = CASE WHEN v_done THEN v_state.pass_pairs_found ELSE s.last_pass_pairs_found END,
      last_clean_pass_at = CASE WHEN v_done AND v_state.pass_pairs_found = 0 THEN p_now ELSE s.last_clean_pass_at END;

  RETURN QUERY SELECT TRUE, v_done, v_state.pass_step, v_state.next_stream_id, v_state.next_after_version,
    v_state.held_types, v_state.held_counts, v_state.held_through, v_state.pass_pairs_found;
END;
$$ LANGUAGE plpgsql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_record_perspective_coverage_page(BIGINT, UUID[], TEXT[], BIGINT[], UUID, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT, TIMESTAMPTZ) IS
  '#3496: records what a page of the full coverage pass found and moves the pass past it, in one transaction.';

-- What is verified, what is open and how far the full pass is, for the log and the health report. No row: no audit has run.
-- <docs>resilience/stream-integrity#what-the-coverage-audit-reports</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageVerificationSqlTests.cs:TheStatus_SaysWhatIsVerified_WhatIsOpen_AndHowFarThePassIsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_perspective_coverage_status()
RETURNS TABLE(
  judged_through BIGINT, gap_streams BIGINT, gap_pairs BIGINT, waiting_pairs BIGINT, pass_started_at TIMESTAMPTZ,
  pass_urgent BOOLEAN, pass_events BIGINT, estimated_events BIGINT, last_pass_completed_at TIMESTAMPTZ,
  last_pass_pairs_found BIGINT, last_clean_pass_at TIMESTAMPTZ, requests_pending BIGINT) AS $$
  SELECT s.judged_through, l.gap_streams, l.gap_pairs, l.waiting_pairs, s.pass_started_at, s.pass_urgent, s.pass_events,
         (SELECT GREATEST(c.reltuples, 0)::BIGINT FROM pg_catalog.pg_class c WHERE c.oid = '__SCHEMA__.wh_event_store'::regclass),
         s.last_pass_completed_at, s.last_pass_pairs_found, s.last_clean_pass_at,
         (SELECT COUNT(*) FROM __SCHEMA__.wh_perspective_coverage_requests)
  FROM __SCHEMA__.wh_perspective_coverage_state s
  CROSS JOIN (
    SELECT COUNT(DISTINCT g.stream_id) FILTER (WHERE g.event_count IS NOT NULL) AS gap_streams,
           COUNT(*) FILTER (WHERE g.event_count IS NOT NULL) AS gap_pairs,
           COUNT(*) FILTER (WHERE g.event_count IS NULL) AS waiting_pairs
    FROM __SCHEMA__.wh_perspective_coverage_listed g) l;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_perspective_coverage_status() IS
  '#3496: the coverage audit''s mark, its open gaps and waiting pairs, the full pass under way and the last one completed.';
