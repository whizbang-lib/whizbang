-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1257_APurgedEventIsCountedAtStreamLevel.sql
-- Date: 2026-12-11
-- Description: An origin's stream-level window counts the events it purged at the positions the purge kept, so a
--              consumer missing one is named a deficit instead of left out (#3052).
--
--              A purge carries its stream's digest (460) and keeps the position of each event this service wrote that it
--              removes (1175): the sealed epochs still count the purged events. The origin's stream-level window (1221,
--              1256) read the live store and its archives only, so a consumer that never received one event of a purged
--              stream mismatched the window at type level, the drill-down named no stream, nothing was recorded, and the
--              same drill-down and its warning repeated every audit.
--
--                the fold        wh_compute_stream_digests_window_archived: 1256's definition copied whole, with the
--                                delta: a branch over wh_purged_event_positions, counted at each kept position for a
--                                stream whose kept positions per (tenant, type) are exactly as many as the events its
--                                bucket carries (1256's rule, a rolled-off bucket included), and which holds nothing in
--                                either archive. The record keeps no flags: the one eligibility rule reads the type, and
--                                the count rules out an event the digests leave out, as for the object index. Otherwise
--                                the stream is counted as before.
--                the indexes     wh_purged_event_positions (stream_id) and (event_type, commit_sequence): the branch reads
--                                the window by type and range and counts a stream's kept positions; the table had only its
--                                primary key (event_id), which the position answer (wh_origin_positions_of) probes. Neither
--                                changes that probe. Built in the migration's transaction: the table grows only with purges.
--
--              Cost: nothing on the emit, claim, inbox or apply path. A purge inserts its kept positions as before, now
--              into two more indexes. The fold runs only for a stream-level drill-down page whose asker asked for archived
--              history; the branch reads the window's range of the asked types through the new index.
--
--              Rolling deploys: one definition in the database for every instance; an instance of an earlier release does
--              not call the function.
--
--              Number 1257: 1255 to 1259 are this round's (#3037, #3052).
--
-- Reversal: reversible (the down file restores 1256's definition and drops the two indexes)
-- Dependencies: 1175 (wh_purged_event_positions), 1256 (wh_compute_stream_digests_window_archived)
-- Objects: wh_compute_stream_digests_window_archived, idx_purged_event_positions_stream,
--          idx_purged_event_positions_type_commit
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE INDEX IF NOT EXISTS idx_purged_event_positions_stream
  ON __SCHEMA__.wh_purged_event_positions (stream_id);
CREATE INDEX IF NOT EXISTS idx_purged_event_positions_type_commit
  ON __SCHEMA__.wh_purged_event_positions (event_type, commit_sequence);

-- ── wh_compute_stream_digests_window_archived: last word 1256, copied whole; 1257: the positions a purge kept ──
-- <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AStreamPurgedWithItsPositionsKept_IsCountedInTheWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_AnObjectArchiveWhoseCarriedDetailRolledOff_IsStillCountedByItsIndexedPositionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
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

    UNION ALL
    -- 1257 (#3052): the positions a purge kept of this service's events (1175), for a stream whose kept positions per
    -- (tenant, type) are exactly as many as the events its bucket carries (1256's rule), and which holds nothing in either
    -- archive. The record keeps no flags (NULL here): the one rule then reads the type alone, and the count rules out a
    -- flag, as for the object index.
    SELECT pp.event_id, pp.stream_id, pp.event_type, COALESCE(pp.tenant_scope, '')
    FROM (SELECT px.*, NULL::integer AS flags FROM __SCHEMA__.wh_purged_event_positions px) pp
    WHERE pp.commit_sequence >= p_since AND pp.commit_sequence < p_until
      AND (v_types IS NULL OR pp.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(pp)
      AND (p_resume_after IS NULL OR pp.stream_id > p_resume_after)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive x WHERE x.stream_id = pp.stream_id)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archived_event_positions x WHERE x.stream_id = pp.stream_id)
      AND (SELECT COUNT(*) FROM __SCHEMA__.wh_purged_event_positions q
           WHERE q.stream_id = pp.stream_id AND q.event_type = pp.event_type
             AND COALESCE(q.tenant_scope, '') = COALESCE(pp.tenant_scope, ''))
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
             WHERE d.origin_service_id = __EMPTY_UUID__::uuid AND d.stream_id = pp.stream_id
               AND d.event_type = pp.event_type AND d.scope_tenant = COALESCE(pp.tenant_scope, ''))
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
'1221 (#3034), 1256 (#3037), 1257 (#3052): 662''s windowed stream fold of this service''s own lane, counting at their positions the stream''s events held only in the archive table, and in an object store''s position index where it accounts for every event the cut carried (a rolled-off bucket carrying its stored count without its live events); and the positions a purge kept where they account for every event the cut carried; a stream with a superseding archived event is counted live only.';
