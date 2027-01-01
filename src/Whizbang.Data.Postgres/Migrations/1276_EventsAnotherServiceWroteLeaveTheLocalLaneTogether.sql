-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1276_EventsAnotherServiceWroteLeaveTheLocalLaneTogether.sql
-- Date: 2026-12-10
-- Description: Events an earlier release's lane return moved into the local lane, whose first hop names the known service
--              that wrote them, go back to that service's lane in one pass (#3047).
--
--              1275 stops the lane return (792, 1036) from taking another service's events for this one's. What it took
--              before stays in the local lane: the re-attribution walk (325) would file such a row under its writer, but
--              it walks forward from a cursor that had passed them, and it starts over only when the ownership map
--              changes, then one window of history per transaction, so the rows would leave the local lane a few at a
--              time, each window recording its own rewrite of this service's history.
--
--                the return   wh_integrity_return_to_writers (new): for the given event types (the caller passes the
--                             local-lane types another service owns), the local rows whose first hop names a known
--                             service other than this one (_wh_first_hop_known_origin, the rule 983 and 985 file a
--                             misattributed row by) move to that service's lane, at most p_limit of them, lowest position
--                             first, all in the caller's one transaction, through 985's move helper
--                             (_wh_integrity_move_origins: no origin position, digests through the shared fold, a
--                             fan-out child marked, both lanes' ledger buckets re-armed). The store's triggers (592)
--                             refold, at commit, each sealed local epoch the rows left, once, and bump the origin
--                             generation once, the rewrite naming the moved types (1172). A row whose first hop names
--                             this service, or no known service, stays: it was written here, or nothing says otherwise.
--
--              Cost: one range of idx_event_store_type_commit_sequence per type and one primary-key probe of each local
--              row's body. The caller runs it once per ownership map, in the maintenance cycle; not on the emit, claim or
--              inbox paths.
--
--              Number 1276: 1275 to 1279 are this change's.
--
-- Reversal: reversible (the down file drops the function; rows already returned stay with their writer, which is correct)
-- Dependencies: 046 (idx_event_store_commit_sequence), 592 (the store's touch triggers), 985 (_wh_first_hop_known_origin,
--               _wh_integrity_move_origins), 1172 (the rewrite's types)
-- Objects: wh_integrity_return_to_writers
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_return_to_writers');
-- <docs>resilience/stream-integrity#another-services-events-leave-the-local-lane-together</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.cs:ReturnToWriters_MovesEveryLocalRowItsFirstHopSaysAnotherServiceWrote_InOneRewriteAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.cs:ReturnToWriters_ARowWrittenHereOrNamingNoKnownService_StaysAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaneReturnWriterSqlTests.cs:ReturnToWriters_StopsAtItsLimit_LowestPositionFirstAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceLaneSplitTests.cs:OriginEventsAnEarlierReleaseMovedIntoTheConsumersOwnLane_GoBackToTheOrigin_InOneRewriteAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_return_to_writers(
  p_event_types TEXT[],
  p_limit INTEGER
) RETURNS TABLE(event_type TEXT, writer_service_id UUID, returned_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_local_service_id UUID;
  v_ids UUID[];
  v_streams UUID[];
  v_tenants TEXT[];
  v_types TEXT[];
  v_from UUID[];
  v_writers UUID[];
  v_sequences BIGINT[];
  v_digested BOOLEAN[];
  v_marks BOOLEAN[];
BEGIN
  SELECT sc.service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config sc LIMIT 1;

  SELECT array_agg(c.event_id), array_agg(c.stream_id), array_agg(c.tenant_scope), array_agg(c.event_type),
         array_agg(__EMPTY_UUID__::uuid), array_agg(c.writer), array_agg(NULL::bigint), array_agg(c.digested), array_agg(c.mark)
    INTO v_ids, v_streams, v_tenants, v_types, v_from, v_writers, v_sequences, v_digested, v_marks
  FROM (
    SELECT r.event_id, r.stream_id, r.tenant_scope, r.event_type, r.writer, r.digested,
           -- 985: a fan-out child that moves on its first hop's word keeps the word (AnsweredByWriter).
           COALESCE(r.flags, 0) & 4 <> 0 AS mark
    FROM (
      SELECT es.event_id, es.stream_id, COALESCE(es.scope ->> 't', '') AS tenant_scope, es.event_type, es.flags,
             es.commit_sequence, __DIGEST_ELIGIBLE_V2__(es) AS digested,
             __SCHEMA__._wh_first_hop_known_origin(es.event_id, eb.metadata, es.flags, NULL) AS writer
      FROM (SELECT DISTINCT u.t FROM unnest(p_event_types) AS u(t) WHERE u.t IS NOT NULL) t
      JOIN __SCHEMA__.wh_event_store es
        ON es.event_type = t.t AND es.commit_sequence IS NOT NULL AND es.origin_service_id IS NULL
      LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    ) r
    WHERE r.writer IS NOT NULL
      AND r.writer IS DISTINCT FROM v_local_service_id
    ORDER BY r.commit_sequence
    LIMIT GREATEST(p_limit, 0)
  ) c;

  IF v_ids IS NULL THEN
    RETURN;
  END IF;

  -- No sequences: the local epochs the rows leave are refolded by the store's triggers at commit, with one bump.
  PERFORM __SCHEMA__._wh_integrity_move_origins(v_ids, v_streams, v_tenants, v_types, v_from, v_writers, v_sequences,
                                                v_digested, v_marks);

  RETURN QUERY
  SELECT m.event_type, m.writer, COUNT(*)::int
  FROM unnest(v_types, v_writers) AS m(event_type, writer)
  GROUP BY m.event_type, m.writer
  ORDER BY m.event_type, m.writer;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_return_to_writers(TEXT[], INTEGER) IS
  '1276 (#3047): moves to its writer''s lane each local row of p_event_types whose first hop names a known service other '
  'than this one, at most p_limit, lowest position first, in the caller''s one transaction through _wh_integrity_move_origins. '
  'The store''s triggers refold the sealed local epochs they left at commit and bump the origin generation once. Returns '
  'the rows moved per type and writer.';
