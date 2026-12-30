-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1833_ARunRecordsWhatBecameOfItsOccurrence.sql
-- Date: 2026-12-29
-- Description: The schedule run history records what became of each occurrence, on one row (#3406).
--
--              wh_schedule_runs did not say what happened. The row written when a schedule fired (status 0) was
--              documented as Success and written before any receptor ran; duration_ms was never set; a failed delivery
--              added a second row with only its message; a retry that later succeeded recorded nothing.
--
--              Now the row written at the fire means Fired (0; 3 when a manual trigger fired it), and the same row is
--              given the outcome when there is one: Succeeded (4), Failed (1), DeadLettered (5), Canceled (6) or
--              Skipped (2), with the duration of the attempt, the attempts so far and the instance, and on a failure its
--              message and stack trace. _wh_spawn_occurrence is not redefined: the value it writes keeps its number.
--
--                wh_schedule_runs.attempts        new column: how many times the occurrence had been attempted when the
--                                 outcome was recorded (the outbox row's counted claims, plus the first attempt, which
--                                 the lease it is stored under does not count).
--                idx_wh_schedule_runs_by_occurrence   new: the outcome finds its row by the occurrence id.
--                fillfactor 80                    leaves room on each page for the outcome, so the update of a row stays
--                                 on its page; it changes no indexed column (schedule_id, fired_at, occurrence_id and
--                                 run_id are the indexed ones), so it is a heap-only update.
--                _wh_schedule_run_kept            new. Whether the service keeps history for an outcome, from
--                                 wh_settings.schedule_run_history (0 or absent: every outcome; 1: failures only, that
--                                 is Failed and DeadLettered; 2: none). An outcome not kept removes the row.
--                wh_complete_outbox_published_with_outcomes   new: 909's wh_complete_outbox_published_as_sent with one
--                                 more parameter, the outcomes of the occurrences among the completed ids as the
--                                 worker saw them, folded into the statement that completes the rows, in both modes. A
--                                 function of its own, as 909's was: a new parameter count on the old name would leave
--                                 909, which has no overload guard, adding a second overload when it is replayed.
--                                 wh_complete_outbox_published_as_sent is left as it is, for an instance of the
--                                 previous release.
--                process_outbox_failures          930's definition: the failure updates the occurrence's row instead of
--                                 adding one. An occurrence whose schedule was canceled while an instance held it is
--                                 not retried and is recorded as canceled (#3410).
--                move_to_dead_letters             241's definition: an occurrence moved to the dead letters is marked.
--                wh_log_schedule_run              071's definition: updates the occurrence's row; adds one only when
--                                 there is none.
--                _wh_cancel_schedule_occurrences  1832's definition: it also reads an occurrence whose one row says
--                                 Failed (it waits on a retry), and a canceled run the service keeps no history for is
--                                 removed.
--
--              Rolling deploys: an instance of an earlier release completes through
--              wh_complete_outbox_published_as_sent, unchanged, and reports failures without the new elements, which read as NULL; its
--              occurrences keep the row written at the fire until they fail, are dead-lettered or are canceled, all of
--              which the shared functions record. Statuses 4 and 5 are new; a reader of an earlier release shows them
--              as numbers it does not name.
--
--                _wh_record_occurrence_outcomes, _wh_record_occurrence_failure, _wh_record_occurrence_dead_lettered
--                                 new. What writes an occurrence's run row, each called only for an occurrence, so the
--                                 completion, failure and dead-letter functions keep their size and a backend that
--                                 handles no occurrence compiles none of them (the hot path's per-backend memory
--                                 budget, BackendMemoryBudgetTests).
--
--              Cost: no new round trip and no new statement on the completion or failure path. A completion that names
--              no occurrence evaluates one IS NOT NULL test more: no function is called and no table is touched. For each occurrence
--              named: one probe of the new index, one heap-only update (or one delete), and one primary-key read of
--              wh_settings. The failure path already read each failed row's metadata to know an occurrence; it now
--              updates one row where it inserted one, and reads the occurrence's schedule by primary key. The index is
--              built in the migration's transaction: the table holds one row per fire inside its retention window.
--
-- Reversal: lossy (the down file restores the functions, drops the new one, the index, the fill factor and wh_schedule_runs.attempts,
--           which discards the attempts recorded meanwhile; a row already given status 4 or 5 keeps it)
-- Dependencies: 066 (wh_schedule_runs), 071 (wh_log_schedule_run), 241 (move_to_dead_letters), 909
--               (wh_complete_outbox_published_as_sent, copied), 930 (process_outbox_failures), 1832
--               (_wh_cancel_schedule_occurrences)
-- Objects: wh_schedule_runs.attempts, idx_wh_schedule_runs_by_occurrence, _wh_schedule_run_kept,
--          _wh_record_occurrence_outcomes, _wh_record_occurrence_failure, _wh_record_occurrence_dead_lettered,
--          wh_complete_outbox_published_with_outcomes, process_outbox_failures, move_to_dead_letters, wh_log_schedule_run,
--          _wh_cancel_schedule_occurrences
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_schedule_runs ADD COLUMN IF NOT EXISTS attempts INTEGER;

-- Room on each page for the outcome an occurrence's row is given after it is written, so the update stays on the page.
ALTER TABLE __SCHEMA__.wh_schedule_runs SET (fillfactor = 80);

CREATE INDEX IF NOT EXISTS idx_wh_schedule_runs_by_occurrence
  ON __SCHEMA__.wh_schedule_runs (occurrence_id);

COMMENT ON COLUMN __SCHEMA__.wh_schedule_runs.status IS
  'ScheduleRunStatus. 0 Fired (queued in the outbox, nothing has handled it), 3 TriggeredEarly (fired by a manual '
  'trigger, queued); then the outcome on the same row: 4 Succeeded, 1 Failed, 5 DeadLettered, 6 Canceled, 2 Skipped.';
COMMENT ON COLUMN __SCHEMA__.wh_schedule_runs.attempts IS
  '1833 (#3406): how many times the occurrence had been attempted when its outcome was recorded (1 for a delivery '
  'that succeeded or failed at the first try); NULL until then.';
COMMENT ON COLUMN __SCHEMA__.wh_schedule_runs.duration_ms IS
  '1833 (#3406): how long the attempt that produced the outcome took, as the worker that made it measured; NULL when '
  'no worker measured one.';

-- ---------------------------------------------------------------------------------------------
-- _wh_schedule_run_kept: whether the service keeps history for an outcome.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_schedule_run_kept');

-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:FailuresOnly_KeepsNoRowOfAnOccurrenceThatSucceededAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:None_KeepsNoRowOfAnOccurrenceThatFailedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:TheHistorySetting_DecidesWhichOutcomesAreKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_schedule_run_kept(p_status SMALLINT) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT CASE COALESCE((SELECT st.setting_value::INTEGER FROM __SCHEMA__.wh_settings st
                        WHERE st.setting_key = 'schedule_run_history'), 0)
           WHEN 0 THEN TRUE                  -- ScheduleRunHistory.All
           WHEN 1 THEN p_status IN (1, 5)    -- ScheduleRunHistory.FailuresOnly: Failed, DeadLettered
           ELSE FALSE                        -- ScheduleRunHistory.None
         END
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_schedule_run_kept(SMALLINT) IS
  '1833 (#3406): whether the service keeps run history for an outcome (ScheduleRunStatus), from '
  'wh_settings.schedule_run_history: 0 or absent every outcome, 1 failures only (Failed, DeadLettered), 2 none.';

-- ---------------------------------------------------------------------------------------------
-- The three writers of an occurrence's outcome. Each is called only for a schedule occurrence, so a backend that
-- handles none never compiles them and the functions that call them stay the size they were.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('_wh_record_occurrence_outcomes');

-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ACompletion_GivesTheOccurrencesRunRowItsOutcome_AndAddsNoRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ARetryThatSucceeds_IsRecordedOnTheSameRow_WithItsAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AnOccurrenceAHookSkipped_IsRecordedSkipped_WithItsNoteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:FailuresOnly_KeepsNoRowOfAnOccurrenceThatSucceededAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:TheOutcome_ChangesNoIndexedColumn_AndIsAHeapOnlyUpdateAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_occurrence_outcomes(
  p_outcomes JSONB,          -- [{id, s (ScheduleRunStatus), d (milliseconds), i (instance), n (note)}]
  p_ids UUID[],              -- the outbox rows the calling statement completed
  p_attempts INTEGER[]       -- their counted claims, by position
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_count INTEGER;
BEGIN
  -- One statement: each named occurrence the caller completed is found by the occurrence index and either given its
  -- outcome (no indexed column changes, so the update is heap-only) or, when the service keeps no history for that
  -- outcome, removed. The attempt that completed it is one more than the row's counted claims: the lease a row is stored
  -- under is not counted.
  WITH outcomes AS (
    SELECT x.id, x.s, x.d, x.i, x.n, c.attempts, __SCHEMA__._wh_schedule_run_kept(x.s) AS kept
    FROM jsonb_to_recordset(p_outcomes) AS x(id UUID, s SMALLINT, d INTEGER, i UUID, n TEXT)
    JOIN unnest(p_ids, p_attempts) AS c(id, attempts) ON c.id = x.id
  ),
  recorded AS (
    UPDATE __SCHEMA__.wh_schedule_runs r
    SET status = oc.s,
        duration_ms = oc.d,
        attempts = oc.attempts + 1,
        instance_id = COALESCE(oc.i, r.instance_id),
        error_message = COALESCE(oc.n, r.error_message)
    FROM outcomes oc
    WHERE r.occurrence_id = oc.id
      AND oc.kept
    RETURNING 1
  ),
  forgotten AS (
    DELETE FROM __SCHEMA__.wh_schedule_runs r
    USING outcomes oc
    WHERE r.occurrence_id = oc.id
      AND NOT oc.kept
    RETURNING 1
  )
  SELECT (SELECT count(*) FROM recorded) + (SELECT count(*) FROM forgotten) INTO v_count;
  RETURN v_count;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_record_occurrence_outcomes(JSONB, UUID[], INTEGER[]) IS
  '1833 (#3406): gives the run row of each named occurrence among the completed outbox rows its outcome (status, '
  'duration, attempt number, instance, note), or removes it when the service keeps no history for that outcome. Called '
  'by wh_complete_outbox_published_with_outcomes, inside its completing statement, only when an occurrence is named.';

SELECT __SCHEMA__.drop_all_overloads('_wh_record_occurrence_failure');

-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_IsRecordedOnTheOccurrencesOwnRow_WithItsMessageAndStackTraceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfAnOccurrenceWhoseRunRowIsGone_StillRecordsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AnAtMostOnceFailure_IsRecordedFailed_AndParkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfAnOccurrenceWhoseScheduleWasCanceled_IsNotRetried_AndIsRecordedCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfACanceledSchedulesOccurrence_InDebugMode_KeepsTheRowMarkedProcessedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:None_KeepsNoRowOfAnOccurrenceThatFailedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_occurrence_failure(
  p_schedule_id UUID,
  p_occurrence_id UUID,
  p_delivery INTEGER,          -- ScheduleDeliveryGuarantee: 1 is at-most-once
  p_status_flags INTEGER,
  p_error TEXT,
  p_failure_reason INTEGER,
  p_stack_trace TEXT,
  p_duration_ms INTEGER,
  p_attempts INTEGER,          -- the outbox row's counted claims before this attempt
  p_holder UUID,
  p_now TIMESTAMPTZ
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
DECLARE
  c_run_failed CONSTANT SMALLINT := 1;       -- ScheduleRunStatus.Failed
  c_run_canceled CONSTANT SMALLINT := 6;     -- ScheduleRunStatus.Canceled
  c_schedule_canceled CONSTANT SMALLINT := 3;
  c_at_most_once CONSTANT INTEGER := 1;
  v_canceled BOOLEAN;
  v_run_status SMALLINT;
BEGIN
  -- #3410: an at-least-once occurrence whose schedule was canceled while an instance held it is not retried. It
  -- failed, and nothing is left to deliver it for, so it is recorded as canceled, with the failure on the row. An
  -- at-most-once occurrence is parked as failed by the caller, canceled or not.
  v_canceled := p_delivery <> c_at_most_once AND EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_schedules sc
    WHERE sc.schedule_id = p_schedule_id AND sc.status = c_schedule_canceled);
  v_run_status := CASE WHEN v_canceled THEN c_run_canceled ELSE c_run_failed END;

  -- One row per occurrence. The row written when the schedule fired is given the failure: its message and stack trace,
  -- the attempt number, the instance that held it and how long the attempt took. No indexed column changes. A second
  -- row is written only when the first is gone (swept by its retention), so a failure is never lost; a row the service
  -- keeps no history for is removed.
  IF __SCHEMA__._wh_schedule_run_kept(v_run_status) THEN
    UPDATE __SCHEMA__.wh_schedule_runs r
    SET status = v_run_status,
        error_message = p_error,
        error_stacktrace = p_stack_trace,
        duration_ms = p_duration_ms,
        attempts = p_attempts + 1,
        instance_id = COALESCE(p_holder, r.instance_id)
    WHERE r.occurrence_id = p_occurrence_id;
    IF NOT FOUND THEN
      INSERT INTO __SCHEMA__.wh_schedule_runs
        (schedule_id, occurrence_id, fired_at, status, error_message, error_stacktrace, duration_ms, attempts, instance_id)
      VALUES (p_schedule_id, p_occurrence_id, p_now, v_run_status, p_error, p_stack_trace, p_duration_ms, p_attempts + 1, p_holder);
    END IF;
  ELSE
    DELETE FROM __SCHEMA__.wh_schedule_runs r WHERE r.occurrence_id = p_occurrence_id;
  END IF;

  IF v_canceled THEN
    -- Finished without a retry, as a completion finishes a row: removed, or in debug mode kept and marked. The caller
    -- holds the row's lock.
    IF COALESCE((SELECT st.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings st WHERE st.setting_key = 'debug_mode'), FALSE) THEN
      UPDATE __SCHEMA__.wh_outbox o
      SET status = o.status | p_status_flags | 32768,  -- Set Failed bit (32768)
          error = p_error,
          failure_reason = COALESCE(p_failure_reason, 0),
          processed_at = p_now,
          instance_id = NULL,
          lease_expiry = NULL
      WHERE o.message_id = p_occurrence_id;
    ELSE
      DELETE FROM __SCHEMA__.wh_outbox o WHERE o.message_id = p_occurrence_id;
    END IF;
  END IF;

  RETURN v_canceled;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_record_occurrence_failure(UUID, UUID, INTEGER, INTEGER, TEXT, INTEGER, TEXT, INTEGER, INTEGER, UUID, TIMESTAMPTZ) IS
  '1833 (#3406): records a failed schedule occurrence on its run row (message, stack trace, attempt number, instance, '
  'duration). Answers TRUE when its schedule was canceled while it was in flight (#3410): the occurrence is then recorded '
  'as canceled and its outbox row finished here, so the caller does not retry it. Called by process_outbox_failures.';

SELECT __SCHEMA__.drop_all_overloads('_wh_record_occurrence_dead_lettered');

-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ADeadLetteredOccurrence_IsRecordedDeadLettered_OnItsOwnRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:None_KeepsNoRowOfAnOccurrenceThatWasDeadLetteredAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_occurrence_dead_lettered(
  p_occurrence_id UUID,
  p_error TEXT,
  p_attempts INTEGER,
  p_instance_id UUID
) RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
  c_dead_lettered CONSTANT SMALLINT := 5;    -- ScheduleRunStatus.DeadLettered
BEGIN
  IF __SCHEMA__._wh_schedule_run_kept(c_dead_lettered) THEN
    UPDATE __SCHEMA__.wh_schedule_runs r
    SET status = c_dead_lettered,
        error_message = COALESCE(p_error, r.error_message),
        attempts = p_attempts,
        instance_id = COALESCE(p_instance_id, r.instance_id)
    WHERE r.occurrence_id = p_occurrence_id;
  ELSE
    DELETE FROM __SCHEMA__.wh_schedule_runs r WHERE r.occurrence_id = p_occurrence_id;
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_record_occurrence_dead_lettered(UUID, TEXT, INTEGER, UUID) IS
  '1833 (#3406): marks the run row of a schedule occurrence moved to the dead letters (5), or removes it when the '
  'service keeps no history. Called by move_to_dead_letters for an outbox row that is an occurrence.';

-- ---------------------------------------------------------------------------------------------
-- wh_complete_outbox_published_with_outcomes: 909's wh_complete_outbox_published_as_sent, with the outcomes.
-- ---------------------------------------------------------------------------------------------
SELECT __SCHEMA__.drop_all_overloads('wh_complete_outbox_published_with_outcomes');

-- <docs>fundamentals/messaging/sequence-integrity#released-by-the-stamp</docs>
-- <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Complete_AnEventTheStampMarkedAfterTheDrainFetchedIt_IsRecordedAsSentWithoutItsPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Complete_AnEventSentWithoutItsPosition_ThatNoStampMarked_IsNotWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Complete_ThatMarksNoRow_StillRecordsWhatWasSentWithoutItsPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Coordinator_CompletesTheRows_AndRecordsTheEventsSentWithoutTheirPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreFlusherMethodsTests.cs:CompleteOutboxPublishedAsync_DeletesRowsInProductionModeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AFencedWrite_IsCountedByKind_AndLoggedAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ACompletion_GivesTheOccurrencesRunRowItsOutcome_AndAddsNoRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ACompletionThatNamesNoOccurrence_LeavesTheRunHistoryAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ARetryThatSucceeds_IsRecordedOnTheSameRow_WithItsAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AnOccurrenceAHookSkipped_IsRecordedSkipped_WithItsNoteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:InDebugMode_TheCompletionRecordsTheOutcomeTooAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:FailuresOnly_KeepsNoRowOfAnOccurrenceThatSucceededAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_outbox_published_with_outcomes(
  p_ids UUID[],
  p_debug_mode BOOLEAN,
  -- The partition epoch each id was claimed under, by position; NULL names none.
  p_epochs BIGINT[],
  -- 909 (#2825): the published events whose envelope carried no commit sequence; NULL or empty names none.
  p_sent_without_position UUID[],
  -- 1833 (#3406): what became of each schedule occurrence among p_ids, as the worker that delivered it saw it: a JSON
  -- array of {id, s (ScheduleRunStatus), d (milliseconds), i (instance), n (note)}. NULL (a batch with no occurrence)
  -- names none, and nothing of wh_schedule_runs is read.
  p_occurrence_outcomes JSONB
) RETURNS INTEGER AS $$
DECLARE
  v_affected INTEGER;
  v_recovered UUID[];         -- 241: the dead letters the completed rows were recovered from
  v_dead_letter_id UUID;
  v_recorded INTEGER;         -- 1833: the run rows given an outcome
BEGIN
  -- 570 (#2556): in map mode an id whose epoch is no longer its partition's is not marked; it is reported fenced.
  IF p_epochs IS NOT NULL AND p_ids IS NOT NULL AND array_length(p_ids, 1) IS NOT NULL
     AND __SCHEMA__.wh_partition_ownership_by_map() THEN
    p_ids := __SCHEMA__._wh_fence_outbox_ids(p_ids, p_epochs);
  END IF;

  IF p_ids IS NULL OR array_length(p_ids, 1) IS NULL THEN
    -- 909 (#2825): what was sent is recorded even when no row is left to mark (fenced, or completed earlier).
    UPDATE __SCHEMA__.wh_event_store es
    SET published_with_sequence = FALSE
    WHERE es.event_id = ANY(p_sent_without_position)
      AND es.published_with_sequence;
    RETURN 0;
  END IF;

  IF p_debug_mode THEN
    -- Debug mode: retain the row for forensics; stamp published_at + processed_at
    -- and set the Published bit. eligible_outbox filters published_at IS NULL so
    -- claim_work treats the row as if deleted on subsequent polls.
    -- 241: counted and collected from the statement's own rows, so the settle below reads nothing again.
    WITH completed AS (
      UPDATE __SCHEMA__.wh_outbox o
      SET processed_at = NOW(),
          published_at = NOW(),
          status = o.status | 4,         -- Published flag
          instance_id = NULL,
          lease_expiry = NULL
      FROM (
        -- 172: locked in (stream_id, created_at, message_id) order; see the production branch.
        SELECT l.message_id
        FROM __SCHEMA__.wh_outbox l
        WHERE l.message_id = ANY(p_ids)
          AND l.processed_at IS NULL
        ORDER BY l.stream_id, l.created_at, l.message_id
        FOR UPDATE OF l
      ) locked
      WHERE o.message_id = locked.message_id
        AND o.processed_at IS NULL
      RETURNING o.recovered_from_dead_letter_id, o.message_id, o.attempts
    ),
    -- 909 (#2825): an event that left without its position is not recorded as published with it, whatever the stamp
    -- saw while its row waited. Written only where the stamp marked it.
    sent_without_position AS (
      UPDATE __SCHEMA__.wh_event_store es
      SET published_with_sequence = FALSE
      WHERE es.event_id = ANY(p_sent_without_position)
        AND es.published_with_sequence
    )
    -- 1833 (#3406): the run row of each occurrence this statement completed is given its outcome, in this statement:
    -- one call, made only when the worker named an occurrence, with the rows the statement completed and their counted
    -- claims. A batch that names none evaluates nothing here, and the function that records is never compiled in a
    -- backend that completes no occurrence.
    SELECT count(*), array_agg(c.recovered_from_dead_letter_id) FILTER (WHERE c.recovered_from_dead_letter_id IS NOT NULL),
           CASE WHEN p_occurrence_outcomes IS NOT NULL
                THEN __SCHEMA__._wh_record_occurrence_outcomes(p_occurrence_outcomes, array_agg(c.message_id), array_agg(c.attempts))
           END
    INTO v_affected, v_recovered, v_recorded
    FROM completed c;
  ELSE
    -- Production mode: row exits the table on success, structurally immune to
    -- claim_work re-issuing it on the next poll cycle.
    --
    -- 172: the rows are locked in (stream_id, created_at, message_id) order before they are deleted.
    -- The bare DELETE locked them in primary-key order, which is not the order any other writer of
    -- the outbox uses; a completion flush that also reports failures holds these rows while
    -- process_outbox_failures takes more, so the two passes must run the same way. Primary-key
    -- lookups, then a sort of the batch: priced by the batch.
    WITH completed AS (
      DELETE FROM __SCHEMA__.wh_outbox o
      USING (
        SELECT l.message_id
        FROM __SCHEMA__.wh_outbox l
        WHERE l.message_id = ANY(p_ids)
          AND l.processed_at IS NULL
        ORDER BY l.stream_id, l.created_at, l.message_id
        FOR UPDATE OF l
      ) locked
      WHERE o.message_id = locked.message_id
        AND o.processed_at IS NULL
      RETURNING o.recovered_from_dead_letter_id, o.message_id, o.attempts
    ),
    -- 909 (#2825): as in debug mode.
    sent_without_position AS (
      UPDATE __SCHEMA__.wh_event_store es
      SET published_with_sequence = FALSE
      WHERE es.event_id = ANY(p_sent_without_position)
        AND es.published_with_sequence
    )
    -- 1833 (#3406): the run row of each occurrence this statement completed is given its outcome, in this statement:
    -- one call, made only when the worker named an occurrence, with the rows the statement completed and their counted
    -- claims. A batch that names none evaluates nothing here, and the function that records is never compiled in a
    -- backend that completes no occurrence.
    SELECT count(*), array_agg(c.recovered_from_dead_letter_id) FILTER (WHERE c.recovered_from_dead_letter_id IS NOT NULL),
           CASE WHEN p_occurrence_outcomes IS NOT NULL
                THEN __SCHEMA__._wh_record_occurrence_outcomes(p_occurrence_outcomes, array_agg(c.message_id), array_agg(c.attempts))
           END
    INTO v_affected, v_recovered, v_recorded
    FROM completed c;
  END IF;

  -- 241 (#1722): a recovered message that has been published settles the dead letter it re-entered from (Recovered).
  -- After the outbox rows, so the outbox keeps its place first in the lock order.
  IF v_recovered IS NOT NULL THEN
    FOREACH v_dead_letter_id IN ARRAY v_recovered LOOP
      PERFORM __SCHEMA__._wh_settle_recovered_dead_letter(v_dead_letter_id, TRUE, NOW());
    END LOOP;
  END IF;

  RETURN v_affected;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_complete_outbox_published_with_outcomes(UUID[], BOOLEAN, BIGINT[], UUID[], JSONB) IS
  '1833 (#3406): completes outbox rows after a successful publish, as wh_complete_outbox_published_as_sent (909) does: '
  'in map mode an id whose epoch is no longer its partition''s is not marked and is reported fenced; production deletes '
  'the rows, debug mode marks them published; each event in p_sent_without_position is unmarked. And each schedule '
  'occurrence named in p_occurrence_outcomes that the statement completed has its wh_schedule_runs row given its '
  'outcome (status, duration, attempts, instance, note) in the same statement, or removed when the service keeps no '
  'history for that outcome.';

-- ---------------------------------------------------------------------------------------------
-- process_outbox_failures: copied from its last word (930), with the 1833 delta: the run row is updated.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/work-coordinator/per-stream-drain</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_TakesItsRowsInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunSqlTests.cs:ProcessOutboxFailures_MidRun_ReleasesTheRestOfTheRunToBeRetriedInOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxInboxFailureReasonSqlTests.cs:OutboxFailure_InTheShapeTheRuntimeWrites_KeepsItsReasonAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimOrphanedAttemptsIncrementSqlTests.cs:ProcessOutboxFailures_DoesNotDoubleCountAttemptsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_TakesTheRunItReleasesInStreamOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_TwoFailuresOfAStream_WhileAnotherTransactionCompletesTheSecondAndTheRun_NeverDeadlocksAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ProcessOutboxFailures_ARowLeasedBehindAFailureAfterItsRowsAreLocked_IsNotTakenOutOfOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamRunDeadlockSqlTests.cs:ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_IsRecordedOnTheOccurrencesOwnRow_WithItsMessageAndStackTraceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfAnOccurrenceWhoseRunRowIsGone_StillRecordsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AnAtMostOnceFailure_IsRecordedFailed_AndParkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfAnOccurrenceWhoseScheduleWasCanceled_IsNotRetried_AndIsRecordedCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfACanceledSchedulesOccurrence_InDebugMode_KeepsTheRowMarkedProcessedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:None_KeepsNoRowOfAnOccurrenceThatFailedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfAMessageThatIsNoOccurrence_TouchesNoRunRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.process_outbox_failures(
  p_failures JSONB,
  p_now TIMESTAMPTZ
) RETURNS VOID AS $$
DECLARE
  v_failure RECORD;
  v_schedule_id TEXT;
  v_delivery INTEGER;
  -- 171: where the failed row sat, so the rest of its run can be released behind it.
  v_holder UUID;
  v_stream UUID;
  -- 579 (#2551): the failed row's place in its stream; the rows after it in emission order are its run's rest.
  v_emission BIGINT;
  -- 930 (#2830): the run rows the lock pass locked; the loop releases these and no others.
  v_run_ids UUID[];
  -- 1833 (#3406): the failed row's claims before this attempt (the claim that leases a row at its store is not counted,
  -- so the attempt that failed is that number plus one), for its run row; and whether its schedule was canceled while
  -- it was in flight.
  v_attempts INTEGER;
  v_canceled BOOLEAN;
BEGIN
  IF jsonb_array_length(p_failures) = 0 THEN RETURN; END IF;

  -- 930 (#2830): every outbox row the loop below writes is locked first, in one (stream_id, created_at, message_id)
  -- pass, as flush_completions locks them (245). kind 2: a failed row, which the loop writes whatever its state. kind 3:
  -- the rest of a failed row's run, which the loop releases while its holder still leases it and it is pending. The
  -- loop visited the failures in that order, but each one locked its row and then its run, and a run is not bounded by
  -- the next failure: with two failures on one stream and a row of another holder between them, the first failure's run
  -- reached past the second failed row, so the flush held a later row of the stream while it waited on an earlier one.
  -- A completion of the same rows, which locks in that order, closed the cycle.
  --
  -- The loop then writes only rows the pass locked: the failed rows, and of each run the rows collected here. A row
  -- leased to the holder after the pass read the runs is not released: locked now, it would be locked after rows of
  -- later streams the pass already holds, which is the same crossing again. With every row held first, the loop waits
  -- on nothing.
  SELECT array_agg(locked.message_id) FILTER (WHERE locked.k_kind = 3)
  INTO v_run_ids
  FROM (
    SELECT o.message_id, k.k_kind
    FROM __SCHEMA__.wh_outbox o
    JOIN (
      SELECT f.id AS k_id, 2 AS k_kind, NULL::UUID AS k_holder
      FROM (
        SELECT (e.elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID AS id
        FROM jsonb_array_elements(p_failures) AS e(elem)
      ) f
      UNION ALL
      SELECT t.message_id, 3, f.instance_id
      FROM __SCHEMA__.wh_outbox f
      JOIN __SCHEMA__.wh_outbox t
        ON t.stream_id = f.stream_id
       -- 579 (#2551): the rest of the run is the rows after the failed one in emission order, as the loop releases them.
       AND t.emission_position > f.emission_position
       AND t.instance_id = f.instance_id
      WHERE f.message_id IN (
          SELECT (e.elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID
          FROM jsonb_array_elements(p_failures) AS e(elem))
        AND f.instance_id IS NOT NULL
        AND f.stream_id IS NOT NULL
        AND f.stream_id <> __EMPTY_UUID__::uuid
        -- An at-most-once schedule occurrence is parked, never retried, so it releases no run.
        AND NOT (f.metadata->>'scheduleId' IS NOT NULL
                 AND COALESCE((f.metadata->>'deliveryGuarantee')::INTEGER, 0) = 1)
        AND t.processed_at IS NULL
        AND t.published_at IS NULL
        AND t.coalesce_group IS NULL
    ) k ON o.message_id = k.k_id
    WHERE k.k_kind = 2
       OR (o.instance_id = k.k_holder
           AND o.processed_at IS NULL
           AND o.published_at IS NULL
           AND o.coalesce_group IS NULL)
    ORDER BY o.stream_id, o.created_at, o.message_id
    FOR UPDATE OF o
  ) locked;

  -- 172: the failures are visited in (stream_id, created_at, message_id) order, not the order the
  -- flush delivered them in. Each one locks its row and then the rest of its run, which lie after it
  -- in that same order, so a flush takes its rows in one ascending pass, the order every other
  -- waiting writer of wh_outbox uses (complete_outbox_published, renew_leases). The read that sorts
  -- them takes no lock. A failure whose row is gone sorts last and updates nothing, as before.
  FOR v_failure IN
    SELECT f.msg_id, f.status_flags, f.error_message, f.failure_reason, f.stack_trace, f.duration_ms
    FROM (
      SELECT
        (e.elem->>__ENVELOPE_FIELD_MESSAGE_ID__)::UUID as msg_id,
        (e.elem->>'CompletedStatus')::INTEGER as status_flags,
        e.elem->>'Error' as error_message,
        COALESCE(e.elem->>'Reason', e.elem->>'FailureReason')::INTEGER as failure_reason,
        -- 1833 (#3406): what the worker adds for a schedule occurrence; absent for every other failure.
        e.elem->>'StackTrace' as stack_trace,
        (e.elem->>'DurationMilliseconds')::INTEGER as duration_ms,
        e.ord
      FROM jsonb_array_elements(p_failures) WITH ORDINALITY AS e(elem, ord)
    ) f
    LEFT JOIN __SCHEMA__.wh_outbox fo ON fo.message_id = f.msg_id
    ORDER BY fo.stream_id NULLS LAST, fo.created_at, f.msg_id, f.ord
  LOOP
    SELECT o.metadata->>'scheduleId', COALESCE((o.metadata->>'deliveryGuarantee')::INTEGER, 0),
           o.instance_id, o.stream_id, o.emission_position, o.attempts
    INTO v_schedule_id, v_delivery, v_holder, v_stream, v_emission, v_attempts
    FROM __SCHEMA__.wh_outbox o
    WHERE o.message_id = v_failure.msg_id;

    -- 1833 (#3406): the occurrence's run row is given the failure by _wh_record_occurrence_failure, which also finishes
    -- an occurrence whose schedule was canceled while it was in flight (#3410) and says so. A failure that is no
    -- occurrence's calls nothing, and a backend that fails no occurrence never compiles it.
    v_canceled := FALSE;
    IF v_schedule_id IS NOT NULL THEN
      v_canceled := __SCHEMA__._wh_record_occurrence_failure(
        v_schedule_id::UUID, v_failure.msg_id, v_delivery, v_failure.status_flags, v_failure.error_message,
        v_failure.failure_reason, v_failure.stack_trace, v_failure.duration_ms, v_attempts, v_holder, p_now);
    END IF;

    IF v_canceled THEN
      NULL;   -- finished by the call above: removed, or in debug mode kept and marked processed
    ELSIF v_schedule_id IS NOT NULL AND v_delivery = 1 THEN
      -- AT-MOST-ONCE (delivery_guarantee = 1): never redeliver. Parked terminally; the failure is
      -- durably recorded in wh_schedule_runs above, which is what makes this safe.
      UPDATE __SCHEMA__.wh_outbox o
      SET status = o.status | v_failure.status_flags | 32768,  -- Set Failed bit (32768)
          error = v_failure.error_message,
          failure_reason = COALESCE(v_failure.failure_reason, 0),
          scheduled_for = 'infinity'::TIMESTAMPTZ,             -- terminal: no retry, ever
          instance_id = NULL,
          lease_expiry = NULL
      WHERE o.message_id = v_failure.msg_id;
    ELSE
      -- Default (at-least-once, and every non-schedule message): retry with backoff. Attempts are
      -- counted by claim_orphaned_outbox alone, so the backoff reads o.attempts as it stands.
      UPDATE __SCHEMA__.wh_outbox o
      SET status = o.status | v_failure.status_flags | 32768,  -- Set Failed bit (32768)
          error = v_failure.error_message,
          failure_reason = COALESCE(v_failure.failure_reason, 0),  -- Default to Unknown (0)
          -- Exponential backoff: 30s * 2^attempts, capped at 5 minutes
          scheduled_for = p_now + (INTERVAL '30 seconds' * LEAST(POWER(2, LEAST(o.attempts, 10)), 10)),
          instance_id = NULL,
          lease_expiry = NULL
      WHERE o.message_id = v_failure.msg_id;

      -- 171: release the rest of the run. The rows of the same stream after the failed one that its
      -- holder still leases were claimed with it and must not publish ahead of its retry. Before
      -- this they stayed leased, the next drain of the stream fetched them, and they went out
      -- before the row that failed. Released, they are unowned and the acquisition's ordering rule
      -- (an earlier row deferred into the future blocks the later ones) holds them behind the
      -- retry. The attempt their claim charged is refunded: none of them was attempted. One range
      -- scan on idx_outbox_stream_run from the failed row's position; the holder test is an index
      -- filter on an INCLUDEd column.
      IF v_holder IS NOT NULL AND v_stream IS NOT NULL AND v_stream <> __EMPTY_UUID__::uuid THEN
        -- 412: the run's rows are locked in (created_at, message_id) order before they are released. The bare
        -- multi-row UPDATE locked them in whatever order its plan read them, which on a plan that reads the heap is not
        -- the stream's, so it could hold a later row of the run while waiting on an earlier one that a completion of
        -- the same rows, locking in stream order, already held: a deadlock.
        UPDATE __SCHEMA__.wh_outbox o
        SET instance_id = NULL,
            lease_expiry = NULL,
            attempts = GREATEST(o.attempts - 1, 0)
        FROM (
          SELECT r.message_id
          FROM __SCHEMA__.wh_outbox r
          WHERE r.stream_id = v_stream
            AND r.emission_position > v_emission
            -- 930 (#2830): only the run rows the lock pass locked, so this takes no lock the pass did not.
            AND r.message_id = ANY(v_run_ids)
            AND r.instance_id = v_holder
            AND r.processed_at IS NULL
            AND r.published_at IS NULL
            AND r.coalesce_group IS NULL
          ORDER BY r.created_at, r.message_id
          FOR UPDATE OF r
        ) run
        WHERE o.message_id = run.message_id
          AND o.instance_id = v_holder
          AND o.processed_at IS NULL
          AND o.published_at IS NULL
          AND o.coalesce_group IS NULL;
      END IF;
    END IF;
  END LOOP;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.process_outbox_failures(JSONB, TIMESTAMPTZ) IS
  '412: the run a retried row releases is locked in (created_at, message_id) order, whatever the plan reads. '
  'Processes outbox message failures: sets the Failed flag, records the error and reason, and '
  'schedules the retry with exponential backoff (capped at 5 minutes), releasing the lease for '
  'reclaim. A failing schedule occurrence also lands a wh_schedule_runs Failed row, and an '
  'at-most-once schedule (delivery_guarantee=1) is parked terminally instead of retried. Reads the '
  'element the runtime writes (MessageId, Reason) as well as the older name (FailureReason). 171: a '
  'retried row releases the rest of its run (later rows of its stream its holder still leases, attempt '
  'refunded), so the stream is retried in order. 172: the failures are applied in (stream_id, created_at, message_id) '
  'order, so the rows are locked in the order every waiting writer of wh_outbox uses. 930 (#2830): every row it writes '
  '(the failed rows and the runs they release) is locked first in one (stream_id, created_at, message_id) pass, so a run '
  'that reaches past a later failed row of its stream is never held while that row is waited on; a run releases only '
  'the rows that pass locked, so nothing is locked after it. 1833 (#3406): a failing schedule occurrence has the row '
  'written when it fired given the failure (message, stack trace, attempts, instance, duration) instead of a second row; one '
  'whose schedule was canceled while it was in flight is not retried and is recorded as canceled (#3410).';

-- ---------------------------------------------------------------------------------------------
-- move_to_dead_letters: copied from its last word (241), with the 1833 delta: a dead-lettered occurrence is marked.
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/dead-letter-queue/recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MoveToDeadLettersSqlTests.cs:MoveToDeadLetters_InboxRow_MovesIntoDlqAndDeletesSourceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqStackTracePreservationSqlTests.cs:MoveToDeadLetters_PreservesFullStackTextAcrossAllSourceTablesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredOutboxMessage_IsStoredInTheShapeItWasStoredInAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:AnOutboxEventRefusedBeforeItWasAppended_IsAppendedWhenRecovered_WithItsScopeAndFlagsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredWorkReentrySqlTests.cs:ARecoveredPerspectiveWorkRow_IsStoredInTheShapeTheEventStoreChainStoresItInAsync</tests>
-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ADeadLetteredOccurrence_IsRecordedDeadLettered_OnItsOwnRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:None_KeepsNoRowOfAnOccurrenceThatWasDeadLetteredAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:AFailure_OfAMessageThatIsNoOccurrence_TouchesNoRunRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.move_to_dead_letters(
  p_dead_letter_id UUID,                                       -- caller generates (TrackedGuid.NewMedo on C# side)
  p_source_table  TEXT,
  p_source_id     UUID,
  p_failure_reason INTEGER,
  p_error_text    TEXT,
  p_instance_id   UUID,
  p_generation    TEXT
) RETURNS UUID AS $$
DECLARE
  v_stream_id      UUID;
  v_message_type   TEXT;
  v_destination    TEXT;
  v_perspective    TEXT;
  v_envelope       JSONB;
  v_metadata       JSONB;
  v_attempts       INTEGER;
  v_source_error   TEXT;
  v_error_text     TEXT;
  v_prior_recovery_attempts INTEGER;
BEGIN

  -- Snapshot per source table. Each branch reads the canonical columns and DELETEs in a
  -- single CTE so the row movement is atomic. The wh_outbox / wh_inbox tables carry the
  -- envelope + metadata directly; wh_perspective_events carries an event_id pointer that
  -- the recovery worker will rejoin against wh_event_store at recovery time.
  IF p_source_table = 'wh_outbox' THEN
    WITH moved AS (
      DELETE FROM __SCHEMA__.wh_outbox
      WHERE message_id = p_source_id
      RETURNING
        stream_id,
        message_type,
        destination,
        event_data,
        metadata,
        attempts,
        envelope_type,
        is_event,
        flags,
        scope,
        priority,
        scheduled_for,
        coalesce_group
    )
    -- 241 (#1722): every field store_outbox_messages takes, so recovery re-enters the message as it was stored.
    SELECT m.stream_id, m.message_type, m.destination,
           jsonb_build_object('event_data', m.event_data, 'metadata', m.metadata,
                              'envelope_type', m.envelope_type, 'is_event', m.is_event, 'flags', m.flags,
                              'scope', m.scope, 'priority', m.priority, 'scheduled_for', m.scheduled_for,
                              'coalesce_group', m.coalesce_group),
           m.metadata, m.attempts
      INTO v_stream_id, v_message_type, v_destination, v_envelope, v_metadata, v_attempts
    FROM moved m;
  ELSIF p_source_table = 'wh_inbox' THEN
    -- 162: attempts and error moved to wh_inbox_state, and a DELETE's RETURNING clause cannot reach
    -- another table's columns. The lease row is read in a sibling CTE instead, which is correct
    -- because every CTE in one statement sees the same pre-statement snapshot: the lease row is
    -- still visible here even though the DELETE's ON DELETE CASCADE is removing it in the same
    -- statement.
    --
    -- LEFT JOIN rather than an inner one, deliberately. If the lease row were somehow missing, an
    -- inner join would return no row, leave v_attempts NULL, and the guard below would raise after
    -- the message had already been deleted, which loses it. The outer join always returns the moved
    -- row, so a missing lease surfaces as the existing NULL-attempts guard rather than as a lost
    -- message.
    WITH lease AS (
      SELECT ist.attempts, ist.error
      FROM __SCHEMA__.wh_inbox_state ist
      WHERE ist.message_id = p_source_id
    ),
    moved AS (
      DELETE FROM __SCHEMA__.wh_inbox
      WHERE message_id = p_source_id
      RETURNING
        stream_id,
        message_type,
        event_data,
        metadata
    )
    SELECT m.stream_id, m.message_type, NULL::TEXT,
           jsonb_build_object('event_data', m.event_data, 'metadata', m.metadata),
           m.metadata, l.attempts, l.error
      INTO v_stream_id, v_message_type, v_destination, v_envelope, v_metadata, v_attempts, v_source_error
    FROM moved m LEFT JOIN lease l ON TRUE;
  ELSIF p_source_table = 'wh_perspective_events' THEN
    WITH moved AS (
      DELETE FROM __SCHEMA__.wh_perspective_events
      WHERE event_work_id = p_source_id
      RETURNING
        stream_id,
        perspective_name,
        event_id,
        attempts,
        error,
        priority
    )
    -- 241 (#1722): and the work row's priority, which store_perspective_events takes.
    SELECT m.stream_id, m.perspective_name,
           jsonb_build_object('event_id', m.event_id, 'perspective_name', m.perspective_name, 'priority', m.priority),
           '{}'::JSONB, m.attempts, m.error
      INTO v_stream_id, v_perspective, v_envelope, v_metadata, v_attempts, v_source_error
    FROM moved m;
    v_message_type := 'perspective_event';
  ELSE
    RAISE EXCEPTION 'move_to_dead_letters: unsupported source table %', p_source_table;
  END IF;

  -- If no row was found (already DLQ'd, already DELETEd by another path), no-op.
  IF v_attempts IS NULL THEN
    RETURN NULL;
  END IF;

  -- Issue #518: the retry budget belongs to the MESSAGE, not to one dead-letter row.
  -- move_to_dead_letters mints a NEW dead_letter_id on every re-failure, and the recovery
  -- worker's exhaustion check reads recovery_attempts off THAT row, so a message that fails
  -- again after recovery restarted from zero, HoldForReviewAfterExhaustion could never engage,
  -- and a single poison message cycled indefinitely (observed: one message dead-lettered 257
  -- times in 15 minutes; 46k rows from 7.6k distinct messages, enough churn to exhaust a shared
  -- database's connection limit). Seeding the new row with the attempts already spent on this
  -- same (source_table, source_id) makes the budget cumulative across incarnations, so the
  -- ladder terminates. A first-time failure still gets its full budget (COALESCE to 0).
  -- Scoped to the CURRENT generation on purpose: a new build is a new chance. Generation-tagged
  -- auto-replay ("we shipped a fix, replay the casualties") depends on previously-exhausted
  -- messages getting a fresh budget after a deploy; a globally-cumulative counter would hold
  -- them forever and silently kill that recovery path.
  SELECT COALESCE(SUM(recovery_attempts), 0) INTO v_prior_recovery_attempts
  FROM __SCHEMA__.wh_dead_letters
  WHERE source_table = p_source_table
    AND source_id = p_source_id
    AND generation IS NOT DISTINCT FROM p_generation;

  -- Migration 118: preserve the source row's stored terminal error (wh_perspective_events.error
  --, the actual apply exception) alongside the caller's promotion wrapper. Without this, DLQ
  -- rows carried only "attempts=N > max=M" and the root cause was unrecoverable once pod logs
  -- rotated. The fingerprint is computed on the ENRICHED text so failure modes cluster by the
  -- real exception instead of collapsing into one wrapper cluster.
  v_error_text := CASE
    WHEN v_source_error IS NOT NULL AND v_source_error <> ''
      THEN COALESCE(p_error_text || ', last error: ', '') || v_source_error
    ELSE p_error_text
  END;

  -- Slice 3a of release/v0.645.0-alpha.1, auto-fingerprint every row at INSERT
  -- time via Slice 2's compute_dead_letter_fingerprint. One source of truth
  -- (the SQL function), three call sites (this INSERT, plus Slice 6's
  -- aggregate_dead_letters version-aware backfill). NULL p_error_text →
  -- NULL fingerprint + NULL version so the column NULLability flows through.
  INSERT INTO __SCHEMA__.wh_dead_letters (
    dead_letter_id,
    source_table,
    source_id,
    stream_id,
    message_type,
    destination,
    perspective_name,
    envelope,
    metadata,
    failure_reason,
    error_text,
    error_fingerprint,
    error_fingerprint_version,
    attempts_when_dlq,
    dead_lettered_by,
    generation,
    recovery_attempts
  ) VALUES (
    p_dead_letter_id,
    p_source_table,
    p_source_id,
    v_stream_id,
    v_message_type,
    v_destination,
    v_perspective,
    v_envelope,
    v_metadata,
    p_failure_reason,
    v_error_text,
    __SCHEMA__.compute_dead_letter_fingerprint(v_error_text),
    CASE WHEN v_error_text IS NOT NULL
         THEN __SCHEMA__.current_dead_letter_fingerprint_version()
         ELSE NULL
    END,
    v_attempts,
    p_instance_id,
    p_generation,
    v_prior_recovery_attempts
  );

  -- 1833 (#3406): a schedule occurrence that is dead-lettered says so on its run row. Its metadata was read with the
  -- row above, so nothing is read again to know it is one; any other row calls nothing here.
  IF p_source_table = 'wh_outbox' AND v_metadata ->> 'scheduleId' IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_record_occurrence_dead_lettered(p_source_id, v_error_text, v_attempts, p_instance_id);
  END IF;

  RETURN p_dead_letter_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.move_to_dead_letters(UUID, TEXT, UUID, INTEGER, TEXT, UUID, TEXT) IS
  'Moves a failed work row into wh_dead_letters and deletes it from its source table, atomically (050; 118: the source '
  'error kept; 120: the retry budget is the message''s; 162: inbox attempts from wh_inbox_state). 241 (#1722): an outbox '
  'row''s envelope keeps every field store_outbox_messages takes (envelope type, event flag, flags, scope, priority, '
  'schedule, coalesce group) and a perspective row''s keeps its priority, so recovery re-enters it as it was stored. '
  '1833 (#3406): a schedule occurrence moved here has its wh_schedule_runs row marked dead-lettered (5).';

-- ---------------------------------------------------------------------------------------------
-- wh_log_schedule_run: 071's, updating the occurrence's row.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/temporal/temporal-engine#run-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:LoggingAnOutcome_UpdatesTheOccurrencesOwnRow_AndAddsOneOnlyWhenThereIsNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:LoggingAnOutcomeTheServiceKeepsNoHistoryFor_RemovesTheRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_log_schedule_run(
  p_schedule_id UUID,
  p_occurrence_id UUID,
  p_status SMALLINT,
  p_note TEXT
) RETURNS VOID
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
BEGIN
  -- 1833 (#3406): one row per occurrence. The row written when the schedule fired is given the outcome; a row is
  -- added only when there is none (a misfire, a run swept by its retention). An outcome the service keeps no history
  -- for removes the row instead.
  IF NOT __SCHEMA__._wh_schedule_run_kept(p_status) THEN
    DELETE FROM __SCHEMA__.wh_schedule_runs r
    WHERE r.occurrence_id = p_occurrence_id AND r.schedule_id = p_schedule_id;
    RETURN;
  END IF;

  UPDATE __SCHEMA__.wh_schedule_runs r
  SET status = p_status,
      error_message = COALESCE(p_note, r.error_message)
  WHERE r.occurrence_id = p_occurrence_id AND r.schedule_id = p_schedule_id;

  IF NOT FOUND THEN
    INSERT INTO __SCHEMA__.wh_schedule_runs
      (schedule_id, occurrence_id, fired_at, status, error_message)
    VALUES (p_schedule_id, p_occurrence_id, NOW(), p_status, p_note);
  END IF;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_log_schedule_run IS
  'Records an outcome on an occurrence''s run row (ScheduleRunStatus: 0 Fired, 1 Failed, 2 Skipped, 3 TriggeredEarly, '
  '4 Succeeded, 5 DeadLettered, 6 Canceled). 1833 (#3406): the row written when the schedule fired is updated; a row is '
  'added only when there is none, and removed when the service keeps no history for the outcome.';

-- ---------------------------------------------------------------------------------------------
-- _wh_cancel_schedule_occurrences: copied from its last word (1832), with the 1833 delta: the history setting.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceWaitingToBePickedUp_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceAPreFireHookDeferred_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceWaitingOnARetry_RemovesIt_AndRecordsItCanceledAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceAnInstanceHolds_LeavesItToFinishAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_WhileAClaimHoldsTheOccurrence_DoesNotWait_AndLeavesItToItsClaimerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:AClaim_WhileACancelHoldsTheOccurrence_NeverDeadlocks_AndTakesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_InDebugMode_KeepsTheOutboxRowMarkedProcessedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_AnOccurrenceRecoveredFromADeadLetter_PutsTheDeadLetterBackForReviewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleCancelCascadeTests.cs:Cancel_LeavesAnAtMostOnceOccurrenceThatFailed_AndAnotherSchedulesOccurrencesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:FailuresOnly_KeepsNoRowOfAnOccurrenceTheCancelCascadedToAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleRunOutcomeSqlTests.cs:ACancel_ReachesAnOccurrenceWaitingOnItsRetry_WhoseOneRowSaysFailedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_cancel_schedule_occurrences(p_schedule_id UUID)
RETURNS INTEGER
LANGUAGE plpgsql
SET timezone = 'UTC'
AS $$
DECLARE
  c_fired CONSTANT SMALLINT := 0;            -- ScheduleRunStatus.Fired
  c_triggered CONSTANT SMALLINT := 3;        -- ScheduleRunStatus.TriggeredEarly
  c_canceled CONSTANT SMALLINT := 6;         -- ScheduleRunStatus.Canceled
  -- 1833 (#3406): a failure is recorded on the occurrence's one row, so an occurrence waiting on its retry reads Failed.
  c_failed CONSTANT SMALLINT := 1;           -- ScheduleRunStatus.Failed
  v_now TIMESTAMPTZ := NOW();
  v_ids UUID[];
  v_dead_letters UUID[];
  v_dead_letter_id UUID;
BEGIN
  -- The occurrences still to be delivered that no instance holds, locked in the outbox's canonical order. A row another
  -- transaction holds (a claim leasing it, a completion or failure flush writing it) is passed over, never waited for:
  -- it is in flight. So is a row whose lease has not expired. An at-most-once occurrence that failed is parked for good
  -- (scheduled_for infinity): it was delivered once, so it is not one still to deliver.
  SELECT array_agg(l.message_id),
         array_agg(l.recovered_from_dead_letter_id) FILTER (WHERE l.recovered_from_dead_letter_id IS NOT NULL)
    INTO v_ids, v_dead_letters
  FROM (
    SELECT o.message_id, o.recovered_from_dead_letter_id
    FROM __SCHEMA__.wh_schedule_runs r
    JOIN __SCHEMA__.wh_outbox o ON o.message_id = r.occurrence_id
    WHERE r.schedule_id = p_schedule_id
      AND r.status IN (c_fired, c_triggered, c_failed)
      AND o.processed_at IS NULL
      AND o.scheduled_for IS DISTINCT FROM 'infinity'::TIMESTAMPTZ
      AND (o.instance_id IS NULL OR o.lease_expiry IS NULL OR o.lease_expiry <= v_now)
    ORDER BY o.stream_id, o.created_at, o.message_id
    FOR UPDATE OF o SKIP LOCKED
  ) l;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;

  IF COALESCE((SELECT st.setting_value::BOOLEAN FROM __SCHEMA__.wh_settings st WHERE st.setting_key = 'debug_mode'), FALSE) THEN
    -- Debug mode keeps finished rows, as a completion does: marked processed, never published.
    UPDATE __SCHEMA__.wh_outbox o
    SET processed_at = v_now,
        instance_id = NULL,
        lease_expiry = NULL
    WHERE o.message_id = ANY(v_ids);
  ELSE
    DELETE FROM __SCHEMA__.wh_outbox o WHERE o.message_id = ANY(v_ids);
  END IF;

  -- Each occurrence's run row says canceled. The row written when it fired is the one updated; no indexed column changes.
  -- 1833 (#3406): or is removed, when the service keeps no history of a canceled occurrence.
  IF __SCHEMA__._wh_schedule_run_kept(c_canceled) THEN
    UPDATE __SCHEMA__.wh_schedule_runs r
    SET status = c_canceled
    WHERE r.schedule_id = p_schedule_id
      AND r.occurrence_id = ANY(v_ids)
      AND r.status IN (c_fired, c_triggered, c_failed);
  ELSE
    DELETE FROM __SCHEMA__.wh_schedule_runs r
    WHERE r.schedule_id = p_schedule_id
      AND r.occurrence_id = ANY(v_ids);
  END IF;

  -- An occurrence an operator re-drove from a dead letter was not delivered: its dead letter goes back for review.
  IF v_dead_letters IS NOT NULL THEN
    FOREACH v_dead_letter_id IN ARRAY v_dead_letters LOOP
      PERFORM __SCHEMA__._wh_settle_recovered_dead_letter(v_dead_letter_id, FALSE, v_now);
    END LOOP;
  END IF;

  RETURN cardinality(v_ids);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_cancel_schedule_occurrences(UUID) IS
  '1832 (#3410): cancels a schedule''s occurrences still in the outbox that no instance holds (no lease, or an expired '
  'one, and not locked by another transaction): removes them (marks them processed in debug mode) and marks their run '
  'rows canceled (6). Returns how many. Called by wh_transition_schedule on a cancel. '
  '1833 (#3406): a canceled run the service keeps no history for is removed.';
