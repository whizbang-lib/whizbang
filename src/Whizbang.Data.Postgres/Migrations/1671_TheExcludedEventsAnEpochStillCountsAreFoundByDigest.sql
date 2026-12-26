-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1671_TheExcludedEventsAnEpochStillCountsAreFoundByDigest.sql
-- Date: 2026-12-25
-- Description: The excluded events a short sealed epoch still counts at the origin are found by the held-subset search's
--              digest proof, and marked counted in that epoch (#3321).
--
--              Marks recorded as unknown to the origin (state 2) cover two kinds of event the origin's answer cannot tell
--              apart: one it never counted, and one it purged before it kept per-event positions and still counts. The
--              origin's digest tells them apart: when this side's epoch lacks exactly n events, and n of the bucket's marks
--              have the difference as their 128-bit digest, the origin counts those n there. The proof, its uniqueness rule
--              and its bounds are the held-subset search's (1311, 1560); no answer or request changes.
--
--                wh_verified_placement_search_subset   (new) 1574's wh_verified_placement_place_subset_within, copied whole
--                                  under a new name for its new column: a bucket still short after the search over
--                                  its held and carried events is searched once more with its state 2 marks beside them. A
--                                  held event of the subset is placed, a carried one moved, and a mark becomes state 3
--                                  (1670) with the epoch; the event stays excluded, and the change is logged. A bucket with
--                                  no such mark is searched exactly as before.
--                wh_verified_placement_place_subset_within   (last word 1574) the previous release's call and columns, now the
--                                  search above.
--                wh_integrity_exclusion_unknown_buckets   (new) which short buckets hold such a mark, so the audit sends only
--                                  those to the search.
--                idx_integrity_exclusions_unknown   (new) the state 2 marks by origin, type and tenant: both reads' range.
--                wh_verified_placement_subset_outcomes   (altered) excluded, the marks a search settled.
--
--              Existing marks converge on deploy without an operator step: the audit compares the epoch the seal stands at,
--              finds it short, and searches the marks. An event the origin never counted is named by no digest and stays
--              state 2.
--
--              Bounds: one or two missing events cost one pass and one hash join over the marks, however many. Three or four
--              read pairs, at most p_max_pairs; past it the marks nearest the epoch in id order (as many as the bound
--              allows) are searched, and if they hold no match the search says it stopped at its bound, as before.
--
--              Cost: nothing on the emit, claim, inbox or drain path. Measured on PostgreSQL 17 on a shared build server, a bucket of
--              one held event and M state 2 marks (random 128-bit digests), default bound of 100,000 pairs, whole search with
--              its marking, buffers and time by the events the epoch lacks:
--                M = 0        one 445 (first call, cold), two to four 31 to 101; 2 to 17 ms: the search as it was, one probe
--                M = 1,000    one 378, two 179 (under 17 ms); three 364, four 166 (0.54 and 0.62 s)
--                M = 17,652   one 931, two 905 (98 and 72 ms); three 918, four 924 (0.48 and 0.57 s, the nearest 447 marks)
--              The audit's probe of a short bucket reads 2 to 22 buffers. The comparison's adjustment reads 6 to 7 buffers
--              with 17,652 state 2 marks, which it leaves alone.
--
--              Rolling deploys: the previous release's call keeps its name, arguments and columns and reaches the new search;
--              it sends a bucket to the search only for its held or carried events, and gains the marks then.
--
--              Number 1671: 1670 to 1679 are #3321's.
--
-- Reversal: reversible (the down file restores 1574's search verbatim and drops the new function, index and column; marks
--           proven counted stay so until 1670's down file returns them to state 2)
-- Dependencies: 1670 (state 3 and its columns), 1574 (wh_verified_placement_place_subset_within), 1560
--               (_wh_held_subset_digest_match), 155 (idx_event_store_origin_lane)
-- Objects: wh_verified_placement_subset_outcomes, idx_integrity_exclusions_unknown, wh_verified_placement_search_subset,
--          wh_verified_placement_place_subset_within, wh_integrity_exclusion_unknown_buckets
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

ALTER TABLE __SCHEMA__.wh_verified_placement_subset_outcomes ADD COLUMN IF NOT EXISTS excluded INTEGER;
COMMENT ON COLUMN __SCHEMA__.wh_verified_placement_subset_outcomes.excluded IS
'1671 (#3321): the excluded events the origin answered unknown that this search proved counted in the epoch (their marks became state 3); null on a row an earlier release wrote.';

CREATE INDEX IF NOT EXISTS idx_integrity_exclusions_unknown
  ON __SCHEMA__.wh_integrity_exclusions (origin_service_id, event_type, tenant_scope) WHERE origin_state = 2;
COMMENT ON INDEX __SCHEMA__.idx_integrity_exclusions_unknown IS
'1671 (#3321): the marks unknown to the origin (state 2) by origin, type and tenant: the held-subset search''s read of a bucket''s excluded candidates, and the audit''s probe for a bucket that has any.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_unknown_buckets');
-- Which of the asked (tenant, type) buckets hold an event an operator excluded that the origin answered unknown (state 2):
-- one probe of idx_integrity_exclusions_unknown per bucket. What a windowed comparison reads to send a short bucket to the
-- held-subset search when an excluded event could be what it lacks.
-- <docs>resilience/integrity-exclusions#an-excluded-event-the-origin-still-counts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:UnknownBuckets_NamesOnlyTheAskedBucketsHoldingAnUnknownMarkAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_unknown_buckets(
  p_origin  UUID,
  p_tenants TEXT[],
  p_types   TEXT[]
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT) AS $$
  SELECT a.te, a.ty
  FROM unnest(p_tenants, p_types) AS a(te, ty)
  WHERE EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions m
    WHERE m.origin_service_id = p_origin AND m.origin_state = 2 AND m.event_type = a.ty AND m.tenant_scope = a.te)
  ORDER BY 1, 2
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_unknown_buckets(UUID, TEXT[], TEXT[]) IS
'1671 (#3321): of the asked (tenant, type) buckets, those holding an excluded event the origin answered unknown (state 2): the short buckets a windowed comparison sends to the held-subset search for them.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_verified_placement_search_subset: 1574's wh_verified_placement_place_subset_within, copied whole; 1671 searches the excluded events too ──
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_search_subset');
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
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.ExcludedEvents.cs:ASealHeldByExcludedEventsTheOriginStillCounts_ProvesThemByDigest_LeavesTheNeverCountedOnesUnknown_AndReachesTheHeadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Subset_ExcludedEventsTheOriginStillCounts_AreFoundByDigest_AndMarkedCountedInTheEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Subset_AHeldEventAndAnExcludedOne_TheDifferenceNamesBoth_AreEachSettledTheirWayAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Subset_AnExcludedEventTheOriginNeverCounted_StaysUnknown_BesideOneItCountsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Subset_MoreExcludedEventsThanThePairBound_AreSearchedNearestTheEpochFirst_AndSayWhenNoneOfThoseMatchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Subset_AHeldEventThatIsTheDifference_IsPlaced_WithoutReadingTheExcludedOnesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_search_subset(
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
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, outcome TEXT, placed INTEGER, candidates INTEGER, deficit INTEGER,
                 excluded INTEGER) AS $$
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
  v_held_excluded BOOLEAN[];      -- 1671 (#3321): whether each is an excluded event the origin answered unknown
  v_excluded_ids  UUID[];
  v_excluded      INTEGER;
  v_near          INTEGER;
  v_near_from     INTEGER;
  v_near_id       UUID;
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
    v_excluded := 0;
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

      -- 1671 (#3321): the bucket is searched twice at most: the events held or carried without a position first, as before;
      -- then, when they leave it short, with the events an operator excluded that the origin answered unknown beside them.
      FOR v_pass IN 1..2 LOOP
        EXIT WHEN v_pass = 2 AND (v_outcome IN ('placed', 'ambiguous', 'no-deficit') OR NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions m
          WHERE m.origin_service_id = p_origin AND m.origin_state = 2 AND m.event_type = v_bucket.ty AND m.tenant_scope = v_bucket.te));

        -- 1530 (#3220): the bucket's held set, read once. Everything below is proven and placed from these arrays only.
        -- 1574 (#3265): with the events carried unplaced, each by the id its digest counts.
        SELECT COALESCE(array_agg(x.event_id ORDER BY x.event_id), ARRAY[]::UUID[]),
               COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.digest_id, 0) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
               COALESCE(array_agg(__SCHEMA__._wh_digest_lane(x.digest_id, 1) ORDER BY x.event_id), ARRAY[]::BIGINT[]),
               COALESCE(array_agg(x.stream_id ORDER BY x.event_id), ARRAY[]::UUID[]),
               COALESCE(array_agg(x.created_at ORDER BY x.event_id), ARRAY[]::TIMESTAMPTZ[]),
               COALESCE(array_agg(x.carried ORDER BY x.event_id), ARRAY[]::BOOLEAN[]),
               COALESCE(array_agg(x.excluded ORDER BY x.event_id), ARRAY[]::BOOLEAN[])
        INTO v_held_ids, v_held_los, v_held_his, v_held_streams, v_held_ats, v_held_carried, v_held_excluded
        FROM (
          SELECT es.event_id, es.event_id AS digest_id, es.stream_id, es.created_at, false AS carried, false AS excluded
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
          SELECT c.event_id, c.digest_id, c.stream_id, c.created_at, true, false
          FROM __SCHEMA__.wh_unplaced_carried_events c
          JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = c.event_id AND u.origin_service_id = p_origin
          WHERE c.origin_service_id = p_origin AND c.placed_position IS NULL
            AND c.scope_tenant = v_bucket.te AND c.event_type = v_bucket.ty
            AND NOT __SCHEMA__.wh_arrived_unsettled(c.created_at, v_settled)
            AND u.answers >= p_unknown_answers
          UNION ALL
          -- 1671 (#3321): on the second pass, the events an operator excluded that the origin answered unknown, each by
          -- its own id: a composite child placed under its origin's id (1192) was positioned there, so it is not among these.
          SELECT m.event_id, m.event_id, m.stream_id, m.marked_at, false, true
          FROM __SCHEMA__.wh_integrity_exclusions m
          WHERE v_pass = 2 AND m.origin_service_id = p_origin AND m.origin_state = 2
            AND m.event_type = v_bucket.ty AND m.tenant_scope = v_bucket.te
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
            IF v_search = 'search-over-bound' AND v_pass = 2 THEN
              -- 1671 (#3321): more excluded events than the bound lets every pair of be read: as many of them as it allows,
              -- nearest in id order, which is time order, to the first event held at a position of the epoch or past it. A
              -- match among them is proven as any other; none leaves the search stopped at its bound.
              v_near := floor((1 + sqrt(1 + 8 * GREATEST(p_max_pairs, 0)::double precision)) / 2)::int;
              SELECT es.event_id INTO v_near_id
              FROM __SCHEMA__.wh_event_store es
              WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence = (
                SELECT min(n.origin_commit_sequence) FROM __SCHEMA__.wh_event_store n
                WHERE n.origin_service_id = p_origin AND n.origin_commit_sequence >= p_since);
              SELECT GREATEST(1, LEAST(count(*)::int - v_near / 2, v_candidates - v_near + 1)) INTO v_near_from
              FROM unnest(v_held_ids) AS h(id) WHERE v_near_id IS NULL OR h.id < v_near_id;
              SELECT r.picks INTO v_picks
              FROM __SCHEMA__._wh_held_subset_digest_match(v_held_los[v_near_from:v_near_from + v_near - 1],
                v_held_his[v_near_from:v_near_from + v_near - 1], v_target_lo, v_target_hi, v_deficit, p_max_pairs) r
              WHERE r.outcome = 'one';
              IF v_picks IS NOT NULL THEN
                v_search := 'one';
                v_picks := ARRAY(SELECT p + v_near_from - 1 FROM unnest(v_picks) AS p);
              END IF;
            END IF;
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
      END LOOP;
    END IF;

    IF v_outcome = 'placed' THEN
      -- 1671 (#3321): the excluded events of the subset are counted at the origin in this epoch: their marks say so from here
      -- on, and the comparison takes them out of its answer. They stay excluded.
      v_excluded_ids := ARRAY(SELECT h.id FROM unnest(v_held_ids, v_held_excluded) AS h(id, excluded)
                              JOIN unnest(v_ids) AS i(id) ON i.id = h.id WHERE h.excluded);
      IF cardinality(v_excluded_ids) > 0 THEN
        UPDATE __SCHEMA__.wh_integrity_exclusions m
        SET origin_state = 3, counted_from = p_since, counted_until = p_until, counted_proven_at = p_now
        WHERE m.event_id = ANY(v_excluded_ids) AND m.origin_service_id = p_origin AND m.origin_state = 2;
        GET DIAGNOSTICS v_excluded = ROW_COUNT;
        INSERT INTO __SCHEMA__.wh_integrity_exclusion_log
          (logged_at, action, origin_service_id, selection_id, event_count, reason, requested_by)
        VALUES (p_now, 'counted', p_origin, NULL, v_excluded,
                format('the origin counts them in its epoch [%s, %s), proven by digest, though it answered them unknown (#3321)', p_since, p_until),
                'held-subset-search');
        PERFORM __SCHEMA__._wh_integrity_exclusion_recount(ARRAY[p_origin], p_now);
      END IF;
      WITH done AS (
        INSERT INTO __SCHEMA__.wh_verified_placements
          (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
        SELECT es.event_id, p_origin, es.stream_id, COALESCE(es.scope ->> 't', ''), es.event_type, __SCHEMA__.wh_epoch_of(p_since, v_width), v_width,
               es.created_at, c_reason, p_now
        FROM __SCHEMA__.wh_event_store es
        WHERE es.event_id = ANY(v_ids) AND es.event_id <> ALL(v_excluded_ids)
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
      v_placed := v_placed + v_excluded;
    END IF;

    IF v_one THEN
      INSERT INTO __SCHEMA__.wh_verified_placement_subset_outcomes AS o
        (origin_service_id, scope_tenant, event_type, epoch_id, outcome, candidates, recorded_at, deficit, excluded)
      VALUES (p_origin, v_bucket.te, v_bucket.ty, __SCHEMA__.wh_epoch_of(p_since, v_width), v_outcome, COALESCE(cardinality(v_ids), 0), p_now,
              v_deficit, v_excluded)
      ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
        outcome = EXCLUDED.outcome, candidates = EXCLUDED.candidates, recorded_at = EXCLUDED.recorded_at,
        deficit = EXCLUDED.deficit, excluded = EXCLUDED.excluded;
    END IF;

    scope_tenant := v_bucket.te;
    event_type := v_bucket.ty;
    outcome := v_outcome;
    placed := v_placed;
    candidates := v_candidates;
    deficit := v_deficit;
    excluded := v_excluded;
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

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_search_subset(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, INTEGER, INTEGER, TIMESTAMPTZ, INTEGER) IS
'1671 (#3321): a bucket its held and carried events leave short is searched again with the events an operator excluded that the origin answered unknown; those the digest proves are marked counted in the epoch and returned as excluded. 1476 (#3201), #3195, 1530 (#3220), 1560 (#3243), 1574 (#3265): held-subset placement; past a cap the whole held set is searched by digest within p_max_pairs, then the O(N) 128-bit digest-verified checks; each bucket''s held set (its held store rows and the events carried unplaced, answered unknown to the bound) is read once, every check and placement is taken from that one read, a carried event placed moves from epoch -1 into the epoch, and each bucket''s deficit and candidates are recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset_within');
-- The held-subset search under the name the previous release calls it by, with that release's six columns: now
-- wh_verified_placement_search_subset, so that release's searches reach the excluded events too. A new name for the new
-- column, because 1574 redefines this one without dropping it first: with another result its replay would fail.
-- <docs>resilience/stream-integrity#a-held-subset-is-found-by-its-digest-past-the-caps</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_OverTheCap_NoSubsetOfTheDeficitsSize_PlacesNothing_AndRecordsNoMatchAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Subset_ExcludedEventsTheOriginStillCounts_AreFoundByDigest_AndMarkedCountedInTheEpochAsync</tests>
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
  SELECT w.scope_tenant, w.event_type, w.outcome, w.placed, w.candidates, w.deficit
  FROM __SCHEMA__.wh_verified_placement_search_subset(p_origin, p_since, p_until, p_tenants, p_types, p_lo, p_hi, p_counts,
    p_unknown_answers, p_settle_seconds, p_max_candidates, p_max_combinations, p_now, p_max_pairs) w;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_subset_within(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, INTEGER, INTEGER, TIMESTAMPTZ, INTEGER) IS
'1671 (#3321): the held-subset placement under the previous release''s name and six columns (1560, 1574), now wh_verified_placement_search_subset, which also searches the events an operator excluded that the origin answered unknown.';
