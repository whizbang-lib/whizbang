-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1545_AParkedWalksWakeCheckIsCostedAsOneCall.sql (#3217): restores 1211's SQL helper, which the
-- planner inlines into the position walk's walk-row scan again.
-- Objects: _wh_origin_held_fingerprint
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- <docs>resilience/stream-integrity#a-walk-with-nothing-to-ask-parks</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_ALapThatAsksNothing_ParksTheWalk_WhichWritesNothingUntilANewlyHeldEventWakesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AnOriginWithNothingLeftHeld_ParksItsWalk_AndALaterHeldEventWakesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_held_fingerprint(p_origin UUID)
RETURNS TABLE(lo BIGINT, hi BIGINT, n BIGINT) AS $$
  SELECT COALESCE(bit_xor(x.lo), 0), COALESCE(bit_xor(x.hi), 0), COALESCE(sum(x.n), 0)::bigint
  FROM (
    SELECT t.digest_lo AS lo, t.digest_hi AS hi, t.event_count AS n
    FROM __SCHEMA__.wh_unsequenced_digest_totals t WHERE t.origin_service_id = p_origin
    UNION ALL
    SELECT c.digest_lo, c.digest_hi, c.event_count::bigint
    FROM __SCHEMA__.wh_unsequenced_digest_changes c WHERE c.origin_service_id = p_origin
    UNION ALL
    SELECT __SCHEMA__._wh_digest_lane(u.event_id, 0), __SCHEMA__._wh_digest_lane(u.event_id, 1), 1::bigint
    FROM __SCHEMA__.wh_unplaced_carried_events u WHERE u.origin_service_id = p_origin AND u.placed_position IS NULL
  ) x;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_held_fingerprint(UUID) IS
'1211 (#3029): an origin''s held set as one value: the XOR of the digest lanes of the counted events held from it without a position and their count, from the held totals, their pending changes and the unplaced carried events. A parked position walk wakes when it changes.';
