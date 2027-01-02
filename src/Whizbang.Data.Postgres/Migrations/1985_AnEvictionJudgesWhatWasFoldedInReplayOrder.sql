-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1985_AnEvictionJudgesWhatWasFoldedInReplayOrder.sql
-- Date: 2027-01-01
-- Description: The record an eviction leaves is right for a stream a replay folds out of version order (#3524).
--
--              1955 took every event of a higher version than the cursor's last event for one the row had not folded. A
--              received stream whose events carry no origin stream version is folded in another order (by the origin's
--              commit sequence, or by id), so a rebuild can leave the cursor below the highest version. The record then
--              stopped just below an event the row had folded: every audit reported the evicted row, the rebuild brought
--              it back, and retention evicted it again with the same record.
--
--                _wh_replay_places_past                 (new) the places the replay folds a stream's events in, asked of the
--                                 one SQL definition of that order, wh_received_stream_order (1511), and never decided here
--                _wh_evict_perspective_row_companions   (1955's, redefined whole) an event past the cursor by version is
--                                 folded too where its place is before the cursor's event's
--                wh_perspective_evictions.position_rule 2 on a record written by this rule
--
--              Two writers place a cursor: a rebuild leaves it on the last event in replay order, a live fold on the
--              highest version. So an event is unfolded only when it is past the cursor in both orders, or still queued.
--              One that is past it by version and before it in replay order was folded only by a replay that read it, so it
--              counts as folded only when it was stored no later than the cursor was written, or the cursor's replay read
--              through its commit sequence. Where that cannot be told from a batched completion, which leaves processed_at
--              alone, the record stays low: the row is rebuilt once, and the rebuild writes the time.
--
--              Not changed, and why:
--                _wh_record_journaled_evictions (1955) has no cursor and compares no versions: what was stored before the
--                  eviction and is not queued was folded, in any order.
--                _wh_correct_eviction_records (1956) still raises only what it can prove. A record written too low before
--                  this migration does not say where its cursor stood, so it reads like one that stopped below an event lost
--                  from the queue, and raising it could hide that event. It heals instead: the audit reports the row, one
--                  rebuild folds it, and its next eviction records by this rule.
--
--              Cost: no index, no write and no lock is added. A removed cursor costs one probe of idx_event_store_stream
--              above the cursor's version; only a stream with a received event there is read a second time, to order it.
--
--              Rolling deploy: the function lives in the database, so an instance of an earlier release writes by the new
--              rule too.
--
-- Reversal: reversible (the down file restores 1955's definition and drops the function; records stay)
-- Dependencies: 1955 (_wh_evict_perspective_row_companions), 1511 (wh_received_stream_order), 1200 (_wh_stream_order_version_first)
-- Objects: _wh_replay_places_past, _wh_evict_perspective_row_companions
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

COMMENT ON COLUMN __SCHEMA__.wh_perspective_evictions.position_rule IS
  'How folded_through was decided. 2: the highest commit sequence folded, in replay order (#3524). 1: the highest folded, by '
  'version, by the journal or by a correction (#3444). Null: the commit sequence of the last event by version, as an earlier '
  'release wrote it.';

-- _wh_replay_places_past: the place of each received event of p_stream_id in the order a replay of p_event_types folds
-- them, on the scale of the stream's versions. Empty when no received event of those types is past p_version: the order
-- then decides nothing the versions do not. A local event keeps its version as its place, and is not returned.
-- <docs>fundamentals/perspectives/row-retention#an-eviction-records-how-far-the-row-folded</docs>
-- <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.ReplayOrder.cs:ThePlacesAnEvictionReads_AreThoseOfTheOneOrder_AndAreReadOnlyWhereTheyCanMatterAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.OneRule.cs:TheOrder_InSqlAndInCSharp_AgreeOverGeneratedStreams_UnderBothRulesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_replay_places_past(
  p_stream_id UUID,
  p_version BIGINT,
  p_event_types TEXT[])
RETURNS TABLE(event_id UUID, place BIGINT) AS $$
BEGIN
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_event_store es
     WHERE es.stream_id = p_stream_id AND es.version > p_version
       AND es.origin_service_id IS NOT NULL
       AND es.event_type = ANY(p_event_types)) THEN
    RETURN;
  END IF;

  RETURN QUERY
  SELECT o.event_id, o.ordered_version
    FROM __SCHEMA__.wh_received_stream_order(p_stream_id, __SCHEMA__._wh_stream_order_version_first(), p_event_types) o;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_replay_places_past(UUID, BIGINT, TEXT[]) IS
  'Issue #3524: the place of each received event of a stream in the order a replay of the given types folds them '
  '(wh_received_stream_order, under the rule in force). Empty when no received event of those types is past p_version.';

-- _wh_evict_perspective_row_companions: 1955's, whole, judging what the row had folded in replay order (1985). Every
-- eviction path calls it after deleting the records, in the same transaction.
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AnEvictedRecord_OfAModelNoCollectiveCovers_RecordsNoAbsenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveModelRegistrationSqlTests.cs:AnEvictedRecord_OfAModelRegisteredBeforeItsFirstApply_RecordsItsAbsenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H38_EvictedRowWokenByAnEvent_CaughtUpBeforeTheWakingEvent_OrNotAsync</tests>
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AStreamWhoseFirstVersionHasTheHighestCommitSequence_IsNoGapOnceEvicted_UntilAnEventArrivesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AnEviction_ReadsOnlyTheEvictedStreamsEvents_WhateverTheStoreHoldsAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEvictionRecordTests.cs:AnEviction_RecordsTheHighestCommitSequenceFolded_NotTheLastVersionsAsync</tests>
-- <docs>fundamentals/perspectives/row-retention#an-eviction-records-how-far-the-row-folded</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.ReplayOrder.cs:AReceivedStreamWithNoOriginVersions_RebuiltOutOfVersionOrder_IsNoGapOnceEvictedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.ReplayOrder.cs:AnEventStoredAfterTheReplayAndBeforeTheEviction_StaysAGapAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.ReplayOrder.cs:AStreamMixingEventsWithAndWithoutAnOriginVersion_IsJudgedInTheOrderTheReplayUsesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(
  p_table_name TEXT,
  p_row_ids UUID[])
RETURNS INTEGER AS $$
DECLARE
  v_names     TEXT[];
  v_cursors   INTEGER := 0;
  v_snapshots INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_row_ids), 0) = 0 THEN
    RETURN 0;
  END IF;

  SELECT array_agg(DISTINCT n.perspective_name)
    INTO v_names
    FROM __SCHEMA__.wh_perspective_registry r
    CROSS JOIN LATERAL unnest(r.perspective_names) AS n(perspective_name)
   WHERE r.table_name = p_table_name;

  IF v_names IS NULL THEN
    RETURN 0;
  END IF;

  -- 1353 (#3028 addendum A.7): the departure of each evicted record, before its cursors go. 1354: of a model a collective
  -- handler names (registered, and not retired), so a model no collective covers records nothing.
  PERFORM __SCHEMA__._wh_collective_depart(
            reg.clr_type_name, ids.row_id, COALESCE(lf.life_id, fe.event_id, ids.row_id), 4::SMALLINT,
            le.scope ->> 't', le.event_id, le.commit_sequence, NULL)
     FROM unnest(p_row_ids) AS ids(row_id)
     CROSS JOIN (
       SELECT DISTINCT r.clr_type_name
         FROM __SCHEMA__.wh_perspective_registry r
         JOIN __SCHEMA__.wh_collective_models m ON m.model_name = r.clr_type_name AND m.retired_at IS NULL
        WHERE r.table_name = p_table_name) reg
     LEFT JOIN LATERAL (
       SELECT x.event_id, x.commit_sequence, x.scope
         FROM (
           SELECT e.event_id, e.commit_sequence, e.scope, 0 AS pick
             FROM __SCHEMA__.wh_perspective_cursors c
             JOIN __SCHEMA__.wh_event_store e ON e.event_id = c.last_event_id
            WHERE c.stream_id = ids.row_id AND c.perspective_name = ANY(v_names)
           UNION ALL
           (SELECT e.event_id, e.commit_sequence, e.scope, 1
              FROM __SCHEMA__.wh_event_store e
             WHERE e.stream_id = ids.row_id
             ORDER BY e.version DESC LIMIT 1)) x
        ORDER BY x.pick, x.commit_sequence DESC NULLS LAST
        LIMIT 1) le ON TRUE
     LEFT JOIN LATERAL (
       SELECT s.life_id
         FROM __SCHEMA__.wh_collective_stamps s
         JOIN __SCHEMA__.wh_collective_models m ON m.model_key = s.model_key
        WHERE m.model_name = reg.clr_type_name AND s.row_id = ids.row_id
        ORDER BY s.seq DESC LIMIT 1) lf ON TRUE
     LEFT JOIN LATERAL (
       SELECT e.event_id FROM __SCHEMA__.wh_event_store e
        WHERE e.stream_id = ids.row_id ORDER BY e.version LIMIT 1) fe ON TRUE;

  -- 854 (#2726): the removed cursors' positions become the eviction record, in the same statement.
  -- 1955 (#3444): the position is the highest commit sequence the row had folded, kept below any event it had not. Each
  -- stream's events are read once per removed cursor, through idx_event_store_stream.
  -- 1985 (#3524): an event of a higher version than the cursor's is folded too where it takes its place before the
  -- cursor's event in replay order, unless it was stored after the cursor was written and no replay read through it.
  WITH removed AS (
    DELETE FROM __SCHEMA__.wh_perspective_cursors c
     WHERE c.stream_id = ANY(p_row_ids)
       AND c.perspective_name = ANY(v_names)
    RETURNING c.stream_id, c.perspective_name, c.last_event_id, c.processed_at, c.replayed_through_commit_sequence
  ), folds AS MATERIALIZED (
    SELECT ma.target_name::text AS perspective_name, array_agg(DISTINCT ma.normalized_message_type::text) AS types
      FROM __SCHEMA__.wh_message_associations ma
     WHERE ma.association_type = __CATEGORY_PERSPECTIVE__ AND ma.target_name = ANY(v_names)
     GROUP BY ma.target_name
  ), recorded AS (
    INSERT INTO __SCHEMA__.wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at, position_rule)
    SELECT r.stream_id, r.perspective_name, p.folded_through, NOW(), 2
      FROM removed r
      JOIN __SCHEMA__.wh_event_store le ON le.event_id = r.last_event_id AND le.commit_sequence IS NOT NULL
      LEFT JOIN folds f ON f.perspective_name = r.perspective_name
      CROSS JOIN LATERAL (
        SELECT LEAST(
                 MAX(e.commit_sequence) FILTER (WHERE e.event_id = le.event_id
                                                   OR (e.is_folded_type AND NOT e.is_queued AND e.is_reached)),
                 -- the audit owes a perspective no ephemeral event
                 MIN(e.commit_sequence) FILTER (WHERE e.is_folded_type AND e.is_durable
                                                  AND (e.is_queued OR NOT e.is_reached)) - 1) AS folded_through
          FROM (
            SELECT x.event_id, x.commit_sequence, x.is_queued, x.is_durable, x.is_folded_type,
                   x.version <= le.version
                     OR (COALESCE(x.place < MAX(x.place) FILTER (WHERE x.event_id = le.event_id) OVER (), FALSE)
                         AND (x.created_at <= r.processed_at
                              OR x.commit_sequence <= COALESCE(r.replayed_through_commit_sequence, -1))) AS is_reached
              FROM (
                SELECT es.event_id, es.version, es.commit_sequence, es.created_at, pe.event_id IS NOT NULL AS is_queued,
                       COALESCE(es.flags, 0) & 8 = 0 AS is_durable,
                       COALESCE(es.event_type = ANY(f.types), FALSE) AS is_folded_type,
                       -- a local event, or a stream the order decides nothing for: its version
                       COALESCE(o.place, es.version) AS place
                  FROM __SCHEMA__.wh_event_store es
                  LEFT JOIN __SCHEMA__._wh_replay_places_past(r.stream_id, le.version, f.types) o ON o.event_id = es.event_id
                  LEFT JOIN __SCHEMA__.wh_perspective_events pe
                    ON pe.stream_id = es.stream_id AND pe.perspective_name = r.perspective_name AND pe.event_id = es.event_id
                   AND pe.processed_at IS NULL
                 WHERE es.stream_id = r.stream_id AND es.commit_sequence IS NOT NULL) x) e) p
    ON CONFLICT (stream_id, perspective_name) DO UPDATE
      SET folded_through = EXCLUDED.folded_through, evicted_at = EXCLUDED.evicted_at, position_rule = EXCLUDED.position_rule
  )
  SELECT count(*) INTO v_cursors FROM removed;

  DELETE FROM __SCHEMA__.wh_perspective_snapshots s
   USING (
     SELECT sn.stream_id, sn.perspective_name, sn.snapshot_event_id,
            ROW_NUMBER() OVER (
              -- 620 (#2463): the latest floor and the latest tip are kept apart, so a tip never costs the row its floor.
              PARTITION BY sn.stream_id, sn.perspective_name, sn.is_tip
              ORDER BY sn.snapshot_version DESC NULLS LAST, sn.sequence_number DESC) AS rn
       FROM __SCHEMA__.wh_perspective_snapshots sn
      WHERE sn.stream_id = ANY(p_row_ids)
        AND sn.perspective_name = ANY(v_names)) ranked
   WHERE ranked.rn > 1
     AND s.stream_id = ranked.stream_id
     AND s.perspective_name = ranked.perspective_name
     AND s.snapshot_event_id = ranked.snapshot_event_id;
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  RETURN v_cursors + v_snapshots;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__._wh_evict_perspective_row_companions(TEXT, UUID[]) IS
  'Issue #1483: for rows just evicted from a perspective table, removes each folding perspective''s '
  'cursor and all but its latest snapshot for those streams. Called by every eviction path. 620 (#2463): the latest '
  'floor and the latest tip snapshot are each kept. 854 (#2726): each removed cursor leaves an eviction record. '
  '1353 (#3028): each evicted record of a model a collective has reached records its departure (an absence, kind 4). '
  '1354 (#3028): only a model a collective handler names records one: registered when its host starts, and not retired. '
  '1955 (#3444): the eviction record names the highest commit sequence folded, not the last version''s. '
  '1985 (#3524): what was folded is judged in replay order where that is not version order.';
