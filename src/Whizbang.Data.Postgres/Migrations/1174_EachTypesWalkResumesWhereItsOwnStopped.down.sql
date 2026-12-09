-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1174_EachTypesWalkResumesWhereItsOwnStopped.sql (#2966): restores 982's function and drops the
-- per-type drill cursors.
-- Objects: wh_integrity_drill_type_cursors, wh_integrity_forget_unaudited_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_unaudited_origins');

-- 977 (#2866), 982: copied whole, the pin is forgotten with the rest.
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
    -- 982: and the pin narrowing left for it.
    DELETE FROM __SCHEMA__.wh_integrity_seal_narrowing_pins p USING stale x WHERE p.origin_service_id = x.origin_service_id
  )
  SELECT x.origin_service_id, COALESCE(x.sealed_through, 0), x.last_heard_at, x.known FROM stale x ORDER BY x.origin_service_id;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_forget_unaudited_origins(TIMESTAMPTZ) IS
  '977 (#2866): forgets the seal, drill cursors, pending checkpoint gaps, seal pin (982) and known-origin row of every origin this service does not audit (not known, or known without a request address) and has not heard from since p_heard_before (its last checkpoint, else its seal''s last move); returns one row per origin forgotten. An audited origin is never touched; a returning origin starts fresh.';

DROP TABLE IF EXISTS __SCHEMA__.wh_integrity_drill_type_cursors;
