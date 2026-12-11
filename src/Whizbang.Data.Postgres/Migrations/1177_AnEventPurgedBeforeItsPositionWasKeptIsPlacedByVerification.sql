-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1177_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql
-- Renumbered: shipped as 1176_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql beside
--             1176_AServiceRemembersTheErasuresItCascaded.sql; 1177 keeps the order the two ran in. A database that applied
--             it under the old name has its ledger row carried over to this name before the ledger is read
--             (MigrationFileRenames), so it is not applied again. Its statements are unchanged, and still name 1176.
-- Date: 2026-12-09
-- Description: A received event its origin purged before it kept per-event positions (1175, #2967) is placed in an epoch
--              by verification, so its windows settle instead of waiting for an operator forever (#2979).
--
--              Before 1175 a purge carried the stream's digest (460, #2363) and kept no position. A consumer holding the
--              stream's events without their positions asks the origin, which answers "unknown" for good; after the
--              unknown-answer bound (910) the events wait for an operator, and neither a rule exclusion nor an operator's
--              exclusion settles them, because the origin's carried digest and its epochs still count them. Verified
--              placement settles them on this side alone, with no change to the origin or the wire:
--                the proof      a table-level stream compare (the origin's stored bucket against this service's stored
--                               bucket) that matches a bucket holding such an event records the bucket as proven
--                               (wh_verified_placement_proofs). A proof counts only while this service's stored bucket
--                               still has the digest it was proven at.
--                the bound      an event of a proven bucket lies, by stream version, between its positioned neighbours
--                               from the same origin; within one stream commit order follows stream version (the stamp,
--                               197 to 850), so its position lies strictly between theirs. The version is the origin's
--                               (origin_stream_version, #2800) where held, else the one stored here. When both fall in
--                               one epoch of this lane, the event is asked about there (wh_verified_placement_candidates).
--                               The bound only chooses the epoch: the check below is what proves the placement.
--                the check      each (tenant, type, epoch) of candidates is asked of the origin as one single-epoch
--                               windowed type answer (wh_verified_placement_ask records the ask), and the answer places
--                               the candidates only when the epoch's fold here with them placed equals it exactly
--                               (wh_verified_placement_settle). An answer that does not verify places nothing: the ask
--                               is marked not verified with its reason, and the epoch stays unsettled and reported.
--                the record     wh_verified_placements (new): origin, event, epoch, reason and when it was verified.
--                               Never the origin-position column: replay order follows origin positions, and an
--                               invented one could replay the event out of order or collide with a real position.
--                the reader     _wh_verified_placed, the one helper: _wh_epoch_buckets (the epoch fold: close, refold,
--                               verify) counts the placements of its epoch; compute_type_digests_epoch_window counts those
--                               of an open epoch it holds whole (a sealed one counts them through its fold); and
--                               compute_type_digests_epoch takes an event placed in a sealed epoch out of the held rows
--                               it folds again. The windowed stream folds read no placement: a purged stream is never
--                               named in a windowed stream answer, and counting it there would read as a surplus.
--                the totals     a placement leaves the held-without-position totals (452): it writes the -1 change the
--                               held fold reads, and the rebuild leaves placed events out.
--                the follow     a placed event that changes (its position filled, its origin, flags, type, tenant,
--                               stream or version changed, or deleted) loses its placement: the trigger gives the held
--                               totals back what the placement took and touches its sealed epoch, which refolds at
--                               commit (592). A truncate of the event store forgets every placement.
--                the walk       wh_origin_position_ask passes a placed event: it is settled, and is not asked about or
--                               reported for an operator again.
--
--              Cost: nothing on the emit, claim or inbox path. The forget trigger fires only for held rows (its WHEN
--              clause), and probes one primary key. The candidate, proof and ask reads run in the maintenance cycle,
--              bounded by the events their origins answered unknown to the bound, which no purge adds to since 1175.
--              A placement adds one row per event, as many as the legacy events it settles.
--
--              Rolling deploys: one definition in the database serves every instance. A verification ask names two epochs
--              and hints the width of one, so the origin answers the first as a shortened window; an instance of the
--              previous release that receives it reads a capped type-level re-check, which heals no type lane. The origin
--              is not changed, so a peer on any release answers as before.
--
-- Reversal: lossy (the down file restores each function's last word and drops the tables; placements are lost, and the
--           events they settled wait again)
-- Dependencies: 452 (the held totals and their change log), 561 and 910 (wh_origin_position_unknown and its answers),
--               592 (_wh_touch_sealed_epochs, the commit refold), 662 (_wh_epoch_buckets, compute_type_digests_epoch,
--               wh_rebuild_unsequenced_digests), 976 (wh_origin_position_ask), 1090 (compute_type_digests_epoch_window)
-- Objects: wh_verified_placements, wh_verified_placement_proofs, wh_verified_placement_asks,
--          wh_verified_placement_proof_asks, _wh_verified_placed, wh_verified_placement_record_proofs,
--          wh_verified_placement_unproven_types, wh_verified_placement_candidates, wh_verified_placement_ask,
--          wh_verified_placement_settle, _wh_forget_verified_placement, _wh_clear_verified_placements,
--          wh_event_store_forgets_verified_placement_update_trg, wh_event_store_forgets_verified_placement_delete_trg,
--          wh_event_store_clears_verified_placements_trg, wh_rebuild_unsequenced_digests, _wh_epoch_buckets,
--          compute_type_digests_epoch, compute_type_digests_epoch_window, wh_origin_position_ask
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_verified_placements (
  event_id          UUID        NOT NULL PRIMARY KEY,
  origin_service_id UUID        NOT NULL,
  stream_id         UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,   -- scope ->> 't', '' when unscoped, as the digests key it
  event_type        TEXT        NOT NULL,
  epoch_id          BIGINT      NOT NULL,
  epoch_width       BIGINT      NOT NULL,   -- the lane's width when placed; a placement counts only under it
  received_at       TIMESTAMPTZ NOT NULL,   -- the event's created_at, which the settle window reads
  reason            TEXT        NOT NULL,
  verified_at       TIMESTAMPTZ NOT NULL,
  request_id        UUID                     -- the verification ask whose answer placed it
);

CREATE INDEX IF NOT EXISTS idx_verified_placements_epoch
  ON __SCHEMA__.wh_verified_placements (origin_service_id, epoch_id);

COMMENT ON TABLE __SCHEMA__.wh_verified_placements IS
'1176 (#2979): received events placed in an epoch by verification: held without a position their origin can no longer give (purged before 1175 kept it), in a stream proven by the origin''s bucket, between positioned neighbours of one epoch, and verified by the origin''s digest of that epoch. Read only by the comparison folds, through _wh_verified_placed; the origin-position column is never written.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_verified_placement_proofs (
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  stream_id         UUID        NOT NULL,
  digest_lo         BIGINT      NOT NULL,   -- this service's stored bucket when the origin's equaled it
  digest_hi         BIGINT      NOT NULL,
  event_count       INTEGER     NOT NULL,
  proven_at         TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, stream_id)
);

COMMENT ON TABLE __SCHEMA__.wh_verified_placement_proofs IS
'1176 (#2979): stream buckets holding events their origin answered unknown, whose stored digest a table-level stream compare found equal to the origin''s. A proof counts only while the stored bucket keeps the digest it was proven at.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_verified_placement_asks (
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  epoch_id          BIGINT      NOT NULL,
  epoch_width       BIGINT      NOT NULL,
  request_id        UUID        NOT NULL UNIQUE,
  event_ids         UUID[]      NOT NULL,
  asked_at          TIMESTAMPTZ NOT NULL,
  outcome           TEXT        NOT NULL DEFAULT 'asked',   -- asked, or not_verified
  outcome_reason    TEXT,
  settled_at        TIMESTAMPTZ,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, epoch_id)
);

