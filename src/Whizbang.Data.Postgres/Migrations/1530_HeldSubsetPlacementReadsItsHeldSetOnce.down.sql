-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1530_HeldSubsetPlacementReadsItsHeldSetOnce.sql (#3220): restores 1485's
-- wh_verified_placement_place_subset verbatim. Placements made while 1530 was in place stay.
-- Objects: wh_verified_placement_place_subset

SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset');
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AllButOneHeldEvent_IsPlacedByTheOneItLeavesOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_NoSubsetTheDifferenceNames_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_ADigestMatchOfAnotherSize_IsRejected_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_OverCap_PlacesUnambiguousTotalOrChronologicalPrefix_By128BitDigestProofAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.cs:ASealHeldInsideASealedEpoch_WithHeldEventsSpreadAcrossEpochsAndOverSubsetCap_PlacesThemAndAdvancesTheSealAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_place_subset(
  p_origin           UUID,
  p_since            BIGINT,
  p_until            BIGINT,
  p_tenants          TEXT[],
  p_types            TEXT[],
  p_lo               BIGINT[],
  p_hi               BIGINT[],
  p_counts           INTEGER[],
  p_unknown_answers  INTEGER,
  p_settle_seconds   INTEGER,
  p_max_candidates   INTEGER,
  p_max_combinations INTEGER,
  p_now              TIMESTAMPTZ
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, outcome TEXT, placed INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_reason CONSTANT TEXT :=
    'held without its origin''s position, which the origin answered unknown to the bound: the one subset of the bucket''s '
    'held events whose size and digest are the epoch''s difference, and the epoch''s fold here with it placed equals the '
    'origin''s digest of the epoch (#3071, #3075)';
  v_width         BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled       TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
  v_one           BOOLEAN := p_since >= 0 AND p_since = __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_since, v_width), v_width) AND p_until = p_since + v_width;
  v_bucket        RECORD;
  v_ids           UUID[];
  v_los           BIGINT[];
  v_his           BIGINT[];
  v_mine_lo       BIGINT;
  v_mine_hi       BIGINT;
  v_mine_n        INTEGER;
  v_deficit       INTEGER;
  v_target_lo     BIGINT;
  v_target_hi     BIGINT;
  v_outcome       TEXT;
  v_picks         INTEGER[];
  v_placed        INTEGER;
  v_total_n       INTEGER;
  v_total_lo      BIGINT;
  v_total_hi      BIGINT;
  v_match_streams UUID[];
  v_oldest_ids    UUID[];
  v_oldest_lo     BIGINT;
  v_oldest_hi     BIGINT;
  v_oldest_n      INTEGER;
  v_newest_ids    UUID[];
  v_newest_lo     BIGINT;
  v_newest_hi     BIGINT;
  v_newest_n      INTEGER;
  v_oldest_ok     BOOLEAN;
  v_newest_ok     BOOLEAN;
