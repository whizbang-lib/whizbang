-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1311_AHeldSubsetTheDigestDifferenceNamesIsPlacedByVerification.sql
-- Date: 2026-12-12
-- Description: In a window that is one epoch, the subset of a bucket's held events that the digest difference names is
--              placed there by verification, bounded, and only when it is the one such subset (#3071, #3075).
--
--              1220 places the events held from the origin without its position in the one epoch a window is only when
--              the window matches with every held event of the bucket counted in. Two shapes never settle that way:
--                #3071  a stream the origin purged whole before it kept positions, held here whole without positions: no
--                       event of it has a positioned neighbour (1177's bound), and another held event of the bucket in a
--                       later epoch keeps the window from matching with every held event counted in.
--                #3075  held stream starts whose true epochs differ: the bucket's held events complete no one epoch whole.
--              The owner's decisions (2026-12-12): a candidate epoch may be chosen from the digest difference, and each
--              epoch is proven on its own; nothing is placed without an exact match, and never by a guess.
--
--                the search     _wh_held_subset_match: among the bucket's held events, the subsets whose size is the
--                               deficit (the origin's count less this epoch's) and whose digest is the difference (the
--                               origin's fold XOR this epoch's), searched only when the subset, or the set of events it
--                               leaves out, has three or fewer events, within p_max_combinations. A subset of another
--                               size is never considered: the count is part of the proof.
--                the guards     more candidates than p_max_candidates, a subset larger than three either way, more
--                               combinations than the cap, no matching subset, or more than one matching subset: nothing
--                               is placed, and the outcome is recorded (wh_verified_placement_subset_outcomes).
--                the proof      1220's, exactly: the window is one epoch of this lane for the origin, and the epoch's fold
--                               here with the subset placed equals the origin's digest of the epoch, lanes and count.
--                the bound      only events the origin answered unknown at least p_unknown_answers times, and none with a
--                               superseding key, are candidates: the position fill can still position the others.
--                the record     wh_verified_placements, as 1176 and 1220 write it, with this reason; the placed events
--                               leave the held totals (452), and the sealed epoch refolds at commit (592).
--
--                wh_verified_placement_subset_outcomes   (new) the latest outcome of each (origin, tenant, type, epoch)
--                                 searched, with the candidates it had: placed, no-match, ambiguous, candidates-over-cap,
--                                 subset-size-over-cap, combinations-over-cap, not-one-epoch or no-deficit.
--                _wh_held_subset_match   (new) the search, over digest lanes alone.
--                wh_verified_placement_place_subset   (new) the search and the placement, per bucket of one window.
--
--              Cost: nothing on the emit, claim, inbox or apply path. The candidates are read through
--              idx_event_store_unsequenced_received, at most p_max_candidates a bucket, and at most p_max_combinations
--              digest comparisons are made a bucket, all in memory.
--
--              Rolling deploys: one definition in the database serves every instance; an earlier release never calls it.
--
-- Reversal: reversible (the down file drops the two functions and the outcome table; placements stay, as 1220's do)
-- Dependencies: 1220 (wh_verified_placement_place_window's proof), 1176 (wh_verified_placements), 452, 592, 1090
-- Objects: wh_verified_placement_subset_outcomes, _wh_held_subset_match, wh_verified_placement_place_subset
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_verified_placement_subset_outcomes (
  origin_service_id UUID NOT NULL,
  scope_tenant TEXT NOT NULL,
  event_type TEXT NOT NULL,
  epoch_id BIGINT NOT NULL,
  outcome TEXT NOT NULL,
  candidates INTEGER NOT NULL,
  recorded_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, epoch_id)
);
COMMENT ON TABLE __SCHEMA__.wh_verified_placement_subset_outcomes IS
'1311 (#3071, #3075): the latest outcome of the held-subset search of each (origin, tenant, type, epoch), and the candidates it had: why a subset was or was not placed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_held_subset_match');
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Match_TwoSubsetsOfTheSizeWithTheDigest_IsAmbiguous_AndPicksNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Match_ASubsetLargerThanThreeEitherWay_IsOverTheCap_AndPicksNoneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Match_MoreCombinationsThanTheCap_PicksNoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_held_subset_match(
  p_lo               BIGINT[],
  p_hi               BIGINT[],
  p_target_lo        BIGINT,
  p_target_hi        BIGINT,
  p_size             INTEGER,
  p_max_combinations INTEGER
) RETURNS TABLE (outcome TEXT, picks INTEGER[]) AS $$
DECLARE
  v_n      INTEGER := COALESCE(cardinality(p_lo), 0);
  v_k      INTEGER := p_size;
  v_left   BOOLEAN := FALSE;
  v_tlo    BIGINT := p_target_lo;
  v_thi    BIGINT := p_target_hi;
  v_combos BIGINT;
  v_found  INTEGER := 0;
  v_pick   INTEGER[];
  i INTEGER;
  j INTEGER;
  l INTEGER;
BEGIN
  IF p_size < 0 OR p_size > v_n THEN
    RETURN QUERY SELECT 'none'::text, NULL::integer[];
    RETURN;
  END IF;
  IF v_k > 3 THEN
    IF v_n - v_k > 3 THEN
      RETURN QUERY SELECT 'subset-size-over-cap'::text, NULL::integer[];
      RETURN;
    END IF;
    -- The events left out instead: their digest is everything's XOR the target.
    v_left := TRUE;
    v_k := v_n - v_k;
    FOR i IN 1 .. v_n LOOP
      v_tlo := v_tlo # p_lo[i];
      v_thi := v_thi # p_hi[i];
    END LOOP;
  END IF;
  v_combos := CASE v_k WHEN 0 THEN 1 WHEN 1 THEN v_n WHEN 2 THEN v_n::bigint * (v_n - 1) / 2
                       ELSE v_n::bigint * (v_n - 1) * (v_n - 2) / 6 END;
  IF v_combos > p_max_combinations THEN
    RETURN QUERY SELECT 'combinations-over-cap'::text, NULL::integer[];
    RETURN;
  END IF;

  IF v_k = 0 THEN
    IF v_tlo = 0 AND v_thi = 0 THEN
      v_found := 1;
      v_pick := ARRAY[]::integer[];
    END IF;
  ELSIF v_k = 1 THEN
    FOR i IN 1 .. v_n LOOP
      IF p_lo[i] = v_tlo AND p_hi[i] = v_thi THEN
        v_found := v_found + 1;
        v_pick := ARRAY[i];
        EXIT WHEN v_found > 1;
      END IF;
    END LOOP;
  ELSIF v_k = 2 THEN
    <<pairs>>
    FOR i IN 1 .. v_n - 1 LOOP
      FOR j IN i + 1 .. v_n LOOP
        IF p_lo[i] # p_lo[j] = v_tlo AND p_hi[i] # p_hi[j] = v_thi THEN
          v_found := v_found + 1;
          v_pick := ARRAY[i, j];
          EXIT pairs WHEN v_found > 1;
        END IF;
      END LOOP;
    END LOOP;
  ELSE
    <<triples>>
    FOR i IN 1 .. v_n - 2 LOOP
      FOR j IN i + 1 .. v_n - 1 LOOP
        FOR l IN j + 1 .. v_n LOOP
          IF p_lo[i] # p_lo[j] # p_lo[l] = v_tlo AND p_hi[i] # p_hi[j] # p_hi[l] = v_thi THEN
            v_found := v_found + 1;
            v_pick := ARRAY[i, j, l];
            EXIT triples WHEN v_found > 1;
          END IF;
        END LOOP;
      END LOOP;
    END LOOP;
  END IF;

  IF v_found = 0 THEN
    RETURN QUERY SELECT 'none'::text, NULL::integer[];
  ELSIF v_found > 1 THEN
    RETURN QUERY SELECT 'ambiguous'::text, NULL::integer[];
  ELSIF v_left THEN
    RETURN QUERY SELECT 'one'::text, ARRAY(SELECT g FROM generate_series(1, v_n) AS g WHERE g <> ALL(v_pick) ORDER BY g);
  ELSE
    RETURN QUERY SELECT 'one'::text, v_pick;
  END IF;
END;
$$ LANGUAGE plpgsql IMMUTABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_held_subset_match(BIGINT[], BIGINT[], BIGINT, BIGINT, INTEGER, INTEGER) IS
'1311 (#3071, #3075): among digest lanes, the one subset of p_size (1-based picks) whose XOR is the target, searched only when it or what it leaves out has three or fewer members, within p_max_combinations: one, none, ambiguous (more than one), subset-size-over-cap or combinations-over-cap.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset');
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_TheOneHeldEventTheDifferenceNames_IsPlacedInTheEpoch_AndTheOthersStayHeldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AllButOneHeldEvent_IsPlacedByTheOneItLeavesOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_NoSubsetTheDifferenceNames_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_ADigestMatchOfAnotherSize_IsRejected_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_PlacesNothing_AndRecordsWhyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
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
  v_width    BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled  TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
  v_one      BOOLEAN := p_since >= 0 AND p_since % v_width = 0 AND p_until = p_since + v_width;
  v_bucket   RECORD;
  v_ids      UUID[];
  v_los      BIGINT[];
  v_his      BIGINT[];
  v_mine_lo  BIGINT;
  v_mine_hi  BIGINT;
  v_mine_n   INTEGER;
  v_outcome  TEXT;
  v_picks    INTEGER[];
  v_placed   INTEGER;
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

      -- The candidates: 1220's held set of the bucket, of the events the origin can no longer position.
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
          AND es.created_at < v_settled
          AND es.supersede_key IS NULL AND u.answers >= p_unknown_answers
          AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
        ORDER BY es.event_id
        LIMIT GREATEST(p_max_candidates, 0) + 1
      ) x;

      IF v_bucket.n - v_mine_n <= 0 THEN
        v_outcome := 'no-deficit';
      ELSIF cardinality(v_ids) > p_max_candidates THEN
        v_outcome := 'candidates-over-cap';
      ELSE
        SELECT r.outcome, r.picks INTO v_outcome, v_picks
        FROM __SCHEMA__._wh_held_subset_match(v_los, v_his, v_bucket.lo # v_mine_lo, v_bucket.hi # v_mine_hi,
          v_bucket.n - v_mine_n, p_max_combinations) r;
        IF v_outcome = 'none' THEN
          v_outcome := 'no-match';
        ELSIF v_outcome = 'one' THEN
          v_outcome := 'placed';
          v_ids := ARRAY(SELECT v_ids[p] FROM unnest(v_picks) AS p);
        END IF;
      END IF;
    END IF;

    IF v_outcome = 'placed' THEN
      -- The picked subset's size is the deficit and its digest the difference: the epoch's fold here with it placed is the
      -- origin's, lanes and count, which is 1220's proof.
      WITH done AS (
        INSERT INTO __SCHEMA__.wh_verified_placements
          (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
        SELECT es.event_id, p_origin, es.stream_id, COALESCE(es.scope ->> 't', ''), es.event_type, p_since / v_width, v_width,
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
      VALUES (p_origin, v_bucket.te, v_bucket.ty, p_since / v_width, v_outcome, COALESCE(cardinality(v_ids), 0), p_now)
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
'1311 (#3071, #3075): for each bucket of a one-epoch window, places the one subset of the events held from the origin without its position (answered unknown to the bound) whose size is the deficit and whose digest is the difference, so the epoch''s fold here with it placed equals the origin''s; past a cap, with no match or with more than one, places nothing. Records each outcome and returns it with the events placed.';
