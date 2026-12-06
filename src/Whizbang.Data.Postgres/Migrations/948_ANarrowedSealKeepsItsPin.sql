-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 948_ANarrowedSealKeepsItsPin.sql
-- Date: 2026-12-05
-- Description: The pin narrowing leaves is kept, so an audit asks to narrow the same window again only when something
--              at the pinned position changed (#2865).
--
--              Narrowing a window that did not match from the seal ends at the first unproven position, which is the
--              seal itself: every position below it is proven, and it is not. Until it is repaired, every audit found the
--              same window unmatched and narrowed it again, about log2 of its width in asks to reach the same answer.
--              wh_integrity_seal_narrowing_pins keeps, per origin, the seal it was pinned at, this service's own fold of that one
--              position then (its two digest lanes and its count), what its integrity exclusions (663) remove there or
--              leave pending then, and when. The origin's settled history below its head
--              does not change without a new generation, which lowers the seal; so while the seal and this fold are as
--              they were, and the pin is younger than the audit's maximum skip, there is nothing to narrow. When the fold
--              moved or the exclusions there changed (a repair landed, a position was filled, an event was excluded, a mark
--              was settled), the audit asks the pinned position
--              alone first.
--
--              wh_integrity_forget_unaudited_origins (939) also forgets an origin's pin.
--
--              Cost: one primary-key read per pinned window that did not match, one upsert per pin. One row per origin.
--
-- Reversal: reversible (the down file drops the table and the two functions and restores 939's forgetting)
-- Dependencies: 939 (wh_integrity_forget_unaudited_origins)
-- Objects: wh_integrity_seal_narrowing_pins, wh_integrity_seal_pin, wh_integrity_record_seal_pin, wh_integrity_forget_unaudited_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_seal_narrowing_pins (
  origin_service_id UUID        NOT NULL PRIMARY KEY,
  seal              BIGINT      NOT NULL,   -- the seal when pinned, which is the first unproven position
  fold_lo           BIGINT      NOT NULL,   -- this service's fold of that position, lane 0
  fold_hi           BIGINT      NOT NULL,   -- lane 1
  fold_count        BIGINT      NOT NULL,   -- the events it counts there
  exclusion_lo      BIGINT      NOT NULL,   -- what this service's integrity exclusions remove there (#2588), lane 0
  exclusion_hi      BIGINT      NOT NULL,   -- lane 1
  exclusion_count   BIGINT      NOT NULL,   -- the events they remove, with the pending marks in the high 32 bits
  pinned_at         TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_seal_narrowing_pins IS
  '948 (#2865): per origin, the first unproven position narrowing stopped at (the seal then) and this service''s fold of it, so the next audit narrows again only when the seal or that fold moved, or the pin aged out.';

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_seal_pin');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_seal_pin');

-- <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinSqlTests.cs:APin_IsKeptPerOrigin_TheLaterReplacingTheEarlierAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_seal_pin(p_origin UUID)
RETURNS TABLE(seal BIGINT, fold_lo BIGINT, fold_hi BIGINT, fold_count BIGINT, exclusion_lo BIGINT, exclusion_hi BIGINT,
              exclusion_count BIGINT, pinned_at TIMESTAMPTZ) AS $$
  SELECT p.seal, p.fold_lo, p.fold_hi, p.fold_count, p.exclusion_lo, p.exclusion_hi, p.exclusion_count, p.pinned_at
  FROM __SCHEMA__.wh_integrity_seal_narrowing_pins p WHERE p.origin_service_id = p_origin;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_seal_pin(UUID) IS
  '948 (#2865): the pin narrowing left for the origin, or no row.';

-- <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SealPinSqlTests.cs:APin_IsKeptPerOrigin_TheLaterReplacingTheEarlierAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_seal_pin(
  p_origin UUID, p_seal BIGINT, p_fold_lo BIGINT, p_fold_hi BIGINT, p_fold_count BIGINT,
  p_exclusion_lo BIGINT, p_exclusion_hi BIGINT, p_exclusion_count BIGINT, p_pinned_at TIMESTAMPTZ)
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_integrity_seal_narrowing_pins AS p
    (origin_service_id, seal, fold_lo, fold_hi, fold_count, exclusion_lo, exclusion_hi, exclusion_count, pinned_at)
  VALUES (p_origin, p_seal, p_fold_lo, p_fold_hi, p_fold_count, p_exclusion_lo, p_exclusion_hi, p_exclusion_count, p_pinned_at)
  ON CONFLICT (origin_service_id) DO UPDATE SET
    seal = EXCLUDED.seal, fold_lo = EXCLUDED.fold_lo, fold_hi = EXCLUDED.fold_hi, fold_count = EXCLUDED.fold_count,
    exclusion_lo = EXCLUDED.exclusion_lo, exclusion_hi = EXCLUDED.exclusion_hi, exclusion_count = EXCLUDED.exclusion_count,
    pinned_at = EXCLUDED.pinned_at;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_seal_pin(UUID, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, TIMESTAMPTZ) IS
  '948 (#2865): keeps the pin narrowing left for the origin, one per origin, the later replacing the earlier.';

-- ── wh_integrity_forget_unaudited_origins: last word 939, copied whole; the pin is forgotten too ──
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_unaudited_origins');

-- 939 (#2866), 948: copied whole, the pin is forgotten with the rest.
-- <docs>resilience/stream-integrity#an-origin-no-longer-audited-is-forgotten</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs:Forget_AnOriginWithASealNothingAudits_SilentPastTheBound_ForgetsItsStateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs:Forget_AnAuditedOrigin_IsNeverForgotten_HoweverLongItIsSilentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs:Forget_AnUnauditedOriginHeardFromInsideTheBound_IsKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_forget_unaudited_origins(p_heard_before TIMESTAMPTZ)
RETURNS TABLE(origin_service_id UUID, sealed_through BIGINT, last_heard_at TIMESTAMPTZ, known BOOLEAN) AS $$
  WITH origins AS (
    SELECT s.origin_service_id FROM __SCHEMA__.wh_integrity_seals s
    UNION
    SELECT k.origin_service_id FROM __SCHEMA__.wh_integrity_known_origins k WHERE NULLIF(k.request_topic, '') IS NULL
  ),
  stale AS (
    SELECT o.origin_service_id, s.sealed_through, GREATEST(k.last_checkpoint_at, s.updated_at) AS last_heard_at,
           k.origin_service_id IS NOT NULL AS known
    FROM origins o
    LEFT JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = o.origin_service_id
    LEFT JOIN __SCHEMA__.wh_integrity_known_origins k ON k.origin_service_id = o.origin_service_id
    WHERE NULLIF(k.request_topic, '') IS NULL
      AND GREATEST(k.last_checkpoint_at, s.updated_at) < p_heard_before
  ),
  seals AS (
    DELETE FROM __SCHEMA__.wh_integrity_seals s USING stale x WHERE s.origin_service_id = x.origin_service_id
  ),
  known_rows AS (
    DELETE FROM __SCHEMA__.wh_integrity_known_origins k USING stale x
    WHERE k.origin_service_id = x.origin_service_id AND NULLIF(k.request_topic, '') IS NULL
      AND k.last_checkpoint_at < p_heard_before
  ),
  cursors AS (
    DELETE FROM __SCHEMA__.wh_integrity_drill_cursors c USING stale x WHERE c.origin_service_id = x.origin_service_id
  ),
  gaps AS (
    DELETE FROM __SCHEMA__.wh_integrity_pending_gaps g USING stale x WHERE g.origin_service_id = x.origin_service_id
  ),
  pins AS (
    -- 948: and the pin narrowing left for it.
    DELETE FROM __SCHEMA__.wh_integrity_seal_narrowing_pins p USING stale x WHERE p.origin_service_id = x.origin_service_id
  )
  SELECT x.origin_service_id, COALESCE(x.sealed_through, 0), x.last_heard_at, x.known FROM stale x ORDER BY x.origin_service_id;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_forget_unaudited_origins(TIMESTAMPTZ) IS
  '939 (#2866): forgets the seal, drill cursors, pending checkpoint gaps, seal pin (948) and known-origin row of every origin this service does not audit (not known, or known without a request address) and has not heard from since p_heard_before (its last checkpoint, else its seal''s last move); returns one row per origin forgotten. An audited origin is never touched; a returning origin starts fresh.';
