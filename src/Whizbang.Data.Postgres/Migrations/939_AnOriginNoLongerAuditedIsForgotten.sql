-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 939_AnOriginNoLongerAuditedIsForgotten.sql
-- Date: 2026-12-05
-- Description: A consumer forgets its integrity state for an origin it no longer audits once nothing has been heard
--              from that origin for a bound (#2866).
--
--              A seal advances only through this service's audit of its origin, and the audit asks only the origins
--              whose checkpoints announced a request address (wh_integrity_known_origins with a request_topic). A seal
--              row for any other origin cannot advance and no longer holds a cut (560), but it was kept forever: the
--              maintenance cycle warned about it on every pass and the seal-coverage gauges counted it.
--
--              wh_integrity_forget_unaudited_origins(p_heard_before) removes, for every origin this service does not
--              audit (not known, or known without a request address) and has not heard from since p_heard_before (its
--              last checkpoint, or its seal's last move when no checkpoint was ever recorded), its seal row, its drill
--              cursors, its pending checkpoint gaps and its known-origin row, and returns one row per origin it forgot.
--              An origin this service audits is never touched. An origin that returns starts fresh: its next
--              checkpoint makes it known again, and with no seal row its audit verifies from the beginning.
--
--              Concurrency: one statement. A checkpoint that gives the origin a request address while the statement
--              runs keeps its known-origin row (the delete re-checks the row it locks); its seal may still go, which
--              only makes the next audit verify from the beginning: forgetting a seal lowers it, which is always safe.
--
--              Cost: reads wh_integrity_seals and wh_integrity_known_origins (one row per origin each), and deletes by
--              the leading primary-key column of wh_integrity_drill_cursors and wh_integrity_pending_gaps. Run once per
--              maintenance cycle.
--
-- Reversal: reversible (the down file drops the function; state already forgotten stays forgotten)
-- Dependencies: 092 (wh_integrity_seals), 339 (wh_integrity_known_origins, wh_integrity_pending_gaps),
--               382 (wh_integrity_drill_cursors), 560 (the meaning of an unaudited seal)
-- Objects: wh_integrity_forget_unaudited_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_unaudited_origins');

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
  )
  SELECT x.origin_service_id, COALESCE(x.sealed_through, 0), x.last_heard_at, x.known FROM stale x ORDER BY x.origin_service_id;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_forget_unaudited_origins(TIMESTAMPTZ) IS
  '939 (#2866): forgets the seal, drill cursors, pending checkpoint gaps and known-origin row of every origin this service does not audit (not known, or known without a request address) and has not heard from since p_heard_before (its last checkpoint, else its seal''s last move); returns one row per origin forgotten. An audited origin is never touched; a returning origin starts fresh.';
