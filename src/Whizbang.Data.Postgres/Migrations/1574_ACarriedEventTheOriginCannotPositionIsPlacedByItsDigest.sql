-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1574_ACarriedEventTheOriginCannotPositionIsPlacedByItsDigest.sql
-- Date: 2026-12-22
-- Description: an event this service cut before it knew its origin position, which the origin purged without keeping
--              positions, is placed in its epoch by the held-subset search's digest proof (#3265).
--
--              A consumer that received events without their origin positions and then cut their stream records each as
--              carried and unplaced (wh_unplaced_carried_events, 801) and books the removal at epoch -1, because it does
--              not know the epoch. No window counts an epoch -1 row, and the only way out was a position answer. The
--              origin books the same removal under the real epoch; when it purged the stream without keeping positions it
--              answers unknown forever, so the consumer's epoch stayed short by exactly those events, and the held-subset
--              search, which read only the events the store still held, never considered them. The seal stopped at that
--              epoch for good.
--
--              placed_verified   (new column of wh_unplaced_carried_events) true when the event was placed by
--                                verification rather than by the origin's position. placed_position then holds the first
--                                position of the epoch the proof named: only the epoch is known, and every reader of a
--                                carried event's place reads its epoch from it (the restore's give-back, the removed-row
--                                checks and rebuilds), so they all find the event where its removal now sits.
--              _wh_place_carried_events_in_epoch   (new) 801's placement for an epoch rather than a position: each carried,
--                                unplaced event named moves its part of the epoch -1 removal row into the epoch's row (whose
--                                recorded range widens to the whole epoch, the only range known), is marked placed by
--                                verification, and the sealed epoch refolds at commit. An event already placed is left as it
--                                is, and a later position answer finds it placed and moves nothing.
--              wh_verified_placement_place_subset_within   (last word 1560, replaced) the bucket's held set is also its
--                                carried, unplaced events answered unknown to the bound and settled, each by the id its
--                                removal counts. The proof is unchanged: the subset's size is the deficit, its 128-bit
--                                digest is the difference, and only a unique match is placed. A held event of the subset is
--                                placed as before; a carried one moves out of epoch -1. Same arguments and columns, so the
--                                previous release's calls (the thirteen-argument one through it) gain the carried events too.
--              wh_carried_unplaced_type_digests   (new) the fold, per (tenant, type), of an origin's settled carried,
--                                unplaced events: what a windowed comparison reads to send a short bucket to the search when
--                                they could be what it lacks.
--              idx_unplaced_carried_events_bucket   (new) the unplaced carried events by origin, type and tenant, so both
--                                reads cost the bucket's carried events, not the origin's.
--
--              Cost (measured, PostgreSQL 17, random 128-bit lanes, one shared six-core build server, whole placement):
--              per bucket searched, one more indexed read of the bucket's unplaced carried events, each joined to its
--              unknown answer by primary key. Without the index, a bucket of 24 among 20,000 carried events of other types
--              read 434 buffers (4 ms) per bucket; with it, 66 buffers (0.2 ms). The candidates are the held and carried
--              events together, so the search stays inside the same p_max_pairs bound (HeldSubsetMaxPairs) and costs what
--              the same number of held events costs: three or four missing among 447 (just inside the default bound),
--              0.9 to 1.3 s carried against 0.7 to 1.0 s held on the same server; one or two missing among 1,000, 30 to
--              100 ms either way. Nothing on the emit, claim, inbox or apply path; the placement writes only the rows it
--              places, and the index is written only when a cut carries an event or a placement places one.
--
-- Reversal: reversible (the down file restores 1560's search verbatim and drops the new functions and the column; carried
--           events placed stay placed, at their epoch's first position, as a position answer would have left them).
-- Dependencies: 801 (wh_unplaced_carried_events), 1442 (_wh_place_carried_events, _wh_touch_sealed_epochs),
--               1560 (wh_verified_placement_place_subset_within), 1441 (wh_arrived_unsettled, wh_unsettled_from)
-- Objects: wh_unplaced_carried_events, idx_unplaced_carried_events_bucket, _wh_place_carried_events_in_epoch,
--          wh_verified_placement_place_subset_within, wh_carried_unplaced_type_digests
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

ALTER TABLE __SCHEMA__.wh_unplaced_carried_events ADD COLUMN IF NOT EXISTS placed_verified BOOLEAN NOT NULL DEFAULT false;
COMMENT ON COLUMN __SCHEMA__.wh_unplaced_carried_events.placed_verified IS
'1574 (#3265): true when the held-subset search placed the event in its epoch by verification (the subset''s size and 128-bit digest are the epoch''s difference) because the origin answered unknown to the bound; placed_position is then the first position of that epoch, standing for the epoch only. False when a position answer placed it, or while it is unplaced.';

CREATE INDEX IF NOT EXISTS idx_unplaced_carried_events_bucket
  ON __SCHEMA__.wh_unplaced_carried_events (origin_service_id, event_type, scope_tenant)
  WHERE placed_position IS NULL;
COMMENT ON INDEX __SCHEMA__.idx_unplaced_carried_events_bucket IS
'1574 (#3265): an origin''s carried events still unplaced, by type and tenant: the held-subset search''s read of a bucket''s carried candidates and the audit''s carried fold of the disagreeing types.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_place_carried_events_in_epoch');
-- 801's carried-event placement (_wh_place_carried_events) for an epoch the digest proof named rather than a position the
-- origin answered: each named event still unplaced moves its part of the epoch -1 removal row to the epoch's row, whose
-- recorded range takes in the whole epoch (where in it the event sat is unknown), and is marked placed by verification at
-- the epoch's first position. An emptied epoch -1 row goes, and the sealed epoch refolds at commit. Returns the events placed.
-- <docs>resilience/stream-integrity#a-carried-event-the-origin-cannot-position-is-placed-by-its-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:Subset_CarriedEventsTheOriginCannotPosition_TheOnesTheDifferenceNames_MoveFromEpochMinusOneIntoTheEpochAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:ACarriedEventPlacedByVerification_IsGivenBackFromItsEpochOnRestore_AndALaterPositionPlacesItNowhereElseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_place_carried_events_in_epoch(
  p_origin UUID, p_event_ids UUID[], p_epoch BIGINT, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_width   BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_from    BIGINT;
  v_through BIGINT;
  v_placed  INTEGER;
  v_taken   INTEGER;   -- the epoch -1 rows updated; read so the update runs
  v_given   INTEGER;   -- the epoch rows written; read so the insert runs
