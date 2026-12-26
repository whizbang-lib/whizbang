-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1670_AnExcludedEventTheOriginStillCountsIsMarkedInItsEpoch.sql (#3321): restores 1590's
-- wh_integrity_exclusion_adjustment, 1596's wh_integrity_exclude and 663's wh_integrity_unexclude, summary and recount
-- verbatim. A mark proven counted in an epoch (state 3) becomes unknown to the origin (state 2) again, as an earlier release
-- wrote it, and the columns go.
-- Objects: wh_integrity_exclusions, wh_integrity_exclusion_origins, idx_integrity_exclusions_counted,
--          wh_integrity_exclusion_adjustment, _wh_integrity_exclusion_recount, wh_integrity_exclusion_summary,
--          wh_integrity_exclude, wh_integrity_unexclude
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_adjustment');
-- <docs>resilience/integrity-exclusions#cross-service-agreement</docs>
-- <docs>resilience/stream-integrity#a-placed-child-excluded-after-its-placement</docs>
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
           x.origin_state = 1 AS held,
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
'1590 (#3289): the held marks are read by an index range over the window, the pending ones at any position. 1241 (#3035): a placed child''s mark is removed under the origin''s id. 663 (#2588): per bucket (by stream, or per tenant and type), what the origin''s answer counts that this side excluded: the XOR of the held marks'' four digest lanes and their count inside the window [p_since, p_until) of origin commit sequences (all of them without one), and the pending marks, which leave the bucket undecided.';

SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_exclusion_recount');
-- <docs>resilience/integrity-exclusions#metrics</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Summary_CountsEachOriginsMarksByState_AndAnOriginWithNoneHasNoRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_exclusion_recount(p_origins UUID[], p_now TIMESTAMPTZ)
RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_integrity_exclusion_origins AS o
    (origin_service_id, excluded_count, pending_count, unknown_count, updated_at)
  SELECT x.origin_service_id, count(*), count(*) FILTER (WHERE x.origin_state = 0),
         count(*) FILTER (WHERE x.origin_state = 2), p_now
  FROM __SCHEMA__.wh_integrity_exclusions x
  WHERE x.origin_service_id = ANY(p_origins)
  GROUP BY x.origin_service_id
  ON CONFLICT (origin_service_id) DO UPDATE
    SET excluded_count = EXCLUDED.excluded_count, pending_count = EXCLUDED.pending_count,
        unknown_count = EXCLUDED.unknown_count, updated_at = EXCLUDED.updated_at;

  DELETE FROM __SCHEMA__.wh_integrity_exclusion_origins o
  WHERE o.origin_service_id = ANY(p_origins)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.origin_service_id = o.origin_service_id);
END;
$$ LANGUAGE plpgsql;

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_exclusion_summary');
-- <docs>resilience/integrity-exclusions#the-summary</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Summary_CountsEachOriginsMarksByState_AndAnOriginWithNoneHasNoRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_exclusion_summary(p_origin UUID)
RETURNS TABLE(origin_service_id UUID, excluded_count BIGINT, pending_count BIGINT, unknown_count BIGINT,
              last_marked_at TIMESTAMPTZ, open_requests BIGINT) AS $$
  SELECT o.origin_service_id, o.excluded_count, o.pending_count, o.unknown_count,
         (SELECT max(x.marked_at) FROM __SCHEMA__.wh_integrity_exclusions x WHERE x.origin_service_id = o.origin_service_id),
         (SELECT count(*) FROM __SCHEMA__.wh_integrity_exclusion_requests r WHERE r.status = 'Pending')
  FROM __SCHEMA__.wh_integrity_exclusion_origins o
  WHERE p_origin IS NULL OR o.origin_service_id = p_origin
  ORDER BY o.origin_service_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_exclusion_summary(UUID) IS
'663 (#2588): per origin (or the one asked), the integrity exclusions it has, how many are pending an answer and how many the origin does not know, when the last was made, and the requests still open.';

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

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_unexclude');
-- <docs>resilience/integrity-exclusions#marking-and-unmarking</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionSqlTests.cs:Unexclude_IsTheExactInverseOfExclude_AndBothAreLoggedAsync</tests>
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
BEGIN
  IF NULLIF(btrim(COALESCE(p_reason, '')), '') IS NULL OR NULLIF(btrim(COALESCE(p_requested_by, '')), '') IS NULL THEN
    RAISE EXCEPTION 'wh_integrity_unexclude: a reason and who asked are required';
  END IF;

  CREATE TEMP TABLE IF NOT EXISTS _wh_unexclusion_batch (
    event_id UUID PRIMARY KEY, origin_service_id UUID, tenant_scope TEXT, event_type TEXT, stream_id UUID,
    origin_commit_sequence BIGINT, now_eligible BOOLEAN NOT NULL DEFAULT false) ON COMMIT DROP;
  TRUNCATE _wh_unexclusion_batch;
  INSERT INTO _wh_unexclusion_batch (event_id, origin_service_id, tenant_scope, event_type, stream_id)
  SELECT x.event_id, x.origin_service_id, x.tenant_scope, x.event_type, x.stream_id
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
      RETURNING es.event_id, es.event_type, es.flags, es.origin_commit_sequence
    )
    UPDATE _wh_unexclusion_batch b
    SET origin_commit_sequence = c.origin_commit_sequence, now_eligible = COALESCE(__DIGEST_ELIGIBLE_V2__(c), false)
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
'663 (#2588): reverses integrity exclusions, the exact inverse of wh_integrity_exclude: clears the flag, folds each event back into its stream digest, refolds the sealed epochs, removes the marks and the buckets'' ledger rows, logs the unmark per origin. Returns per asked event unmarked or not_excluded.';

UPDATE __SCHEMA__.wh_integrity_exclusions SET origin_state = 2 WHERE origin_state = 3;
DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_exclusions_counted;
-- RECLAIM: not required: a null column takes no space, and few marks hold one.
ALTER TABLE __SCHEMA__.wh_integrity_exclusions DROP COLUMN IF EXISTS counted_from;
-- RECLAIM: not required: a null column takes no space, and few marks hold one.
ALTER TABLE __SCHEMA__.wh_integrity_exclusions DROP COLUMN IF EXISTS counted_until;
-- RECLAIM: not required: a null column takes no space, and few marks hold one.
ALTER TABLE __SCHEMA__.wh_integrity_exclusions DROP COLUMN IF EXISTS counted_proven_at;
-- RECLAIM: not required: the table holds one row per origin.
ALTER TABLE __SCHEMA__.wh_integrity_exclusion_origins DROP COLUMN IF EXISTS counted_count;
SELECT __SCHEMA__._wh_integrity_exclusion_recount(ARRAY(SELECT o.origin_service_id FROM __SCHEMA__.wh_integrity_exclusion_origins o), NOW());
COMMENT ON TABLE __SCHEMA__.wh_integrity_exclusions IS
'663 (#2588): received events an operator excluded from integrity checks, one row per event, with where the origin holds it (0 pending, 1 held at origin_commit_sequence, 2 unknown to the origin). The comparison removes state 1 marks from the origin''s answer and treats a bucket with a state 0 mark as undecided.';
