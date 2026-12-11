-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1205_AFanOutsProducerOrderFollowsTheStreamOrderRuleInForce.sql
-- Date: 2026-12-09
-- Description: Whether a fan-out the sink applied follows another in its producer's order is judged by the stream order
--              rule in force (#2994).
--
--              wh_rewind_fan_out_rows_applied_late (915) asks, for a fan-out the sink applies late, whether a fan-out of
--              the same producer that follows it in the producer's order was already applied to the key's rows. It
--              compared two fan-outs by their origin commit sequences first. Under rule 2 (1200) two events of one origin
--              that both carry an origin stream version are ordered by it, so a key stream whose commit sequences were
--              stamped out of its version order is judged as the replay folds it.
--
--              * wh_rewind_fan_out_rows_applied_late: 915's definition copied whole, with the delta: under rule 2 the
--                version comparison comes first. Under rule 1 it is 915's, unchanged.
--
--              Cost: one primary-key probe of wh_settings per call, as an init plan of the statement that reads the
--              applied fan-outs. Not on the receive, claim or drain path.
--
--              Number 1205: the sixth of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: reversible (the down file restores 915's definition)
-- Dependencies: 915 (wh_rewind_fan_out_rows_applied_late), 1200 (_wh_stream_order_version_first)
-- Objects: wh_rewind_fan_out_rows_applied_late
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
  v_origin_sequence BIGINT;
  v_origin_version BIGINT;   -- 915 (#2800)
  v_rows UUID[];
  v_triggers UUID[];
  v_flagged INTEGER := 0;
  v_followed_at BIGINT;
BEGIN
  SELECT es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.origin_stream_version
  INTO v_sequence, v_origin, v_origin_sequence, v_origin_version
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
  SELECT min(es.commit_sequence) INTO v_followed_at
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_key_stream_id
    AND es.origin_service_id = v_origin
    AND es.commit_sequence < v_sequence
    AND es.event_type = ANY(p_event_types)
    AND es.scope ->> 't' = p_tenant
    -- The producer's order, as ReplayEventOrder deals one origin's events: by origin position when both carry one, by
    -- id otherwise (an event that lost its position is placed among the positioned ones by the id the producer minted).
    AND CASE
          -- 1205 (#2994): under stream order rule 2 two versioned events are ordered by their versions before anything
          -- else, whatever their commit sequences say.
          WHEN __SCHEMA__._wh_stream_order_version_first()
               AND es.origin_stream_version IS NOT NULL AND v_origin_version IS NOT NULL
            THEN (es.origin_stream_version, es.event_id) > (v_origin_version, p_event_id)
          WHEN COALESCE(es.origin_commit_sequence, 0) > 0 AND COALESCE(v_origin_sequence, 0) > 0
            THEN (es.origin_commit_sequence, es.event_id) > (v_origin_sequence, p_event_id)
          -- 915 (#2800): then by the producer's stream versions when both carry one; the id only where neither does.
          WHEN es.origin_stream_version IS NOT NULL AND v_origin_version IS NOT NULL
            THEN es.origin_stream_version > v_origin_version
          ELSE es.event_id > p_event_id
        END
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
  ' 915 (#2800): two fan-outs without origin positions are ordered by the producer''s stream versions when both carry one. 1205 (#2994): under stream order rule 2 two versioned fan-outs are ordered by their origin stream versions before their commit sequences.';
