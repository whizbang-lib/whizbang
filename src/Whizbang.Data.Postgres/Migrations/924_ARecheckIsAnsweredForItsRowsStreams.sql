-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 924_ARecheckIsAnsweredForItsRowsStreams.sql
-- Date: 2026-12-04
-- Description: A stream-level re-check names the streams of its ledger rows, and the origin answers those streams alone,
--              in one page (#2815).
--
--              A re-check asked for every stream of a type over a row's window, paged, and a walk follows at most
--              MaxManifestPagesPerAudit pages of a window per audit interval, so in a type with more streams in one
--              window than that many pages hold, rows on later pages were never compared.
--
--                wh_compute_stream_digests_window_streams (new): wh_compute_stream_digests_window (last word 662) copied
--                  whole under a new name, with the page cursor and the page bound replaced by a list of streams: the
--                  window's digests of exactly those streams, unpaged. The eligibility rule (version 2), the slot rule
--                  and the fold are the same, so the digests equal the paged function's for the same streams. Each
--                  branch reads the streams through the store's (stream_id, version) index.
--
--              Number 924: 917 to 919 are taken by changes in flight; 907 and 910 are this branch's earlier changes.
--
-- Reversal: reversible (the function goes; an origin then answers a re-check over every stream of its types, paged)
-- Dependencies: 662 (wh_compute_stream_digests_window, the eligibility rule version 2), 461 (_wh_slot_id,
--               _wh_is_slot_anchor), 336 (_wh_digest_lane)
-- Objects: wh_compute_stream_digests_window_streams
-- Constants: the double-underscore tokens in this file (for example __DIGEST_ELIGIBLE_V2__) are substituted at apply
--            time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_compute_stream_digests_window_streams');

-- The window [p_since, p_until) of the lane, folded per (tenant, type, stream) for exactly p_streams. A stream with nothing
-- in the window has no row.
-- <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:TheByStreamWindowFold_EqualsThePagedFoldForTheAskedStreams_AndNamesNoOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compute_stream_digests_window_streams(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_streams        UUID[],        -- 924 (#2815): only these streams, unpaged
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, stream_id UUID, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER,
                id_lo BIGINT, id_hi BIGINT)
LANGUAGE plpgsql STABLE
SET plan_cache_mode = force_custom_plan
AS $$
DECLARE
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_types   TEXT[];
  v_settled TIMESTAMPTZ := p_now - make_interval(secs => p_settle_seconds);
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(DISTINCT __SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  RETURN QUERY
  WITH win AS (
    -- One branch per lane (332), each with the window as a direct range on its own indexed column. Exactly one is live
    -- per call; under the custom plan the other is pruned and the type list is a constant the planner can index.
    -- 461 (#2364): a superseding key counts as its slot, once, at its first copy's place and in its type bucket.
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS w_event, es.stream_id AS w_stream, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS w_type,
           COALESCE(es.scope ->> 't', '') AS w_tenant
    FROM __SCHEMA__.wh_event_store es
    WHERE p_origin_lane IS NULL AND es.origin_service_id IS NULL
      AND es.commit_sequence >= p_since AND es.commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < v_settled
      AND es.stream_id = ANY(COALESCE(p_streams, ARRAY[]::UUID[]))
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE p_origin_lane IS NOT NULL AND es.origin_service_id = p_origin_lane
      AND es.origin_commit_sequence >= p_since AND es.origin_commit_sequence < p_until
      AND es.supersede_slot_at IS NULL
      AND (v_types IS NULL OR es.event_type = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < v_settled
      AND es.stream_id = ANY(COALESCE(p_streams, ARRAY[]::UUID[]))
    UNION ALL
    SELECT CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, es.stream_id, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text, COALESCE(es.scope ->> 't', '')
    FROM __SCHEMA__.wh_event_store es
    WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL) OR es.origin_service_id = p_origin_lane)
      AND es.supersede_slot_at >= p_since AND es.supersede_slot_at < p_until
      -- A row with an inherited place carries a key, so its bucket type is this expression, which the index holds.
      AND (v_types IS NULL OR COALESCE(es.supersede_slot_type, es.event_type) = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < v_settled
      AND es.stream_id = ANY(COALESCE(p_streams, ARRAY[]::UUID[]))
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


COMMENT ON FUNCTION __SCHEMA__.wh_compute_stream_digests_window_streams(UUID, TEXT[], BIGINT, BIGINT, UUID[], TIMESTAMPTZ, INTEGER) IS
'924 (#2815): wh_compute_stream_digests_window''s fold of [p_since, p_until) for exactly p_streams, unpaged: the origin''s answer to a re-check that names its rows'' streams.';
