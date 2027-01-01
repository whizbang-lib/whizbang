-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1202_AnEventAfterTheCursorIsJudgedByTheStreamOrderRuleInForce.sql (#2994): restores 1052's
-- _wh_follows_origin_marks, which reads no stream order rule.
-- Objects: _wh_follows_origin_marks

SELECT __SCHEMA__.drop_all_overloads('_wh_follows_origin_marks');

-- <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheFollowsRule_AgreesWithTheReplay_ForEveryPendingEventOfTheCursorsOriginAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.FollowsOriginOrder.cs:TheFollowsRule_IsFalse_ForALocalEvent_AndForAnAppliedEventAsync</tests>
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
$$ LANGUAGE sql IMMUTABLE PARALLEL SAFE;


COMMENT ON FUNCTION __SCHEMA__._wh_follows_origin_marks(UUID, BIGINT, BIGINT, UUID, UUID, BIGINT, UUID, UUID, UUID, JSONB) IS
'1052 (#2933): whether an event comes after every applied event of its origin, from a cursor''s complete origin marks by '
'the replay''s rule, answering true only where the marks prove it; false for a local event and for the event once applied.';
