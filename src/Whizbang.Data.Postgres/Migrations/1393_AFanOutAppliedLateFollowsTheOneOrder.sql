-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1393_AFanOutAppliedLateFollowsTheOneOrder.sql
-- Date: 2026-12-16
-- Description: Whether an applied fan-out follows one the collective sink applies late is read from the one order of a
--              received stream (#3132, from the #3135 audit).
--
--              wh_rewind_fan_out_rows_applied_late compared the late event with each applied fan-out alone: by origin
--              position, then origin stream version, then id. The replay places an event without a position before the
--              first of its origin's positioned events whose running maximum passes it, which can be an event before
--              either of the two, so a pair cannot see it: an applied fan-out the replay folds after the late one was read
--              as before it, and the rows were rewound from too late a point, or not at all.
--
--                wh_rewind_fan_out_rows_applied_late   (last word 1205, copied whole) the delta: an applied fan-out follows
--                                 the late one when wh_received_stream_order (1391) puts it after the late one in the key
--                                 stream's events of p_event_types, the read the rows' replay folds and orders
--                                 (CollectiveReplayApplier.InterleaveFanOutsAsync, ReplayEventOrder); the pairwise CASE and
--                                 the origin position variables it compared are gone
--
--              Cost: one read of the key stream's events of the fan-out's types (the pairwise test read its origin's
--              events of those types), ordered in memory. Not on the claim or drain path.
--
--              Rolling deploys: the name and arguments are unchanged.
--
--              Number 1393: reserved for this change (#3132).
--
-- Reversal: reversible (the down file restores 1205's definition)
-- Dependencies: 1205 (wh_rewind_fan_out_rows_applied_late), 1391 (wh_received_stream_order), 1200 (_wh_stream_order_version_first)
-- Objects: wh_rewind_fan_out_rows_applied_late (last word 1205)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_rewind_fan_out_rows_applied_late');
-- <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
-- <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:ARowPastTheFanOut_IsRewoundFromItsFirstEventAfterIt_AndNoOtherRowIsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:AnUnstampedFanOut_RewindsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:AFanOutReceivedBeforeOneItFollows_RewindsTheRowsThatTookBoth_FromTheirLastEventBeforeItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:OnlyAnAppliedFanOutOfTheTypesFromTheSameProducerThatFollowsIt_RewindsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_TheSinkAppliesAnOlderRenameAfterTheOrdersNewerEvent_RewindsTheOrder_AsReplayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_ARenameReceivedOutOfItsProducersOrder_RewindsTheOrder_AsReplayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/FanOutReplayIntegrationTests.Interleaving.cs:Live_RenamesReceivedInTheirProducersOrder_RewindNothing_AsReplayAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.cs:UnderRuleTwo_AFanOutStampedAfterTheOneItPrecedes_IsOrderedByItsOriginVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.OneOrder.cs:AnUnpositionedFanOutAppliedLate_IsFollowedByEveryFanOutTheReplayPutsAfterIt_SoTheRowRewindsFromBeforeTheEarliestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutLateApplyRewindSqlTests.OneOrder.cs:OverGeneratedKeyStreams_TheRowIsRewoundFromBeforeTheEarliestFanOutTheReplayFoldsAfterTheLateOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rewind_fan_out_rows_applied_late(
  p_table TEXT,
  p_key_column TEXT,
  p_perspective_name TEXT,
  p_key_stream_id UUID,
  p_tenant TEXT,
  p_event_id UUID,
  p_now TIMESTAMPTZ,
  p_event_types TEXT[]
) RETURNS INTEGER AS $$
DECLARE
  v_sequence BIGINT;
  v_origin UUID;
  v_rows UUID[];
  v_triggers UUID[];
  v_flagged INTEGER := 0;
  v_followed_at BIGINT;
BEGIN
  SELECT es.commit_sequence, es.origin_service_id
  INTO v_sequence, v_origin
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = p_event_id;
  -- An event with no commit position cannot be compared with a row's own events; the sink stamps none it applies.
  IF v_sequence IS NULL THEN
    RETURN 0;
  END IF;

  EXECUTE format(
    'SELECT array_agg(r.id ORDER BY r.id), array_agg(t.event_id ORDER BY r.id)
     FROM __SCHEMA__.%I r
     CROSS JOIN LATERAL (
       SELECT es.event_id
       FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = r.id AND es.commit_sequence > $3
       ORDER BY es.version
       LIMIT 1
     ) t
     WHERE r.%I = $1 AND r.scope ->> ''t'' = $2 AND (r.metadata ->> ''CommitSequence'')::bigint > $3',
    p_table, p_key_column)
  INTO v_rows, v_triggers
  USING p_key_stream_id, p_tenant, v_sequence;
  IF v_rows IS NOT NULL THEN
    v_flagged := __SCHEMA__._wh_rewind_perspectives_from(
      v_rows, array_fill(p_perspective_name, ARRAY[cardinality(v_rows)]), v_triggers, p_now);
  END IF;

  -- #2651: only a received event has a producer's order to be out of.
  IF v_origin IS NULL THEN
    RETURN v_flagged;
  END IF;

  -- The earliest fan-out the sink already applied to the key's rows that follows this one in the producer's order.
  -- 1393 (#3132): the order is the one order (wh_received_stream_order) of the key stream's events of p_event_types, the
  -- read its rows' replay folds (CollectiveReplayApplier.InterleaveFanOutsAsync reads those types and orders them by
  -- ReplayEventOrder). Never a comparison of the two events alone: an event without a position goes before the first of
  -- its origin's positioned events whose running maximum passes it, which can be an event before either of them.
  WITH replay AS MATERIALIZED (
    SELECT o.event_id, o.ordered_version
    FROM __SCHEMA__.wh_received_stream_order(p_key_stream_id, __SCHEMA__._wh_stream_order_version_first(), p_event_types) o
  )
  SELECT min(es.commit_sequence) INTO v_followed_at
  FROM replay f
  JOIN __SCHEMA__.wh_event_store es ON es.event_id = f.event_id AND es.stream_id = p_key_stream_id
  WHERE es.origin_service_id = v_origin
    AND es.commit_sequence < v_sequence
    AND es.scope ->> 't' = p_tenant
    AND f.ordered_version > (SELECT me.ordered_version FROM replay me WHERE me.event_id = p_event_id)
    -- Applied: its sink row is no longer pending. One still pending lands after this one, in the producer's order.
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.stream_id = es.stream_id
        AND pe.perspective_name = '__collective__'
        AND pe.event_id = es.event_id
        AND pe.processed_at IS NULL);
  IF v_followed_at IS NULL THEN
    RETURN v_flagged;
  END IF;

  -- Each row the event reaches that had an own event before the fan-out it follows, from the last such event.
  EXECUTE format(
    'SELECT array_agg(r.id ORDER BY r.id), array_agg(t.event_id ORDER BY r.id)
     FROM __SCHEMA__.%I r
     CROSS JOIN LATERAL (
       SELECT es.event_id
       FROM __SCHEMA__.wh_event_store es
       WHERE es.stream_id = r.id AND es.commit_sequence < $3
       ORDER BY es.version DESC
       LIMIT 1
     ) t
     WHERE r.%I = $1 AND r.scope ->> ''t'' = $2',
    p_table, p_key_column)
  INTO v_rows, v_triggers
  USING p_key_stream_id, p_tenant, v_followed_at;
  IF v_rows IS NULL THEN
    RETURN v_flagged;
  END IF;

  RETURN v_flagged + __SCHEMA__._wh_rewind_perspectives_from(
    v_rows, array_fill(p_perspective_name, ARRAY[cardinality(v_rows)]), v_triggers, p_now);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_rewind_fan_out_rows_applied_late(TEXT, TEXT, TEXT, UUID, TEXT, UUID, TIMESTAMPTZ, TEXT[]) IS
'790 (#2622, #2651): after the collective sink applies a fan-out event to the rows of p_table whose p_key_column holds p_key_stream_id in p_tenant, rewinds each whose last folded own event (metadata CommitSequence) was committed after the event, from its first own event committed after it; and, for a received event, when an applied fan-out of p_event_types on the stream from the same producer was committed before it but follows it in the producer''s order, rewinds each row the event reaches from its last own event committed before the earliest such fan-out. Returns the rows newly flagged; 0 for an event with no commit sequence.'
  ' 915 (#2800): two fan-outs without origin positions are ordered by the producer''s stream versions when both carry one. 1205 (#2994): under stream order rule 2 two versioned fan-outs are ordered by their origin stream versions before their commit sequences.'
  ' 1393 (#3132): whether an applied fan-out follows this one is read from the one order (wh_received_stream_order) of the key stream''s events of p_event_types, the read the rows'' replay folds.';
