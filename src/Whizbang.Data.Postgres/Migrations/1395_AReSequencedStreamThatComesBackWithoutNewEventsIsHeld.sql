-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1395_AReSequencedStreamThatComesBackWithoutNewEventsIsHeld.sql
-- Date: 2026-12-16
-- Description: The received-stream re-sequence gets a convergence guard (#3133). Nothing stopped the re-sequence from
--              re-sequencing the same stream on every pass, and nothing reported it: a stream that never settles, whatever
--              the cause (a disagreement over the order, a replay that appends events the next pass reads as out of
--              order), was rewound from its first event on every lap, and the only signal was the side effects.
--
--              1. What is recorded. Each stream a declaring run re-sequences records, on its stream ledger row
--                 (wh_stream_lifecycle, one row per stream), when it was last re-sequenced (resequenced_at), how many
--                 events moved (resequence_moved), the received events it held then (resequence_received_events), and
--                 how many times in a row it has been re-sequenced with no new received event since the time before
--                 (resequence_repeats, 0 the first time and after a new received event). A held stream is marked
--                 (resequence_held_at) the first time it is held.
--
--                 A received event, not any event: only a received event can change an origin's order, and the loop the
--                 guard exists for is fed by a replay's local appends. The re-sequence only permutes versions, so the
--                 count of a stream's received events changes only when one arrives (or a purge takes the stream).
--
--              2. What is decided (wh_received_stream_resequence_guard). For each stream a batch is about to re-sequence,
--                 read under the batch's stream locks: the received events it holds now, the repeat this re-sequence
--                 would be, and whether it is already held. The repairer holds a stream whose repeat would pass the
--                 run's bound (ReceivedStreamResequenceRequest.MaxRepeatsWithoutNewEvents; the scheduled step passes
--                 Whizbang:ReceivedStreamResequence:MaxRepeatsWithoutNewEvents, default 1): it is reported, left in its
--                 stored order and not rewound, until a new received event reaches it. A run without a bound holds
--                 nothing, so an operator's run is never held. The guard reads no order: it holds whatever the order rule
--                 in force is.
--
--              3. The write (wh_record_received_stream_resequences). One statement per batch, in the batch's transaction
--                 after its applies, updates the ledger rows of the streams it re-sequenced or held.
--
--              Where the state lives. On the stream ledger row, so it is reclaimed with the stream: a purge removes the
--              row, and the ledger's own retention (sealing, archiving, the release of ephemeral types) carries it. No
--              table is added. A stream the ledger has not reached yet (its one-time backfill is still running) has no
--              row: it is re-sequenced unguarded, as before this version, and the guard never writes a ledger row of its
--              own.
--
--              Cost. No new write, and no new read, on the claim, inbox, outbox or emit paths. The columns are nullable
--              with no default, so adding them rewrites nothing, and none is indexed, so the guard's update and every
--              append stay heap-only. The re-sequence, a maintenance step, gains one read per batch (a count of each
--              candidate stream's received events by its stream index, the events its plan already reads) and one
--              primary-key update per batch.
--
--              Rolling deploys. A version before this one neither reads nor writes the columns: its passes re-sequence
--              as before and record nothing, and the next pass of this version reads the record it left.
--
--              Number 1395: 1395 to 1398 reserved for #3133.
--
-- Reversal: lossy (the down file drops the two functions and the five columns; what they recorded goes with them)
-- Dependencies: 260 (wh_stream_lifecycle), 555 (the received-stream re-sequence)
-- Objects: resequenced_at, resequence_moved, resequence_received_events, resequence_repeats, resequence_held_at,
--          wh_received_stream_resequence_guard, wh_record_received_stream_resequences
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

-- ===========================================================================================
-- What a stream's ledger row records of its re-sequences
-- ===========================================================================================

ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS resequenced_at TIMESTAMPTZ NULL;
ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS resequence_moved INTEGER NULL;
ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS resequence_received_events BIGINT NULL;
ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS resequence_repeats INTEGER NULL;
ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS resequence_held_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.resequenced_at IS
  '1395 (#3133): when the received-stream re-sequence last re-sequenced the stream; null for a stream never re-sequenced, '
  'or re-sequenced only by a version before 1395.';
COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.resequence_moved IS
  '1395 (#3133): how many events the last re-sequence of the stream moved.';
COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.resequence_received_events IS
  '1395 (#3133): the received events (origin_service_id set) the stream held when it was last re-sequenced; a different '
  'count at the next re-sequence means a new received event arrived in between.';
COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.resequence_repeats IS
  '1395 (#3133): how many times in a row the stream has been re-sequenced with no new received event since the re-sequence '
  'before; 0 the first time, and after a new received event.';
COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.resequence_held_at IS
  '1395 (#3133): when the re-sequence first held the stream, its repeats past the run''s bound; cleared when it is '
  're-sequenced again, which a new received event allows.';

-- ===========================================================================================
-- What the guard decides from, read under the batch's stream locks
-- ===========================================================================================

-- For each stream: the received events it holds now, the repeat a re-sequence now would be (0 when it was never
-- re-sequenced, when a received event arrived since, or when it has no ledger row), and whether it is already held.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamReSequencedAgainWithNoNewReceivedEvents_IsRecordedAsARepeat_AndAnUnboundedRunNeverHoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_PastTheBound_AStreamIsHeld_NotRewoundAgain_AndReportedEveryPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_ANewReceivedEventBetweenPasses_ResetsTheCount_AndReleasesAHeldStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_ALocalEventBetweenPasses_IsNoNewReceivedEvent_AndTheCountGoesOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamWithoutALedgerRow_IsReSequencedUnguarded_AndRecordsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_resequence_guard(p_stream_ids UUID[])
RETURNS TABLE(stream_id UUID, received_events BIGINT, next_repeats INTEGER, held BOOLEAN) AS $$
  SELECT s.id,
         r.received,
         CASE WHEN l.resequenced_at IS NOT NULL AND l.resequence_received_events = r.received
              THEN COALESCE(l.resequence_repeats, 0) + 1
              ELSE 0 END,
         l.resequence_held_at IS NOT NULL AND l.resequence_received_events = r.received
  FROM unnest(p_stream_ids) AS s(id)
  CROSS JOIN LATERAL (
    SELECT count(*) AS received
    FROM __SCHEMA__.wh_event_store e
    WHERE e.stream_id = s.id
      AND e.origin_service_id IS NOT NULL) r
  LEFT JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = s.id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_received_stream_resequence_guard(UUID[]) IS
  'The received-stream re-sequence''s convergence guard (#3133): for each stream, the received events it holds, the repeat '
  'a re-sequence now would be (0 unless it was re-sequenced before with the same received events) and whether it is '
  'already held. Read under the batch''s stream locks, before the applies.';

-- ===========================================================================================
-- The guard's write: one statement per batch, after the batch's applies
-- ===========================================================================================

-- Records each re-sequenced stream's re-sequence (when, how many events moved, the received events it held, the repeat
-- it was) and releases its hold, and marks each held stream held the first time. A stream with no ledger row is skipped.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamReSequencedAgainWithNoNewReceivedEvents_IsRecordedAsARepeat_AndAnUnboundedRunNeverHoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_PastTheBound_AStreamIsHeld_NotRewoundAgain_AndReportedEveryPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_ANewReceivedEventBetweenPasses_ResetsTheCount_AndReleasesAHeldStreamAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_received_stream_resequences(
  p_stream_ids UUID[],
  p_moved INTEGER[],
  p_received_events BIGINT[],
  p_repeats INTEGER[],
  p_held_stream_ids UUID[],
  p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET resequenced_at = p_now,
      resequence_moved = u.moved,
      resequence_received_events = u.received,
      resequence_repeats = u.repeats,
      resequence_held_at = NULL
  FROM unnest(p_stream_ids, p_moved, p_received_events, p_repeats) AS u(id, moved, received, repeats)
  WHERE l.stream_id = u.id;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET resequence_held_at = p_now
  WHERE l.stream_id = ANY(p_held_stream_ids)
    AND l.resequence_held_at IS NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_received_stream_resequences(UUID[], INTEGER[], BIGINT[], INTEGER[], UUID[], TIMESTAMPTZ) IS
  'The received-stream re-sequence''s record (#3133), one statement per batch: each re-sequenced stream''s ledger row '
  'records when, how many events moved, the received events it held and the repeat it was, and is released from a hold; '
  'each held stream is marked held the first time.';