BEGIN
  v_from := __SCHEMA__.wh_epoch_start(p_epoch, v_width);
  v_through := __SCHEMA__.wh_epoch_start(p_epoch + 1, v_width) - 1;
  WITH placed AS (
    UPDATE __SCHEMA__.wh_unplaced_carried_events u
    SET placed_position = v_from, placed_at = p_now, placed_verified = true
    WHERE u.event_id = ANY(p_event_ids) AND u.origin_service_id = p_origin AND u.placed_position IS NULL
    RETURNING u.scope_tenant AS te, u.event_type AS ty, u.digest_id AS did
  ),
  folded AS (
    SELECT p.te, p.ty, bit_xor(__SCHEMA__._wh_digest_lane(p.did, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(p.did, 1)) AS hi,
           COUNT(*)::int AS n
    FROM placed p GROUP BY 1, 2
  ),
  taken AS (
    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM folded x
    WHERE r.origin_service_id = p_origin AND r.scope_tenant = x.te AND r.event_type = x.ty AND r.epoch_id = -1
    RETURNING 1
  ),
  given AS (
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at,
       removed_from, removed_through)
    SELECT p_origin, x.te, x.ty, p_epoch, x.lo, x.hi, x.n, p_now, v_from, v_through
    FROM folded x
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = r.removed_lo # EXCLUDED.removed_lo,
      removed_hi = r.removed_hi # EXCLUDED.removed_hi,
      removed_count = r.removed_count + EXCLUDED.removed_count,
      -- 1090 (#2961), as 801's placement keeps it: a row whose earlier positions were never recorded stays unrecorded.
      removed_from = CASE WHEN r.removed_count > 0 AND r.removed_from IS NULL THEN NULL
                          ELSE LEAST(r.removed_from, EXCLUDED.removed_from) END,
      removed_through = CASE WHEN r.removed_count > 0 AND r.removed_through IS NULL THEN NULL
                             ELSE GREATEST(r.removed_through, EXCLUDED.removed_through) END,
      updated_at = EXCLUDED.updated_at
    RETURNING 1
  )
  SELECT (SELECT COALESCE(SUM(x.n), 0) FROM folded x)::int, (SELECT COUNT(*) FROM taken)::int, (SELECT COUNT(*) FROM given)::int
    INTO v_placed, v_taken, v_given;

  DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
  WHERE r.origin_service_id = p_origin AND r.epoch_id = -1
    AND r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

  PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[v_from]);
  RETURN v_placed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_place_carried_events_in_epoch(UUID, UUID[], BIGINT, TIMESTAMPTZ) IS