COMMENT ON TABLE __SCHEMA__.wh_verified_placement_asks IS
'1176 (#2979): one single-epoch verification ask per (origin, tenant, type, epoch): outstanding (asked), or answered without verifying (not_verified, with the reason): the epochs that stay unsettled and reported. A verified ask is removed; its placements are the record.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_verified_placement_proof_asks (
  origin_service_id UUID        NOT NULL,
  event_type        TEXT        NOT NULL,
  asked_at          TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, event_type)
);

COMMENT ON TABLE __SCHEMA__.wh_verified_placement_proof_asks IS
'1176 (#2979): when each origin was last asked for a type''s stored stream buckets to prove the streams holding events it answered unknown; asked again only after the re-ask interval.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_verified_placed: the one reader of the placements, for the comparison folds. Per (tenant, type): the digest lanes
-- and count of the events placed in the lane's epochs p_epoch_from to p_epoch_to under width p_width, of the types given
-- (NULL: every type), received before p_received_before (NULL: whenever).
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:AnOpenEpoch_CountsItsPlacedEvent_OnlyInAWindowThatHoldsTheEpochWholeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_verified_placed(
  p_lane            UUID,
  p_epoch_from      BIGINT,
  p_epoch_to        BIGINT,
  p_width           BIGINT,
  p_types           TEXT[],
  p_received_before TIMESTAMPTZ
) RETURNS TABLE (b_tenant TEXT, b_type TEXT, b_lo BIGINT, b_hi BIGINT, b_cnt BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT p.scope_tenant, p.event_type,
         bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(p.event_id, 1)),
         COUNT(*)
  FROM __SCHEMA__.wh_verified_placements p
  WHERE p.origin_service_id = p_lane
    AND p.epoch_id BETWEEN p_epoch_from AND p_epoch_to
    AND p.epoch_width = p_width
    AND (p_types IS NULL OR p.event_type = ANY(p_types))
    AND (p_received_before IS NULL OR p.received_at < p_received_before)
  GROUP BY 1, 2
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_verified_placed(UUID, BIGINT, BIGINT, BIGINT, TEXT[], TIMESTAMPTZ) IS
'Internal (1176, #2979): the events placed by verification in a range of a lane''s epochs, folded per (tenant, type). The only reader of wh_verified_placements for a digest: the epoch fold and the windowed type folds read it.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_verified_placement_record_proofs: the buckets a table-level stream compare found equal to the origin's. Each is
-- recorded only when this service's stored bucket has exactly that digest and holds an event the origin answered unknown.
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Candidates_OfferOnlyAnEventOfAProvenStream_BetweenPositionedNeighboursOfOneEpoch_AnsweredUnknownToTheBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_record_proofs(
  p_origin  UUID,
  p_tenants TEXT[],
  p_types   TEXT[],
  p_streams UUID[],
  p_lo      BIGINT[],
  p_hi      BIGINT[],
  p_now     TIMESTAMPTZ
) RETURNS INTEGER AS $$
DECLARE
  v_rows INTEGER;
BEGIN
  INSERT INTO __SCHEMA__.wh_verified_placement_proofs AS pr
    (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, proven_at)
  SELECT p_origin, d.scope_tenant, d.event_type, d.stream_id, d.digest_lo, d.digest_hi, d.event_count, p_now
  FROM unnest(p_tenants, p_types, p_streams, p_lo, p_hi) AS m(te, ty, s, lo, hi)
  JOIN __SCHEMA__.wh_stream_digests d
    ON d.origin_service_id = p_origin AND d.scope_tenant = COALESCE(m.te, '') AND d.event_type = m.ty
   AND d.stream_id = m.s AND d.digest_lo = m.lo AND d.digest_hi = m.hi
  WHERE EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_store es
    JOIN __SCHEMA__.wh_origin_position_unknown u ON u.event_id = es.event_id
    WHERE es.stream_id = m.s AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL
      AND COALESCE(es.scope ->> 't', '') = d.scope_tenant AND es.event_type = d.event_type)
  ORDER BY 2, 3, 4
  ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO UPDATE SET
    digest_lo = EXCLUDED.digest_lo, digest_hi = EXCLUDED.digest_hi, event_count = EXCLUDED.event_count,
    proven_at = EXCLUDED.proven_at;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_record_proofs(UUID, TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[], TIMESTAMPTZ) IS
