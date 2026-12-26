-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1670_AnExcludedEventTheOriginStillCountsIsMarkedInItsEpoch.sql
-- Date: 2026-12-25
-- Description: An excluded event the origin still counts, though it can no longer name it, is marked with the epoch the
--              origin counts it in, and comes out of the origin's answer there (#3321).
--
--              A mark the origin answered unknown (state 2) meant "the origin never counted it", so the comparison removed
--              nothing for it. An origin also answers unknown for an event it purged before it kept per-event positions
--              (1175), which its sealed epoch still counts: a cut never changes the digest (460). Excluding such an event
--              took it out of this side's fold only, and the epoch was short by it for good.
--
--                origin_state 3    (new) counted at the origin in a proven epoch, not nameable: counted_from and
--                                  counted_until are the epoch's positions [from, until), counted_proven_at when it was
--                                  proven. State 2 keeps its meaning: nothing shows that the origin counts it. The origin
--                                  position column is never written: only the epoch is known (#2979's recording rule).
--                wh_integrity_exclusion_adjustment   1590's, copied whole: a state 3 mark is removed from a type window that
--                                  holds its epoch whole, and from the whole history.
--                wh_integrity_exclude     1596's, copied whole: an event placed by verification is marked state 3 in the
--                                  epoch of its placement, so excluding it cannot leave that epoch short.
--                wh_integrity_unexclude   663's, copied whole: a state 3 mark's event is placed by verification in its epoch
--                                  again, so unexcluding it cannot leave the epoch short either.
--                wh_integrity_exclusion_summary, _wh_integrity_exclusion_recount   663's, copied whole, with counted_count.
--
--              1671 finds the state 2 marks an epoch still counts, by digest, and makes them state 3.
--
--              Cost: nothing on the emit, claim, inbox or drain path. A comparison reads one more index range, empty for an
--              origin with no state 3 mark; a mark and an unmark read the placements by primary key.
--
--              Rolling deploys: a previous release calls the same functions with the same arguments and reads their columns by
--              name, so it adjusts by the new state too. It counts a state 3 mark as held at the origin, which it is.
--
--              Number 1670: 1670 to 1679 are #3321's.
--
-- Reversal: reversible (the down file restores 1590's, 1596's and 663's definitions; a state 3 mark becomes state 2)
-- Dependencies: 663 (the marks and their functions), 1590 (the adjustment), 1596 (wh_integrity_exclude), 1177
--               (wh_verified_placements and the trigger that forgets one), 452 (wh_unsequenced_digest_changes), 1442
--               (wh_epoch_of, wh_epoch_start, _wh_epoch_width, _wh_touch_sealed_epochs)
-- Objects: wh_integrity_exclusions, wh_integrity_exclusion_origins, idx_integrity_exclusions_counted,
--          wh_integrity_exclusion_adjustment, _wh_integrity_exclusion_recount, wh_integrity_exclusion_summary,
--          wh_integrity_exclude, wh_integrity_unexclude
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_exclusions ADD COLUMN IF NOT EXISTS counted_from BIGINT;
ALTER TABLE __SCHEMA__.wh_integrity_exclusions ADD COLUMN IF NOT EXISTS counted_until BIGINT;
ALTER TABLE __SCHEMA__.wh_integrity_exclusions ADD COLUMN IF NOT EXISTS counted_proven_at TIMESTAMPTZ;
ALTER TABLE __SCHEMA__.wh_integrity_exclusion_origins ADD COLUMN IF NOT EXISTS counted_count BIGINT NOT NULL DEFAULT 0;

COMMENT ON TABLE __SCHEMA__.wh_integrity_exclusions IS
'663 (#2588), 1670 (#3321): received events an operator excluded from integrity checks, one row per event, with where the origin holds it: 0 pending its answer, 1 held at origin_commit_sequence, 2 unknown to the origin and nothing shows it counts the event, 3 unknown to the origin by id but proven, by digest, counted in its epoch [counted_from, counted_until). The comparison removes state 1 and 3 marks from the origin''s answer and treats a bucket with a state 0 mark as undecided.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_exclusions.counted_from IS
'1670 (#3321): the first position of the epoch the origin was proven to count the event in (state 3); the position itself is not known. Null in every other state.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_exclusions.counted_until IS
'1670 (#3321): the end (exclusive) of the epoch the origin was proven to count the event in (state 3).';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_exclusions.counted_proven_at IS
'1670 (#3321): when the event was proven counted there: by the held-subset search''s digest proof, or when the mark was made for an event already placed by verification.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_exclusion_origins.counted_count IS
'1670 (#3321): the origin''s marks proven counted in an epoch though it cannot name them (state 3).';

CREATE INDEX IF NOT EXISTS idx_integrity_exclusions_counted
  ON __SCHEMA__.wh_integrity_exclusions (origin_service_id, counted_from) WHERE origin_state = 3;
COMMENT ON INDEX __SCHEMA__.idx_integrity_exclusions_counted IS
'1670 (#3321): the marks proven counted at the origin (state 3) by origin and epoch start, so the comparison''s adjustment reads those inside its window by one index range.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_integrity_exclusion_adjustment: last word 1590, copied whole; 1670 removes the marks counted in a proven epoch ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_adjustment');
-- <docs>resilience/integrity-exclusions#cross-service-agreement</docs>
-- <docs>resilience/stream-integrity#a-placed-child-excluded-after-its-placement</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Adjustment_RemovesACountedMark_FromAWindowHoldingItsEpochWhole_AndFromTheWholeHistory_ButNoWindowedStreamAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.Window.cs:Adjustment_AnswersTheSameRows_ForHeldMarksInsideBeforeAndAfterTheWindow_AndPendingOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.Window.cs:Adjustment_ReadsOnlyTheHeldMarksInsideTheWindow_AndThePendingOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Adjustment_IsTheXorAndCountOfTheHeldMarksInTheWindow_AndCountsPendingOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildStoredDigestSqlTests.cs:AChildExcludedAfterPlacement_LeavesTheOriginsAnswerUnderTheOriginsId_AndIsCorrectedNoMoreAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_adjustment(
  p_origin UUID,
  p_event_types TEXT[],
  p_stream_ids UUID[],
  p_since BIGINT,
  p_until BIGINT,
  p_by_stream BOOLEAN
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, id_lo BIGINT,
                id_hi BIGINT, event_count INTEGER, pending_count INTEGER) AS $$
  SELECT g.tenant_scope, g.event_type, g.stream_id,
         COALESCE(bit_xor(g.l0) FILTER (WHERE g.held), 0), COALESCE(bit_xor(g.l1) FILTER (WHERE g.held), 0),
         COALESCE(bit_xor(g.l2) FILTER (WHERE g.held), 0), COALESCE(bit_xor(g.l3) FILTER (WHERE g.held), 0),
         (count(*) FILTER (WHERE g.held))::int, (count(*) FILTER (WHERE NOT g.held))::int
  FROM (
    SELECT x.tenant_scope, x.event_type,
           CASE WHEN p_by_stream THEN x.stream_id ELSE __EMPTY_UUID__::uuid END AS stream_id,
           x.origin_state <> 0 AS held,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 0) AS l0,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 1) AS l1,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 2) AS l2,
           __SCHEMA__._wh_digest_lane(COALESCE(p.origin_event_id, x.event_id), 3) AS l3
    FROM (
      -- No window: every held mark of the origin.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 1
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- A window with no end: the held marks from its start.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NOT NULL AND p_until IS NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 1
        AND x.origin_commit_sequence >= p_since
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- A window: the held marks inside [p_since, p_until).
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NOT NULL AND p_until IS NOT NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 1
        AND x.origin_commit_sequence >= p_since AND x.origin_commit_sequence < p_until
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- 1670 (#3321): the marks a digest proof found counted in an epoch: all of them without a window.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NULL
        AND x.origin_service_id = p_origin AND x.origin_state = 3
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
      UNION ALL
      -- 1670 (#3321): in a window, those whose epoch it holds whole (only the epoch is known, as for a verified placement),
      -- per type only: a windowed stream answer never names a stream purged without its positions.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE p_since IS NOT NULL AND NOT p_by_stream
        AND x.origin_service_id = p_origin AND x.origin_state = 3
        AND x.counted_from >= p_since AND x.counted_from < COALESCE(p_until, 9223372036854775807)
        AND x.counted_until <= COALESCE(p_until, 9223372036854775807)
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
      UNION ALL
      -- The pending marks, at any position: they leave every window undecided.
      SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.origin_state, x.origin_commit_sequence
      FROM __SCHEMA__.wh_integrity_exclusions x
      WHERE x.origin_service_id = p_origin AND x.origin_state = 0
        AND (p_event_types IS NULL OR x.event_type = ANY(p_event_types))
        AND (p_stream_ids IS NULL OR x.stream_id = ANY(p_stream_ids))
    ) x
    -- 1241 (#3035): the origin's id of a placed child, recorded at the position the mark holds; a probe by primary key.
    LEFT JOIN __SCHEMA__.wh_placed_child_origin_ids p
      ON p.event_id = x.event_id AND p.origin_service_id = x.origin_service_id
     AND p.origin_commit_sequence = x.origin_commit_sequence
  ) g
  GROUP BY g.tenant_scope, g.event_type, g.stream_id
  ORDER BY g.tenant_scope, g.event_type, g.stream_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_adjustment(UUID, TEXT[], UUID[], BIGINT, BIGINT, BOOLEAN) IS
'1670 (#3321): a mark counted in a proven epoch (state 3) is removed from every type window that holds the epoch whole and from the whole history. 1590 (#3289): the held marks are read by an index range over the window, the pending ones at any position. 1241 (#3035): a placed child''s mark is removed under the origin''s id. 663 (#2588): per bucket (by stream, or per tenant and type), what the origin''s answer counts that this side excluded: the XOR of the held marks'' four digest lanes and their count inside the window [p_since, p_until) of origin commit sequences (all of them without one), and the pending marks, which leave the bucket undecided.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_integrity_exclusion_recount: last word 663, copied whole; 1670 counts the state 3 marks ──
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_recount');
-- <docs>resilience/integrity-exclusions#metrics</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Summary_CountsEachOriginsMarksByState_AndAnOriginWithNoneHasNoRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_exclusion_recount(p_origins UUID[], p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_exclusion_origins AS o
    (origin_service_id, excluded_count, pending_count, unknown_count, counted_count, updated_at)
  SELECT x.origin_service_id, count(*), count(*) FILTER (WHERE x.origin_state = 0),
         count(*) FILTER (WHERE x.origin_state = 2), count(*) FILTER (WHERE x.origin_state = 3), p_now
  FROM __SCHEMA__.wh_integrity_exclusions x
  WHERE x.origin_service_id = ANY(p_origins)
  GROUP BY x.origin_service_id
  ON CONFLICT (origin_service_id) DO UPDATE
    SET excluded_count = EXCLUDED.excluded_count, pending_count = EXCLUDED.pending_count,
        unknown_count = EXCLUDED.unknown_count, counted_count = EXCLUDED.counted_count, updated_at = EXCLUDED.updated_at;

  DELETE FROM __SCHEMA__.wh_integrity_exclusion_origins o
  WHERE o.origin_service_id = ANY(p_origins)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.origin_service_id = o.origin_service_id);
END;
$$ LANGUAGE plpgsql;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_integrity_exclusion_summary: last word 663, copied whole; 1670 adds counted_count ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_summary');
-- <docs>resilience/integrity-exclusions#the-summary</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Summary_CountsEachOriginsMarksByState_AndAnOriginWithNoneHasNoRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_summary(p_origin UUID)
RETURNS TABLE(origin_service_id UUID, excluded_count BIGINT, pending_count BIGINT, unknown_count BIGINT,
              last_marked_at TIMESTAMPTZ, open_requests BIGINT, counted_count BIGINT) AS $$
  SELECT o.origin_service_id, o.excluded_count, o.pending_count, o.unknown_count,
         (SELECT max(x.marked_at) FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.origin_service_id = o.origin_service_id),
         (SELECT count(*) FROM __SCHEMA__.wh_integrity_exclusion_requests r WHERE r.status = 'Pending'),
         o.counted_count
  FROM __SCHEMA__.wh_integrity_exclusion_origins o
  WHERE p_origin IS NULL OR o.origin_service_id = p_origin
  ORDER BY o.origin_service_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_summary(UUID) IS
'663 (#2588): per origin (or the one asked), the integrity exclusions it has, how many are pending an answer and how many the origin does not know, when the last was made, and the requests still open. 1670 (#3321): and how many it counts in a proven epoch without naming them.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_integrity_exclude: last word 1596, copied whole; 1670 keeps the epoch of a verified placement on the mark ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclude');
-- <docs>resilience/integrity-exclusions#where-the-origin-holds-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Exclude_RefusesOwnEventsEventsWrittenHereMissingAndSupersedingOnes_AndMarksTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Exclude_TakesTheEventOutOfItsDigestEpochAndHeldFold_RecordsWhereTheOriginHoldsIt_AndForgetsItsLedgerRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Unexclude_IsTheExactInverseOfExclude_AndBothAreLoggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionAgreementTests.cs:EventsTheOriginLost_AreMarkedNotHeldThere_SoTheirEpochComparesClean_AndTheSealPassesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Exclude_AnEventPlacedByVerification_IsMarkedCountedInItsEpoch_AndUnexcludePlacesItBackAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclude(
  p_event_ids UUID[],
  p_reason TEXT,
  p_requested_by TEXT,
  p_selection_id UUID,
  p_service_name TEXT,
  p_now TIMESTAMPTZ
) RETURNS TABLE(event_id UUID, outcome TEXT, origin_service_id UUID) AS $$
#variable_conflict use_column
DECLARE
  c_flag_integrity_excluded CONSTANT INTEGER := 256;  -- EventFlags.IntegrityExcluded (1 << 8)
  v_ids UUID[];
  v_streams UUID[];
  v_origins UUID[];
