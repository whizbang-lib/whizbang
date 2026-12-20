-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1476_HeldSubsetsAndPositionWalkConverge.sql: restores 1300's wh_origin_position_ask and
-- 1442's wh_verified_placement_place_subset verbatim; prior escalated_at backfills and verified placements stay.
-- Objects: wh_origin_position_ask, wh_verified_placement_place_subset
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'origin_position_escalated_backfilled';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- 1301's definition restored verbatim.
-- <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkPark.cs:Ask_AParkedWalk_WakesWhenTheBackoffOfAnEphemeralEventItPassedComesDueAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL DEFAULT NULL,
  p_max_read INTEGER DEFAULT NULL,
  p_unknown_bound INTEGER DEFAULT NULL,
  p_backoff_factor DOUBLE PRECISION DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_consumed INTEGER;
  v_unknown INTEGER;
  v_ineligible INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
  v_lap_ended BOOLEAN;
  v_lap_asked BOOLEAN;
  v_lo BIGINT;
  v_hi BIGINT;
  v_n BIGINT;
  v_due TIMESTAMPTZ;
BEGIN
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
     WHERE u.placed_position IS NULL ORDER BY u.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
            WHERE u.placed_position IS NULL AND u.origin_service_id > o.id
            ORDER BY u.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id, w.lap_asked INTO v_origin, v_after_at, v_after_id, v_lap_asked
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE CASE
          WHEN w.parked_count IS NULL THEN w.next_lap_at IS NULL OR w.next_lap_at <= p_now
          ELSE (w.next_lap_at IS NOT NULL AND w.next_lap_at <= p_now)
               OR NOT EXISTS (SELECT 1 FROM __SCHEMA__._wh_origin_held_fingerprint(w.origin_service_id) f
                              WHERE f.lo = w.parked_lo AND f.hi = w.parked_hi AND f.n = w.parked_count)
        END
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = z.event_id)
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                     WHERE u.event_id = z.event_id
                                       AND (p_unknown_recheck IS NULL
                                            OR u.recorded_at > p_now - p_unknown_recheck
                                                 * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))) AS askable
    FROM (
      (SELECT es.event_id, es.created_at, __INTEGRITY_COUNTED_V2__(es) AS counted
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT v_bound)
      UNION ALL
      (SELECT u.event_id, u.created_at, TRUE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT v_bound)
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT v_bound
  ),
  n AS (
    SELECT r.*, count(*) FILTER (WHERE r.askable) OVER (ORDER BY r.created_at, r.event_id ROWS UNBOUNDED PRECEDING) AS taken
    FROM r
  ),
  b AS (
    SELECT n.* FROM n WHERE n.taken < v_batch OR (n.askable AND n.taken = v_batch)
  )
  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id) FILTER (WHERE b.askable), ARRAY[]::UUID[]),
         count(*)::int,
         (count(*) FILTER (WHERE b.counted AND NOT b.askable))::int,
         (count(*) FILTER (WHERE NOT b.counted))::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (SELECT count(*)::int FROM r)
    INTO v_ids, v_consumed, v_unknown, v_ineligible, v_last_at, v_last_id, v_read
  FROM b;

  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  v_lap_ended := v_read < v_bound AND v_consumed = v_read;
  v_lap_asked := COALESCE(v_lap_asked, FALSE) OR cardinality(v_ids) > 0;
  IF v_lap_ended AND NOT v_lap_asked AND p_unknown_recheck IS NOT NULL THEN
    SELECT f.lo, f.hi, f.n INTO v_lo, v_hi, v_n FROM __SCHEMA__._wh_origin_held_fingerprint(v_origin) f;
    SELECT min(u.recorded_at + p_unknown_recheck * __SCHEMA__._wh_unknown_backoff(u.answers, p_unknown_bound, p_backoff_factor))
      INTO v_due
    FROM __SCHEMA__.wh_origin_position_unknown u
    WHERE u.origin_service_id = v_origin
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = u.event_id)
      AND (EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                   WHERE es.event_id = u.event_id AND es.origin_service_id = v_origin AND es.origin_commit_sequence IS NULL
                     AND __INTEGRITY_COUNTED_V2__(es))
           OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_unplaced_carried_events c
                      WHERE c.event_id = u.event_id AND c.origin_service_id = v_origin AND c.placed_position IS NULL));
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, updated_at = p_now, lap_asked = FALSE,
        next_lap_at = CASE WHEN v_due IS NULL THEN NULL ELSE GREATEST(v_due, p_now + p_lap_pause) END,
        parked_lo = v_lo, parked_hi = v_hi, parked_count = v_n
    WHERE w.origin_service_id = v_origin;
  ELSIF v_lap_ended THEN
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now,
        lap_asked = FALSE, parked_lo = NULL, parked_hi = NULL, parked_count = NULL
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now,
        lap_asked = v_lap_asked, parked_lo = NULL, parked_hi = NULL, parked_count = NULL
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_position_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTERVAL, INTEGER, INTEGER, DOUBLE PRECISION) IS
'561 (#2544): the next batch of one origin''s held rows without a position, after its walk''s cursor. 800 (#2701): an unknown answer older than p_unknown_recheck is asked again. 976 (#2862): only counted events are asked, reading up to p_max_read rows. 1176 (#2979): an event placed by verification is never asked. 1210 (#3015): with p_unknown_bound and p_backoff_factor, an event answered unknown n >= p_unknown_bound times waits p_unknown_recheck * p_backoff_factor ^ (n - p_unknown_bound + 1). 1211 (#3029): a lap that asked nothing parks the walk until its origin''s held set changes or the earliest backoff it passed comes due. 1260, 1300 (#3045): an event is asked when the checkpoint counts it (INTEGRITY_COUNTED_V2), an ephemeral one too.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_verified_placement_place_subset');

-- 1442's definition restored verbatim.
-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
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
#variable_conflict use_column
DECLARE
  c_reason CONSTANT TEXT :=
    'held without its origin''s position, which the origin answered unknown to the bound: the one subset of the bucket''s '
    'held events whose size and digest are the epoch''s difference, and the epoch''s fold here with it placed equals the '
    'origin''s digest of the epoch (#3071, #3075)';
  v_width    BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled  TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
  v_one      BOOLEAN := p_since >= 0 AND p_since = __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(p_since, v_width), v_width) AND p_until = p_since + v_width;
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
'1311 (#3071, #3075): for each bucket of a one-epoch window, places the one subset of the events held from the origin without its position (answered unknown to the bound) whose size is the deficit and whose digest is the difference, so the epoch''s fold here with it placed equals the origin''s; past a cap, with no match or with more than one, places nothing. Records each outcome and returns it with the events placed.';