'1176 (#2979): records, from a table-level stream compare, each bucket whose stored digest here equals the origin''s and that holds an event the origin answered unknown: the stream is proven. Returns the buckets recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_verified_placement_unproven_types: the types to ask the origin's stored stream buckets of, to prove the streams
-- holding its events answered unknown to the bound beside a positioned one, whose bucket has no current proof. Each type
-- is offered at most once per re-ask interval (asked at or before p_reask_before), and is marked asked.
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:UnprovenTypes_AreOfferedOncePerReaskInterval_AndOnlyForAStreamWithAPositionedEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Candidates_OfferOnlyAnEventOfAProvenStream_BetweenPositionedNeighboursOfOneEpoch_AnsweredUnknownToTheBoundAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_unproven_types(
  p_origin          UUID,
  p_unknown_answers INTEGER,
  p_reask_before    TIMESTAMPTZ,
  p_now             TIMESTAMPTZ,
  p_limit           INTEGER
) RETURNS TABLE (event_type TEXT) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH due AS (
    SELECT DISTINCT es.event_type AS ty
    FROM __SCHEMA__.wh_origin_position_unknown u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id
    LEFT JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = p_origin AND d.scope_tenant = COALESCE(es.scope ->> 't', '') AND d.event_type = es.event_type
     AND d.stream_id = es.stream_id
    LEFT JOIN __SCHEMA__.wh_verified_placement_proofs pr
      ON pr.origin_service_id = p_origin AND pr.scope_tenant = d.scope_tenant AND pr.event_type = d.event_type
     AND pr.stream_id = d.stream_id AND pr.digest_lo = d.digest_lo AND pr.digest_hi = d.digest_hi
    WHERE u.origin_service_id = p_origin AND u.answers >= p_unknown_answers
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND es.supersede_key IS NULL
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND pr.stream_id IS NULL
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store n
                  WHERE n.stream_id = es.stream_id AND n.origin_service_id = p_origin AND n.origin_commit_sequence IS NOT NULL)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placement_proof_asks a
                      WHERE a.origin_service_id = p_origin AND a.event_type = es.event_type AND a.asked_at > p_reask_before)
    ORDER BY 1
    LIMIT GREATEST(p_limit, 0)
  ),
  marked AS (
    INSERT INTO __SCHEMA__.wh_verified_placement_proof_asks AS a (origin_service_id, event_type, asked_at)
    SELECT p_origin, due.ty, p_now FROM due
    ON CONFLICT (origin_service_id, event_type) DO UPDATE SET asked_at = EXCLUDED.asked_at
    RETURNING a.event_type AS ty
  )
  SELECT m.ty FROM marked m ORDER BY 1;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_unproven_types(UUID, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
'1176 (#2979): the types whose stored stream buckets to ask the origin for, to prove the streams holding its events answered unknown to the bound beside a positioned one; each marked asked, and offered again only after the re-ask interval.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_verified_placement_candidates: the events to verify a placement of, grouped by (tenant, type, epoch). An event is a
-- candidate when it is held from the origin without a position, digest-eligible and not superseding, settled (received
-- before p_settled_before), answered unknown at least p_unknown_answers times, in a proven bucket, not placed yet, and its
-- positioned neighbours from the same origin by stream version both sit in one epoch of the lane. A group with an
-- outstanding ask (asked after p_asked_before) or one that did not verify recently (settled after p_failed_before) waits.
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Candidates_OfferOnlyAnEventOfAProvenStream_BetweenPositionedNeighboursOfOneEpoch_AnsweredUnknownToTheBoundAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnEpochThatDoesNotVerify_ChangesNothing_AndIsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_candidates(
  p_origin          UUID,
  p_unknown_answers INTEGER,
  p_settled_before  TIMESTAMPTZ,
  p_asked_before    TIMESTAMPTZ,
  p_failed_before   TIMESTAMPTZ,
  p_limit           INTEGER
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, epoch_id BIGINT, epoch_width BIGINT, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
BEGIN
  RETURN QUERY
  WITH held AS (
    SELECT es.event_id AS eid, es.stream_id AS s, es.version AS v, es.origin_stream_version AS ov, d.scope_tenant AS te,
           d.event_type AS ty
    FROM __SCHEMA__.wh_origin_position_unknown u
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id
    JOIN __SCHEMA__.wh_stream_digests d
      ON d.origin_service_id = p_origin AND d.scope_tenant = COALESCE(es.scope ->> 't', '') AND d.event_type = es.event_type
     AND d.stream_id = es.stream_id
    JOIN __SCHEMA__.wh_verified_placement_proofs pr
      ON pr.origin_service_id = p_origin AND pr.scope_tenant = d.scope_tenant AND pr.event_type = d.event_type
     AND pr.stream_id = d.stream_id AND pr.digest_lo = d.digest_lo AND pr.digest_hi = d.digest_hi
     AND pr.event_count = d.event_count
    WHERE u.origin_service_id = p_origin AND u.answers >= p_unknown_answers
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND es.supersede_key IS NULL
      AND es.created_at < p_settled_before
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
  ),
  bounded AS (
    -- Within one stream the origin's commit order follows its stream version, so the event's position lies strictly
    -- between its neighbours'. The version is the one the origin appended at, when this service holds it (#2800), and
    -- otherwise the one this service stored at, which follows the order it received them in. The bound only chooses which
    -- epoch to ask about; the verification proves the placement, since an event placed in an epoch it does not belong to
    -- cannot make that epoch's fold equal the origin's.
    SELECT h.*,
           (SELECT n.origin_commit_sequence FROM __SCHEMA__.wh_event_store n
            WHERE n.stream_id = h.s AND n.origin_service_id = p_origin AND n.origin_commit_sequence IS NOT NULL
              AND CASE WHEN h.ov IS NULL THEN n.version < h.v ELSE n.origin_stream_version < h.ov END
            ORDER BY CASE WHEN h.ov IS NULL THEN n.version ELSE n.origin_stream_version END DESC LIMIT 1) AS below,
           (SELECT n.origin_commit_sequence FROM __SCHEMA__.wh_event_store n
            WHERE n.stream_id = h.s AND n.origin_service_id = p_origin AND n.origin_commit_sequence IS NOT NULL
              AND CASE WHEN h.ov IS NULL THEN n.version > h.v ELSE n.origin_stream_version > h.ov END
            ORDER BY CASE WHEN h.ov IS NULL THEN n.version ELSE n.origin_stream_version END ASC LIMIT 1) AS above
    FROM held h
  ),
  grouped AS (
    SELECT b.te, b.ty, b.below / v_width AS epoch, array_agg(b.eid ORDER BY b.eid) AS ids
    FROM bounded b
    WHERE b.below IS NOT NULL AND b.above IS NOT NULL AND b.below / v_width = b.above / v_width
    GROUP BY 1, 2, 3
  )
  SELECT g.te, g.ty, g.epoch, v_width, g.ids
  FROM grouped g
  WHERE NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_verified_placement_asks a
    WHERE a.origin_service_id = p_origin AND a.scope_tenant = g.te AND a.event_type = g.ty AND a.epoch_id = g.epoch
      AND ((a.outcome = 'asked' AND a.asked_at > p_asked_before)
           OR (a.outcome = 'not_verified' AND a.settled_at > p_failed_before)))
  ORDER BY g.epoch, g.te, g.ty
  LIMIT GREATEST(p_limit, 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_candidates(UUID, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
'1176 (#2979): the held events of proven buckets, answered unknown to the bound, whose positioned neighbours by stream version sit in one epoch of the lane, grouped by (tenant, type, epoch); a group with an outstanding or recently failed ask waits.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_verified_placement_ask: records the single-epoch verification ask about to be sent, replacing any earlier ask of the
-- same (origin, tenant, type, epoch).
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_ask(
  p_request_id UUID,
  p_origin     UUID,
  p_tenant     TEXT,
  p_type       TEXT,
  p_epoch      BIGINT,
  p_width      BIGINT,
  p_event_ids  UUID[],
  p_now        TIMESTAMPTZ
) RETURNS VOID AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_verified_placement_asks AS a
    (origin_service_id, scope_tenant, event_type, epoch_id, epoch_width, request_id, event_ids, asked_at)
  VALUES (p_origin, COALESCE(p_tenant, ''), p_type, p_epoch, p_width, p_request_id, p_event_ids, p_now)
  ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
    epoch_width = EXCLUDED.epoch_width, request_id = EXCLUDED.request_id, event_ids = EXCLUDED.event_ids,
    asked_at = EXCLUDED.asked_at, outcome = 'asked', outcome_reason = NULL, settled_at = NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_ask(UUID, UUID, TEXT, TEXT, BIGINT, BIGINT, UUID[], TIMESTAMPTZ) IS
'1176 (#2979): records a single-epoch verification ask before it is sent, so its answer is recognized by its request id.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_verified_placement_settle: the answer to a verification ask, given as the answer's digests (p_tenants to p_counts)
-- and whether it is the whole answer (p_whole: one chunk). No row when p_request_id names no outstanding ask of the
-- origin (not a verification answer). Otherwise one row: placed (the epoch's fold here with the asked events still
-- placeable placed equals the origin's digest exactly, so they are placed), not_verified (another window was answered,
-- or the folds differ: nothing is placed, and the ask records why), nothing_left (no asked event is placeable any more),
-- or elsewhere (a chunk of a larger answer without the asked bucket: it decides nothing, and the ask stays outstanding).
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnEpochThatDoesNotVerify_ChangesNothing_AndIsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnAnswerOverAnotherWindow_IsNotVerified_AndAnUnknownRequestIsNoPlacementAskAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AnEventThatLeftTheHeldSetSinceTheAsk_LeavesNothingToPlaceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AChunkWithoutTheAskedBucket_DecidesNothing_AndTheWholeAnswerWithoutItIsNotVerifiedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AStreamTheOriginPurgedBeforeItKeptPositions_IsProvenPlacedAndVerified_AndTheSealPassesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceVerifiedPlacementTests.cs:AnEpochTheConsumerIsShortIn_IsNotPlaced_AndStaysReportedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_verified_placement_settle(
  p_request_id     UUID,
  p_origin         UUID,
  p_since          BIGINT,
  p_until          BIGINT,
  p_tenants        TEXT[],
  p_types          TEXT[],
  p_lo             BIGINT[],
  p_hi             BIGINT[],
  p_counts         INTEGER[],
  p_whole          BOOLEAN,
  p_settle_seconds INTEGER,
  p_now            TIMESTAMPTZ
) RETURNS TABLE (outcome TEXT, scope_tenant TEXT, event_type TEXT, epoch_id BIGINT, placed INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_reason CONSTANT TEXT :=
    'purged by its origin before positions were kept: its stream matched the origin''s digest, it lies between positioned '
    'neighbours of this epoch, and the epoch''s fold with it placed equals the origin''s (#2979)';
  v_tenant  TEXT;
  v_type    TEXT;
  v_epoch   BIGINT;
  v_width   BIGINT;
  v_ids     UUID[];
  v_still   UUID[];
  v_lo      BIGINT;
  v_hi      BIGINT;
  v_n       INTEGER;
  v_mine_lo BIGINT;
  v_mine_hi BIGINT;
  v_mine_n  INTEGER;
  v_their_lo BIGINT;
  v_their_hi BIGINT;
  v_their_n  INTEGER;
  v_reason  TEXT;
BEGIN
  SELECT a.scope_tenant, a.event_type, a.epoch_id, a.epoch_width, a.event_ids
  INTO v_tenant, v_type, v_epoch, v_width, v_ids
  FROM __SCHEMA__.wh_verified_placement_asks a
  WHERE a.request_id = p_request_id AND a.origin_service_id = p_origin AND a.outcome = 'asked'
  FOR UPDATE;
  IF v_type IS NULL THEN
    RETURN;
  END IF;

  IF p_since <> v_epoch * v_width OR p_until <> (v_epoch + 1) * v_width THEN
    v_reason := 'the answer covers another window than the asked epoch';
  ELSE
    -- The asked events still placeable: held, eligible, unplaced, in the bucket that was asked.
    SELECT array_agg(es.event_id ORDER BY es.event_id),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), 0),
           COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)), 0),
           COUNT(*)::int
    INTO v_still, v_lo, v_hi, v_n
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids)
      AND es.origin_service_id = p_origin AND es.origin_commit_sequence IS NULL AND es.supersede_key IS NULL
      AND COALESCE(es.scope ->> 't', '') = v_tenant AND es.event_type = v_type
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id);
    IF v_n = 0 THEN
      DELETE FROM __SCHEMA__.wh_verified_placement_asks a WHERE a.request_id = p_request_id;
      RETURN QUERY SELECT 'nothing_left'::text, v_tenant, v_type, v_epoch, 0;
      RETURN;
    END IF;

    -- The origin's digest of the bucket. A chunk without it leaves the decision to the chunk that has it; the whole answer
    -- without it says the origin counts nothing there.
    SELECT m.lo, m.hi, m.n INTO v_their_lo, v_their_hi, v_their_n
    FROM unnest(p_tenants, p_types, p_lo, p_hi, p_counts) AS m(te, ty, lo, hi, n)
    WHERE COALESCE(m.te, '') = v_tenant AND m.ty = v_type
    LIMIT 1;
    IF v_their_n IS NULL THEN
      IF NOT p_whole THEN
        RETURN QUERY SELECT 'elsewhere'::text, v_tenant, v_type, v_epoch, 0;
        RETURN;
      END IF;
      v_their_lo := 0;
      v_their_hi := 0;
      v_their_n := 0;
    END IF;

    -- The epoch's fold here, as the aligned window answers it.
    SELECT COALESCE(bit_xor(w.digest_lo), 0), COALESCE(bit_xor(w.digest_hi), 0), COALESCE(SUM(w.event_count), 0)::int
    INTO v_mine_lo, v_mine_hi, v_mine_n
    FROM __SCHEMA__.compute_type_digests_epoch_window(p_origin, ARRAY[v_type], p_since, p_until, p_now, p_settle_seconds) w
    WHERE w.tenant = v_tenant AND w.event_type = v_type;

    IF v_mine_lo # v_lo = v_their_lo AND v_mine_hi # v_hi = v_their_hi AND v_mine_n + v_n = v_their_n THEN
      INSERT INTO __SCHEMA__.wh_verified_placements
        (event_id, origin_service_id, stream_id, scope_tenant, event_type, epoch_id, epoch_width, received_at, reason,
         verified_at, request_id)
      SELECT es.event_id, p_origin, es.stream_id, v_tenant, v_type, v_epoch, v_width, es.created_at, c_reason, p_now, p_request_id
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_still)
      ORDER BY es.event_id;
      -- The placed events leave the held-without-position totals (452): one -1 change each, as a leaving row writes.
      INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
        (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
      SELECT p_origin, v_tenant, v_type, __SCHEMA__._wh_digest_lane(s.id, 0), __SCHEMA__._wh_digest_lane(s.id, 1), -1
      FROM unnest(v_still) AS s(id);
      -- A sealed epoch refolds at commit (592), now counting them through _wh_epoch_buckets.
      PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[p_origin], ARRAY[v_epoch * v_width]);
      DELETE FROM __SCHEMA__.wh_verified_placement_asks a WHERE a.request_id = p_request_id;
      RETURN QUERY SELECT 'placed'::text, v_tenant, v_type, v_epoch, v_n;
      RETURN;
    END IF;
    v_reason := 'the epoch''s fold here with them placed differs from the origin''s digest of the epoch';
  END IF;

  UPDATE __SCHEMA__.wh_verified_placement_asks a
  SET outcome = 'not_verified', outcome_reason = v_reason, settled_at = p_now
  WHERE a.request_id = p_request_id;
  RETURN QUERY SELECT 'not_verified'::text, v_tenant, v_type, v_epoch, 0;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_verified_placement_settle(UUID, UUID, BIGINT, BIGINT, TEXT[], TEXT[], BIGINT[], BIGINT[], INTEGER[], BOOLEAN, INTEGER, TIMESTAMPTZ) IS
