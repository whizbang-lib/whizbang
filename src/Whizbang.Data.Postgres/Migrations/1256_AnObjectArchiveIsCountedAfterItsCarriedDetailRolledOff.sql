-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1256_AnObjectArchiveIsCountedAfterItsCarriedDetailRolledOff.sql
-- Date: 2026-12-11
-- Description: An origin's stream-level window counts a stream archived to its object store after the stream's carried
--              detail rolled off, as it does within the resting period (#3034, #3037).
--
--              1221's window fold counts a stream held only in an object store by the store's position index, when the
--              indexed positions per (tenant, type) are exactly as many as the events its cut carried
--              (wh_stream_digests.carried_count), so the index holds no event the digests leave out. After the resting
--              period wh_roll_off_carried_detail clears the carried columns and keeps carried_at; the sum read NULL as
--              nothing, so the stream was counted live only. A consumer missing an event of it mismatched the window at
--              type level, where the sealed epoch keeps the removed part, and the drill-down named no stream: its seal
--              stayed below the epoch for good.
--
--                the fold        wh_compute_stream_digests_window_archived: 1221's definition copied whole, with the delta:
--                                a bucket whose detail rolled off (carried_count NULL, carried_at set) carries its stored
--                                count without its live events, by the same rule and slot counting as every digest fold.
--                                That is the rule #2927 accepted for a recomputed answer, and the one 1255 follows for a
--                                restore: rolled-off detail is still carried. A bucket that never carried anything
--                                (carried_at NULL) counts nothing, as before.
--
--              Cost: nothing on the emit, claim, inbox or apply path. The fold runs only for a stream-level drill-down page
--              whose asker asked for archived history; the delta adds, only for a rolled-off bucket, one read of that
--              stream's live events of the type through the (stream_id, version) index.
--
--              Rolling deploys: one definition in the database for every instance; an instance of an earlier release
--              does not call the function.
--
--              Number 1256: 1255 to 1259 are this round's (#3037, #3052).
--
-- Reversal: reversible (the down file restores 1221's definition)
-- Dependencies: 460 (the carried columns, wh_roll_off_carried_detail), 1221 (wh_compute_stream_digests_window_archived)
-- Objects: wh_compute_stream_digests_window_archived
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ── wh_compute_stream_digests_window_archived: last word 1221, copied whole; 1256: a rolled-off bucket is still carried ──
-- <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AnObjectArchiveWhoseCarriedDetailRolledOff_IsStillCountedByItsIndexedPositionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AStreamArchivedToAnObjectStore_IsCountedByItsIndexedPositions_WhenTheyAccountForWhatTheCutCarriedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AnObjectArchiveWhoseIndexHoldsAnEventTheCutDidNotCarry_IsNotCountedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceScenarioTests.cs:Scenario_RunToItsFixedPoint_ReachesTheVerdictItRecordsAsync</tests>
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
    -- The index keeps no flags (NULL here): the one rule then reads the type alone, and the count below rules out a flag.
    SELECT p.event_id, p.stream_id, p.event_type, COALESCE(p.tenant_scope, '')
    FROM (SELECT ix.*, NULL::integer AS flags FROM __SCHEMA__.wh_archived_event_positions ix) p
    WHERE p.commit_sequence >= p_since AND p.commit_sequence < p_until
      AND (v_types IS NULL OR p.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(p)
      AND (p_resume_after IS NULL OR p.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = p.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_archived_event_positions q
           WHERE q.stream_id = p.stream_id AND q.event_type = p.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(p.tenant_scope, ''))
          -- 1256 (#3037): a bucket whose carried detail rolled off carries what its cut removed all the same: its stored
          -- count without its live events (the rule #2927 accepted for every recomputed answer), not nothing.
          = (SELECT COALESCE(SUM(CASE
                     WHEN d.carried_count IS NOT NULL THEN d.carried_count
                     WHEN d.carried_at IS NOT NULL THEN d.event_count - (
                       SELECT COUNT(*) FROM __SCHEMA__.wh_event_store es
                       WHERE es.stream_id = d.stream_id AND es.origin_service_id IS NULL
                         AND COALESCE(es.scope ->> 't', '') = d.scope_tenant
                         AND (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END) = d.event_type
                         AND __DIGEST_ELIGIBLE_V2__(es)
                         AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version)))
                   END), 0)
             FROM __SCHEMA__.wh_stream_digests d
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
'1221 (#3034), 1256 (#3037): 662''s windowed stream fold of this service''s own lane, counting at their positions the stream''s events held only in the archive table, and in an object store''s position index where it accounts for every event the cut carried (a rolled-off bucket carrying its stored count without its live events); a stream with a superseding archived event is counted live only.';
