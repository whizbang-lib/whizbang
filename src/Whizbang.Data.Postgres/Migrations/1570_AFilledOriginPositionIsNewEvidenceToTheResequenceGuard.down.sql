-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1570_AFilledOriginPositionIsNewEvidenceToTheResequenceGuard.sql (#3250), lossy: the guard and its
-- record go back to their 1395 definitions, which count received events only, and the digest column, the record that
-- writes it, the guard that reads it and the helper go. The digests recorded go with the column; 1395's guard never
-- reads them.
-- Objects: resequence_positions_digest, _wh_received_stream_evidence, wh_received_stream_resequence_guard_with_positions,
--          wh_received_stream_resequence_guard, wh_record_received_stream_resequences_with_positions,
--          wh_record_received_stream_resequences
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

DROP FUNCTION IF EXISTS __SCHEMA__.wh_record_received_stream_resequences_with_positions(UUID[], INTEGER[], BIGINT[], BIGINT[], INTEGER[], UUID[], TIMESTAMPTZ);

-- wh_received_stream_resequence_guard: 1395's definition, verbatim.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_PastTheBound_AStreamIsHeld_NotRewoundAgain_AndReportedEveryPassAsync</tests>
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

-- wh_record_received_stream_resequences: 1395's definition, verbatim.
-- <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.Guard.cs:Guard_AStreamReSequencedAgainWithNoNewReceivedEvents_IsRecordedAsARepeat_AndAnUnboundedRunNeverHoldsItAsync</tests>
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

DROP FUNCTION IF EXISTS __SCHEMA__.wh_received_stream_resequence_guard_with_positions(UUID[]);
DROP FUNCTION IF EXISTS __SCHEMA__._wh_received_stream_evidence(UUID);

-- RECLAIM: not required: a nullable column with no default, set only on a stream the re-sequence re-sequenced (a few bytes
--          on those rows alone; every other row carries it as a null bit it already has).
ALTER TABLE __SCHEMA__.wh_stream_lifecycle DROP COLUMN IF EXISTS resequence_positions_digest;
