-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1560_AHeldSubsetIsFoundByItsDigestPastTheCap.sql
-- Date: 2026-12-20
-- Description: past its caps, the held-subset search finds the few events a sealed epoch lacks by their digest (#3243).
--
--              1311's search tried combinations of at most p_max_candidates held events and skipped a bucket holding
--              more; 1476's fallbacks past the cap take the held set whole, by stream or by arrival. A consumer holding
--              many events of one type without the origin's position, one per stream, spread over many epochs (streams
--              the origin purged before it kept positions), has each sealed epoch short by only the few of them that
--              belong there. Neither path finds those few, so the seal stood at the first such epoch.
--
--              _wh_held_subset_digest_match   (new) among digest lanes, the one subset of the deficit's size whose XOR is
--                                             the epoch's difference, found by hashing: one pass for one event, a hash
--                                             join for two, a hash join of pairs with events for three, and of pairs with
--                                             pairs (meet in the middle) for four; the set left out instead when it is
--                                             smaller. Bounded by the pairs a search of three or four reads
--                                             (p_max_pairs): past it, search-over-bound. One match, none, or more than one.
--              wh_verified_placement_place_subset_within   (new) 1530's placement with the pair bound: past a cap, the
--                                             bucket's whole held set (the one read of 1530) is
--                                             searched by digest before the O(N) checks, which stay for a subset larger
--                                             than four either way and for a search past its bound. Each bucket's
--                                             deficit is recorded beside its candidates, which past a cap are the whole
--                                             held set, and the origin's searches stopped at the bound in epochs its
--                                             seal has not passed are kept as the held_subset_search_over_bound health
--                                             fact (#3164).
--              wh_verified_placement_place_subset   the previous release's thirteen-argument call, now the search
--                                             above at the default bound, with its four columns. A new name rather than
--                                             a fourteenth argument, because 1442 redefines this one without clearing
--                                             overloads: a second arity would leave a replay with two functions.
--              wh_verified_placement_subset_outcomes   (altered) a deficit column.
--
--              The proof is unchanged: the subset's size is the deficit and its 128-bit digest is the difference, so the
--              epoch's fold here with it placed equals the origin's. An epoch placed leaves the held set, so the next
--              epoch the audit reaches, in seal order, searches fewer.
--
--              Cost (measured, PostgreSQL 17, random 128-bit lanes): 48 held events, any deficit up to four, under 4 ms;
--              448 held events (100,000 pairs, the default bound), deficit three 36 ms and four 73 ms (163 ms under a
--              generic plan); 1,000 held events (500,000 pairs) deficit four 1.4 s. A deficit of one or two reads no pairs
--              and costs about 2 ms at 1,000 held events. Nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: the previous release's thirteen-argument call keeps its signature and its four columns and
--              reaches the search through it at the default bound; this release calls the new name with its own bound.
--
-- Reversal: reversible (the down file restores 1530's definition verbatim, drops the search and the column; placements
--           made stay, as every verified placement's does).
-- Dependencies: 1530 (wh_verified_placement_place_subset), 1311 (wh_verified_placement_subset_outcomes),
--               1420 (wh_integrity_record_health_fact), 336 (_wh_digest_lane)
-- Objects: wh_verified_placement_subset_outcomes, _wh_held_subset_digest_match, wh_verified_placement_place_subset_within,
--          wh_verified_placement_place_subset
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

ALTER TABLE __SCHEMA__.wh_verified_placement_subset_outcomes ADD COLUMN IF NOT EXISTS deficit INTEGER;
COMMENT ON COLUMN __SCHEMA__.wh_verified_placement_subset_outcomes.deficit IS
'1560 (#3243): the events the epoch lacked when the bucket was searched (the origin''s count less this epoch''s); null on a row an earlier release wrote, or when the window was not one epoch.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_held_subset_digest_match');
-- Among digest lanes, the one subset of p_size (1-based picks, in order) whose XOR is the target, found by hashing: the
-- subset itself, or the set it leaves out when that is smaller, of at most four. Three or four read every pair, at most
-- p_max_pairs of them. Nested loops are off so a generic plan, which cannot see the arrays' lengths, never joins pairs to
-- pairs row by row. Outcomes: one, none, ambiguous, subset-size-over-cap, search-over-bound.
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:DigestMatch_FindsTheOneSubsetOfEachSizeUpToFour_EitherWay_ByHashingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:DigestMatch_TwoSubsetsOfTheSizeWithTheDigest_AreAmbiguous_AndPickNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:DigestMatch_NoSubset_LargerThanFourEitherWay_OrPastTheBound_PicksNoneAndSaysWhyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_held_subset_digest_match(
  p_lo        BIGINT[],
  p_hi        BIGINT[],
  p_target_lo BIGINT,
  p_target_hi BIGINT,
  p_size      INTEGER,
  p_max_pairs INTEGER
) RETURNS TABLE (outcome TEXT, picks INTEGER[]) AS $$
DECLARE
  v_n       INTEGER := COALESCE(cardinality(p_lo), 0);
  v_k       INTEGER := p_size;
  v_left    BOOLEAN := FALSE;
  v_tlo     BIGINT := p_target_lo;
  v_thi     BIGINT := p_target_hi;
  v_found   INTEGER;
  v_pick    INTEGER[];
BEGIN
  IF p_size < 0 OR p_size > v_n THEN
    RETURN QUERY SELECT 'none'::text, NULL::integer[];
    RETURN;
  END IF;
  IF v_n - v_k < v_k THEN
    -- The events left out instead: their digest is everything's XOR the target.
    v_left := TRUE;
    v_k := v_n - v_k;
    SELECT v_tlo # COALESCE(bit_xor(h.lo), 0), v_thi # COALESCE(bit_xor(h.hi), 0) INTO v_tlo, v_thi
    FROM unnest(p_lo, p_hi) AS h(lo, hi);
  END IF;
  IF v_k > 4 THEN
    RETURN QUERY SELECT 'subset-size-over-cap'::text, NULL::integer[];
    RETURN;
  END IF;
  IF v_k >= 3 AND v_n::bigint * (v_n - 1) / 2 > GREATEST(p_max_pairs, 0) THEN
    RETURN QUERY SELECT 'search-over-bound'::text, NULL::integer[];
    RETURN;
  END IF;

  IF v_k = 0 THEN
    v_found := CASE WHEN v_tlo = 0 AND v_thi = 0 THEN 1 ELSE 0 END;
    v_pick := ARRAY[]::integer[];
  ELSIF v_k = 1 THEN
    SELECT count(*)::int, min(ARRAY[m.i]) INTO v_found, v_pick
    FROM (
      SELECT s.i::int AS i FROM unnest(p_lo, p_hi) WITH ORDINALITY AS s(lo, hi, i)
      WHERE s.lo = v_tlo AND s.hi = v_thi
    ) m;
  ELSIF v_k = 2 THEN
    WITH s AS (SELECT u.lo, u.hi, u.i::int AS i FROM unnest(p_lo, p_hi) WITH ORDINALITY AS u(lo, hi, i))
    SELECT count(*)::int, min(m.pick) INTO v_found, v_pick
    FROM (
      SELECT ARRAY[a.i, b.i] AS pick FROM s a JOIN s b ON b.lo = (a.lo # v_tlo) AND b.hi = (a.hi # v_thi)
      WHERE a.i < b.i
    ) m;
  ELSIF v_k = 3 THEN
    WITH s AS (SELECT u.lo, u.hi, u.i::int AS i FROM unnest(p_lo, p_hi) WITH ORDINALITY AS u(lo, hi, i)),
    p AS (SELECT a.i, b.i AS j, a.lo # b.lo AS lo, a.hi # b.hi AS hi FROM s a JOIN s b ON a.i < b.i)
    SELECT count(*)::int, min(m.pick) INTO v_found, v_pick
    FROM (
      SELECT ARRAY[p.i, p.j, c.i] AS pick FROM p JOIN s c ON c.lo = (p.lo # v_tlo) AND c.hi = (p.hi # v_thi)
      WHERE p.j < c.i
    ) m;
  ELSE
    WITH s AS (SELECT u.lo, u.hi, u.i::int AS i FROM unnest(p_lo, p_hi) WITH ORDINALITY AS u(lo, hi, i)),
    p AS (SELECT a.i, b.i AS j, a.lo # b.lo AS lo, a.hi # b.hi AS hi FROM s a JOIN s b ON a.i < b.i)
    SELECT count(*)::int, min(m.pick) INTO v_found, v_pick
    FROM (
      SELECT ARRAY[x.i, x.j, y.i, y.j] AS pick FROM p x JOIN p y ON y.lo = (x.lo # v_tlo) AND y.hi = (x.hi # v_thi)
      WHERE x.j < y.i
    ) m;
  END IF;

  IF v_found = 0 THEN
    RETURN QUERY SELECT 'none'::text, NULL::integer[];
    RETURN;
  ELSIF v_found > 1 THEN
    RETURN QUERY SELECT 'ambiguous'::text, NULL::integer[];
    RETURN;
  END IF;
  IF v_left THEN
    RETURN QUERY SELECT 'one'::text, ARRAY(SELECT g FROM generate_series(1, v_n) AS g WHERE g <> ALL(v_pick) ORDER BY g);
  ELSE
    RETURN QUERY SELECT 'one'::text, ARRAY(SELECT g FROM unnest(v_pick) AS g ORDER BY g);
  END IF;
END;
$$ LANGUAGE plpgsql IMMUTABLE SET enable_nestloop = off;

COMMENT ON FUNCTION __SCHEMA__._wh_held_subset_digest_match(BIGINT[], BIGINT[], BIGINT, BIGINT, INTEGER, INTEGER) IS
'1560 (#3243): among digest lanes, the one subset of p_size (1-based picks) whose XOR is the target, found by hashing the subset or the set it leaves out when that is smaller, of at most four, reading at most p_max_pairs pairs: one, none, ambiguous (more than one), subset-size-over-cap or search-over-bound.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset_within');

-- 1530's wh_verified_placement_place_subset under a name of its own, with the pair bound: past a cap it first searches the
-- bucket's whole held set by digest (_wh_held_subset_digest_match) for the one subset the epoch lacks, bounded by
-- p_max_pairs (#3243), records and returns each bucket's deficit beside its candidates, and keeps the
-- held_subset_search_over_bound health fact of the origin. A name of its own, not a fourteenth argument: an earlier file
-- (1442) redefines the thirteen-argument function without clearing overloads, so a second arity would leave a replay with
-- two functions and every call ambiguous.
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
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
      SELECT COALESCE(array_agg(x.event_id ORDER BY x.event_id), ARRAY[]::UUID[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.event_id, 0) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
             COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.event_id, 1) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
             COALESCE(array_agg(x.stream_id ORDER BY x.event_id), ARRAY[]::UUID[]),
             COALESCE(array_agg(x.created_at ORDER BY x.event_id), ARRAY[]::TIMESTAMPTZ[])
      INTO v_held_ids, v_held_los, v_held_his, v_held_streams, v_held_ats
      FROM (
        SELECT es.event_id, es.stream_id, es.created_at
        FROM __SCHEMA__.wh_event_store es
        JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
        WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
          AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
          AND __DIGEST_ELIGIBLE_V2__(es)
          AND NOT __SCHEMA__.wh_arrived_unsettled(es.created_at, v_settled)
          AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
          AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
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
'1476 (#3201), #3195, 1530 (#3220), 1560 (#3243): held-subset placement; past a cap the whole held set is searched by digest within p_max_pairs, then the O(N) 128-bit digest-verified checks; each bucket''s held set is read once, every check and placement is taken from that one read, and each bucket''s deficit and candidates are recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset');

-- The thirteen-argument held-subset placement the previous release calls, with its four columns: now the search above at
-- the default pair bound (100,000, OriginPositionFillOptions.DEFAULT_HELD_SUBSET_MAX_PAIRS), so that release gains the
-- search by digest too. Same arity and columns as every earlier definition, so a replay of any of them replaces it.
-- <docs>resilience/stream-integrity#a-held-subset-is-found-by-its-digest-past-the-caps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_TheThirteenArgumentCallOfThePreviousRelease_SearchesByDigestWithTheDefaultBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_IsSearchedByDigest_AndPlacesTheOneTheDifferenceNamesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync</tests>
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
  SELECT w.scope_tenant, w.event_type, w.outcome, w.placed
  FROM __SCHEMA__.wh_verified_placement_place_subset_within(p_origin, p_since, p_until, p_tenants, p_types, p_lo, p_hi, p_counts,
    p_unknown_answers, p_settle_seconds, p_max_candidates, p_max_combinations, p_now, 100000) w;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_subset(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, INTEGER, INTEGER, TIMESTAMPTZ) IS
'1311 (#3071, #3075), 1560 (#3243): the previous release''s held-subset placement, now wh_verified_placement_place_subset_within at the default pair bound of 100,000; its four columns.';

