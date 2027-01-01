-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1956_AnEarlierEvictionRecordIsCorrectedWhenItIsRead.sql
-- Date: 2026-12-31
-- Description: An eviction record an earlier release stored too low is corrected when a coverage audit reads it (#3444).
--
--              Before 1955 a record held the commit sequence of the cursor's last event by version. Where an earlier
--              version held a higher one, the audit reported the evicted row as a gap. _wh_correct_eviction_records takes
--              the (stream, perspective) pairs an audit page is about to report and raises each such record to the
--              highest commit sequence the row had folded, when the stored data proves it: every event past the record
--              that the audit would owe the perspective
--                is a lower version than the event the record names,
--                was stored before the eviction, by more than p_margin (the audit's settle window: two clocks and the
--                  transaction that stored the event lie between the two times),
--                and is not still queued for the perspective.
--              Otherwise the record is left as it is: the pair is reported and rebuilt, and its next eviction records by
--              1955's rule. A record written by that rule (position_rule = 1) is never touched.
--
--              Cost: nothing is walked and nothing runs at migration time. A call reads the records of at most one
--              page's gaps, and the events of the streams whose record an earlier release wrote. A record is corrected
--              once.
--
--              Rolling deploy: an instance of an earlier release never calls it and reads a corrected record as it reads
--              any other. A record being written is skipped, not waited for.
--
-- Reversal: reversible (the down file drops the function; corrected records stay)
-- Dependencies: 1955 (wh_perspective_evictions.position_rule)
-- Objects: _wh_correct_eviction_records
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('_wh_correct_eviction_records');

-- The pairs are p_stream_ids and p_perspective_names, place by place. Returns the records corrected.
-- <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
-- <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:ARecordAnEarlierReleaseStored_IsCorrectedWhenTheAuditReadsIt_AndIsNoGapAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AnEarlierRecord_IsLeftAlone_WhereItCannotBeToldThatTheRowHadFoldedTheEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:AnEarlierRecord_IsNotRaisedPastAnEventStillQueuedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs:ARecordWrittenByTheRuleInForce_IsNeverCorrectedAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEvictionRecordTests.cs:AnEarlierRecord_IsCorrected_OnlyWhereEveryEventWasStoredBeforeTheEvictionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_correct_eviction_records(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_margin INTERVAL)
RETURNS INTEGER AS $$
DECLARE
  v_corrected INTEGER := 0;
BEGIN
  WITH earlier AS MATERIALIZED (
    SELECT ev.stream_id, ev.perspective_name, ev.folded_through, ev.evicted_at
      FROM unnest(p_stream_ids, p_perspective_names) AS a(stream_id, perspective_name)
      JOIN __SCHEMA__.wh_perspective_evictions ev
        ON ev.stream_id = a.stream_id AND ev.perspective_name = a.perspective_name
     WHERE ev.position_rule IS NULL
     ORDER BY ev.stream_id, ev.perspective_name
       FOR UPDATE OF ev SKIP LOCKED
  ), proven AS (
    SELECT r.stream_id, r.perspective_name, f.folded_through
      FROM earlier r
      CROSS JOIN LATERAL (
        SELECT array_agg(DISTINCT ma.normalized_message_type::text) AS types
          FROM __SCHEMA__.wh_message_associations ma
         WHERE ma.association_type = __CATEGORY_PERSPECTIVE__ AND ma.target_name = r.perspective_name) t
      CROSS JOIN LATERAL (
        SELECT es.version
          FROM __SCHEMA__.wh_event_store es
         WHERE es.stream_id = r.stream_id AND es.commit_sequence = r.folded_through
         ORDER BY es.version LIMIT 1) last_folded
      CROSS JOIN LATERAL (
        SELECT MAX(es.commit_sequence) AS folded_through,
               bool_and(es.version < last_folded.version AND es.created_at < r.evicted_at - p_margin AND pe.event_id IS NULL) AS holds
          FROM __SCHEMA__.wh_event_store es
          LEFT JOIN __SCHEMA__.wh_perspective_events pe
            ON pe.stream_id = es.stream_id AND pe.perspective_name = r.perspective_name AND pe.event_id = es.event_id
           AND pe.processed_at IS NULL
         WHERE es.stream_id = r.stream_id
           AND es.commit_sequence > r.folded_through
           AND es.event_type = ANY(t.types)
           -- the audit owes a perspective no ephemeral event
           AND COALESCE(es.flags, 0) & 8 = 0) f
     WHERE f.holds
  )
  UPDATE __SCHEMA__.wh_perspective_evictions ev
     SET folded_through = p.folded_through, position_rule = 1
    FROM proven p
   WHERE ev.stream_id = p.stream_id AND ev.perspective_name = p.perspective_name;
  GET DIAGNOSTICS v_corrected = ROW_COUNT;

  RETURN v_corrected;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_correct_eviction_records(UUID[], TEXT[], INTERVAL) IS
  'Issue #3444: raises the eviction records of the given (stream, perspective) pairs that an earlier release stored at the '
  'last version''s commit sequence to the highest one folded, where every event past the record is a lower version stored '
  'more than p_margin before the eviction and not queued. Any other record is left as it is. Returns the records corrected.';
