-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1259_ARecheckOfNamedStreamsCountsArchivedHistory.sql
-- Date: 2026-12-11
-- Description: An origin's answer to a stream-level ask that names its streams (a ledger re-check, #2815) counts the
--              history it holds only in its archives, or kept the positions of when it purged it, when the asker asks for
--              it (#3034, #3052).
--
--              A drill-down page counts that history since 1221 (and 1256, 1257), so a consumer missing an event of an
--              archived or purged stream records the stream's deficit. The ledger re-check then asks for the row's streams
--              by name, and the origin answered a named ask from its live store only (924's fold): the purged or archived
--              stream answered as holding nothing in the window. The re-check read the row as moved and let it go, the next
--              audit drilled down and recorded it again, and a loss recorded once (#3052) was recorded every cycle.
--
--                the fold        wh_compute_stream_digests_window_archived_streams (new): 1257's fold of this service's own
--                                lane, copied whole, for the named streams only and unpaged, as 924's fold answers a named
--                                ask: every branch keeps the stream filter in place of the page cursor. The origin uses it
--                                for a named ask that asks for archived history (RequestIntegrityManifest.CountsArchivedHistory)
--                                and echoes that it did, so the asker folds its own archived history of the streams the
--                                same way, as for a drill-down page.
--
--              Cost: nothing on the emit, claim, inbox or apply path. The fold runs only for a re-check that asks for it,
--              over the streams it names, through the same indexes as 1257's branches plus each stream's own.
--
--              Rolling deploys: the function is new and called only by an instance on this release answering an ask that
--              names CountsArchivedHistory; an instance of an earlier release, and an asker that does not ask, keep 924's
--              fold, as before.
--
--              Number 1259: 1255 to 1259 are this round's (#3037, #3052).
--
-- Reversal: reversible (the down file drops the function)
-- Dependencies: 924 (the named ask), 1257 (wh_compute_stream_digests_window_archived, copied)
-- Objects: wh_compute_stream_digests_window_archived_streams
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryStreamWindowSqlTests.cs:Origin_ANamedAskCountingArchivedHistory_CountsTheNamedStreamsAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived_streams(
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_streams        UUID[],        -- only these streams, unpaged (924's rule)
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
      AND es.stream_id = ANY(p_streams)
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE es.origin_service_id IS NULL
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < v_settled
      AND es.stream_id = ANY(p_streams)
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
      AND a.stream_id = ANY(p_streams)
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
      AND p.stream_id = ANY(p_streams)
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
      AND pp.stream_id = ANY(p_streams)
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
  )
  SELECT w.w_tenant, w.w_type, w.w_stream,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 0)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 1)),
         COUNT(*)::int,
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 2)),
         bit_xor(__SCHEMA__._wh_digest_lane(w.w_event, 3))
  FROM win w
  GROUP BY 1, 2, 3
  ORDER BY 3, 1, 2;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_compute_stream_digests_window_archived_streams(TEXT[], BIGINT, BIGINT, UUID[], TIMESTAMPTZ, INTEGER) IS
'1259 (#3034, #3052): 1257''s windowed stream fold of this service''s own lane (live history, the archive table, an object store''s position index and the positions a purge kept), for the named streams only and unpaged, as 924''s fold answers a named ask.';
