-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1521_ATypeRowItsWindowNoLongerFindsShortIsDecidedAgain.sql
-- Date: 2026-12-19
-- Description: A type-lane ledger row recorded as a deficit is decided again when a comparison of its own window finds the
--              type no longer short there: it records what the window holds now, and the repair ladder it no longer needs
--              stops pinning the seal (#3223).
--
--              A type lane's row is written as a deficit by a windowed comparison that finds the type short, and only a
--              comparison that finds it short again rewrites it (a deficit that grew restarts its ladder; 405). One that
--              finds the window even, or this service holding more than its origin, left the row as it was. So a row
--              recorded short before the events arrived (or before the store counted some of them twice) kept its deficit
--              while its repair ladder ran out: repair re-asked for history this service already held, gave up, marked
--              the row exhausted, and the seal reported a pinned deficit no repair could close, although the window's
--              difference was of another kind that repair never could have closed.
--
--                wh_integrity_redecide_type_lanes   (new) for each named type lane (the empty stream) of the origin whose
--                                 row is a deficit over exactly the compared window ([COALESCE(p_window_from, 0),
--                                 p_window_until]), when the comparison's difference (origin less local) is zero or less: the
--                                 row records the comparison's digests and difference and is no longer a deficit, and its
--                                 repair ladder is cleared (attempts, the last repair, the exhausted mark, a pending answer
--                                 and the whole-history walk). An unhealable mark, the given-up re-arms and a recorded loss
--                                 stay. A row over another window, a per-stream row and a row the comparison still finds
--                                 short are left as they are. Answers the rows decided again.
--
--              Cost: one UPDATE by the ledger's primary key per named lane, only when a comparison finds a type lane not
--              short; never on the emit, claim, inbox or apply path.
--
--              Rolling deploys: the function is new; only this release's comparison calls it. An older instance leaves the
--              row as before, and the next comparison by a newer one decides it.
--
--              Number 1521: the second of the range reserved for #3223 (1520 to 1524).
--
-- Reversal: reversible (the down file drops the function; rows it decided stay as decided, which is what their window holds)
-- Dependencies: 090 (wh_integrity_ledger), 251 (is_deficit), 320 (deficit_events), 856 (the type lane's window and ladder)
-- Objects: wh_integrity_redecide_type_lanes
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_redecide_type_lanes');

-- <docs>resilience/stream-integrity#a-type-lane-is-asked-for-the-window-it-is-short-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRedecideSqlTests.cs:Redecide_AnExhaustedDeficitRowItsWindowNowFindsEvenOrOver_RecordsTheWindow_AndClearsItsLadderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRedecideSqlTests.cs:Redecide_LeavesARowOfAnotherWindow_AStreamRow_AndALaneStillShortAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_redecide_type_lanes(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_origin_los        BIGINT[],
  p_origin_his        BIGINT[],
  p_local_los         BIGINT[],
  p_local_his         BIGINT[],
  p_differences       BIGINT[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_now               TIMESTAMPTZ
) RETURNS INTEGER
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
DECLARE
  v_from    BIGINT := COALESCE(p_window_from, 0);
  v_decided INTEGER;
BEGIN
  WITH keys AS (
    SELECT DISTINCT ON (COALESCE(k.tenant, ''), k.etype)
           COALESCE(k.tenant, '') AS tenant, k.etype, k.olo, k.ohi, k.llo, k.lhi, k.diff
    FROM unnest(p_tenant_scopes, p_event_types, p_origin_los, p_origin_his, p_local_los, p_local_his, p_differences)
      AS k(tenant, etype, olo, ohi, llo, lhi, diff)
    WHERE k.diff <= 0
    ORDER BY COALESCE(k.tenant, ''), k.etype
  ),
  decided AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET is_deficit           = false,
        deficit_events       = k.diff,
        origin_lo            = k.olo,
        origin_hi            = k.ohi,
        local_lo             = k.llo,
        local_hi             = k.lhi,
        repair_attempts      = 0,
        last_repair_at       = NULL,
        exhausted_at         = NULL,
        answer_pending_until = NULL,
        walk_after           = NULL,
        walk_request_id      = NULL,
        last_touched         = p_now
    FROM keys k
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = k.tenant AND l.event_type = k.etype
      AND l.stream_id = __EMPTY_UUID__::uuid
      AND l.is_deficit
      AND COALESCE(l.window_from, 0) = v_from AND l.window_until = p_window_until
    RETURNING 1
  )
  SELECT COUNT(*)::INTEGER INTO v_decided FROM decided;
  RETURN v_decided;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_redecide_type_lanes(UUID, TEXT[], TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT, BIGINT, TIMESTAMPTZ) IS
'1521 (#3223): decides again each named type lane (the empty stream) of the origin recorded as a deficit over exactly the compared window ([COALESCE(p_window_from, 0), p_window_until]) when the comparison finds its difference (origin less local) zero or less: the row records the comparison''s digests and difference, is no longer a deficit, and its repair ladder is cleared (attempts, last repair, exhausted mark, pending answer, whole-history walk). Unhealable marks, given-up re-arms and recorded losses stay. Answers the rows decided again.';
