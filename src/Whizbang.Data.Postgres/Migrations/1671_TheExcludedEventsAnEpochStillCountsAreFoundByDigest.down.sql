-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1671_TheExcludedEventsAnEpochStillCountsAreFoundByDigest.sql (#3321): restores 1574's
-- wh_verified_placement_place_subset_within verbatim, and drops wh_verified_placement_search_subset,
-- wh_integrity_exclusion_unknown_buckets,
-- idx_integrity_exclusions_unknown and the outcome table's excluded column. A mark proven counted stays so; 1670's down file
-- returns it to unknown.
-- Objects: wh_verified_placement_subset_outcomes, idx_integrity_exclusions_unknown, wh_verified_placement_search_subset,
--          wh_verified_placement_place_subset_within, wh_integrity_exclusion_unknown_buckets
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_unknown_buckets');
DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_exclusions_unknown;

SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset_within');
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <docs>resilience/stream-integrity#a-carried-event-the-origin-cannot-position-is-placed-by-its-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_CarriedEventsTheOriginCannotPosition_TheOnesTheDifferenceNames_MoveFromEpochMinusOneIntoTheEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_AHeldEventAndACarriedOne_TheDifferenceNamesBoth_AreEachPlacedTheirWayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_CarriedEventsNoSubsetOfTheDeficitsSizeMatches_PlaceNothing_AndEpochMinusOneStaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_TwoCarriedSubsetsShareTheDigest_IsAmbiguous_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_ACarriedEventNotYetAnsweredUnknownToTheBound_IsNoCandidateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_ACarriedEventArrivedInsideTheSettleWindow_IsNoCandidateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_OverTheCap_CarriedEventsAreSearchedByDigest_AndCountAgainstThePairBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.CarriedEvents.cs:ASealHeldByEventsTheConsumerCutUnpositioned_AndTheOriginPurgedWithoutPositions_PlacesThemByDigest_AndReachesTheHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AllButOneHeldEvent_IsPlacedByTheOneItLeavesOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_NoSubsetTheDifferenceNames_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_ADigestMatchOfAnotherSize_IsRejected_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_IsSearchedByDigest_AndPlacesTheOneTheDifferenceNamesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_OverTheCap_TheFewHeldEventsTheDifferenceNames_AreFoundByDigest_AndPlacedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_OverTheCap_NoSubsetOfTheDeficitsSize_PlacesNothing_AndRecordsNoMatchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_OverTheCap_PastTheWorkBound_PlacesNothing_RecordsWhy_AndStatesItAsAHealthFactAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_TheThirteenArgumentCallOfThePreviousRelease_SearchesByDigestWithTheDefaultBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_OverCap_PlacesUnambiguousTotalOrChronologicalPrefix_By128BitDigestProofAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.SubsetOneRead.cs:Subset_OverCap_AnEventResolvedWhileAllHeldEventsAreProven_IsNotPlacedWithoutProofAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.SubsetOneRead.cs:Subset_OverCap_AnEventResolvedWhileTheUniqueStreamIsProven_IsNotPlacedWithoutProofAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.SubsetOneRead.cs:Subset_OverCap_TheOldestPrefixOfAHeldSet_IsPlacedFromTheOneReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.cs:ASealHeldInsideASealedEpoch_WithHeldEventsSpreadAcrossEpochsAndOverSubsetCap_PlacesThemAndAdvancesTheSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.DigestSearch.cs:ASealHeldInsideASealedEpoch_ShortByAFewOfManyHeldEventsOnePerStream_PlacesEachEpochsByDigest_AndReachesTheHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Coordinator_PassesThePairBound_AndReadsEachBucketsCandidatesAndDeficit_NoneOutsideOneEpochAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_place_subset_within(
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
  p_now              TIMESTAMPTZ,
  p_max_pairs        INTEGER
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, outcome TEXT, placed INTEGER, candidates INTEGER, deficit INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_reason CONSTANT TEXT :=
    'held without its origin''s position, which the origin answered unknown to the bound: the one subset of the bucket''s '
    'held events whose size and digest are the epoch''s difference, and the epoch''s fold here with it placed equals the '
    'origin''s digest of the epoch (#3071, #3075)';
  v_width         BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled       TIMESTAMPTZ := __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds);
  v_one           BOOLEAN := p_since >= 0 AND p_since = __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_since, v_width), v_width) AND p_until = p_since + v_width;
  v_cap           INTEGER := GREATEST(p_max_candidates, 0);
  v_bucket        RECORD;
  v_ids           UUID[];
  v_los           BIGINT[];
  v_his           BIGINT[];
  v_held_ids      UUID[];
  v_held_los      BIGINT[];
  v_held_his      BIGINT[];
  v_held_streams  UUID[];
  v_held_ats      TIMESTAMPTZ[];
  v_held_carried  BOOLEAN[];      -- 1574 (#3265): whether each is a carried event rather than a held store row
  v_carried_ids   UUID[];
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
  v_search        TEXT;
  v_candidates    INTEGER;
BEGIN
  FOR v_bucket IN
    SELECT COALESCE(m.te, '') AS te, m.ty, m.lo, m.hi, m.n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
  LOOP
    v_placed := 0;
    v_ids := ARRAY[]::UUID[];
    v_deficit := NULL;
    v_candidates := NULL;
    IF NOT v_one THEN
      v_outcome := 'not-one-epoch';
    ELSE
      SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
      INTO v_mine_lo, v_mine_hi, v_mine_n
      FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_bucket.ty], p_since, p_until, p_now, p_settle_seconds) w
      WHERE w.tenant = v_bucket.te AND w.event_type = v_bucket.ty;

      -- 1530 (#3220): the bucket's held set, read once. Everything below is proven and placed from these arrays only.
      -- 1574 (#3265): with the events carried unplaced, each by the id its digest counts.
      SELECT COALESCE(array_agg(x.event_id ORDER BY x.event_id), ARRAY[]::UUID[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.digest_id, 0) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.digest_id, 1) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
             COALESCE(array_agg(x.stream_id ORDER BY x.event_id), ARRAY[]::UUID[]),
             COALESCE(array_agg(x.created_at ORDER BY x.event_id), ARRAY[]::TIMESTAMPTZ[]),
             COALESCE(array_agg(x.carried ORDER BY x.event_id), ARRAY[]::BOOLEAN[])
      INTO v_held_ids, v_held_los, v_held_his, v_held_streams, v_held_ats, v_held_carried
      FROM (
        SELECT es.event_id, es.event_id AS digest_id, es.stream_id, es.created_at, false AS carried
        FROM __SCHEMA__.wh_event_store es
        JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
        WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
          AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
          AND __DIGEST_ELIGIBLE_V2__(es)
          AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
          AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
          AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
        UNION ALL
        -- 1574 (#3265): the events cut before their position was known, whose removal waits at epoch -1, which the origin
        -- answered unknown to the bound: the same candidates as a held row, by the id their removal counts.
        SELECT c.event_id, c.digest_id, c.stream_id, c.created_at, true
        FROM __SCHEMA__.wh_unplaced_carried_events c
        JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = c.event_id AND u.origin_service_id = p_origin
        WHERE c.origin_service_id = p_origin AND c.placed_position IS NULL
          AND c.scope_tenant = v_bucket.te AND c.event_type = v_bucket.ty
          AND NOT __SCHEMA__.wh_arrived_unsettled(c.created_at, v_settled)
          AND u.answers >= p_unknown_answers
      ) x;

      -- The bounded candidates the search reads: the first p_max_candidates + 1 by id, as 1311 read them.
      v_ids := v_held_ids[1:v_cap + 1];
      v_los := v_held_los[1:v_cap + 1];
      v_his := v_held_his[1:v_cap + 1];

      v_deficit := v_bucket.n - v_mine_n;
      v_candidates := cardinality(v_held_ids);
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

        -- 1560 (#3243): past a cap, the whole held set is searched by digest for the one subset of the deficit's size
        -- whose digest is the difference: hashing, not combinations, bounded by the pairs it reads. Its answer stands
        -- when it searched: one is placed, none or more than one places nothing. Only a subset larger than four either
        -- way, or a search past its bound, falls through to the checks below.
        IF v_outcome IN ('candidates-over-cap', 'subset-size-over-cap', 'combinations-over-cap') THEN
          SELECT r.outcome, r.picks INTO v_search, v_picks
          FROM __SCHEMA__._wh_held_subset_digest_match(v_held_los, v_held_his, v_target_lo, v_target_hi, v_deficit, p_max_pairs) r;
          IF v_search = 'one' THEN
            v_ids := ARRAY(SELECT v_held_ids[p] FROM unnest(v_picks) AS p);
            v_outcome := 'placed';
          ELSE
            -- The whole held set was searched (or would have been): its size is the candidates recorded.
            v_ids := v_held_ids;
          END IF;
          IF v_search = 'none' THEN
            v_outcome := 'no-match';
          ELSIF v_search = 'ambiguous' THEN
            v_outcome := 'ambiguous';
          ELSIF v_search = 'search-over-bound' THEN
            v_outcome := 'search-over-bound';
          END IF;
        END IF;

        -- 1476 (#3201), 1530 (#3220): past a cap, deterministic 128-bit digest-verified subsets in O(N), each tested
        -- on the one read above and placed from it.
        IF v_outcome IN ('candidates-over-cap', 'subset-size-over-cap', 'combinations-over-cap', 'search-over-bound') THEN
          SELECT COUNT(*)::int, COALESCE(bit_xor(h.lo), 0), COALESCE(bit_xor(h.hi), 0)
          INTO v_total_n, v_total_lo, v_total_hi
          FROM unnest(v_held_los, v_held_his) AS h(lo, hi);

          IF v_total_n = v_deficit AND v_total_lo = v_target_lo AND v_total_hi = v_target_hi THEN
            v_ids := v_held_ids;
            v_outcome := 'placed';
          ELSE
            SELECT COALESCE(array_agg(s.stream_id ORDER BY s.stream_id), ARRAY[]::UUID[])
            INTO v_match_streams
            FROM (
              SELECT h.stream_id
              FROM unnest(v_held_streams, v_held_los, v_held_his) AS h(stream_id, lo, hi)
              GROUP BY h.stream_id
              HAVING COUNT(*) >= 2 AND COUNT(*) = v_deficit
                 AND bit_xor(h.lo) = v_target_lo
                 AND bit_xor(h.hi) = v_target_hi
            ) s;

            IF cardinality(v_match_streams) = 1 THEN
              SELECT COALESCE(array_agg(h.event_id ORDER BY h.event_id), ARRAY[]::UUID[])
              INTO v_ids
              FROM unnest(v_held_ids, v_held_streams) AS h(event_id, stream_id)
              WHERE h.stream_id = v_match_streams[1];
              v_outcome := 'placed';
            ELSE
              SELECT COALESCE(array_agg(o.event_id ORDER BY o.event_id), ARRAY[]::UUID[]),
                     COALESCE(bit_xor(o.lo), 0), COALESCE(bit_xor(o.hi), 0), COUNT(*)::int
              INTO v_oldest_ids, v_oldest_lo, v_oldest_hi, v_oldest_n
              FROM (
                SELECT h.event_id, h.lo, h.hi
                FROM unnest(v_held_ids, v_held_los, v_held_his, v_held_ats) AS h(event_id, lo, hi, created_at)
                ORDER BY h.created_at ASC, h.event_id ASC
                LIMIT v_deficit
              ) o;

              SELECT COALESCE(array_agg(n.event_id ORDER BY n.event_id), ARRAY[]::UUID[]),
                     COALESCE(bit_xor(n.lo), 0), COALESCE(bit_xor(n.hi), 0), COUNT(*)::int
              INTO v_newest_ids, v_newest_lo, v_newest_hi, v_newest_n
              FROM (
                SELECT h.event_id, h.lo, h.hi
                FROM unnest(v_held_ids, v_held_los, v_held_his, v_held_ats) AS h(event_id, lo, hi, created_at)
                ORDER BY h.created_at DESC, h.event_id DESC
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
      -- 1574 (#3265): the carried events of the subset move from epoch -1 into the epoch.
      v_carried_ids := ARRAY(SELECT h.id FROM unnest(v_held_ids, v_held_carried) AS h(id, carried) WHERE h.carried AND h.id = ANY(v_ids));
      IF cardinality(v_carried_ids) > 0 THEN
        v_placed := v_placed + __SCHEMA__._wh_place_carried_events_in_epoch(p_origin, v_carried_ids,
          __SCHEMA__.wh_epoch_of(p_since, v_width), p_now);
      END IF;
      IF v_placed > 0 THEN
        PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[p_since]);
      END IF;
    END IF;

    IF v_one THEN
      INSERT INTO __SCHEMA__.wh_verified_placement_subset_outcomes AS o
        (origin_service_id, scope_tenant, event_type, epoch_id, outcome, candidates, recorded_at, deficit)
      VALUES (p_origin, v_bucket.te, v_bucket.ty, __SCHEMA__.wh_epoch_of(p_since, v_width), v_outcome, COALESCE(cardinality(v_ids), 0), p_now,
              v_deficit)
      ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
        outcome = EXCLUDED.outcome, candidates = EXCLUDED.candidates, recorded_at = EXCLUDED.recorded_at,
        deficit = EXCLUDED.deficit;
    END IF;

    scope_tenant := v_bucket.te;
    event_type := v_bucket.ty;
    outcome := v_outcome;
    placed := v_placed;
    candidates := v_candidates;
    deficit := v_deficit;
    RETURN NEXT;
  END LOOP;

  -- 1560 (#3243): the origin's one-epoch searches that stopped at the work bound, in epochs its seal has not passed, as a
  -- health fact: the integrity health report names the pair until a wider bound, a position or an exclusion settles them.
  IF v_one THEN
    PERFORM __SCHEMA__.wh_integrity_record_health_fact(p_origin, 'held_subset_search_over_bound', (
      SELECT COUNT(*)
      FROM __SCHEMA__.wh_verified_placement_subset_outcomes o
      WHERE o.origin_service_id = p_origin AND o.outcome = 'search-over-bound'
        AND __SCHEMA__.wh_epoch_start(o.epoch_id + 1, v_width) > COALESCE(
          (SELECT s.sealed_through FROM __SCHEMA__.wh_integrity_seals s WHERE s.origin_service_id = p_origin), 0)
    ), p_now);
  END IF;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_subset_within(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, INTEGER, INTEGER, TIMESTAMPTZ, INTEGER) IS
'1476 (#3201), #3195, 1530 (#3220), 1560 (#3243), 1574 (#3265): held-subset placement; past a cap the whole held set is searched by digest within p_max_pairs, then the O(N) 128-bit digest-verified checks; each bucket''s held set (its held store rows and the events carried unplaced, answered unknown to the bound) is read once, every check and placement is taken from that one read, a carried event placed moves from epoch -1 into the epoch, and each bucket''s deficit and candidates are recorded.';

SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_search_subset');

-- RECLAIM: not required: the table holds one row per searched bucket and epoch.
ALTER TABLE __SCHEMA__.wh_verified_placement_subset_outcomes DROP COLUMN IF EXISTS excluded;
