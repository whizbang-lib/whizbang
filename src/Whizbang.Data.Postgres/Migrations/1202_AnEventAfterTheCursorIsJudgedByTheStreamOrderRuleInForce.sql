-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1202_AnEventAfterTheCursorIsJudgedByTheStreamOrderRuleInForce.sql
-- Date: 2026-12-09
-- Description: Whether a pending event comes after everything a cursor applied of its origin is judged by the stream
--              order rule in force (#2994).
--
--              _wh_follows_origin_marks (1052, #2933) answers, from a cursor's origin marks, whether an event stored
--              below the cursor comes after every applied event of its origin, so the perspective claim's fetch and the
--              completions apply it without a rewind. Under rule 1 it placed a positioned event by its commit sequence.
--              Under rule 2 (1200) two versioned events are ordered by their versions alone, so:
--
--                a versioned event       follows when no applied version is at or after its own and, for the applied
--                                        events without a version, either there are none or its position is above every
--                                        applied position and no applied unpositioned id sorts above its own
--                an event without one    never: it is placed against the origin's versioned events by all of them,
--                                        applied or not, and one the cursor has not applied can sit between it and an
--                                        applied event without a version; the marks hold neither, so the rewind
--                                        decides, as before 1052. Events of this release's producers all carry a
--                                        version, so this is history and producers of an earlier release only
--                under rule 1            1052's rule, unchanged
--
--              It stays sound: it answers true only where the replay (ReplayEventOrder, rule 2) places the event after
--              every applied event of its origin whatever is not applied yet; where the marks cannot tell, it answers
--              false and the caller keeps the rewind, which is correct, only not needed.
--
--              * _wh_follows_origin_marks: 1052's definition copied whole with the delta. Its signature is unchanged, so
--                complete_perspective_cursor_work, update_perspective_cursors and get_stream_events_with_origin_order
--                call it as they do. It reads the switch, so it is STABLE where it was IMMUTABLE; it is still one
--                expression, which the planner inlines into the calling statement, and the switch is then one
--                primary-key probe per statement, not per row.
--
--              The perspective claim itself orders a stream's queued work by the stream version each row carries (922,
--              923), which is the version the receive chain stored the event at (1201) and the re-sequence keeps (1203):
--              its indexes and its query are unchanged, and it gains no read and no write.
--
--              Number 1202: the third of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: reversible (the down file restores 1052's definition)
-- Dependencies: 1052 (_wh_follows_origin_marks), 1200 (_wh_stream_order_version_first), 913 (the version marks)
-- Objects: _wh_follows_origin_marks
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_follows_origin_marks');

-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheFollowsRule_AgreesWithTheReplay_ForEveryPendingEventOfTheCursorsOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheFollowsRule_IsFalse_ForALocalEvent_AndForAnAppliedEventAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.VersionFirst.cs:TheFollowsRule_UnderRuleTwo_AgreesWithTheReplay_ForEveryPendingEventOfTheCursorsOriginAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_follows_origin_marks(
  p_origin UUID,
  p_position BIGINT,
  p_origin_version BIGINT,
  p_event_id UUID,
  p_mark_origin UUID,
  p_mark_position BIGINT,
  p_mark_id UUID,
  p_mark_unpositioned_id UUID,
  p_mark_positioned_id UUID,
  p_mark_other_origins JSONB
) RETURNS BOOLEAN AS $$
  -- The origin's marks: the fixed columns for the stream's first origin, its entry in the map for any other; the version
  -- mark (w) is in the map for every origin (913).
  SELECT CASE
    WHEN p_origin IS NULL THEN FALSE
    -- 1202 (#2994), rule 2, a versioned event: it comes after every applied versioned event when no applied version is at
    -- or after its own, and after the applied events without a version when either there are none (a version mark, no
    -- applied positioned event without a version, no applied unpositioned event) or it carries a position above every
    -- applied one and no applied unpositioned id sorts above its own: an event without a version goes before the first
    -- versioned event with a higher position, or id, and this event is such a one.
    WHEN __SCHEMA__._wh_stream_order_version_first() AND p_origin_version IS NOT NULL THEN
      NOT COALESCE((p_mark_other_origins -> (p_origin::TEXT) ->> 'w')::BIGINT >= p_origin_version, FALSE)
      AND (
        ((p_mark_other_origins -> (p_origin::TEXT) ->> 'w') IS NOT NULL
          AND (p_mark_other_origins -> (p_origin::TEXT) ->> 'r') IS NULL
          AND CASE WHEN p_mark_origin = p_origin THEN p_mark_unpositioned_id
                   ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'u')::UUID END IS NULL)
        OR (p_position IS NOT NULL
          AND NOT COALESCE(CASE WHEN p_mark_origin = p_origin THEN p_mark_position
                                ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'p')::BIGINT END >= p_position, FALSE)
          AND NOT COALESCE(CASE WHEN p_mark_origin = p_origin THEN p_mark_unpositioned_id
                                ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'u')::UUID END > p_event_id, FALSE)))
    -- 1202 (#2994), rule 2, an event without a version: never. It is placed against the origin's versioned events by
    -- every one of them, applied or not, and a versioned event the cursor has not applied can sit between it and an
    -- applied event without a version; the marks hold neither. The rewind decides, as it did before 1052.
    WHEN __SCHEMA__._wh_stream_order_version_first() THEN FALSE
    WHEN p_position IS NULL THEN
      p_origin_version IS NULL
      AND (p_mark_other_origins -> (p_origin::TEXT) ->> 'w') IS NULL
      AND CASE WHEN p_mark_origin = p_origin THEN p_mark_position
               ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'p')::BIGINT END IS NULL
      AND NOT COALESCE(CASE WHEN p_mark_origin = p_origin THEN p_mark_id
                            ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'i')::UUID END >= p_event_id, FALSE)
    ELSE NOT (
      COALESCE(CASE WHEN p_mark_origin = p_origin THEN p_mark_position
                    ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'p')::BIGINT END >= p_position, FALSE)
      OR COALESCE((p_mark_other_origins -> (p_origin::TEXT) ->> 'w')::BIGINT >= p_origin_version, FALSE)
      OR COALESCE(
           CASE WHEN p_mark_origin = p_origin THEN p_mark_unpositioned_id
                ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'u')::UUID END > p_event_id
           AND (CASE WHEN p_mark_origin = p_origin THEN p_mark_unpositioned_id
                     ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'u')::UUID END
                  > CASE WHEN p_mark_origin = p_origin THEN p_mark_positioned_id
                         ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'q')::UUID END
                OR CASE WHEN p_mark_origin = p_origin THEN p_mark_positioned_id
                        ELSE (p_mark_other_origins -> (p_origin::TEXT) ->> 'q')::UUID END IS NULL
                OR (p_mark_other_origins -> (p_origin::TEXT) ->> 'w') IS NOT NULL), FALSE))
  END
$$ LANGUAGE sql STABLE PARALLEL SAFE;


COMMENT ON FUNCTION __SCHEMA__._wh_follows_origin_marks(UUID, BIGINT, BIGINT, UUID, UUID, BIGINT, UUID, UUID, UUID, JSONB) IS
'1052 (#2933): whether an event comes after every applied event of its origin, from a cursor''s complete origin marks by '
'the replay''s rule, answering true only where the marks prove it; false for a local event and for the event once applied. 1202 (#2994): under stream order rule 2 a versioned event is judged by the applied versions, and by the applied positions only against applied events without a version.';
