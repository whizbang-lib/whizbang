-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1317_AnOriginTheFillCannotAskIsNotCountedAsAsked.sql
-- Date: 2026-12-13
-- Description: The origin-version walk asks only the origins the fill can send to, so an origin with no request address
--              is never counted as asked, and is named instead (#3084).
--
--              wh_origin_version_ask counted asked for the origin it picked before the C# side decided whether it could
--              send; an origin this service does not audit (no request address) was picked every pass, counted as asked
--              and never asked, so the walk reported progress it never made and kept the turn of an origin it could ask.
--
--                wh_origin_version_ask_among   (new) 1206's wh_origin_version_ask, copied whole, with p_origins: only
--                                 those origins are picked (NULL is every origin). A new name, not a fourth argument, so
--                                 the ask keeps one arity and 1206's file needs no overload guard.
--                wh_origin_version_unaskable   (new) the origins held events wait on a version for that are not in
--                                 p_origins: the fill names each once.
--
--              The other defect of #3084 (a batch of only versioned rows ended the pass) is the caller's: it now goes on
--              to the next batch.
--
--              Cost: none added to the ask; the new read probes one lane index per walk row, once per fill cycle.
--
--              Rolling deploys: 1206's wh_origin_version_ask stays as it is; an instance of an earlier release calls it
--              and asks as before.
--
-- Reversal: reversible (the down file drops the two new functions)
-- Dependencies: 1204, 1206 (the origin-version walk)
-- Objects: wh_origin_version_ask_among, wh_origin_version_unaskable
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_ask_among');
-- ── wh_origin_version_ask_among: 1206's wh_origin_version_ask, copied whole, asking only the origins the caller can send to ──
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_NamesTheReceivedEventsThatHoldASequenceAndNoVersion_InTheOriginsOrder_AndAdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_WhileRuleOneIsInForce_AsksNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_TakesTheOriginAskedLongestAgo_AndReadsNoMoreThanItsBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_WithNothingAfterAnyWalksPosition_WritesNoWalk_UntilANewlyReceivedEventIsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Ask_PassesAnOriginWithNothingAfterItsPosition_SoAnotherOriginsNewEventIsAskedAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:StreamVersions_AnOriginWithNoRequestTopic_IsNotCountedAsAskedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_version_ask_among(
  p_batch_size INTEGER,
  p_max_read INTEGER,
  p_now TIMESTAMPTZ,
  p_origins UUID[]
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], rows_read INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after BIGINT;
  v_ids UUID[];
  v_read INTEGER;
  v_last BIGINT;
BEGIN
  -- Rule 1 orders nothing by a filled version, and nothing changes before every instance has reached rule 2.
  IF NOT __SCHEMA__._wh_stream_order_version_first() THEN
    RETURN;
  END IF;

  -- Every origin events are held from, one probe of the lane index per origin (a skip scan).
  INSERT INTO __SCHEMA__.wh_origin_version_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_sequence INTO v_origin, v_after
  FROM __SCHEMA__.wh_origin_version_walk w
  -- An origin that answered no versions (an earlier release) is asked again only once its wait has passed.
  WHERE (w.next_ask_at IS NULL OR w.next_ask_at <= p_now)
    -- 1317 (#3084): only an origin the caller can send to; one it cannot ask is never counted as asked. NULL (the call of a
    -- release before 1317) is every origin, as before.
    AND (p_origins IS NULL OR w.origin_service_id = ANY(p_origins))
    -- 1206: only an origin with a row after its walk's position, one probe of its lane index. An origin with none is
    -- passed and its walk is not written, so an idle walk writes nothing and never holds the turn of one with work.
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                WHERE es.origin_service_id = w.origin_service_id
                  AND es.origin_commit_sequence > w.after_sequence)
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  -- Up to v_bound rows after the walk's position, in the origin's order; the batch consumes every row up to its
  -- v_batch-th one without a version, so a run of versioned rows never spends a request.
  WITH r AS (
    SELECT es.event_id, es.origin_commit_sequence AS seq, es.origin_stream_version IS NULL AS unversioned
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id = v_origin
      AND es.origin_commit_sequence > v_after
    ORDER BY es.origin_commit_sequence
    LIMIT v_bound
  ),
  numbered AS (
    SELECT r.*, count(*) FILTER (WHERE r.unversioned) OVER (ORDER BY r.seq) AS asked_so_far
    FROM r
  )
  SELECT array_agg(n.event_id ORDER BY n.seq) FILTER (WHERE n.unversioned), count(*)::int, max(n.seq)
    INTO v_ids, v_read, v_last
  FROM numbered n
  WHERE n.asked_so_far < v_batch OR (n.asked_so_far = v_batch AND n.unversioned);

  UPDATE __SCHEMA__.wh_origin_version_walk w
  SET after_sequence = COALESCE(v_last, w.after_sequence),
      asked = w.asked + COALESCE(cardinality(v_ids), 0),
      updated_at = p_now
  WHERE w.origin_service_id = v_origin;

  RETURN QUERY SELECT v_origin, COALESCE(v_ids, ARRAY[]::UUID[]), COALESCE(v_read, 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_version_ask_among(INTEGER, INTEGER, TIMESTAMPTZ, UUID[]) IS
  '1317 (#3084): 1206''s wh_origin_version_ask for only the origins in p_origins (every origin when NULL). Issue #2994: takes the origin asked longest ago and returns the next p_batch_size of its received events that hold a '
  'commit sequence and no origin stream version, after its walk''s position, reading at most p_max_read rows; advances '
  'the walk past every row it consumed. Nothing while stream order rule 1 is in force. 1206: takes only an origin with a '
  'row after its walk''s position, so an ask with nothing to read writes nothing. Called by the origin-position-fill '
  'maintenance step.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_version_unaskable');
-- <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:StreamVersions_AnOriginWithNoRequestTopic_IsNotCountedAsAskedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_version_unaskable(p_origins UUID[])
RETURNS TABLE(origin_service_id UUID) AS $$
  SELECT w.origin_service_id
  FROM __SCHEMA__.wh_origin_version_walk w
  WHERE NOT (w.origin_service_id = ANY(COALESCE(p_origins, ARRAY[]::UUID[])))
    AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                WHERE es.origin_service_id = w.origin_service_id
                  AND es.origin_commit_sequence > w.after_sequence
                  AND es.origin_stream_version IS NULL)
  ORDER BY w.origin_service_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_version_unaskable(UUID[]) IS
  '1317 (#3084): the origins the version walk holds events without a version from that are not in p_origins, the origins the caller can send to. The fill names each once.';
