-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1323_AWalkStepWithMoreLeftIsAskedOnAtOnce.sql (#3073): 793's walk record comes back.
-- Objects: wh_integrity_record_type_lane_walk
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_type_lane_walk');

-- Applies the origin's window answer (BackfillWindowAnswer) to the type lane awaiting that walk step: the walk continues
-- after p_stopped_at when more remains (p_has_more), and starts again from the beginning when the answer reached the
-- origin's head. The step stops being awaited either way. Returns the rows that took it: 0 for an answer to anything
-- else (a subscription backfill, a later step, a row since asked another way).
-- <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerThatReachedTheHead_StartsTheNextWalkFromTheBeginningAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneWalkSqlTests.cs:Walk_AnAnswerToAStepNoLongerAwaited_MovesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceTypeLaneWalkTests.cs:Drain_AWindowlessTypeLaneDeficitLargerThanTheOriginsCap_IsWalked_AndHealsWithinTheBudgetAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_type_lane_walk(
  p_origin_service_id UUID,
  p_request_id        UUID,
  p_stopped_at        BIGINT,
  p_has_more          BOOLEAN,
  p_now               TIMESTAMPTZ
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
DECLARE
  v_taken INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET walk_after      = CASE WHEN p_has_more THEN COALESCE(p_stopped_at, l.walk_after) ELSE NULL END,
      walk_request_id = NULL,
      last_touched    = p_now
  WHERE l.walk_request_id = p_request_id   -- idx_integrity_ledger_walk_request
    AND l.origin_service_id = p_origin_service_id
    AND l.stream_id = __EMPTY_UUID__::uuid;
  GET DIAGNOSTICS v_taken = ROW_COUNT;
  RETURN v_taken;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_type_lane_walk(UUID, UUID, BIGINT, BOOLEAN, TIMESTAMPTZ) IS
'793 (#2664): applies a whole-history walk step''s window answer to the type lane of p_origin_service_id awaiting step p_request_id: walk_after moves to p_stopped_at when p_has_more, and is cleared (the next walk starts at the beginning) when the answer reached the origin''s head; the step stops being awaited. Returns the rows that took it (0 or 1).';