BEGIN
  IF NULLIF(btrim(COALESCE(p_reason, '')), '') IS NULL OR NULLIF(btrim(COALESCE(p_requested_by, '')), '') IS NULL THEN
    RAISE EXCEPTION 'wh_integrity_exclude: a reason and who asked are required';
  END IF;

  CREATE TEMP TABLE IF NOT EXISTS _wh_exclusion_batch (
    event_id UUID PRIMARY KEY, outcome TEXT, origin_service_id UUID, tenant_scope TEXT, event_type TEXT, stream_id UUID,
    origin_commit_sequence BIGINT, was_eligible BOOLEAN, disowned BOOLEAN,
    counted_from BIGINT, counted_until BIGINT) ON COMMIT DROP;
  TRUNCATE _wh_exclusion_batch;
  INSERT INTO _wh_exclusion_batch
    (event_id, outcome, origin_service_id, tenant_scope, event_type, stream_id, origin_commit_sequence, was_eligible, disowned)
  SELECT * FROM __SCHEMA__._wh_integrity_exclusion_candidates(p_event_ids, p_service_name);
  -- 1670 (#3321): an event placed by verification is counted by its origin in that epoch, whatever the origin answers of its
  -- position. Read before the flag is set: the flag's change forgets the placement (1177).
  UPDATE _wh_exclusion_batch b
  SET counted_from = __SCHEMA__.wh_epoch_start(p.epoch_id, p.epoch_width),
      counted_until = __SCHEMA__.wh_epoch_start(p.epoch_id + 1, p.epoch_width)
  FROM __SCHEMA__.wh_verified_placements p
  WHERE p.event_id = b.event_id AND b.outcome = 'mark';

  SELECT array_agg(b.event_id ORDER BY b.event_id), array_agg(DISTINCT b.stream_id), array_agg(DISTINCT b.origin_service_id)
    INTO v_ids, v_streams, v_origins
  FROM _wh_exclusion_batch b WHERE b.outcome = 'mark';

  IF v_ids IS NOT NULL THEN
    -- The streams' append locks, in the emit chain's order, so a concurrent fold of the same bucket waits for this one.
    PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
    FROM (SELECT DISTINCT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY 1) s;

    -- The flag. The held fold's trigger (452) takes a held row out of the held set.
    UPDATE __SCHEMA__.wh_event_store es
    SET flags = COALESCE(es.flags, 0) | c_flag_integrity_excluded
    WHERE es.event_id = ANY(v_ids);

    -- Only a row the rule counted is in a bucket; XOR is self-inverse, so folding its hashes again takes it out.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(b.origin_service_id), array_agg(b.tenant_scope), array_agg(b.event_type), array_agg(b.stream_id),
      array_agg(b.event_id), 'unfold', p_now)
    FROM _wh_exclusion_batch b
    WHERE b.outcome = 'mark' AND b.was_eligible;
    DELETE FROM __SCHEMA__.wh_stream_digests d
    WHERE d.stream_id = ANY(v_streams) AND d.origin_service_id = ANY(v_origins) AND d.event_count <= 0;

    -- The sealed epochs of each origin lane that counted a marked row refold without it (_wh_epoch_buckets reads the
    -- rule). Received lanes only, so no origin generation of this service moves.
    PERFORM __SCHEMA__._wh_refold_epochs_covering(r.lane, r.mn, r.mx)
    FROM (
      SELECT b.origin_service_id AS lane, MIN(b.origin_commit_sequence) AS mn, MAX(b.origin_commit_sequence) AS mx
      FROM _wh_exclusion_batch b
      WHERE b.outcome = 'mark' AND b.was_eligible AND b.origin_commit_sequence IS NOT NULL
      GROUP BY b.origin_service_id
    ) r;

    -- The event is resolved by decision: its recorded unknown answer is kept on the mark, not in the ask's table.
    DELETE FROM __SCHEMA__.wh_origin_position_unknown u WHERE u.event_id = ANY(v_ids);

    INSERT INTO __SCHEMA__.wh_integrity_exclusions
      (event_id, origin_service_id, tenant_scope, event_type, stream_id, origin_state, origin_commit_sequence,
       local_present, reason, marked_by, marked_at, selection_id, counted_from, counted_until, counted_proven_at)
    SELECT b.event_id, b.origin_service_id, b.tenant_scope, b.event_type, b.stream_id,
           -- 1596 (#3292): the origin's answer decides where it holds the event, not whether this side's copy carries a
           -- position: an event the origin answered lost (a surplus check's answer 2) is not held there, whatever position
           -- it was received with, so the adjustment must not remove it from an answer that never counted it.
           CASE WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_surplus_checks c
                             WHERE c.event_id = b.event_id AND c.answer = 2) THEN 2
                WHEN b.origin_commit_sequence IS NOT NULL THEN 1
                -- 1670 (#3321): counted there in the epoch its placement proved.
                WHEN b.counted_from IS NOT NULL THEN 3
                WHEN b.disowned THEN 2 ELSE 0 END,
           b.origin_commit_sequence, true, btrim(p_reason), btrim(p_requested_by), p_now, p_selection_id,
           b.counted_from, b.counted_until, CASE WHEN b.counted_from IS NOT NULL THEN p_now END
    FROM _wh_exclusion_batch b
    WHERE b.outcome = 'mark';

    -- The repair ledger's rows of the buckets it touched: the next comparison, made after the adjustment, records a
    -- divergence only if one remains, and the repair drain never re-asks for an excluded event in between.
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING (
      SELECT DISTINCT b.origin_service_id, b.tenant_scope, b.event_type, b.stream_id FROM _wh_exclusion_batch b WHERE b.outcome = 'mark'
      UNION
      SELECT DISTINCT b.origin_service_id, b.tenant_scope, b.event_type, __EMPTY_UUID__::uuid FROM _wh_exclusion_batch b WHERE b.outcome = 'mark'
    ) k(origin_service_id, tenant_scope, event_type, stream_id)
    WHERE l.origin_service_id = k.origin_service_id AND l.tenant_scope = k.tenant_scope
      AND l.event_type = k.event_type AND l.stream_id = k.stream_id;

    INSERT INTO __SCHEMA__.wh_integrity_exclusion_log
      (logged_at, action, origin_service_id, selection_id, event_count, reason, requested_by)
    SELECT p_now, 'exclude', b.origin_service_id, p_selection_id, count(*)::int, btrim(p_reason), btrim(p_requested_by)
    FROM _wh_exclusion_batch b WHERE b.outcome = 'mark'
    GROUP BY b.origin_service_id;

    PERFORM __SCHEMA__._wh_integrity_exclusion_recount(v_origins, p_now);
  END IF;

  RETURN QUERY
  SELECT b.event_id, CASE WHEN b.outcome = 'mark' THEN 'marked' ELSE b.outcome END, b.origin_service_id
  FROM _wh_exclusion_batch b
  ORDER BY b.event_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclude(UUID[], TEXT, TEXT, UUID, TEXT, TIMESTAMPTZ) IS
'1670 (#3321): a mark of an event placed by verification is counted at the origin in that epoch (state 3). 1596 (#3292): a mark of an event the origin answered lost is not held there (state 2). 663 (#2588): excludes the asked received events from integrity: sets EventFlags.IntegrityExcluded, unfolds them from their stream digests, refolds the sealed epochs that counted them, records where their origin holds them, removes their unknown answers and their buckets'' ledger rows, logs the mark per origin. Returns per asked event marked or why not.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_integrity_unexclude: last word 663, copied whole; 1670 places an event counted in a proven epoch there again ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_unexclude');
-- <docs>resilience/integrity-exclusions#marking-and-unmarking</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Unexclude_IsTheExactInverseOfExclude_AndBothAreLoggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Exclude_AnEventPlacedByVerification_IsMarkedCountedInItsEpoch_AndUnexcludePlacesItBackAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs:Unexclude_ACountedMark_WhoseLanesEpochWidthChanged_LeavesTheEventHeldAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_unexclude(
  p_event_ids UUID[],
  p_reason TEXT,
  p_requested_by TEXT,
  p_selection_id UUID,
  p_now TIMESTAMPTZ
) RETURNS TABLE(event_id UUID, outcome TEXT, origin_service_id UUID) AS $$
#variable_conflict use_column
DECLARE
  c_flag_integrity_excluded CONSTANT INTEGER := 256;  -- EventFlags.IntegrityExcluded (1 << 8)
  v_streams UUID[];
  v_origins UUID[];
  v_placed_lanes UUID[];
  v_placed_from BIGINT[];
  v_placed BIGINT;
