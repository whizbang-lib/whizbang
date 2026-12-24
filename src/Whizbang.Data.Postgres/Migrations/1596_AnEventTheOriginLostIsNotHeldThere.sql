-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1596_AnEventTheOriginLostIsNotHeldThere.sql
-- Date: 2026-12-23
-- Description: Excluding an event the origin answered lost marks it not held at the origin (#3292).
--
--              wh_integrity_exclude (663) set a mark's state from this side's copy alone: held (1) whenever the copy
--              carries an origin position. An event the origin answered lost (the surplus check of #3266, migration 1578,
--              answer 2) still carries the position it was received with, so it was marked held. The comparison then took
--              it out of this side's fold (correct) and also out of the origin's answer through the adjustment (wrong: the
--              origin never counted it), so the origin's adjusted count fell short by exactly the excluded number and the
--              sealed epoch never matched.
--
--                wh_integrity_exclude: 663's, copied whole, with the state taken from the origin's answer: lost (a surplus
--                               check answered 2) is state 2, which the adjustment ignores; a position is held (1); an
--                               unknown answer is 2; otherwise pending (0), as before.
--
--              Existing marks converge on deploy, without an operator step:
--                - a held mark whose event the origin answered lost (its surplus check is still recorded) becomes state 2;
--                - a held mark above its origin's seal whose surplus check was already let go (the next surplus ask lets
--                  an excluded event's check go) becomes pending (0), so the origin is asked where it holds the event and
--                  its answer settles it: held (1) where it holds it, unknown (2) where it lost it. Its bucket is
--                  undecided until then (compared, never repaired), the price of asking once again;
--                - the per-origin counts are rewritten, and the sealed epochs the changed marks cover refold.
--
--              Cost: one EXISTS by primary key per marked event, on an operator's exclusion only. The repair reads the held
--              marks above each origin's seal once, on deploy.
--
--              Number 1596: in the 1591 to 1599 range of round 19.
--
-- Reversal: reversible (the down file restores 663's wh_integrity_exclude; re-stated marks keep their state)
-- Dependencies: 663 (wh_integrity_exclude, copied with the delta; _wh_integrity_exclusion_recount), 1578
--               (wh_origin_surplus_checks), 092 (wh_integrity_seals), 408 (_wh_refold_epochs_covering)
-- Objects: wh_integrity_exclude, _wh_integrity_exclusion_restate_lost
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── wh_integrity_exclude: last word 663, copied whole; 1596 takes the state from the origin's answer ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclude');
-- <docs>resilience/integrity-exclusions#where-the-origin-holds-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Exclude_RefusesOwnEventsEventsWrittenHereMissingAndSupersedingOnes_AndMarksTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Exclude_TakesTheEventOutOfItsDigestEpochAndHeldFold_RecordsWhereTheOriginHoldsIt_AndForgetsItsLedgerRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Unexclude_IsTheExactInverseOfExclude_AndBothAreLoggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionAgreementTests.cs:EventsTheOriginLost_AreMarkedNotHeldThere_SoTheirEpochComparesClean_AndTheSealPassesItAsync</tests>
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
    origin_commit_sequence BIGINT, was_eligible BOOLEAN, disowned BOOLEAN) ON COMMIT DROP;
  TRUNCATE _wh_exclusion_batch;
  INSERT INTO _wh_exclusion_batch SELECT * FROM __SCHEMA__._wh_integrity_exclusion_candidates(p_event_ids, p_service_name);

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
       local_present, reason, marked_by, marked_at, selection_id)
    SELECT b.event_id, b.origin_service_id, b.tenant_scope, b.event_type, b.stream_id,
           -- 1596 (#3292): the origin's answer decides where it holds the event, not whether this side's copy carries a
           -- position: an event the origin answered lost (a surplus check's answer 2) is not held there, whatever position
           -- it was received with, so the adjustment must not remove it from an answer that never counted it.
           CASE WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_surplus_checks c
                             WHERE c.event_id = b.event_id AND c.answer = 2) THEN 2
                WHEN b.origin_commit_sequence IS NOT NULL THEN 1 WHEN b.disowned THEN 2 ELSE 0 END,
           b.origin_commit_sequence, true, btrim(p_reason), btrim(p_requested_by), p_now, p_selection_id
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
'1596 (#3292): a mark of an event the origin answered lost is not held there (state 2). 663 (#2588): excludes the asked received events from integrity: sets EventFlags.IntegrityExcluded, unfolds them from their stream digests, refolds the sealed epochs that counted them, records where their origin holds them, removes their unknown answers and their buckets'' ledger rows, logs the mark per origin. Returns per asked event marked or why not.';



-- ── _wh_integrity_exclusion_restate_lost: the repair, run once below ───────────────────────────────────────────
-- Re-states the held marks the origin's answers contradict, and says how many it changed: a held mark whose event the
-- origin answered lost (its surplus check, answer 2) becomes not held (2); a held mark above its origin's seal with no
-- surplus answer recorded (the next ask let it go once the event was excluded) becomes pending (0), so the origin is asked
-- where it holds the event and its answer settles it. A held mark the origin confirmed (answer 1), or one below the seal,
-- is left alone. Rewrites the counts of the origins it changed and refolds the sealed epochs their marks cover.
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_restate_lost');
-- <docs>resilience/integrity-exclusions#where-the-origin-holds-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:RestateLost_MakesALostHeldMarkNotHeld_AsksAgainAboutAnUnprovenOne_AndLeavesTheRestAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_exclusion_restate_lost(p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_origins UUID[];
  v_mins    BIGINT[];
  v_maxs    BIGINT[];
  v_changed INTEGER;
BEGIN
  WITH lost AS (
    UPDATE __SCHEMA__.wh_integrity_exclusions x SET origin_state = 2
    FROM __SCHEMA__.wh_origin_surplus_checks c
    WHERE c.event_id = x.event_id AND c.answer = 2 AND x.origin_state = 1
    RETURNING x.origin_service_id, x.origin_commit_sequence
  ), unproven AS (
    UPDATE __SCHEMA__.wh_integrity_exclusions x SET origin_state = 0, asked_at = NULL
    WHERE x.origin_state = 1
      AND x.origin_commit_sequence > COALESCE((SELECT s.sealed_through FROM __SCHEMA__.wh_integrity_seals s
                                                WHERE s.origin_service_id = x.origin_service_id), 0)
      -- An answer recorded either way is the origin's word: held stays held, lost is re-stated above.
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_surplus_checks c
                      WHERE c.event_id = x.event_id AND c.answer IN (1, 2))
    RETURNING x.origin_service_id, x.origin_commit_sequence
  ), changed AS (
    SELECT l.origin_service_id, l.origin_commit_sequence FROM lost l
    UNION ALL
    SELECT u.origin_service_id, u.origin_commit_sequence FROM unproven u
  )
  SELECT array_agg(g.origin_service_id), array_agg(g.mn), array_agg(g.mx), COALESCE(sum(g.n), 0)::int
    INTO v_origins, v_mins, v_maxs, v_changed
  FROM (
    SELECT c.origin_service_id, MIN(c.origin_commit_sequence) AS mn, MAX(c.origin_commit_sequence) AS mx, count(*) AS n
    FROM changed c
    GROUP BY c.origin_service_id
  ) g;

  IF v_origins IS NULL THEN
    RETURN 0;
  END IF;
  PERFORM __SCHEMA__._wh_integrity_exclusion_recount(v_origins, p_now);
  PERFORM __SCHEMA__._wh_refold_epochs_covering(r.lane, r.mn, r.mx)
  FROM unnest(v_origins, v_mins, v_maxs) AS r(lane, mn, mx);
  RETURN v_changed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_exclusion_restate_lost(TIMESTAMPTZ) IS
'1596 (#3292): re-states the held integrity exclusion marks the origin''s answers contradict: lost (a surplus check answered 2) becomes not held (2); held above the seal with no surplus answer recorded becomes pending (0), to be asked again. Rewrites the changed origins'' counts and refolds the epochs their marks cover; returns how many marks changed.';

-- The repair, once: existing marks converge on deploy without an operator step.
SELECT __SCHEMA__._wh_integrity_exclusion_restate_lost(NOW());
