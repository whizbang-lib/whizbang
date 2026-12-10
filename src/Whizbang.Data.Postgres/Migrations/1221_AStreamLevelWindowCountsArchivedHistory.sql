-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1221_AStreamLevelWindowCountsArchivedHistory.sql
-- Date: 2026-12-10
-- Description: An origin's stream-level window counts the history it holds only in its archive, when the asker asks
--              for it (#3034).
--
--              An origin archives a whole stream once its own seal covers it, and by default does not wait for its
--              consumers (Sealing:CutWaitsForConsumers). A consumer that never received one event of the stream holds the
--              rest. Its audit mismatches the window at type level, because a sealed epoch keeps what a cut removed
--              (460), and drills down to stream level; but the origin's windowed stream fold
--              (wh_compute_stream_digests_window) reads the live store only, so the archived stream is not named, the
--              drill-down finds no stream to repair, and the consumer's seal stays below the epoch for good. The archive
--              read-through that would resend the event (#2970) is never reached.
--
--                the fold        wh_compute_stream_digests_window_archived: the window fold of this service's own lane
--                                (662's wh_compute_stream_digests_window, copied whole for the local lane) plus, at their
--                                positions, the stream's events held only in the archive:
--                                  - the archive table (wh_event_archive), folded by the same eligibility rule as every
--                                    digest fold, from its own flags and type;
--                                  - an object store's position index (wh_archived_event_positions, 800), which keeps no
--                                    flags: a stream is counted only when, per (tenant, type), its indexed positions are
--                                    exactly as many as the events its cut carried (wh_stream_digests.carried_count, 460),
--                                    so the index holds no event the digests leave out. Otherwise the stream is counted
--                                    live only, as before.
--                                A stream with a superseding event in its archive is counted live only, as before: a
--                                superseding event counts as its key's slot, which its archive row cannot say. Paging is
--                                over whole streams, live and archived together, as 662's fold pages.
--                the indexes     idx_event_archive_local_position (the archive table's own-lane rows by position) and
--                                idx_event_archive_received_position (received rows by origin and origin position, for the
--                                consumer's fold, which runs as inline SQL in the coordinator), and
--                                idx_archived_event_positions_position (the object index by position).
--
--              Cost: nothing on the emit, claim, inbox or apply path. The fold runs only for a stream-level drill-down page
--              whose asker asked for it; its archive branches read the window's range of the three indexes. The indexes
--              are built once on tables an archive writes into, not on the event store.
--
--              Rolling deploys: the function is new and called only by an instance on this release, answering an ask that
--              names CountsArchivedHistory; an instance of an earlier release, and an asker that does not ask, keep 662's
--              fold. A consumer counts its own archived history only on the echo, so a pair with either side on an earlier
--              release compares live history only, as before.
--
--              Number 1221: 1220 to 1229 are this round's (#3014, #3024, #3034).
--
-- Reversal: reversible (the down file drops the function and the three indexes)
-- Dependencies: 085 and 262 (wh_event_archive and its position columns), 460 (wh_stream_digests.carried_count),
--               662 (wh_compute_stream_digests_window), 800 (wh_archived_event_positions)
-- Objects: wh_compute_stream_digests_window_archived, idx_event_archive_local_position, idx_event_archive_received_position,
--          idx_archived_event_positions_position
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE INDEX IF NOT EXISTS idx_event_archive_local_position
  ON __SCHEMA__.wh_event_archive (commit_sequence)
  WHERE origin_service_id IS NULL AND commit_sequence IS NOT NULL;

CREATE INDEX IF NOT EXISTS idx_event_archive_received_position
  ON __SCHEMA__.wh_event_archive (origin_service_id, origin_commit_sequence)
  WHERE origin_service_id IS NOT NULL AND origin_commit_sequence IS NOT NULL;

CREATE INDEX IF NOT EXISTS idx_archived_event_positions_position
  ON __SCHEMA__.wh_archived_event_positions (commit_sequence);

-- <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AStreamArchivedToTheTable_IsCountedInTheWindow_WhereTheLiveFoldLeavesItOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_ArchivedEventsTheDigestsLeaveOut_AreNotCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AStreamWithASupersedingEventInItsArchive_IsCountedLiveOnly_AsBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AStreamArchivedToAnObjectStore_IsCountedByItsIndexedPositions_WhenTheyAccountForWhatTheCutCarriedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AnObjectArchiveWhoseIndexHoldsAnEventTheCutDidNotCarry_IsNotCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/IntegrityEraFixtureTests.cs:EachEra_RunThroughTheWholeEngine_ConvergesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived(
  p_origin_lane    UUID,          -- must be NULL: only this service's own lane has an archive to count
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_resume_after   UUID,          -- page start: only streams above this id (NULL = from the first)
  p_max_streams    INTEGER,       -- whole streams on this page
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT)
LANGUAGE plpgsql STABLE
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  v_types   TEXT[];
  v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
BEGIN
  IF p_origin_lane IS NOT NULL THEN
    RETURN;   -- a received lane's archived history is folded by its holder, as a consumer, never answered.
  END IF;
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(DISTINCT __SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  RETURN QUERY
  WITH win AS (
    -- 662's local-lane branches, copied whole.
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS w_event, es.stream_id AS w_stream, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS w_type,
           COALESCE(es.scope ->> 't', '') AS w_tenant
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.commit_sequence >= p_since AND es.commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < v_settled
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < v_settled
      AND (p_resume_after IS NULL OR es.stream_id > p_resume_after)
    UNION ALL
    -- 1221 (#3034): the archive table's own-lane events at their positions, unless the stream's archive holds a
    -- superseding event (EventFlags.Superseding, 128).
    SELECT a.event_id, a.stream_id, a.event_type::text, COALESCE(a.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.origin_service_id IS NULL
      AND a.commit_sequence >= p_since AND a.commit_sequence < p_until
      AND (v_types IS NULL OR a.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(a)
      AND a.created_at < v_settled
      AND (p_resume_after IS NULL OR a.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x
                      WHERE x.stream_id = a.stream_id AND COALESCE(x.flags, 0) & 128 <> 0)
    UNION ALL
    -- 1221 (#3034): an object store's indexed positions, for a stream whose index holds exactly as many events of each
    -- (tenant, type) as its cut carried, and which keeps nothing in the archive table.
    SELECT p.event_id, p.stream_id, p.event_type, COALESCE(p.tenant_scope, '')
    FROM __SCHEMA__.wh_archived_event_positions p
    WHERE p.commit_sequence >= p_since AND p.commit_sequence < p_until
      AND (v_types IS NULL OR p.event_type = ANY(v_types))
      AND split_part(p.event_type, ',', 1) <> ALL(__DIGEST_EXEMPT_TYPES__)
      AND (p_resume_after IS NULL OR p.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = p.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_archived_event_positions q
           WHERE q.stream_id = p.stream_id AND q.event_type = p.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(p.tenant_scope, ''))
          = (SELECT COALESCE(SUM(d.carried_count), 0) FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = __EMPTY_UUID__::uuid AND d.stream_id = p.stream_id
               AND d.event_type = p.event_type AND d.scope_tenant = COALESCE(p.tenant_scope, ''))
  ),
  last_picked AS (
    -- The page's last stream: the p_max_streams-th distinct stream id in order. Every row up to it is on the page.
    SELECT pk.w_stream
    FROM (SELECT DISTINCT w.w_stream FROM win w ORDER BY w.w_stream LIMIT p_max_streams) pk
    ORDER BY pk.w_stream DESC
    LIMIT 1
  )
  SELECT w.w_tenant, w.w_type, w.w_stream,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 0)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 1)),
         COUNT(*)::int,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 2)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 3))
  FROM win w
  WHERE w.w_stream <= (SELECT lp.w_stream FROM last_picked lp)
  GROUP BY 1, 2, 3
  ORDER BY 3, 1, 2;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived(UUID, TEXT[], BIGINT, BIGINT, UUID, INTEGER, TIMESTAMPTZ, INTEGER) IS
'1221 (#3034): 662''s windowed stream fold of this service''s own lane, counting at their positions the stream''s events held only in the archive table, and in an object store''s position index where it accounts for every event the cut carried; a stream with a superseding archived event is counted live only.';