BEGIN
  IF NULLIF(btrim(COALESCE(p_reason, '')), '') IS NULL OR NULLIF(btrim(COALESCE(p_requested_by, '')), '') IS NULL THEN
    RAISE EXCEPTION 'wh_integrity_unexclude: a reason and who asked are required';
  END IF;

  CREATE TEMP TABLE IF NOT EXISTS _wh_unexclusion_batch (
    event_id UUID PRIMARY KEY, origin_service_id UUID, tenant_scope TEXT, event_type TEXT, stream_id UUID,
    origin_commit_sequence BIGINT, now_eligible BOOLEAN NOT NULL DEFAULT false, counted_from BIGINT, counted_until BIGINT,
    received_at TIMESTAMPTZ) ON COMMIT DROP;
  TRUNCATE _wh_unexclusion_batch;
  INSERT INTO _wh_unexclusion_batch (event_id, origin_service_id, tenant_scope, event_type, stream_id, counted_from, counted_until)
  SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id, x.counted_from, x.counted_until
  FROM __SCHEMA__.wh_integrity_exclusions x
  WHERE x.event_id = ANY(COALESCE(p_event_ids, ARRAY[]::UUID[]));

  SELECT array_agg(DISTINCT b.stream_id), array_agg(DISTINCT b.origin_service_id) INTO v_streams, v_origins
  FROM _wh_unexclusion_batch b;

  IF v_origins IS NOT NULL THEN
    PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || s.sid::text))
    FROM (SELECT DISTINCT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY 1) s;

    -- The flag goes; the held fold's trigger (452) puts a held row back in the held set.
    WITH cleared AS (
      UPDATE __SCHEMA__.wh_event_store es
      SET flags = COALESCE(es.flags, 0) & ~c_flag_integrity_excluded
      FROM _wh_unexclusion_batch b
      WHERE es.event_id = b.event_id
      RETURNING es.event_id, es.event_type, es.flags, es.origin_commit_sequence, es.created_at
    )
    UPDATE _wh_unexclusion_batch b
    SET origin_commit_sequence = c.origin_commit_sequence, now_eligible = COALESCE(__DIGEST_ELIGIBLE_V2__(c), false),
        received_at = c.created_at
    FROM cleared c
    WHERE b.event_id = c.event_id;

    -- Every row the rule counts again joins its bucket, through the one fold helper.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(b.origin_service_id), array_agg(b.tenant_scope), array_agg(b.event_type), array_agg(b.stream_id),
      array_agg(b.event_id), 'fold', p_now)
    FROM _wh_unexclusion_batch b
    WHERE b.now_eligible;

    PERFORM __SCHEMA__._wh_refold_epochs_covering(r.lane, r.mn, r.mx)
    FROM (
      SELECT b.origin_service_id AS lane, MIN(b.origin_commit_sequence) AS mn, MAX(b.origin_commit_sequence) AS mx
      FROM _wh_unexclusion_batch b
      WHERE b.now_eligible AND b.origin_commit_sequence IS NOT NULL
      GROUP BY b.origin_service_id
    ) r;

    -- 1670 (#3321): an event its origin counts in a proven epoch without naming it is placed there again, by the proof its
    -- mark kept, so the epoch both sides agree on stays agreed; it leaves the held totals as every placement does (1177).
    -- A lane whose epoch width changed since leaves it held, to be placed as any held event is.
    WITH placed AS (
      INSERT INTO __SCHEMA__.wh_verified_placements
        (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason, verified_at)
      SELECT b.event_id, b.origin_service_id, b.stream_id, b.tenant_scope, b.event_type, __SCHEMA__.wh_epoch_of(b.counted_from, w.width), w.width,
             b.received_at, 'unexcluded: its digest proved its origin counts it in this epoch while it was excluded (#3321)', p_now
      FROM _wh_unexclusion_batch b
      CROSS JOIN LATERAL (SELECT __SCHEMA__._wh_epoch_width(b.origin_service_id) AS width) w
      WHERE b.now_eligible AND b.origin_commit_sequence IS NULL
        AND b.counted_until - b.counted_from = w.width
        AND b.counted_from = __SCHEMA__.wh_epoch_start(__SCHEMA__.wh_epoch_of(b.counted_from, w.width), w.width)
      ORDER BY b.event_id
      ON CONFLICT (event_id) DO NOTHING
      RETURNING event_id, origin_service_id, scope_tenant, event_type,
                __SCHEMA__.wh_epoch_start(epoch_id, epoch_width) AS epoch_from
    ),
    left_held AS (
      INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
        (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
      SELECT p.origin_service_id, p.scope_tenant, p.event_type, __SCHEMA__._wh_digest_lane(p.event_id, 0),
             __SCHEMA__._wh_digest_lane(p.event_id, 1), -1
      FROM placed p
      RETURNING 1
    )
    SELECT array_agg(p.origin_service_id), array_agg(p.epoch_from), (SELECT count(*) FROM left_held)
      INTO v_placed_lanes, v_placed_from, v_placed
    FROM placed p;
    IF v_placed > 0 THEN
      PERFORM __SCHEMA__._wh_touch_sealed_epochs(v_placed_lanes, v_placed_from);
    END IF;

    -- The buckets changed on this side: whatever the ledger knew of them is stale, and the next comparison decides.
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING (
      SELECT DISTINCT b.origin_service_id, b.tenant_scope, b.event_type, b.stream_id FROM _wh_unexclusion_batch b
      UNION
      SELECT DISTINCT b.origin_service_id, b.tenant_scope, b.event_type, __EMPTY_UUID__::uuid FROM _wh_unexclusion_batch b
    ) k(origin_service_id, tenant_scope, event_type, stream_id)
    WHERE l.origin_service_id = k.origin_service_id AND l.tenant_scope = k.tenant_scope
      AND l.event_type = k.event_type AND l.stream_id = k.stream_id;

    DELETE FROM __SCHEMA__.wh_integrity_exclusions x USING _wh_unexclusion_batch b WHERE x.event_id = b.event_id;

    INSERT INTO __SCHEMA__.wh_integrity_exclusion_log
      (logged_at, action, origin_service_id, selection_id, event_count, reason, requested_by)
    SELECT p_now, 'unexclude', b.origin_service_id, p_selection_id, count(*)::int, btrim(p_reason), btrim(p_requested_by)
    FROM _wh_unexclusion_batch b
    GROUP BY b.origin_service_id;

    PERFORM __SCHEMA__._wh_integrity_exclusion_recount(v_origins, p_now);
  END IF;

  RETURN QUERY
  SELECT a.eid, CASE WHEN b.event_id IS NULL THEN 'not_excluded' ELSE 'unmarked' END, b.origin_service_id
  FROM (SELECT DISTINCT y.eid FROM unnest(COALESCE(p_event_ids, ARRAY[]::UUID[])) AS y(eid)) a
  LEFT JOIN _wh_unexclusion_batch b ON b.event_id = a.eid
  ORDER BY a.eid;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_unexclude(UUID[], TEXT, TEXT, UUID, TIMESTAMPTZ) IS
'663 (#2588): reverses integrity exclusions, the exact inverse of wh_integrity_exclude: clears the flag, folds each event back into its stream digest, refolds the sealed epochs, removes the marks and the buckets'' ledger rows, logs the unmark per origin. Returns per asked event unmarked or not_excluded. 1670 (#3321): an event marked counted in a proven epoch is placed there again by verification.';
