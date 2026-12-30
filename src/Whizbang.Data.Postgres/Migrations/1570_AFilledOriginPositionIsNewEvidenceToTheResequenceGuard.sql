-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1570_AFilledOriginPositionIsNewEvidenceToTheResequenceGuard.sql
-- Date: 2026-12-21
-- Description: The received-stream re-sequence's convergence guard counts a filled origin position as new evidence, so a
--              stream whose history is still being given its origin stream versions is not held (#3250).
--
--              1395 (#3133) held a stream re-sequenced again with the same count of received events, on the premise that
--              only a received event can change an origin's order. The origin-position fill (1204) changes it too: it
--              gives received history its origin stream versions a batch at a time, in the origin's commit order, across
--              every stream of the origin, so a stream whose history spans several batches gains versions over several
--              passes with no new received event. Under rule 2 each batch can move the stream (versioned events are
--              ordered by version, and the others are placed among them by commit sequence), each pass that followed was
--              counted a repeat, and the stream was held after its second, left in an order its versions no longer give,
--              until a new received event reached it. The order itself was a fixed point all along: a stream stored in its
--              plan's order is planned again as it is.
--
--                _wh_received_stream_evidence (new) the one reading of what a stream's origin order is decided from: its
--                                 received events (count) and a digest of their origin positions (origin, commit sequence,
--                                 origin stream version, by event). A position is filled once and never overwritten, so the
--                                 digest changes exactly when the evidence does.
--                resequence_positions_digest (new column of wh_stream_lifecycle) the digest when the stream was last
--                                 re-sequenced
--                wh_received_stream_resequence_guard_with_positions (new) 1395's guard with the delta: a re-sequence
--                                 is a repeat, and a held stream stays held, only when neither the received events nor the
--                                 digest changed since the last re-sequence; returns the digest it read, which the record
--                                 keeps. A stream recorded before 1570 has no digest: its next re-sequence is a first answer,
--                                 which releases the streams 1395 held while their versions were still being filled.
--                wh_received_stream_resequence_guard (last word 1395, replaced) the call of an earlier release: the same
--                                 guard's first four columns
--                wh_record_received_stream_resequences_with_positions (new) 1395's record, plus the digest the guard read
--                wh_record_received_stream_resequences (last word 1395, replaced) the call of an earlier release, which
--                                 passes no digest: the same record, with the digest read when it records
--
--              Cost: the guard reads the rows it read (each candidate stream's received events, by the stream index) and
--              hashes each one's positions; the record writes one more column of the row it already updates. Nothing is
--              added to the receive, claim, inbox, outbox or emit paths; the column is nullable with no default and in no
--              index, so adding it rewrites nothing and the update stays heap-only.
--
--              Rolling deploys: the guard and record an earlier release calls keep their names, arguments and columns, and
--              now decide and record by the same evidence (the record reads the digest itself), so a stream either release
--              re-sequences is judged by the same evidence on the next pass of either release.
--
--              Number 1570: 1570 to 1579 reserved for #3250.
--
-- Reversal: lossy (the down file restores 1395's guard and record and drops the new guard, the new record, the helper and
--           the column)
-- Dependencies: 1395 (the guard, its record and the ledger columns), 1204 (the fill of origin stream versions)
-- Objects: resequence_positions_digest, _wh_received_stream_evidence, wh_received_stream_resequence_guard_with_positions,
--          wh_received_stream_resequence_guard, wh_record_received_stream_resequences_with_positions,
--          wh_record_received_stream_resequences
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

ALTER TABLE __SCHEMA__.wh_stream_lifecycle ADD COLUMN IF NOT EXISTS resequence_positions_digest BIGINT NULL;

COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.resequence_positions_digest IS
  '1570: a digest of the origin positions (origin, commit sequence, origin stream version) of the received events '
  'the stream held when it was last re-sequenced; a different digest at the next re-sequence means a position was filled '
  'in between. Null for a stream never re-sequenced, or re-sequenced only by a version before 1570.';

-- ===========================================================================================
-- What a stream's origin order is decided from
-- ===========================================================================================

-- The received events a stream holds and a digest of their origin positions: the guard's evidence, read once here for the
-- guard and for the record an earlier release calls. Order-independent (a sum of per-event hashes), so no sort.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_VersionsFilledBetweenPasses_AreNewEvidence_SoTheStreamIsNotHeld_AndReachesItsVersionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamComingBackWithTheSameReceivedEventsAndPositions_IsStillARepeatAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_received_stream_evidence(p_stream_id UUID)
RETURNS TABLE(received BIGINT, positions_digest BIGINT) AS $$
  SELECT count(*),
         (COALESCE(sum(hashtextextended(concat_ws(' ', e.event_id, e.origin_service_id,
                                                  COALESCE(e.origin_commit_sequence, 0), COALESCE(e.origin_stream_version, 0)), 0)),
                   0) % 9223372036854775807)::BIGINT
  FROM __SCHEMA__.wh_event_store e
  WHERE e.stream_id = p_stream_id
    AND e.origin_service_id IS NOT NULL;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_received_stream_evidence(UUID) IS
  '1570: what a received stream''s origin order is decided from, as the re-sequence''s convergence guard reads it: '
  'the received events the stream holds and a digest of their origin positions (origin, commit sequence, origin stream '
  'version). A filled position changes the digest; a re-sequence, which only permutes versions, does not. Read-only.';

-- ===========================================================================================
-- What the guard decides from, read under the batch's stream locks
-- ===========================================================================================

-- 1395's guard under a new name, with the delta: a repeat, and a hold, need the same digest as well as the same received
-- events, and the digest read is returned for the record to keep. A new name, not a fifth column on the old one: a replay
-- of 1395 recreates the old name with its four columns, which Postgres refuses over a function returning five (42P13).
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamReSequencedAgainWithNoNewReceivedEvents_IsRecordedAsARepeat_AndAnUnboundedRunNeverHoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_PastTheBound_AStreamIsHeld_NotRewoundAgain_AndReportedEveryPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_ANewReceivedEventBetweenPasses_ResetsTheCount_AndReleasesAHeldStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_ALocalEventBetweenPasses_IsNoNewReceivedEvent_AndTheCountGoesOnAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamWithoutALedgerRow_IsReSequencedUnguarded_AndRecordsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_VersionsFilledBetweenPasses_AreNewEvidence_SoTheStreamIsNotHeld_AndReachesItsVersionOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamComingBackWithTheSameReceivedEventsAndPositions_IsStillARepeatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamRecordedBeforeTheDigest_IsAFirstAnswer_WhichReleasesItsHoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePartialOriginVersionsTests.cs:AStreamWhoseVersionsArriveInBatches_OutOfCommitOrder_ReachesItsVersionOrder_WithNoStreamHeldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_resequence_guard_with_positions(p_stream_ids UUID[])
RETURNS TABLE(stream_id UUID, received_events BIGINT, next_repeats INTEGER, held BOOLEAN, positions_digest BIGINT) AS $$
  SELECT s.id,
         r.received,
         CASE WHEN l.resequenced_at IS NOT NULL AND l.resequence_received_events = r.received
                   -- 1570 (#3250): and no position filled since; a stream recorded before 1570 has no digest to compare.
                   AND COALESCE(l.resequence_positions_digest = r.positions_digest, FALSE)
              THEN COALESCE(l.resequence_repeats, 0) + 1
              ELSE 0 END,
         l.resequence_held_at IS NOT NULL AND l.resequence_received_events = r.received
           AND COALESCE(l.resequence_positions_digest = r.positions_digest, FALSE),
         r.positions_digest
  FROM unnest(p_stream_ids) AS s(id)
  CROSS JOIN LATERAL __SCHEMA__._wh_received_stream_evidence(s.id) r
  LEFT JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = s.id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_received_stream_resequence_guard_with_positions(UUID[]) IS
  'The received-stream re-sequence''s convergence guard (#3133, 1570): for each stream, the received events it holds, the '
  'repeat a re-sequence now would be (0 unless it was re-sequenced before with the same evidence), whether it is already '
  'held, and the digest of its received events'' origin positions, which the record keeps. The evidence is the received '
  'events and that digest (_wh_received_stream_evidence), so a position the origin-position fill gives a stream between '
  'passes is new evidence, as a new received event is. Read under the batch''s stream locks, before the plans.';

-- The guard as an earlier release calls it: its name and four columns, decided by the same evidence.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AnEarlierReleasesGuard_JudgesTheSameEvidenceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_resequence_guard(p_stream_ids UUID[])
RETURNS TABLE(stream_id UUID, received_events BIGINT, next_repeats INTEGER, held BOOLEAN) AS $$
  SELECT g.stream_id, g.received_events, g.next_repeats, g.held
  FROM __SCHEMA__.wh_received_stream_resequence_guard_with_positions(p_stream_ids) g;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_received_stream_resequence_guard(UUID[]) IS
  'The received-stream re-sequence''s convergence guard (#3133) as a release before 1570 calls it: '
  'wh_received_stream_resequence_guard_with_positions without the digest, so a stream either release reaches is judged by '
  'the same evidence. Read under the batch''s stream locks.';

-- ===========================================================================================
-- The guard's write: one statement per batch, after the batch's applies
-- ===========================================================================================

-- 1395's record, with the digest the guard read for each re-sequenced stream (read before the stream was planned, so a
-- position filled after the read is new evidence on the next pass, never absorbed into this record).
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamReSequencedAgainWithNoNewReceivedEvents_IsRecordedAsARepeat_AndAnUnboundedRunNeverHoldsItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_PastTheBound_AStreamIsHeld_NotRewoundAgain_AndReportedEveryPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_VersionsFilledBetweenPasses_AreNewEvidence_SoTheStreamIsNotHeld_AndReachesItsVersionOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_received_stream_resequences_with_positions(
  p_stream_ids UUID[],
  p_moved INTEGER[],
  p_received_events BIGINT[],
  p_positions_digests BIGINT[],
  p_repeats INTEGER[],
  p_held_stream_ids UUID[],
  p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET resequenced_at = p_now,
      resequence_moved = u.moved,
      resequence_received_events = u.received,
      resequence_positions_digest = u.digest,
      resequence_repeats = u.repeats,
      resequence_held_at = NULL
  FROM unnest(p_stream_ids, p_moved, p_received_events, p_positions_digests, p_repeats) AS u(id, moved, received, digest, repeats)
  WHERE l.stream_id = u.id;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET resequence_held_at = p_now
  WHERE l.stream_id = ANY(p_held_stream_ids)
    AND l.resequence_held_at IS NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_received_stream_resequences_with_positions(UUID[], INTEGER[], BIGINT[], BIGINT[], INTEGER[], UUID[], TIMESTAMPTZ) IS
  'The received-stream re-sequence''s record (#3133, 1570), one statement per batch: each re-sequenced stream''s '
  'ledger row records when, how many events moved, the received events it held, the digest of their origin positions the '
  'guard read and the repeat it was, and is released from a hold; each held stream is marked held the first time.';

-- The record as an earlier release calls it (no digest): the same record, with each stream's digest read now.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AnEarlierReleasesRecord_KeepsTheDigestToo_SoTheNextPassJudgesTheSameEvidenceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_received_stream_resequences(
  p_stream_ids UUID[],
  p_moved INTEGER[],
  p_received_events BIGINT[],
  p_repeats INTEGER[],
  p_held_stream_ids UUID[],
  p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  PERFORM __SCHEMA__.wh_record_received_stream_resequences_with_positions(
    p_stream_ids, p_moved, p_received_events,
    ARRAY(SELECT (SELECT ev.positions_digest FROM __SCHEMA__._wh_received_stream_evidence(u.id) ev)
          FROM unnest(p_stream_ids) WITH ORDINALITY AS u(id, n) ORDER BY u.n),
    p_repeats, p_held_stream_ids, p_now);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_received_stream_resequences(UUID[], INTEGER[], BIGINT[], INTEGER[], UUID[], TIMESTAMPTZ) IS
  'The received-stream re-sequence''s record (#3133) as a release before 1570 calls it: '
  'wh_record_received_stream_resequences_with_positions, with each re-sequenced stream''s digest of origin positions read '
  'when it records (1570), so a stream an earlier release re-sequences is judged by the same evidence next pass.';