'1176 (#2979): settles a single-epoch verification answer: places the asked events only when the epoch''s fold here with them placed equals the origin''s digest exactly; otherwise places nothing and records why. No row for an answer that is not a verification.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The placement follows its event. A held row that changes or goes loses its placement: the held totals get back what
-- the placement took (the held-fold trigger has just removed or re-added the row as it now stands), and the sealed epoch
-- that counted it refolds at commit.
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:APlacedEvent_ThatChanges_IsForgotten_ItsSealedEpochRefolds_AndTheHeldTotalsStayExactAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_forget_verified_placement() RETURNS TRIGGER AS $$
DECLARE
  v_origin UUID;
  v_tenant TEXT;
  v_type   TEXT;
  v_epoch  BIGINT;
  v_width  BIGINT;
BEGIN
  DELETE FROM __SCHEMA__.wh_verified_placements p WHERE p.event_id = OLD.event_id
  RETURNING p.origin_service_id, p.scope_tenant, p.event_type, p.epoch_id, p.epoch_width
  INTO v_origin, v_tenant, v_type, v_epoch, v_width;
  IF v_origin IS NULL THEN
    RETURN NULL;
  END IF;
  INSERT INTO __SCHEMA__.wh_unsequenced_digest_changes
    (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
  VALUES (v_origin, v_tenant, v_type, __SCHEMA__._wh_digest_lane(OLD.event_id, 0), __SCHEMA__._wh_digest_lane(OLD.event_id, 1), 1);
  PERFORM __SCHEMA__._wh_touch_sealed_epochs(ARRAY[v_origin], ARRAY[v_epoch * v_width]);
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_forget_verified_placement() IS
'Internal (1176, #2979): the row trigger that forgets the placement of a held event that changed or went, gives the held totals back what the placement took, and touches its sealed epoch for the commit refold.';

-- An emptied event store holds nothing to place. Emptied with DELETE, never a nested TRUNCATE (880).
-- -- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:AnEmptiedStore_ForgetsEveryPlacementAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_clear_verified_placements() RETURNS TRIGGER AS $$
BEGIN
  DELETE FROM __SCHEMA__.wh_verified_placements;
  DELETE FROM __SCHEMA__.wh_verified_placement_proofs;
  DELETE FROM __SCHEMA__.wh_verified_placement_asks;
  DELETE FROM __SCHEMA__.wh_verified_placement_proof_asks;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_clear_verified_placements() IS
'Internal (1176, #2979): the statement trigger on TRUNCATE of wh_event_store that forgets every placement, proof and ask.';

-- Only held rows fire (the WHEN clauses); the columns are those the held fold, the bound and the bucket read.
DROP TRIGGER IF EXISTS wh_event_store_forgets_verified_placement_update_trg ON __SCHEMA__.wh_event_store;
CREATE TRIGGER wh_event_store_forgets_verified_placement_update_trg
  AFTER UPDATE OF origin_service_id, origin_commit_sequence, flags, event_type, scope, event_id, stream_id, version
  ON __SCHEMA__.wh_event_store
  FOR EACH ROW
  WHEN (OLD.origin_service_id IS NOT NULL AND OLD.origin_commit_sequence IS NULL)
  EXECUTE FUNCTION __SCHEMA__._wh_forget_verified_placement();

DROP TRIGGER IF EXISTS wh_event_store_forgets_verified_placement_delete_trg ON __SCHEMA__.wh_event_store;
CREATE TRIGGER wh_event_store_forgets_verified_placement_delete_trg
  AFTER DELETE ON __SCHEMA__.wh_event_store
  FOR EACH ROW
  WHEN (OLD.origin_service_id IS NOT NULL AND OLD.origin_commit_sequence IS NULL)
  EXECUTE FUNCTION __SCHEMA__._wh_forget_verified_placement();

DROP TRIGGER IF EXISTS wh_event_store_clears_verified_placements_trg ON __SCHEMA__.wh_event_store;
CREATE TRIGGER wh_event_store_clears_verified_placements_trg
  AFTER TRUNCATE ON __SCHEMA__.wh_event_store
  FOR EACH STATEMENT
  EXECUTE FUNCTION __SCHEMA__._wh_clear_verified_placements();


-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── wh_rebuild_unsequenced_digests: last word 662, copied whole; 1176 leaves out the events placed by verification ──
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:ARebuildOfTheHeldTotals_LeavesAPlacedEventOutAsync</tests>
-- Recomputes the totals from the rows. The SHARE lock keeps writers out while it reads, so no change is missed or
-- counted twice; readers are not blocked.
-- <docs>resilience/stream-integrity#the-held-fold-is-maintained-as-rows-change</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnsequencedHeldFoldCostSqlTests.cs:ARebuild_FoldsTheRowsTheTrackingNeverSaw_AndAnswersAsTheRowsDoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rebuild_unsequenced_digests() RETURNS BIGINT AS $$
DECLARE
  v_rows BIGINT;
BEGIN
  LOCK TABLE __SCHEMA__.wh_event_store IN SHARE MODE;
  DELETE FROM __SCHEMA__.wh_unsequenced_digest_changes;
  DELETE FROM __SCHEMA__.wh_unsequenced_digest_totals;
  INSERT INTO __SCHEMA__.wh_unsequenced_digest_totals
    (origin_service_id, scope_tenant, event_type, digest_lo, digest_hi, event_count)
  SELECT es.origin_service_id, COALESCE(es.scope ->> 't', ''), es.event_type,
         bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)), bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)),
         COUNT(*)
  FROM __SCHEMA__.wh_event_store es
  WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
    AND __DIGEST_ELIGIBLE_V2__(es)
    -- 1176 (#2979): an event placed by verification has left the held totals.
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = es.event_id)
  GROUP BY 1, 2, 3;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── _wh_epoch_buckets: last word 662, copied whole; 1176 counts the events placed in the epoch by verification ──
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:APlacedEvent_ThatChanges_IsForgotten_ItsSealedEpochRefolds_AndTheHeldTotalsStayExactAsync</tests>
-- <docs>resilience/stream-integrity#what-is-digested</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>resilience/stream-integrity#cuts-carry-their-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:EpochRecheck_AfterACut_FindsNoDrift_AndStillFindsADamagedSealAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Refold_OfAnEpochACutTouched_KeepsTheRemovedPartInTheSealAsync</tests>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:AfterAReap_TheHealAndTheSealRecheckFindNoDrift_AndStillFindALossAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_epoch_buckets(
  p_lane  UUID,
  p_epoch BIGINT,
  p_width BIGINT
) RETURNS TABLE (b_tenant TEXT, b_type TEXT, b_lo BIGINT, b_hi BIGINT, b_cnt INTEGER)
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_from  BIGINT := p_epoch * p_width;
  v_to    BIGINT := (p_epoch + 1) * p_width;   -- exclusive