BEGIN
  FOR v_bucket IN
    SELECT COALESCE(m.te, '') AS te, m.ty, m.lo, m.hi, m.n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
  LOOP
    v_placed := 0;
    v_ids := ARRAY[]::UUID[];
    IF NOT v_one THEN
      v_outcome := 'not-one-epoch';
    ELSE
      SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
      INTO v_mine_lo, v_mine_hi, v_mine_n
      FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_bucket.ty], p_since, p_until, p_now, p_settle_seconds) w
      WHERE w.tenant = v_bucket.te AND w.event_type = v_bucket.ty;

      SELECT COALESCE(array_agg(x.event_id ORDER BY x.event_id), ARRAY[]::UUID[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.event_id, 0) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.event_id, 1) ORDER BY x.event_id), ARRAY[]::BIGINT[])
      INTO v_ids, v_los, v_his
      FROM (
        SELECT es.event_id
        FROM __SCHEMA__.wh_event_store es
        JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
        WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
          AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
          AND __DIGEST_ELIGIBLE_V2__(es)
          AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
          AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
          AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
        ORDER BY es.event_id
        LIMIT GREATEST(p_max_candidates, 0) + 1
      ) x;

      v_deficit := v_bucket.n - v_mine_n;
      IF v_deficit <= 0 THEN
        v_outcome := 'no-deficit';
      ELSE
        v_target_lo := v_bucket.lo # v_mine_lo;
        v_target_hi := v_bucket.hi # v_mine_hi;
        IF cardinality(v_ids) > p_max_candidates THEN
          v_outcome := 'candidates-over-cap';
        ELSE
          SELECT r.outcome, r.picks INTO v_outcome, v_picks
          FROM __SCHEMA__._wh_held_subset_match(v_los, v_his, v_target_lo, v_target_hi, v_deficit, p_max_combinations) r;
          IF v_outcome = 'none' THEN
            v_outcome := 'no-match';
          ELSIF v_outcome = 'one' THEN
            v_outcome := 'placed';
            v_ids := ARRAY(SELECT v_ids[p] FROM unnest(v_picks) AS p);
          END IF;
        END IF;

        -- 1476 (#3201): when combinatorial search is past a cap, test deterministic 128-bit digest-verified subsets in O(N).
        IF v_outcome IN ('candidates-over-cap', 'subset-size-over-cap', 'combinations-over-cap') THEN
          SELECT COUNT(*)::int,
                 COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), 0),
                 COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)), 0)
          INTO v_total_n, v_total_lo, v_total_hi
          FROM __SCHEMA__.wh_event_store es
          JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
          WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
            AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
            AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
            AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
            AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);

          IF v_total_n = v_deficit AND v_total_lo = v_target_lo AND v_total_hi = v_target_hi THEN
            SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[])
            INTO v_ids
            FROM __SCHEMA__.wh_event_store es
            JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
            WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
              AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
              AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
              AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
              AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
            v_outcome := 'placed';
          ELSE
            SELECT COALESCE(array_agg(s.stream_id ORDER BY s.stream_id), ARRAY[]::UUID[])
            INTO v_match_streams
            FROM (
              SELECT es.stream_id
              FROM __SCHEMA__.wh_event_store es
              JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
              WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
              GROUP BY es.stream_id
              HAVING COUNT(*) >= 2 AND COUNT(*) = v_deficit
                 AND bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)) = v_target_lo
                 AND bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)) = v_target_hi
            ) s;

            IF cardinality(v_match_streams) = 1 THEN
              SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[])
              INTO v_ids
              FROM __SCHEMA__.wh_event_store es
              JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
              WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                AND es.stream_id = v_match_streams[1]
                AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
              v_outcome := 'placed';
            ELSE
              SELECT COALESCE(array_agg(o.event_id ORDER BY o.event_id), ARRAY[]::UUID[]),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(o.event_id, 0)), 0),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(o.event_id, 1)), 0),
                     COUNT(*)::int
              INTO v_oldest_ids, v_oldest_lo, v_oldest_hi, v_oldest_n
              FROM (
                SELECT es.event_id
                FROM __SCHEMA__.wh_event_store es
                JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
                WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                  AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                  AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                  AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                  AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
                ORDER BY es.created_at ASC, es.event_id ASC
                LIMIT v_deficit
              ) o;

              SELECT COALESCE(array_agg(n.event_id ORDER BY n.event_id), ARRAY[]::UUID[]),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(n.event_id, 0)), 0),
                     COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(n.event_id, 1)), 0),
                     COUNT(*)::int
              INTO v_newest_ids, v_newest_lo, v_newest_hi, v_newest_n
              FROM (
                SELECT es.event_id
                FROM __SCHEMA__.wh_event_store es
                JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
                WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
                  AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
                  AND __DIGEST_ELIGIBLE_V2__(es) AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
                  AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
                  AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
                ORDER BY es.created_at DESC, es.event_id DESC
                LIMIT v_deficit
              ) n;

              v_oldest_ok := v_oldest_n = v_deficit AND v_oldest_lo = v_target_lo AND v_oldest_hi = v_target_hi;
              v_newest_ok := v_newest_n = v_deficit AND v_newest_lo = v_target_lo AND v_newest_hi = v_target_hi;
              IF v_oldest_ok AND (NOT v_newest_ok OR v_oldest_ids = v_newest_ids) THEN
                v_ids := v_oldest_ids;
                v_outcome := 'placed';
              ELSIF v_newest_ok AND NOT v_oldest_ok THEN
                v_ids := v_newest_ids;
                v_outcome := 'placed';
              END IF;
            END IF;
          END IF;
        END IF;
      END IF;
    END IF;

    IF v_outcome = 'placed' THEN
      WITH done AS (
        INSERT INTO __SCHEMA__.wh_verified_placements
          (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
        SELECT es.event_id, p_origin, es.stream_id, COALESCE(es.scope ->> 't', ''), es.event_type, __SCHEMA__.wh_epoch_of(p_since, v_width), v_width,
               es.created_at, c_reason, p_now
        FROM __SCHEMA__.wh_event_store es
        WHERE es.event_id = ANY(v_ids)
        ORDER BY es.event_id
        ON CONFLICT (event_id) DO NOTHING
        RETURNING event_id, scope_tenant, event_type
      ),
      left_held AS (
        INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
          (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
        SELECT p_origin, d.scope_tenant, d.event_type, __SCHEMA__._wh_digest_lane(d.event_id, 0),
               __SCHEMA__._wh_digest_lane(d.event_id, 1), -1
        FROM done d
        RETURNING 1
      )
      SELECT COUNT(*)::int INTO v_placed FROM left_held;
      IF v_placed > 0 THEN
        PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[p_since]);
      END IF;
    END IF;

    IF v_one THEN
      INSERT INTO __SCHEMA__.wh_verified_placement_subset_outcomes AS o
        (origin_service_id, scope_tenant, event_type, epoch_id, outcome, candidates, recorded_at)
      VALUES (p_origin, v_bucket.te, v_bucket.ty, __SCHEMA__.wh_epoch_of(p_since, v_width), v_outcome, COALESCE(cardinality(v_ids), 0), p_now)
      ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
        outcome = EXCLUDED.outcome, candidates = EXCLUDED.candidates, recorded_at = EXCLUDED.recorded_at;
    END IF;

    scope_tenant := v_bucket.te;
    event_type := v_bucket.ty;
    outcome := v_outcome;
    placed := v_placed;
    RETURN NEXT;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_subset(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, INTEGER, INTEGER, TIMESTAMPTZ) IS
'1476 (#3201), #3195: held-subset placement with deterministic O(N) 128-bit digest-verified checks using wh_unsettled_from and wh_arrived_unsettled.';

