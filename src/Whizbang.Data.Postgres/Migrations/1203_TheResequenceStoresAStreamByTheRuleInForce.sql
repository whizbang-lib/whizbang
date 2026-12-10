-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1203_TheResequenceStoresAStreamByTheRuleInForce.sql
-- Date: 2026-12-09
-- Description: The received-stream re-sequence finds, and stores, a stream by the stream order rule in force, and a plan
--              made by another rule is not applied (#2994).
--
--              The re-sequence (#1629) stores a received stream in the order a replay folds it. Under rule 1 it
--              confirmed a stream whose creating event was stamped after its update, instead of repairing it. Under rule
--              2 (1200) it stores the origin's versioned events in version order.
--
--                wh_received_stream_order_window  914's definition copied, with the delta: under rule 2 a stream is a
--                                       candidate when an origin's versioned events are out of version order, its events
--                                       without a version are out of rule 1's order among themselves, or one of them is
--                                       misplaced against the versioned ones (a versioned event stored before it carries
--                                       a higher commit sequence, or the versioned event stored just after it does not).
--                                       A stream in version order is no candidate whatever its sequences say. Under rule
--                                       1 it marks what 914 marked. Still a candidate filter: the planner
--                                       (ReceivedStreamOrder) decides the moves.
--                wh_resequence_stream_by_rule     922's wh_resequence_stream copied under a new name, with the delta: the
--                                       caller names the rule it planned by (p_rule), and a plan made by another rule
--                                       than the one in force is not applied (outcome rule_changed, nothing written).
--                wh_resequence_stream             the name and argument list an earlier release calls, now the same apply
--                                       for a plan made by rule 1: an earlier release plans by rule 1, so once rule 2
--                                       is in force an instance of one that started late cannot store a stream back in
--                                       rule 1's order. Its argument list is unchanged, so no second overload of the
--                                       name exists for a replay of 555 or 922 to leave beside it.
--
--              Rolling deploys: the window and wh_resequence_stream keep the names and argument lists an earlier release
--              calls. While rule 1 is in force every instance, of either release, finds and stores what 914 and 922 did.
--
--              Cost: the window reads the rows it read before and adds window functions over them; the apply adds one
--              primary-key probe of wh_settings per stream it re-sequences. Neither is on the receive, claim or drain
--              path.
--
--              Number 1203: the fourth of the range reserved for #2994 (1200 to 1209).
--
-- Reversal: reversible (the down file restores 914's window and 922's apply, and drops wh_resequence_stream_by_rule)
-- Dependencies: 914 (wh_received_stream_order_window), 922 (wh_resequence_stream), 1200 (the switch)
-- Objects: wh_received_stream_order_window, wh_resequence_stream_by_rule, wh_resequence_stream
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted at apply time (README rule 12).

-- ---------------------------------------------------------------------------------------------
-- wh_received_stream_order_window: 914's definition, a candidate by the stream order rule in force (1203).
-- ---------------------------------------------------------------------------------------------
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_AStreamInItsOriginVersionOrder_IsNotMarked_WhateverItsIdsAsync</tests>
-- <docs>operations/infrastructure/resequencing-received-streams#finding-the-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Window_MarksEveryStreamThePlannerWouldMove_AndNoStreamInOrder_OverEveryArrangementAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_EphemeralCollectiveAndArchivedStreams_AreLeftAloneAndReportedAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.VersionFirst.cs:Window_UnderRuleTwo_MarksEveryStreamThePlannerWouldMove_AndNoPureStreamInOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_order_window(p_after_stream_id UUID, p_window INTEGER)
RETURNS TABLE(stream_id UUID, out_of_order BOOLEAN, skip_reason TEXT) AS $$
  WITH w AS (
    SELECT DISTINCT es.stream_id
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id > p_after_stream_id
    ORDER BY es.stream_id ASC
    LIMIT p_window
  ),
  -- 1203 (#2994): the stream order rule in force, read once.
  rule AS (
    SELECT __SCHEMA__._wh_stream_order_version_first() AS version_first
  ),
  received AS (
    SELECT es.stream_id, es.event_id, es.version, es.origin_service_id,
           COALESCE(es.origin_commit_sequence, 0) AS seq,
           -- 914 (#2800): the origin versions, which order an origin's events that carry them; the id only where not.
           es.origin_stream_version AS ver,
           -- 1203 (#2994): a backbone event of rule 2 carries an origin stream version. Each lag is over the events of
           -- the row's own kind (backbone or not): under rule 1 no event is backbone, and they are 914's lags.
           rule.version_first,
           (rule.version_first AND es.origin_stream_version IS NOT NULL) AS backbone,
           lag(es.event_id) OVER kind AS prev_id,
           lag(es.origin_stream_version) OVER kind AS prev_ver,
           -- 1203: what places an event without a version against the backbone: the row stored just before it, the
           -- highest commit sequence among the versioned events stored before it, and what the origin's events hold.
           lag(es.origin_stream_version IS NOT NULL) OVER stored AS prev_versioned,
           lag(COALESCE(es.origin_commit_sequence, 0)) OVER stored AS prev_seq,
           max(es.origin_commit_sequence) FILTER (WHERE es.origin_stream_version IS NOT NULL)
             OVER (stored ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS versioned_seq_before,
           bool_or(es.origin_stream_version IS NOT NULL) OVER origin_events AS any_versioned,
           bool_or(es.origin_stream_version IS NULL) OVER origin_events AS any_unversioned,
           bool_or(es.origin_commit_sequence IS NULL) OVER origin_events AS any_unsequenced
    FROM __SCHEMA__.wh_event_store es
    JOIN w ON w.stream_id = es.stream_id
    CROSS JOIN rule
    WHERE es.origin_service_id IS NOT NULL
      AND es.origin_service_id <> __EMPTY_UUID__::uuid
    WINDOW origin_events AS (PARTITION BY es.stream_id, es.origin_service_id),
           stored AS (PARTITION BY es.stream_id, es.origin_service_id ORDER BY es.version ASC),
           kind AS (PARTITION BY es.stream_id, es.origin_service_id, (rule.version_first AND es.origin_stream_version IS NOT NULL)
                    ORDER BY es.version ASC)
  ),
  positioned AS (
    SELECT r.stream_id, r.seq,
           lag(r.seq) OVER (PARTITION BY r.stream_id, r.origin_service_id ORDER BY r.version ASC) AS prev_seq
    FROM received r
    -- 1203: rule 2's backbone is ordered by version, whatever its commit sequences say.
    WHERE r.seq > 0 AND NOT r.backbone
  ),
  marked AS (
    SELECT w.stream_id,
           EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id AND NOT r.backbone
                     AND CASE WHEN r.prev_ver IS NOT NULL AND r.ver IS NOT NULL THEN r.prev_ver > r.ver
                              ELSE r.prev_id > r.event_id END)
           OR EXISTS (SELECT 1 FROM positioned p WHERE p.stream_id = w.stream_id AND p.prev_seq > p.seq)
           -- 1203 (#2994), rule 2: the backbone out of its version order (the id breaking a tie).
           OR EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id AND r.backbone
                     AND (r.prev_ver > r.ver OR (r.prev_ver = r.ver AND r.prev_id > r.event_id)))
           -- 1203 (#2994), rule 2: an origin whose events mix versioned and not. An event without a version goes just
           -- before the first versioned event with a higher commit sequence, so it is misplaced when a versioned event
           -- stored before it carries a higher sequence, or when the versioned event stored just after it is not above
           -- it by the highest sequence so far. An origin with an event that has no sequence is placed by ids, which
           -- no window reads: it is always a candidate, and the planner decides.
           OR EXISTS (SELECT 1 FROM received r WHERE r.stream_id = w.stream_id
                     AND r.version_first AND r.any_versioned AND r.any_unversioned
                     AND (r.any_unsequenced
                          OR (NOT r.backbone AND r.versioned_seq_before > r.seq)
                          OR (r.backbone AND NOT r.prev_versioned
                              AND GREATEST(COALESCE(r.versioned_seq_before, 0), r.seq) <= r.prev_seq)))
           AS out_of_order
    FROM w
  )
  SELECT m.stream_id, m.out_of_order,
         CASE
           WHEN NOT m.out_of_order THEN NULL
           WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                        WHERE es.stream_id = m.stream_id AND COALESCE(es.flags, 0) & 8 <> 0) THEN 'Ephemeral'
           WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                        WHERE es.stream_id = m.stream_id AND COALESCE(es.flags, 0) & 1 <> 0) THEN 'Collective'
           WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest am WHERE am.stream_id = m.stream_id)
             OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = m.stream_id) THEN 'Archived'
         END
  FROM marked m
  ORDER BY m.stream_id ASC;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_received_stream_order_window(UUID, INTEGER) IS
'#1629: the next p_window streams after p_after_stream_id, each marked a candidate for the re-sequence (out of its origins'' order by the stream order rule in force), with why an out-of-order stream is left alone (Ephemeral, Collective or Archived, the names of ResequenceSkipReason). Rule 1 (914, #2800): for one origin, a later version holding a lower origin stream version when both carry one (a lower id otherwise), or a later positioned event a lower origin sequence. Rule 2 (1203, #2994): an origin''s versioned events out of version order, its events without a version out of rule 1''s order among themselves, or one of them misplaced against the versioned ones. A candidate filter: the planner (ReceivedStreamOrder) decides the moves. Read-only.';


-- ---------------------------------------------------------------------------------------------
-- wh_resequence_stream_by_rule: 922's wh_resequence_stream, applied only for a plan made by the rule in force (1203).
-- ---------------------------------------------------------------------------------------------
-- <docs>operations/infrastructure/resequencing-received-streams#what-a-re-sequence-changes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_ASingleOriginStoredOutOfOrder_IsStoredInTheOriginsOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Resequence_RewindsEveryPerspectiveOfTheStreamFromItsStart_AndLeavesTheCollectiveSinkAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_AnAppendDuringTheRun_WaitsForIt_AndLandsAfterTheStreamsLastVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_APlanTheStreamNoLongerMatches_ChangesNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_APlanThatIsNotAPermutationOfItsVersions_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:Apply_ACompletionThatRacesTheFlag_LeavesTheRewindAskedForAsync</tests>
-- <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkStreamVersionSqlTests.cs:TheResequence_MovesTheQueuedCopies_WithTheVersionsItRenumbersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/QueuedPerspectiveWorkCarriesItsStreamVersionGuardTests.cs:EveryFunctionThatQueuesPerspectiveWork_WritesItsEventsStreamVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/QueuedPerspectiveWorkCarriesItsStreamVersionGuardTests.cs:EveryFunctionThatRenumbersEvents_KeepsTheQueuedCopiesOfTheirVersionsAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.VersionFirst.cs:Apply_APlanMadeByAnotherRuleThanTheOneInForce_ChangesNothing_SoAMixedFleetStoresOneOrderAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_resequence_stream_by_rule(
  p_stream_id UUID,
  p_event_ids UUID[],
  p_from_versions INTEGER[],
  p_to_versions INTEGER[],
  p_now TIMESTAMPTZ,
  -- 1203 (#2994): the stream order rule the caller planned by.
  p_rule INTEGER
) RETURNS TABLE(outcome TEXT, perspectives_rewound INTEGER, snapshots_removed INTEGER) AS $$
DECLARE
  v_count INTEGER := COALESCE(array_length(p_event_ids, 1), 0);
  v_matched INTEGER;
  v_snapshots INTEGER;
  v_rewound INTEGER;
  v_trigger UUID;
  v_trigger_version BIGINT;
BEGIN
  IF v_count = 0
     OR COALESCE(array_length(p_from_versions, 1), 0) <> v_count
     OR COALESCE(array_length(p_to_versions, 1), 0) <> v_count
     OR (SELECT count(DISTINCT e) FROM unnest(p_event_ids) AS e) <> v_count
     OR (SELECT array_agg(v ORDER BY v ASC) FROM unnest(p_from_versions) AS v)
        IS DISTINCT FROM (SELECT array_agg(v ORDER BY v ASC) FROM unnest(p_to_versions) AS v) THEN
    RAISE EXCEPTION 'wh_resequence_stream: the plan for stream % is not a permutation of the versions its events hold', p_stream_id
      USING ERRCODE = '22023';
  END IF;

  -- The emit chains' lock (re-entrant when the caller already took it), so no append numbers the stream meanwhile.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  -- 1203 (#2994): a plan made by another rule than the one in force is not applied. An instance of an earlier release
  -- plans by rule 1 (wh_resequence_stream below); once rule 2 is in force its plan would store the stream back in the
  -- order rule 2 repaired, and the two would rewind each other's streams for good. Read under the stream's lock, so the
  -- rule cannot change between the check and the renumber for this stream.
  IF p_rule IS DISTINCT FROM __SCHEMA__.wh_stream_order_rule() THEN
    RETURN QUERY SELECT 'rule_changed'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- Every named event must still be where the plan read it; the rows are locked for the renumber.
  SELECT count(*) INTO v_matched
  FROM (
    SELECT es.event_id
    FROM __SCHEMA__.wh_event_store es
    JOIN unnest(p_event_ids, p_from_versions) AS p(event_id, from_version)
      ON p.event_id = es.event_id AND es.version = p.from_version
    WHERE es.stream_id = p_stream_id
    FOR UPDATE OF es
  ) AS held;
  IF v_matched <> v_count THEN
    RETURN QUERY SELECT 'changed'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- Through negatives below zero (a stream may start at version 0), so no intermediate row meets another's version.
  UPDATE __SCHEMA__.wh_event_store es
  SET version = -(es.version + 1)
  WHERE es.stream_id = p_stream_id AND es.event_id = ANY(p_event_ids);

  UPDATE __SCHEMA__.wh_event_store es
  SET version = p.to_version
  FROM unnest(p_event_ids, p_to_versions) AS p(event_id, to_version)
  WHERE es.stream_id = p_stream_id AND es.event_id = p.event_id;

  -- 922 (#2800): the queued work of each moved event follows it, or the claim orders the stream by the old versions.
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET stream_version = p.to_version
  FROM unnest(p_event_ids, p_to_versions) AS p(event_id, to_version)
  WHERE pe.stream_id = p_stream_id AND pe.event_id = p.event_id;

  -- Every snapshot of the stream holds a fold in the old order.
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = p_stream_id;
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  -- The rewind replays from the stream's first event: no snapshot sits below it.
  SELECT es.event_id, es.version INTO v_trigger, v_trigger_version
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY es.version ASC
  LIMIT 1;

  WITH flagged AS (
    UPDATE __SCHEMA__.wh_perspective_cursors c
    SET status = c.status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = v_trigger,
        rewind_flagged_at = p_now,
        rewind_first_flagged_at = COALESCE(c.rewind_first_flagged_at, p_now),
        replayed_through_commit_sequence = NULL
    WHERE c.stream_id = p_stream_id
      AND c.perspective_name <> '__collective__'
    RETURNING c.perspective_name
  ),
  queued AS (
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority,
      stream_version)
    SELECT gen_random_uuid(), p_stream_id, f.perspective_name, v_trigger,
      __SCHEMA__.compute_partition(p_stream_id, 10000), 1, 0, p_now, __PRIORITY_BACKGROUND__, v_trigger_version
    FROM flagged f
    -- A processed row of the trigger (debug mode keeps it) is made pending again; a pending one is left as it is.
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO UPDATE
      SET processed_at = NULL, status = EXCLUDED.status, attempts = 0, error = NULL, failure_reason = NULL,
          instance_id = NULL, lease_expiry = NULL, claimed_at = NULL, scheduled_for = NULL,
          stream_version = EXCLUDED.stream_version
      WHERE __SCHEMA__.wh_perspective_events.processed_at IS NOT NULL
    RETURNING 1
  )
  SELECT count(*) INTO v_rewound FROM flagged;

  RETURN QUERY SELECT 'resequenced'::TEXT, v_rewound, v_snapshots;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_resequence_stream_by_rule(UUID, UUID[], INTEGER[], INTEGER[], TIMESTAMPTZ, INTEGER) IS
'#1629: stores each named event of p_stream_id at its new version (a permutation of the versions they hold, else 22023), under the stream''s lock, when every one is still at its planned old version (else ''changed'' and nothing written); removes the stream''s snapshots and flags every cursor but the collective sink''s RewindRequired at the stream''s first event, queuing that trigger, so its perspectives replay it from the start. 922 (#2800): the queued work of each moved event, and the trigger, carry their new versions. 1203 (#2994): a plan made by another stream order rule (p_rule) than the one in force is not applied: ''rule_changed'' and nothing written.';

-- ---------------------------------------------------------------------------------------------
-- wh_resequence_stream: the call of an earlier release, which plans by rule 1 (1203).
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.VersionFirst.cs:Apply_AnEarlierReleasesCall_WhichNamesNoRule_IsAppliedOnlyWhileRuleOneIsInForceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/OverloadGuardsCoverEveryDefinitionSiteTests.cs:EveryMultiArityFunction_ClearsItsOverloadsAtEveryDefinitionSiteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/RedefinedFunctionsCarryEveryBranchTests.cs:EveryFunctionRedefinedMoreThanOnce_FinalDefinitionCarriesEveryRedefinitionsChangeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_resequence_stream(
  p_stream_id UUID,
  p_event_ids UUID[],
  p_from_versions INTEGER[],
  p_to_versions INTEGER[],
  p_now TIMESTAMPTZ
) RETURNS TABLE(outcome TEXT, perspectives_rewound INTEGER, snapshots_removed INTEGER) AS $$
  -- The caller names no rule: it is an instance of a release that plans by rule 1.
  SELECT r.outcome, r.perspectives_rewound, r.snapshots_removed
  FROM __SCHEMA__.wh_resequence_stream_by_rule(p_stream_id, p_event_ids, p_from_versions, p_to_versions, p_now, 1) r;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_resequence_stream(UUID, UUID[], INTEGER[], INTEGER[], TIMESTAMPTZ) IS
'#1629, 1203 (#2994): the re-sequence apply as a release before the stream order rule calls it. Applies the plan as one made by rule 1 (wh_resequence_stream_by_rule), so it stores what 922 did while rule 1 is in force and answers ''rule_changed'', writing nothing, once rule 2 is.';