'Internal (1574, #3265): places carried, unplaced events of an origin in an epoch the held-subset digest proof named: their part moves from the removed row at epoch -1 to the epoch''s row (its range widened to the whole epoch), each is marked placed by verification at the epoch''s first position, and the sealed epoch refolds at commit. Returns the events placed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_verified_placement_place_subset_within: last word 1560, copied whole; 1574 searches the carried events too ──
-- 1530's wh_verified_placement_place_subset under a name of its own, with the pair bound: past a cap it first searches the
-- bucket's whole held set by digest (_wh_held_subset_digest_match) for the one subset the epoch lacks, bounded by
-- p_max_pairs (#3243), records and returns each bucket's deficit beside its candidates, and keeps the
-- held_subset_search_over_bound health fact of the origin. A name of its own, not a fourteenth argument: an earlier file
-- (1442) redefines the thirteen-argument function without clearing overloads, so a second arity would leave a replay with
-- two functions and every call ambiguous. 1574 (#3265): the bucket's held set is also the events this service carries,
-- unplaced, from the origin (cut before their position was known, their removal at epoch -1), answered unknown to the bound
-- and settled, each by the id its digest counts; a carried event the proof places moves from epoch -1 into the epoch
-- (_wh_place_carried_events_in_epoch). Same arguments and columns, so every release's call reaches it.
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

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_carried_unplaced_type_digests');
-- The fold, per (tenant, type), of the events an origin's lane carries unplaced here (cut before their position was known),
-- received before the settle instant: what a windowed comparison reads to tell whether they could be what a short bucket
-- lacks, and send it to the held-subset search. One indexed read of the origin's unplaced carried events.
-- <docs>resilience/stream-integrity#a-carried-event-the-origin-cannot-position-is-placed-by-its-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Carried.cs:CarriedUnplacedTypeDigests_FoldEachTenantAndTypesSettledUnplacedCarriedEvents_AndNothingElseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_carried_unplaced_type_digests(
  p_origin         UUID,
  p_event_types    TEXT[],
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER) AS $$
  SELECT c.scope_tenant, c.event_type,
         bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 1)), COUNT(*)::int
  FROM __SCHEMA__.wh_unplaced_carried_events c
  WHERE c.origin_service_id = p_origin AND c.placed_position IS NULL
    AND c.event_type = ANY(p_event_types)
    AND NOT __SCHEMA__.wh_arrived_unsettled(c.created_at, __SCHEMA__.wh_unsettled_from(p_now, p_settle_seconds))
  GROUP BY 1, 2
  ORDER BY 1, 2
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_carried_unplaced_type_digests(UUID, TEXT[], TIMESTAMPTZ, INTEGER) IS
'1574 (#3265): the fold per (tenant, type) of an origin''s carried, unplaced events received before the settle instant (wh_unsettled_from, wh_arrived_unsettled): what a windowed comparison reads to send a short bucket to the held-subset search.';
