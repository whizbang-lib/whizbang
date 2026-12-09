-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1174_EachTypesWalkResumesWhereItsOwnStopped.sql
-- Date: 2026-12-09
-- Description: The stream-level walk of an audit window keeps its resume point per event type, so a walk of one set of
--              types never moves the walk of another (#2966).
--
--              382 keeps one resume point per (origin, window start). The types a drill-down walks rotate: at most
--              MaxDrillDownTypesPerAudit of the window's mismatched types per audit, least recently drilled first. A walk of
--              one set of types stopped by the page budget left the cursor past streams the next set never compared, and
--              the next set resumed after it. With walks that keep stopping, each set is handed the cursor another left,
--              so a stream of one type before it is never compared by any audit, and an event missing from it is never
--              recorded.
--
--              1. wh_integrity_drill_type_cursors (new): per (origin, window start, event type), the last stream a walk of
--                 that type stopped by the budget compared. A walk keeps it for each of its types when the budget stops
--                 it, and takes the cursors of its types when it next drills down: it resumes after the smallest of them,
--                 or from the window's first stream when one of its types has none (taken, so used once, as 382's). Each
--                 type's walk therefore covers the window contiguously from its first stream; a type that shares a walk
--                 with a type behind it compares some streams again, never skips one.
--              2. wh_integrity_forget_unaudited_origins: 982's, copied whole with the delta: it forgets the origin's
--                 per-type cursors too.
--
--              382's table stays for a release still running during a rolling deploy, which reads and writes it as before;
--              a walk it stopped is resumed by this release from the window's first stream (no cursor of its types), which
--              compares streams again and skips none.
--
--              Cost: a stopped walk writes one row per type it walked (at most MaxDrillDownTypesPerAudit) instead of one; a
--              drill-down deletes them by primary key. Keeping cursors deletes the origin's cursors of windows below its
--              seal, as 382 does. Neither is on the emit path.
--
--              Number 1174: 1170 to 1189 are this change's.
--
-- Reversal: reversible (the down file restores 982's function and drops the table)
-- Dependencies: 382 (wh_integrity_drill_cursors), 982 (wh_integrity_forget_unaudited_origins, copied with the delta above)
-- Objects: wh_integrity_drill_type_cursors, wh_integrity_forget_unaudited_origins
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_drill_type_cursors (
  origin_service_id      UUID        NOT NULL,
  window_since           BIGINT      NOT NULL,   -- the window's first commit sequence, which names it across audits
  event_type             TEXT        NOT NULL,   -- the type the stopped walk compared, as the ask named it
  resume_after_stream_id UUID        NOT NULL,   -- the last stream the stopped walk compared
  saved_at               TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, window_since, event_type)
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_drill_type_cursors IS
  '1174 (#2966): per type, where the stream-level walk of an audit window stopped at the consumer''s page budget. A walk '
  'resumes after the smallest cursor of its types, or from the first stream when one has none, so the rotating sets of '
  'types never hand each other a cursor past streams they did not compare. Taken once.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_forget_unaudited_origins: 982's, copied whole with the 1174 delta (the per-type cursors).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_unaudited_origins');

-- 977 (#2866), 982: copied whole, the pin is forgotten with the rest.
-- <docs>resilience/stream-integrity#an-origin-no-longer-audited-is-forgotten</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs:Forget_AnOriginWithASealNothingAudits_SilentPastTheBound_ForgetsItsStateAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs:Forget_AnAuditedOrigin_IsNeverForgotten_HoweverLongItIsSilentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs:Forget_AnUnauditedOriginHeardFromInsideTheBound_IsKeptAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityDrillTypeCursorSqlTests.cs:Forget_AnOriginNoLongerAudited_ForgetsItsPerTypeCursorsAsync</tests>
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
  -- 1174 (#2966): and its per-type drill cursors.
  type_cursors AS (
    DELETE FROM __SCHEMA__.wh_integrity_drill_type_cursors c USING stale x WHERE c.origin_service_id = x.origin_service_id
  ),
  pins AS (
    -- 982: and the pin narrowing left for it.
    DELETE FROM __SCHEMA__.wh_integrity_seal_narrowing_pins p USING stale x WHERE p.origin_service_id = x.origin_service_id
  )
  SELECT x.origin_service_id, COALESCE(x.sealed_through, 0), x.last_heard_at, x.known FROM stale x ORDER BY x.origin_service_id;
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_forget_unaudited_origins(TIMESTAMPTZ) IS
  '1174 (#2966): and its per-type drill cursors. 977 (#2866): forgets the seal, drill cursors, pending checkpoint gaps, seal pin (982) and known-origin row of every origin this service does not audit (not known, or known without a request address) and has not heard from since p_heard_before (its last checkpoint, else its seal''s last move); returns one row per origin forgotten. An audited origin is never touched; a returning origin starts fresh.';
