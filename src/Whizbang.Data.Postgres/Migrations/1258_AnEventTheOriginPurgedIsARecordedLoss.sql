-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1258_AnEventTheOriginPurgedIsARecordedLoss.sql
-- Date: 2026-12-11
-- Description: An event the origin purged before the consumer received it is recorded once as a loss repair cannot
--              change, and its window is not drilled down again (#3052).
--
--              Since 1257 the origin's stream-level window counts the positions a purge kept, so the consumer's drill-down
--              names the purged stream it is missing an event of, and records the deficit in its repair ledger. Nobody can
--              redeliver it: the origin's answer carries nothing, and without more the repair is asked, given up and
--              re-armed forever (#3015), and the type-level mismatch of the window is drilled down again every audit.
--
--                wh_integrity_purged_streams    the origin's side: of the streams a redelivery request named that its
--                                answer did not reach, those it purged (a stream purge marker, perspective '*', or a
--                                kept position). The answer's last bundle names them (RedeliveryComposite.PurgedStreamIds).
--                wh_integrity_mark_purged_streams_unhealable   the consumer's side: marks its deficit rows of those
--                                streams under that origin as ones repair cannot change (unhealable_at, 249), returning
--                                the rows marked so each is reported once. A marked row is not asked for again and is
--                                reported again only if either side's digest changes, as every unhealable row.
--                wh_integrity_ledger.lost_at   (new) set with the mark: the loss is final. While the row stays marked
--                                unhealable, the ledger re-check (wh_integrity_claim_ledger_recheck_rearming, 1170's,
--                                copied whole with that delta in each lane) neither re-checks nor re-arms it: re-armed,
--                                it was asked of the origin again and given up again forever (#3015). A changed digest on
--                                either side still lifts the unhealable mark (249), and the row is then judged as any other.
--                wh_integrity_window_mismatch_is_recorded_loss   the consumer's side: whether a window's type-level
--                                difference is exactly what its unhealable stream rows of the (tenant, type) record over
--                                their windows inside it (both hash lanes and the count). The audit then does not drill
--                                the window down again; any other difference beside them and it does.
--
--              Cost: nothing on the emit, claim, inbox or apply path. The origin's read runs once per redelivery answer
--              that left a named stream unreached, by primary key (the markers) and the new stream index (the kept
--              positions, 1257). The mark runs once per such answer received. The recorded-loss read runs once per
--              mismatched (tenant, type) of a windowed type-level comparison, through the ledger's primary key prefix.
--
--              Rolling deploys: an origin on an earlier release names no purged stream, and a consumer on an earlier
--              release ignores the field: both keep today's repair loop, no worse. The recorded-loss read is the
--              consumer's own.
--
--              Number 1258: 1255 to 1259 are this round's (#3037, #3052).
--
-- Reversal: lossy (the down file drops the three functions, restores 1170's claim and drops lost_at; rows already marked
--           stay unhealable, and are re-checked and re-armed again as every unhealable row)
-- Dependencies: 090 (wh_integrity_ledger), 249 (unhealable_at), 979 (the ledger's window parts), 1170 (the claim), 1175
--               (wh_purged_event_positions), 1257 (its stream index)
-- Objects: wh_integrity_purged_streams, wh_integrity_mark_purged_streams_unhealable,
--          wh_integrity_window_mismatch_is_recorded_loss, wh_integrity_ledger.lost_at, wh_integrity_claim_ledger_recheck_rearming
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger ADD COLUMN IF NOT EXISTS lost_at TIMESTAMPTZ NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.lost_at IS
  '1258 (#3052): when the origin answered that it purged this row''s stream, so no answer will bring the missing events. Set with unhealable_at; while both are set the ledger re-check neither re-checks nor re-arms the row.';

-- <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs:PurgedStreams_NamesOnlyTheStreamsAPurgeRecorded_ByMarkerOrKeptPositionAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_purged_streams(p_stream_ids UUID[])
RETURNS TABLE(stream_id UUID)
LANGUAGE sql STABLE
AS $$
  SELECT DISTINCT s.id
  FROM unnest(p_stream_ids) AS s(id)
  WHERE EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_purge_markers m WHERE m.stream_id = s.id AND m.perspective_name = '*')
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_purged_event_positions p WHERE p.stream_id = s.id)
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_purged_streams(UUID[]) IS
'1258 (#3052): of the given streams, those this service purged (a stream purge marker for every perspective, or a position a purge kept): no redelivery from it can bring their purged events back.';

-- <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs:MarkPurgedStreams_MarksThatOriginsDeficitRowsOfThoseStreams_EachOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_mark_purged_streams_unhealable(
  p_origin_service_id UUID,
  p_stream_ids        UUID[],
  p_now               TIMESTAMPTZ
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET unhealable_at = p_now,
      lost_at       = p_now,
      last_touched  = p_now
  WHERE l.origin_service_id = p_origin_service_id
    AND l.stream_id = ANY(p_stream_ids)
    AND l.stream_id <> __EMPTY_UUID__::uuid
    AND l.is_deficit IS TRUE
    AND l.unhealable_at IS NULL
  RETURNING l.tenant_scope, l.event_type, l.stream_id;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_mark_purged_streams_unhealable(UUID, UUID[], TIMESTAMPTZ) IS
'1258 (#3052): marks the deficit rows of the given streams under the origin as ones repair cannot change, because the origin answered that it purged them, and returns the rows this call marked (a row already marked is not returned), so each is reported once.';

-- <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs:RecordedLoss_AccountsForAWindowsMismatch_OnlyWhenItsUnhealableRowsExplainAllOfItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_window_mismatch_is_recorded_loss(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_since             BIGINT,
  p_until             BIGINT,
  p_difference_lo     BIGINT,
  p_difference_hi     BIGINT,
  p_difference_count  BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT COUNT(*) > 0
     AND COUNT(*) = COUNT(x.olo) AND COUNT(*) = COUNT(x.ohi) AND COUNT(*) = COUNT(x.llo) AND COUNT(*) = COUNT(x.lhi)
     AND COUNT(*) = COUNT(x.d)
     AND bit_xor(x.olo # x.llo) = p_difference_lo
     AND bit_xor(x.ohi # x.lhi) = p_difference_hi
     AND SUM(x.d) = p_difference_count
  FROM __SCHEMA__.wh_integrity_ledger l
  CROSS JOIN LATERAL unnest(l.window_parts_from, l.window_parts_until, l.window_parts_deficit,
                            l.window_parts_origin_lo, l.window_parts_origin_hi,
                            l.window_parts_local_lo, l.window_parts_local_hi) AS x(f, u, d, olo, ohi, llo, lhi)
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = COALESCE(p_tenant_scope, '')
    AND l.event_type = p_event_type
    AND l.stream_id <> __EMPTY_UUID__::uuid
    AND l.unhealable_at IS NOT NULL
    AND x.f >= p_since AND x.u <= p_until
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_window_mismatch_is_recorded_loss(UUID, TEXT, TEXT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT) IS
'1258 (#3052): whether the unhealable stream rows of the (tenant, type) under the origin, over their windows inside [p_since, p_until), account for the whole type-level difference of that window (both hash lanes and the count): a window whose mismatch is a recorded loss is not drilled down again.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_ledger_recheck_rearming');

-- ── wh_integrity_claim_ledger_recheck_rearming: last word 1170, copied whole; 1258: a final loss is left alone ──
-- <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PurgedStreamRecordedLossSqlTests.cs:ClaimLedgerRecheck_ARowMarkedAsAFinalLoss_IsNeitherRecheckedNorReArmed_UntilTheMarkIsLiftedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedBeforeReceiptTests.cs:AnEventTheOriginPurgedBeforeTheConsumerReceivedIt_IsRecorded_AndNotAskedForEveryCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(
  p_origin_ids      UUID[],
  p_reported_before TIMESTAMPTZ,
  p_now             TIMESTAMPTZ,
  p_limit           INTEGER,
  p_max_attempts    INTEGER,
  p_rearm_first     INTERVAL,
  p_rearm_max       INTERVAL,
  -- 996 (#2903): an answered row last asked at or before this instant is asked again; NULL (an older release's call)
  -- leaves the lane as 404 drew it.
  p_answer_wait_before TIMESTAMPTZ DEFAULT NULL
) RETURNS TABLE (
  origin_service_id UUID,
  tenant_scope      TEXT,
  event_type        TEXT,
  stream_id         UUID,
  window_from       BIGINT,
  window_until      BIGINT,
  healed            BOOLEAN,
  was_open          BOOLEAN,
  rearmed           BOOLEAN,
  reopened          BOOLEAN
)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
DECLARE
  v_origins UUID[];
  v_tenants TEXT[];
  v_types   TEXT[];
  v_streams UUID[];
  v_claimed INTEGER;
BEGIN
  -- 404 (#2259): the answered lane first, through idx_integrity_ledger_answered (996). 996 (#2903): a row asked about
  -- since its answer is in the lane again once that ask is older than the answer wait while the answer is younger than the
  -- threshold. A compared answer removes the row, moves its window or clears answered_at, so a row still answered after an
  -- ask is one whose answer was never compared: refused by the compare gate or the pair guard, dropped by the generation
  -- guard, never sent, or lost to a restart. Without this it waited out the threshold although the repair had healed it.
  SELECT array_agg(a.origin_service_id), array_agg(a.tenant_scope), array_agg(a.event_type), array_agg(a.stream_id)
  INTO v_origins, v_tenants, v_types, v_streams
  FROM (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.answered_at IS NOT NULL
      -- 1258 (#3052): a loss the origin declared final is neither re-checked nor re-armed while it stays marked.
      AND NOT (l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL)
      AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
           OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before))
    ORDER BY l.answered_at ASC, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  ) a;
  v_claimed := COALESCE(cardinality(v_streams), 0);

  -- 1170 (#2965): the given-up lane. Only this claim judges a row repair gave up on (the stored-digest heal on a stream
  -- archived here, the re-arm after its back-off), and the stale lane takes a row only once its last report is older than
  -- the threshold. The hourly audit re-reports a divergence it still sees every 60 to 80 minutes, always under the
  -- threshold, so a given-up row the audit kept seeing was never judged, and its window pinned the seal. This lane takes
  -- such a row once its last re-check is older than the threshold (so at most once per threshold, as the stale lane does),
  -- or at once when its re-arm is due, whatever its last report. Through idx_integrity_ledger_given_up (1170): the marked
  -- rows only. A row at the attempt budget without a mark predates 320's mark and is left to the stale lane, as before.
  -- The answered lane's predicate is left out, so no row is taken twice.
  IF v_claimed < p_limit THEN
    SELECT v_origins || COALESCE(array_agg(g.origin_service_id), ARRAY[]::uuid[]),
           v_tenants || COALESCE(array_agg(g.tenant_scope), ARRAY[]::text[]),
           v_types || COALESCE(array_agg(g.event_type), ARRAY[]::text[]),
           v_streams || COALESCE(array_agg(g.stream_id), ARRAY[]::uuid[])
    INTO v_origins, v_tenants, v_types, v_streams
    FROM (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.origin_service_id = ANY(p_origin_ids)
        AND l.stream_id <> __EMPTY_UUID__::uuid
        AND (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
        -- 1258 (#3052): a loss the origin declared final is neither re-checked nor re-armed while it stays marked.
        AND NOT (l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL)
        AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before
             OR __SCHEMA__._wh_integrity_rearm_due(
                  l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
                  l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now))
        AND NOT (l.answered_at IS NOT NULL
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
                      OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before)))
      ORDER BY l.rechecked_at ASC NULLS FIRST, l.first_seen_at ASC
      LIMIT p_limit - v_claimed
      FOR UPDATE SKIP LOCKED
    ) g;
    v_claimed := COALESCE(cardinality(v_streams), 0);
  END IF;

  -- The rest of the bound: the stale rows, as 375 claims them. SKIP LOCKED does not skip the rows this call just locked,
  -- so the answered lane's rows are left out by its predicate: with room left, that lane took every row it could. 1170: and
  -- so are the given-up lane's.
  IF v_claimed < p_limit THEN
    SELECT v_origins || COALESCE(array_agg(s.origin_service_id), ARRAY[]::uuid[]),
           v_tenants || COALESCE(array_agg(s.tenant_scope), ARRAY[]::text[]),
           v_types || COALESCE(array_agg(s.event_type), ARRAY[]::text[]),
           v_streams || COALESCE(array_agg(s.stream_id), ARRAY[]::uuid[])
    INTO v_origins, v_tenants, v_types, v_streams
    FROM (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.origin_service_id = ANY(p_origin_ids)
        AND l.stream_id <> __EMPTY_UUID__::uuid
        AND COALESCE(l.last_reported_at, l.first_seen_at) < p_reported_before
        -- 1258 (#3052): a loss the origin declared final is neither re-checked nor re-armed while it stays marked.
        AND NOT (l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL)
        AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before)
        -- 996 (#2903): the answered lane's predicate, so no row is taken by both lanes.
        AND NOT (l.answered_at IS NOT NULL
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
                      OR (l.rechecked_at <= p_answer_wait_before AND l.answered_at > p_reported_before)))
        -- 1170 (#2965): the given-up lane's predicate, so no row is taken by both lanes.
        AND NOT ((l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
                 AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before
                      OR __SCHEMA__._wh_integrity_rearm_due(
                           l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until,
                           l.first_seen_at, l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now)))
      ORDER BY COALESCE(l.last_reported_at, l.first_seen_at) ASC, l.first_seen_at ASC
      LIMIT p_limit - v_claimed
      FOR UPDATE SKIP LOCKED
    ) s;
  END IF;

  IF COALESCE(cardinality(v_streams), 0) = 0 THEN
    RETURN;
  END IF;

  -- 881 (#2742): one statement judges and writes every claimed row, by primary key: a row repair gave up on is healed
  -- by its stored digest on a stream archived here, or re-armed when its back-off has passed.
  RETURN QUERY
  WITH judged AS MATERIALIZED (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id,
           l.unhealable_at IS NOT NULL AS was_unhealable,
           -- A stamp as 404's: an answered row at the answer's time when that is later than the clock.
           CASE WHEN l.answered_at IS NOT NULL AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at)
                THEN GREATEST(p_now, l.answered_at) ELSE p_now END AS stamp,
           CASE WHEN __SCHEMA__._wh_integrity_gave_up(l.unhealable_at, l.exhausted_at, l.repair_attempts, p_max_attempts)
                THEN __SCHEMA__._wh_integrity_archived_stream_heals(
                       l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi)
                ELSE false END AS heals,
           __SCHEMA__._wh_integrity_rearm_due(
             l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
             l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now) AS due
    FROM unnest(v_origins, v_tenants, v_types, v_streams) AS k(origin, tenant, etype, sid)
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = k.origin AND l.tenant_scope = k.tenant AND l.event_type = k.etype AND l.stream_id = k.sid
  ),
  cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING judged j
    WHERE j.heals
      AND l.origin_service_id = j.origin_service_id AND l.tenant_scope = j.tenant_scope
      AND l.event_type = j.event_type AND l.stream_id = j.stream_id
    RETURNING l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
              true AS healed, NOT j.was_unhealable AS was_open, false AS rearmed, false AS reopened
  ),
  stamped AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET rechecked_at         = j.stamp,
        repair_attempts      = CASE WHEN j.due THEN 0 ELSE l.repair_attempts END,
        last_repair_at       = CASE WHEN j.due THEN NULL ELSE l.last_repair_at END,
        unhealable_at        = CASE WHEN j.due THEN NULL ELSE l.unhealable_at END,
        exhausted_at         = CASE WHEN j.due THEN NULL ELSE l.exhausted_at END,
        answer_pending_until = CASE WHEN j.due THEN NULL ELSE l.answer_pending_until END,
        answered_at          = CASE WHEN j.due THEN NULL ELSE l.answered_at END,
        walk_after           = CASE WHEN j.due THEN NULL ELSE l.walk_after END,
        walk_request_id      = CASE WHEN j.due THEN NULL ELSE l.walk_request_id END,
        given_up_rearms      = l.given_up_rearms + CASE WHEN j.due THEN 1 ELSE 0 END,
        -- 980 (#2861): a fresh ladder for every window the row holds.
        window_parts_unhealable_at = CASE WHEN j.due THEN NULL ELSE l.window_parts_unhealable_at END,
        last_touched         = CASE WHEN j.due THEN p_now ELSE l.last_touched END
    FROM judged j
    WHERE NOT j.heals
      AND l.origin_service_id = j.origin_service_id AND l.tenant_scope = j.tenant_scope
      AND l.event_type = j.event_type AND l.stream_id = j.stream_id
    RETURNING l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.window_from, l.window_until,
              false AS healed, false AS was_open, j.due AS rearmed, j.due AND j.was_unhealable AS reopened
  )
  SELECT c.origin_service_id, c.tenant_scope, c.event_type, c.stream_id, c.window_from, c.window_until,
         c.healed, c.was_open, c.rearmed, c.reopened
  FROM cured c
  UNION ALL
  SELECT s.origin_service_id, s.tenant_scope, s.event_type, s.stream_id, s.window_from, s.window_until,
         s.healed, s.was_open, s.rearmed, s.reopened
  FROM stamped s;
END;
$$;
COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(UUID[], TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL, TIMESTAMPTZ) IS
'1258 (#3052): no lane takes a row marked unhealable as a loss the origin declared final (lost_at). 1170 (#2965): between the answered and the stale lanes, takes a row marked unhealable or exhausted whose last re-check is older than p_reported_before, or whose re-arm is due, whatever its last report, so the audit re-reporting a divergence it still sees no longer keeps a given-up row from its heal or its re-arm. 996 (#2903): the answered lane also takes a row asked about since its answer whose last ask was at or before p_answer_wait_before while its answer is younger than p_reported_before: that ask''s answer was never compared, so the row is asked again instead of waiting out the threshold. p_answer_wait_before NULL (an older release''s call) claims as before. 980 (#2861): a re-armed row also clears every window''s given-up mark. 881 (#2742): claims per-stream ledger rows for the idle re-check exactly as 404''s wh_integrity_claim_ledger_recheck does, then removes as healed each claimed row repair gave up on that is on a stream archived here with a stored whole-stream digest equal to the origin digest it recorded (healed, was_open), and gives each other one whose back-off has passed a fresh ladder (rearmed, reopened when an unhealable mark was lifted). Rows still being repaired or in their back-off are only stamped.';
