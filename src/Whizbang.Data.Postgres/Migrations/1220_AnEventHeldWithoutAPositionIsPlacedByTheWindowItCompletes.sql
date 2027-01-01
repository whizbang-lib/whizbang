-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1220_AnEventHeldWithoutAPositionIsPlacedByTheWindowItCompletes.sql
-- Date: 2026-12-10
-- Description: A seal never passes an event nobody positioned, placed or excluded (#3014, owner's decision 2A). An audit
--              window that matches only with the events held without their origin's position counted in is the proof
--              that they belong in it, and when the window is one epoch, the placement is recorded from that proof.
--
--              A windowed type-level compare folds the window by origin position, which leaves out the events this
--              service holds from the origin without one, and places them by identity (#2102): when the window's fold
--              with every such event of the bucket counted in equals the origin's, the window matched, and the seal
--              advanced through it. Nothing recorded where those events stood, so the seal passed events nobody had
--              positioned, placed or excluded (an event of a stream the origin purged before it kept positions, whose
--              neighbours span two epochs, so verified placement (1176, #2979) could not choose an epoch for it).
--
--                the proof      the same proof 1176's settle uses: the window is one epoch of this service's lane for
--                               the origin, and that epoch's fold here with the held events placed equals the origin's
--                               digest of the epoch exactly, bucket by bucket (tenant, type). The held events are every
--                               event of the bucket held from the origin without its position, digest-eligible, not
--                               placed yet, older than the settle window: the set the compare counted in.
--                the bound      only events the origin answered unknown at least p_unknown_answers times, and none with a
--                               superseding key, are placed. Any other held event in the bucket places nothing: the
--                               origin-position fill can still give it its real position, which a placement would stop it
--                               asking for (wh_origin_position_ask passes a placed event).
--                the record     wh_verified_placements, as 1176 writes it: the epoch, a reason, the time. The placed events
--                               leave the held totals (452) and their sealed epoch refolds at commit (592), so the window's
--                               own fold counts them, and the audit seals it on that.
--                all or none    a bucket that does not verify, a window that is not one epoch, or an event past the bound
--                               missing places nothing, and the compare leaves the window unsealed (it narrows toward the
--                               epoch the held events complete, #2865).
--
--              Cost: nothing on the emit, claim, inbox or apply path. The function reads the origin's held rows through
--              idx_event_store_unsequenced_received (452) and the one epoch's window fold the compare already computed,
--              and runs only when a window matched with held events counted in, which no event with a position needs.
--
--              Rolling deploys: one definition in the database serves every instance. An instance of an earlier release
--              never calls it and seals a held-only window as before; the origin is not changed.
--
--              Number 1220: 1220 to 1229 are this round's (#3014, #3024, #3034).
--
-- Reversal: reversible (the down file drops the function; placements it recorded stay, as 1176's do)
-- Dependencies: 452 (wh_unsequenced_digest_changes, idx_event_store_unsequenced_received), 561 and 910
--               (wh_origin_position_unknown), 592 (_wh_touch_sealed_epochs), 1090 (compute_type_digests_epoch_window),
--               1176 (wh_verified_placements)
-- Objects: wh_verified_placement_place_window
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_HeldEventsCompletingOneEpoch_ArePlacedThere_AndTheWindowFoldsTheOriginsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_AWindowWiderThanOneEpoch_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_AnOriginDigestTheHeldEventsDoNotComplete_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_AHeldEventTheOriginMayStillPosition_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_ASecondHeldEventOfTheType_MakesTheWindowsProofTooSmall_AndPlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Window.cs:PlaceWindow_ABucketNoEventIsHeldIn_PlacesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_NeverSealsPastAnEventNobodySettledAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_place_window(
  p_origin          UUID,
  p_since           BIGINT,
  p_until           BIGINT,
  p_tenants         TEXT[],
  p_types           TEXT[],
  p_lo              BIGINT[],
  p_hi              BIGINT[],
  p_counts          INTEGER[],
  p_unknown_answers INTEGER,
  p_settle_seconds  INTEGER,
  p_now             TIMESTAMPTZ
) RETURNS INTEGER AS $$
DECLARE
  c_reason CONSTANT TEXT :=
    'held without its origin''s position, which the origin answered unknown to the bound: the audit window it completes is '
    'one epoch, and the epoch''s fold here with it placed equals the origin''s digest of the epoch (#3014)';
  v_width    BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_settled  TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
  v_bucket   RECORD;
  v_ids      UUID[] := ARRAY[]::UUID[];
  v_held     UUID[];
  v_lo       BIGINT;
  v_hi       BIGINT;
  v_n        INTEGER;
  v_open     INTEGER;
  v_mine_lo  BIGINT;
  v_mine_hi  BIGINT;
  v_mine_n   INTEGER;
  v_placed   INTEGER;
BEGIN
  IF p_since < 0 OR p_since % v_width <> 0 OR p_until <> p_since + v_width OR COALESCE(cardinality(p_types), 0) = 0 THEN
    RETURN 0;
  END IF;

  FOR v_bucket IN
    SELECT COALESCE(m.te, '') AS te, m.ty, m.lo, m.hi, m.n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
  LOOP
    -- The held set the compare counted in, and how many of it the origin may still position.
    SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[]),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), 0),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)), 0),
           COUNT(*)::int,
           COUNT(*) FILTER (WHERE es.supersede_key IS NOT NULL OR COALESCE(u.answers, 0) < p_unknown_answers)::int
    INTO v_held, v_lo, v_hi, v_n, v_open
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id AND u.origin_service_id = p_origin
    WHERE es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
      AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND es.created_at < v_settled
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
    IF v_n = 0 OR v_open > 0 THEN
      RETURN 0;
    END IF;

    -- The epoch's fold here, as the aligned window answers it, must equal the origin's with the held set placed.
    SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
    INTO v_mine_lo, v_mine_hi, v_mine_n
    FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_bucket.ty], p_since, p_until, p_now, p_settle_seconds) w
    WHERE w.tenant = v_bucket.te AND w.event_type = v_bucket.ty;
    IF NOT (v_mine_lo # v_lo = v_bucket.lo AND v_mine_hi # v_hi = v_bucket.hi AND v_mine_n + v_n = v_bucket.n) THEN
      RETURN 0;
    END IF;
    v_ids := v_ids || v_held;
  END LOOP;

  WITH placed AS (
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
  -- The placed events leave the held-without-position totals (452): one -1 change each, as a leaving row writes.
  left_held AS (
    INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
      (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
    SELECT p_origin, p.scope_tenant, p.event_type, __SCHEMA__._wh_digest_lane(p.event_id, 0),
           __SCHEMA__._wh_digest_lane(p.event_id, 1), -1
    FROM placed p
    RETURNING 1
  )
  SELECT COUNT(*)::int INTO v_placed FROM left_held;

  -- A sealed epoch refolds at commit (592), now counting them through _wh_epoch_buckets.
  IF v_placed > 0 THEN
    PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[p_since]);
  END IF;
  RETURN v_placed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_place_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], INTEGER, INTEGER, TIMESTAMPTZ) IS
'1220 (#3014): places the events held from the origin without its position in the one epoch an audit window is, when the epoch''s fold here with them placed equals the origin''s digest of every bucket given, and every one of them was answered unknown to the bound; otherwise places nothing. Returns how many it placed.';