BEGIN
  IF p_lane = c_zero THEN
    RETURN QUERY
    SELECT u.t, u.ty, bit_xor(u.lo), bit_xor(u.hi), SUM(u.n)::int
    FROM (
      -- 461 (#2364): a superseding key counts as its slot, once (its anchor), where its first copy sat: a row that
      -- inherited a place (supersede_slot_at) counts there, read through idx_event_store_slot_at, and nowhere else.
      SELECT COALESCE(es.scope ->> 't', '') AS t, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS ty,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0) AS lo,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1) AS hi,
             1 AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id IS NULL
        AND es.commit_sequence >= v_from AND es.commit_sequence < v_to
        AND es.supersede_slot_at IS NULL
        AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      UNION ALL
      SELECT COALESCE(es.scope ->> 't', ''), (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0),
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1),
             1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id IS NULL
        AND es.supersede_slot_at >= v_from AND es.supersede_slot_at < v_to
        AND __DIGEST_ELIGIBLE_V2__(es)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      UNION ALL
      -- 460 (#2363): what a cut removed from this epoch still counts in its fold.
      SELECT r.scope_tenant, r.event_type, r.removed_lo, r.removed_hi, r.removed_count
      FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = p_lane AND r.epoch_id = p_epoch
    ) u
    GROUP BY 1, 2;
  ELSE
    RETURN QUERY
    SELECT u.t, u.ty, bit_xor(u.lo), bit_xor(u.hi), SUM(u.n)::int
    FROM (
      -- 461 (#2364): a superseding key counts as its slot, once (its anchor), where its first copy sat: a row that
      -- inherited a place (supersede_slot_at) counts there, read through idx_event_store_slot_at, and nowhere else.
      SELECT COALESCE(es.scope ->> 't', '') AS t, (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text AS ty,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0) AS lo,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1) AS hi,
             1 AS n
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = p_lane
        AND es.origin_commit_sequence >= v_from AND es.origin_commit_sequence < v_to
        AND es.supersede_slot_at IS NULL
        AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      UNION ALL
      SELECT COALESCE(es.scope ->> 't', ''), (CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END)::text,
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0),
             __SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1),
             1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.origin_service_id = p_lane
        AND es.supersede_slot_at >= v_from AND es.supersede_slot_at < v_to
        AND __DIGEST_ELIGIBLE_V2__(es)
        AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      UNION ALL
      -- 460 (#2363): what a cut removed from this epoch still counts in its fold.
      SELECT r.scope_tenant, r.event_type, r.removed_lo, r.removed_hi, r.removed_count
      FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = p_lane AND r.epoch_id = p_epoch
      UNION ALL
      -- 1176 (#2979): the events this service placed in this epoch by verification, read through the one helper.
      SELECT v.b_tenant, v.b_type, v.b_lo, v.b_hi, v.b_cnt::int
      FROM __SCHEMA__._wh_verified_placed(p_lane, p_epoch, p_epoch, p_width, NULL, NULL) v
    ) u
    GROUP BY 1, 2;
  END IF;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── compute_type_digests_epoch: last word 662, copied whole; 1176 counts an event placed in a sealed epoch once ──
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <docs>resilience/stream-integrity#unstamped-history</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochServedTypeDigestSqlTests.cs:LocalLane_AnUnstampedRow_IsLeftOutOfTheOpenWindowUntilItIsStampedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochServedTypeDigestSqlTests.cs:ReceivedLane_ARowWithNoOriginSequence_StillFoldsInTheOpenWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochServedTypeDigestSqlTests.cs:EpochComposition_EqualsTheFullFold_AcrossClosedAndOpenRangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:TypeAnswer_IsTheSameBeforeAndAfterACut_SealedOrOpenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:Reap_DeletesOlderCopies_AndLeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.compute_type_digests_epoch(
  p_origin_lane    UUID,          -- NULL = the local lane (this service's own emissions)
  p_event_types    TEXT[],        -- NULL = all types
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER)
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_lane      UUID := COALESCE(p_origin_lane, c_zero);
  v_frontier  BIGINT := -1;
  v_width     BIGINT;
  v_open_from BIGINT := 0;
  v_types     TEXT[];
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(__SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  SELECT f.closed_through_epoch, f.epoch_width INTO v_frontier, v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = v_lane;

  IF v_width IS NULL OR v_frontier < 0 THEN
    v_frontier := -1;      -- nothing sealed: the whole lane folds live below
    v_open_from := 0;
  ELSE
    v_open_from := (v_frontier + 1) * v_width;
  END IF;

  RETURN QUERY
  WITH sealed AS (
    SELECT de.scope_tenant AS b_tenant, de.event_type AS b_type,
           bit_xor(de.digest_lo) AS lo, bit_xor(de.digest_hi) AS hi,
           SUM(de.event_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epochs de
    WHERE de.origin_service_id = v_lane
      AND de.epoch_id <= v_frontier
      AND (v_types IS NULL OR de.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  open_fold AS (
    -- The live remainder. #1791: in the local lane only stamped rows fold. A row the stamper has not yet
    -- sequenced is not settled here: the windowed answer, integrity_settled_max and the stamp fence all wait for its
    -- sequence, and once it has one it folds where that sequence puts it, so it never falls through the crack.
    -- A received row keeps the NULL-sequence branch: it can lack the origin's sequence for good (published
    -- before its stamp, or received before 087), and the open window is the only place it can ever fold.
    -- 461 (#2364): a superseding key counts as its slot, once, at the place its first copy sat.
    SELECT COALESCE(es.scope ->> 't', '') AS b_tenant, CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS b_type,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1)) AS hi,
           COUNT(*)::bigint AS cnt
    FROM __SCHEMA__.wh_event_store es
    WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL)
           OR es.origin_service_id = p_origin_lane)
      AND (CASE WHEN p_origin_lane IS NULL
                THEN COALESCE(es.supersede_slot_at, es.commit_sequence) IS NOT NULL
                     AND COALESCE(es.supersede_slot_at, es.commit_sequence) >= v_open_from
                ELSE COALESCE(es.supersede_slot_at, es.origin_commit_sequence) IS NULL
                     OR COALESCE(es.supersede_slot_at, es.origin_commit_sequence) >= v_open_from
           END)
      AND (v_types IS NULL OR CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(es)  -- 216 (#1492)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
      AND es.created_at < p_now - make_interval(secs => p_settle_seconds)
    GROUP BY 1, 2
  ),
  open_removed AS (
    -- 460 (#2363): what a cut removed above the frontier (or with no position) still counts in the open window.
    SELECT r.scope_tenant AS b_tenant, r.event_type AS b_type,
           bit_xor(r.removed_lo) AS lo, bit_xor(r.removed_hi) AS hi, SUM(r.removed_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_lane
      AND (r.epoch_id > v_frontier OR r.epoch_id = -1)
      AND (v_types IS NULL OR r.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  placed_sealed AS (
    -- 1176 (#2979): an event placed by verification in a sealed epoch is counted by that epoch's fold. The open fold
    -- reads every held row, so it is taken out of it once more here (XOR is its own inverse), and counts once.
    SELECT v.b_tenant, v.b_type, v.b_lo AS lo, v.b_hi AS hi, -v.b_cnt AS cnt
    FROM __SCHEMA__._wh_verified_placed(v_lane, 0, v_frontier, v_width, v_types,
                                         p_now - make_interval(secs => p_settle_seconds)) v
    WHERE p_origin_lane IS NOT NULL
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM open_fold UNION ALL SELECT * FROM open_removed
        UNION ALL SELECT * FROM placed_sealed) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- ── compute_type_digests_epoch_window: last word 1090, copied whole; 1176 counts the events placed in an open epoch it holds whole ──
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:Settle_AVerifiedEpoch_PlacesTheEvent_InTheEpochFoldAndTheAlignedWindow_AndOutOfTheHeldTotalsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:AnOpenEpoch_CountsItsPlacedEvent_OnlyInAWindowThatHoldsTheEpochWholeAsync</tests>
-- <docs>resilience/stream-integrity#windowed-manifests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/WindowedDigestLaneReadTests.cs:TypeDigestWindow_ReadsTheWindow_NotTheLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AuditDigestLaneSqlTests.cs:Reconciliation_AuditTraffic_OriginAndSubscriberAnswerTheSameAsync</tests>
-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>fundamentals/events/superseding-events#the-digest-counts-the-key</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingCountsTheKeySqlTests.cs:Reap_DeletesOlderCopies_AndLeavesTheDigestTheSealsAndTheGenerationAsTheyWereAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDigestWindowOverSealedEpochsReadTests.cs:AnAlignedWindowOverSealedEpochs_ReadsNoEventsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TypeDigestWindowOverSealedEpochsReadTests.cs:AnUnalignedWindowOverSealedEpochs_ReadsOnlyItsFringesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedHistoryWindowSqlTests.cs:AWindowThatEndsInsideWhatACutRemovedFromAnEpoch_DoesNotCountItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ThreeServiceArchivedHistoryTests.cs:AConsumerThatArchivedItsCopyBeforeSealing_AgreesWithTheOrigin_AndIsNotSentItAgainAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.compute_type_digests_epoch_window(
  p_origin_lane    UUID,          -- NULL = the local lane
  p_event_types    TEXT[],        -- NULL = all types
  p_since          BIGINT,        -- inclusive
  p_until          BIGINT,        -- exclusive, pre-clamped at the settled max
  p_now            TIMESTAMPTZ,
  p_settle_seconds INTEGER
) RETURNS TABLE (tenant TEXT, event_type TEXT, digest_lo BIGINT, digest_hi BIGINT, event_count INTEGER)
LANGUAGE plpgsql STABLE
AS $$
DECLARE
  c_zero CONSTANT UUID := __EMPTY_UUID__;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  v_lane     UUID := COALESCE(p_origin_lane, c_zero);
  v_frontier BIGINT := -1;
  v_width    BIGINT;
  v_e_lo     BIGINT;
  v_e_hi     BIGINT;
  v_types    TEXT[];
  -- 1037: the two ranges the window folds live, each [lo, hi); an empty one has lo = hi.
  v_r1_lo    BIGINT;
  v_r1_hi    BIGINT;
  v_r2_lo    BIGINT;
  v_r2_hi    BIGINT;
  -- 1176 (#2979): the lane's epoch width, and the first epoch above its sealed run.
  v_pwidth   BIGINT;
  v_open     BIGINT;
BEGIN
  IF p_event_types IS NOT NULL THEN
    SELECT array_agg(__SCHEMA__.normalize_event_type(t)) INTO v_types
    FROM unnest(p_event_types) AS t;
  END IF;

  SELECT f.closed_through_epoch, f.epoch_width INTO v_frontier, v_width
  FROM __SCHEMA__.wh_digest_epoch_frontiers f
  WHERE f.origin_service_id = v_lane;

  IF v_width IS NULL OR v_frontier < 0 THEN
    v_e_lo := 0;
    v_e_hi := -1;   -- no sealed epochs: the whole window folds live
  ELSE
    -- Sealed epochs fully inside [p_since, p_until): first with start >= since, last whose
    -- exclusive end fits, both clamped to the frontier. An empty run (e_lo > e_hi) = all live.
    v_e_lo := (p_since + v_width - 1) / v_width;
    v_e_hi := LEAST(p_until / v_width - 1, v_frontier);
  END IF;

  -- 1037: the positions the window folds live, as ranges the lane reads directly: the whole window when no sealed epoch
  -- fits, otherwise the low fringe below the first whole epoch and everything above the last sealed one. The sealed run
  -- between them is answered from wh_digest_epochs and its events are not read at all.
  IF v_e_lo > v_e_hi THEN
    v_r1_lo := p_since;
    v_r1_hi := p_until;
    v_r2_lo := p_until;
    v_r2_hi := p_until;
  ELSE
    v_r1_lo := p_since;
    v_r1_hi := GREATEST(p_since, v_e_lo * v_width);
    v_r2_lo := LEAST(p_until, (v_e_hi + 1) * v_width);
    v_r2_hi := p_until;
  END IF;

  v_pwidth := __SCHEMA__._wh_epoch_width(v_lane);
  v_open := CASE WHEN v_width IS NULL OR v_frontier < 0 THEN 0 ELSE v_frontier + 1 END;

  RETURN QUERY
  WITH sealed AS (
    SELECT de.scope_tenant AS b_tenant, de.event_type AS b_type,
           bit_xor(de.digest_lo) AS lo, bit_xor(de.digest_hi) AS hi,
           SUM(de.event_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epochs de
    WHERE de.origin_service_id = v_lane
      AND de.epoch_id BETWEEN v_e_lo AND v_e_hi
      AND (v_types IS NULL OR de.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  removed AS (
    -- 1090 (#2961): what a cut removed from an epoch the sealed run does not answer for, counted only when every
    -- position it removed lies inside the window (an epoch's removed row cannot be split). A sealed epoch's own fold
    -- already counts what was removed from it, so the sealed run's rows are left to it. A row with no recorded
    -- positions (a cut before 1090) is never counted here, and the window reads as it did.
    SELECT r.scope_tenant AS b_tenant, r.event_type AS b_type,
           bit_xor(r.removed_lo) AS lo, bit_xor(r.removed_hi) AS hi, SUM(r.removed_count)::bigint AS cnt
    FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_lane
      AND r.epoch_id >= 0
      AND NOT (r.epoch_id BETWEEN v_e_lo AND v_e_hi)
      AND r.removed_from >= p_since
      AND r.removed_through < p_until
      AND r.removed_count > 0
      AND (v_types IS NULL OR r.event_type = ANY(v_types))
    GROUP BY 1, 2
  ),
  live_ranges AS (
    -- 1037: the ranges above, the empty one dropped.
    SELECT r.lo, r.hi FROM (VALUES (v_r1_lo, v_r1_hi), (v_r2_lo, v_r2_hi)) AS r(lo, hi) WHERE r.lo < r.hi
  ),
  lane AS (
    -- 332 (#2080): one branch per lane, each with the window as a direct range on its own indexed column, so the read
    -- is the window's rows (idx_event_store_commit_sequence for the local lane, the 155 lane index for an origin's)
    -- instead of the whole lane filtered through a CASE no index can serve. Exactly one branch is live per call.
    -- 461 (#2364): a row that inherited its key's place (supersede_slot_at) is read at that place, through
    -- idx_event_store_slot_at, and not at its own.
    -- 1037: each branch reads one live range at a time, so a range scan covers only positions the fold keeps; the whole
    -- window was read and its sealed positions dropped afterwards, a read the width of the window for every answer.
    SELECT x.*
    FROM live_ranges rg
    CROSS JOIN LATERAL (
      SELECT es.*, es.commit_sequence AS lane_seq
      FROM __SCHEMA__.wh_event_store es
      WHERE p_origin_lane IS NULL AND es.origin_service_id IS NULL
        AND es.commit_sequence >= rg.lo AND es.commit_sequence < rg.hi
        AND es.supersede_slot_at IS NULL
      UNION ALL
      SELECT es.*, es.origin_commit_sequence AS lane_seq
      FROM __SCHEMA__.wh_event_store es
      WHERE p_origin_lane IS NOT NULL AND es.origin_service_id = p_origin_lane
        AND es.origin_commit_sequence >= rg.lo AND es.origin_commit_sequence < rg.hi
        AND es.supersede_slot_at IS NULL
      UNION ALL
      SELECT es.*, es.supersede_slot_at AS lane_seq
      FROM __SCHEMA__.wh_event_store es
      WHERE ((p_origin_lane IS NULL AND es.origin_service_id IS NULL) OR es.origin_service_id = p_origin_lane)
        AND es.supersede_slot_at >= rg.lo AND es.supersede_slot_at < rg.hi
    ) x
  ),
  live_fold AS (
    -- The window minus the sealed run: the low fringe [since, e_lo*width) and the tail
    -- [(e_hi+1)*width, until), or the whole window when no epoch fits (e_lo > e_hi).
    SELECT COALESCE(l.scope ->> 't', '') AS b_tenant, CASE WHEN l.supersede_key IS NULL THEN l.event_type ELSE COALESCE(l.supersede_slot_type, l.event_type) END AS b_type,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN l.supersede_key IS NULL THEN l.event_id ELSE __SCHEMA__._wh_slot_id(l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key) END, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN l.supersede_key IS NULL THEN l.event_id ELSE __SCHEMA__._wh_slot_id(l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key) END, 1)) AS hi,
           COUNT(*)::bigint AS cnt
    FROM lane l
    WHERE l.lane_seq IS NOT NULL
      AND l.lane_seq >= p_since AND l.lane_seq < p_until
      AND (v_e_lo > v_e_hi
           OR l.lane_seq < v_e_lo * v_width
           OR l.lane_seq >= (v_e_hi + 1) * v_width)
      AND (v_types IS NULL OR CASE WHEN l.supersede_key IS NULL THEN l.event_type ELSE COALESCE(l.supersede_slot_type, l.event_type) END = ANY(v_types))
      AND __DIGEST_ELIGIBLE_V2__(l)  -- 216 (#1492)
      AND (l.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(l.event_id, l.stream_id, COALESCE(l.supersede_group, l.event_type), l.supersede_key, l.origin_service_id, l.origin_commit_sequence, l.version))
      AND l.created_at < p_now - make_interval(secs => p_settle_seconds)
    GROUP BY 1, 2
  ),
  placed AS (
    -- 1176 (#2979): the events placed by verification in an epoch the window holds whole and the sealed run does not
    -- answer for (a sealed epoch's own fold counts its placements). A placement names its epoch, never a position, so
    -- a window holding an epoch in part counts none of it. The windowed stream folds read no placement.
    SELECT v.b_tenant, v.b_type, v.b_lo AS lo, v.b_hi AS hi, v.b_cnt AS cnt
    FROM __SCHEMA__._wh_verified_placed(v_lane, GREATEST((p_since + v_pwidth - 1) / v_pwidth, v_open),
                                         p_until / v_pwidth - 1, v_pwidth, v_types,
                                         p_now - make_interval(secs => p_settle_seconds)) v
    WHERE p_origin_lane IS NOT NULL
  )
  SELECT u.b_tenant, u.b_type, bit_xor(u.lo), bit_xor(u.hi), SUM(u.cnt)::int
  FROM (SELECT * FROM sealed UNION ALL SELECT * FROM live_fold UNION ALL SELECT * FROM removed
        UNION ALL SELECT * FROM placed) u
  GROUP BY 1, 2
  ORDER BY 1, 2;
END;
$$;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_ask');

-- ── wh_origin_position_ask: last word 976, copied whole; 1176 passes the events placed by verification ──
-- <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.cs:ThePositionAsk_PassesAPlacedEvent_SoItIsNotReportedForAnOperatorAgainAsync</tests>
-- <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_AsksOnlyEventsADigestCounts_AndPassesTheRestUnaskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ABoundReachedBeforeAnyAskableRow_AdvancesPastWhatItReadAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_WalksOneOriginInBoundedBatches_AndRestartsTheLapOnlyAfterThePauseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_ServesTheOriginServedLeastRecently_AndLeavesOutUnknownAnswersAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_AnUnknownAnswerOlderThanTheRecheck_IsAskedOnceMore_AndWaitsTheIntervalAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Ask_OnALargeStore_ReadsOnlyItsBatchOfTheHeldIndexAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownRecheck.cs:Ask_WithoutARecheck_NeverAsksAnUnknownAnswerAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutWaitsForOriginPositionSqlTests.cs:ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/DuplicateOverloadSweepTests.cs:Initialize_OnACleanDatabase_DoesNotTriggerTheSweepAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_position_ask(
  p_batch_size INTEGER,
  p_lap_pause INTERVAL,
  p_now TIMESTAMPTZ,
  p_unknown_recheck INTERVAL DEFAULT NULL,
  p_max_read INTEGER DEFAULT NULL
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[], lap_ended BOOLEAN, passed_unknown INTEGER, passed_ineligible INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_batch INTEGER := GREATEST(p_batch_size, 1);
  v_bound INTEGER := GREATEST(p_batch_size, COALESCE(p_max_read, p_batch_size), 1);
  v_origin UUID;
  v_after_at TIMESTAMPTZ;
  v_after_id UUID;
  v_ids UUID[];
  v_read INTEGER;
  v_consumed INTEGER;
  v_unknown INTEGER;
  v_ineligible INTEGER;
  v_last_at TIMESTAMPTZ;
  v_last_id UUID;
  v_lap_ended BOOLEAN;
BEGIN
  -- Every origin holding a row without its position, one index probe per origin (a skip scan of the held index).
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
     WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL
     ORDER BY es.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT es.origin_service_id FROM __SCHEMA__.wh_event_store es
            WHERE es.origin_service_id IS NOT NULL AND es.origin_commit_sequence IS NULL AND es.origin_service_id > o.id
            ORDER BY es.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  -- 801 (#2700): and every origin with a carried event still waiting for a position, one probe of the partial index each.
  INSERT INTO __SCHEMA__.wh_origin_position_walk (origin_service_id)
  WITH RECURSIVE o(id) AS (
    (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
     WHERE u.placed_position IS NULL ORDER BY u.origin_service_id LIMIT 1)
    UNION ALL
    SELECT (SELECT u.origin_service_id FROM __SCHEMA__.wh_unplaced_carried_events u
            WHERE u.placed_position IS NULL AND u.origin_service_id > o.id
            ORDER BY u.origin_service_id LIMIT 1)
    FROM o WHERE o.id IS NOT NULL
  )
  SELECT o.id FROM o WHERE o.id IS NOT NULL
  ON CONFLICT (origin_service_id) DO NOTHING;

  SELECT w.origin_service_id, w.after_created_at, w.after_event_id INTO v_origin, v_after_at, v_after_id
  FROM __SCHEMA__.wh_origin_position_walk w
  WHERE w.next_lap_at IS NULL OR w.next_lap_at <= p_now
  ORDER BY w.updated_at ASC NULLS FIRST, w.origin_service_id
  LIMIT 1
  FOR UPDATE SKIP LOCKED;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  -- 976 (#2862): up to v_bound rows in the walk's order, each marked counted (the rule) and askable (counted, and not
  -- answered unknown within the recheck interval); the batch consumes every row up to its v_batch-th askable one.
  WITH r AS (
    SELECT z.event_id, z.created_at, z.counted,
           z.counted
           -- 1176 (#2979): an event placed by verification is settled, and never asked about again.
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_verified_placements vp WHERE vp.event_id = z.event_id)
           AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_position_unknown u
                                     WHERE u.event_id = z.event_id
                                       -- 800 (#2701): an unknown answer at least p_unknown_recheck old is asked again.
                                       AND (p_unknown_recheck IS NULL OR u.recorded_at > p_now - p_unknown_recheck)) AS askable
    FROM (
      (SELECT es.event_id, es.created_at, __DIGEST_ELIGIBLE_V2__(es) AS counted
       FROM __SCHEMA__.wh_event_store es
       WHERE es.origin_service_id = v_origin
         AND es.origin_commit_sequence IS NULL
         AND (v_after_at IS NULL OR (es.created_at, es.event_id) > (v_after_at, v_after_id))
       ORDER BY es.created_at, es.event_id
       LIMIT v_bound)
      UNION ALL
      (-- 801 (#2700): the carried events still waiting, after the same cursor; a cut carries only counted events
       SELECT u.event_id, u.created_at, TRUE
       FROM __SCHEMA__.wh_unplaced_carried_events u
       WHERE u.origin_service_id = v_origin
         AND u.placed_position IS NULL
         AND (v_after_at IS NULL OR (u.created_at, u.event_id) > (v_after_at, v_after_id))
       ORDER BY u.created_at, u.event_id
       LIMIT v_bound)
    ) z
    ORDER BY z.created_at, z.event_id
    LIMIT v_bound
  ),
  n AS (
    SELECT r.*, count(*) FILTER (WHERE r.askable) OVER (ORDER BY r.created_at, r.event_id ROWS UNBOUNDED PRECEDING) AS taken
    FROM r
  ),
  b AS (
    SELECT n.* FROM n WHERE n.taken < v_batch OR (n.askable AND n.taken = v_batch)
  )
  SELECT COALESCE(array_agg(b.event_id ORDER BY b.created_at, b.event_id) FILTER (WHERE b.askable), ARRAY[]::UUID[]),
         count(*)::int,
         (count(*) FILTER (WHERE b.counted AND NOT b.askable))::int,
         (count(*) FILTER (WHERE NOT b.counted))::int,
         (array_agg(b.created_at ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (array_agg(b.event_id ORDER BY b.created_at DESC, b.event_id DESC))[1],
         (SELECT count(*)::int FROM r)
    INTO v_ids, v_consumed, v_unknown, v_ineligible, v_last_at, v_last_id, v_read
  FROM b;

  -- 800 (#2701): an unknown answer asked again waits the whole interval before the next time.
  IF p_unknown_recheck IS NOT NULL AND cardinality(v_ids) > 0 THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown u
    SET recorded_at = p_now
    WHERE u.event_id = ANY(v_ids);
  END IF;

  v_lap_ended := v_read < v_bound AND v_consumed = v_read;
  IF v_lap_ended THEN
    -- The lap reached the end: start over after the pause, so an event the origin has not stamped yet is asked again.
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = NULL, after_event_id = NULL, next_lap_at = p_now + p_lap_pause, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  ELSE
    UPDATE __SCHEMA__.wh_origin_position_walk w
    SET after_created_at = v_last_at, after_event_id = v_last_id, next_lap_at = NULL, updated_at = p_now
    WHERE w.origin_service_id = v_origin;
  END IF;

  RETURN QUERY SELECT v_origin, v_ids, v_lap_ended, v_unknown, v_ineligible;
END;
$$ LANGUAGE plpgsql;
