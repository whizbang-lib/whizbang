-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 881_ARepairGivenUpOnIsAskedAgainOnABackOff.sql
-- Date: 2026-12-02
-- Description: A ledger row repair gave up on is asked again on a bounded back-off, a given-up row on a stream archived
--              here whose stored digest equals the origin's is healed by the re-check, and an upgrade gives every row
--              given up before this fix one fresh attempt, once (#2742).
--
--              A row repair gave up on (unhealable_at or exhausted_at set, or at the attempt budget) stayed given up for
--              good. The idle ledger re-check reached it (rechecked_at moved), but a row still short kept its marks, so
--              nothing asked the origin again after a release fixed the reason it gave up: a type lane whose roll-up
--              still differed (856's re-check heals only a match, and 856's re-arm runs only for a window that differs),
--              and a per-stream row the re-check found still short. A per-stream row that exhausted on a stream archived
--              here before #2722 shipped never reached #2722's stored-digest heal, which runs on a repair's answer, and
--              an exhausted row is never asked again; such a row holding the seal (797) kept archiving blocked.
--
--              1. wh_integrity_ledger.given_up_rearms (new): how often the re-check re-armed the row. The back-off
--                 doubles with it.
--              2. _wh_integrity_gave_up, _wh_integrity_rearm_due (new): the one rule both claims below use. A row gave up
--                 when it is marked unhealable or exhausted or holds p_max_attempts attempts. It is due a re-arm once
--                 p_first * 2^given_up_rearms (at most p_max) has passed since it gave up (the latest of its exhausted
--                 mark, its unhealable mark and its last repair; its first sighting when it has none) and no answer is
--                 still awaited. A row under its budget is still being repaired and is never due.
--              3. _wh_integrity_archived_stream_heals (new): a per-stream bucket on a stream archived here (its
--                 wh_stream_lifecycle row is Archived) whose stored whole-stream digest equals the origin digest given,
--                 by 798's _wh_integrity_local_matches_origin, the equality #2722's answer heal applies. Never a type lane.
--              4. wh_integrity_claim_ledger_recheck_rearming (new): 404's per-stream claim (its two lanes, its order and
--                 its stamps, copied whole) under a new name with the delta: each claimed row that gave up is removed as
--                 healed when (3) holds, window or not, and otherwise re-armed when (2) says it is due (a fresh ladder:
--                 attempts, last repair, both marks, a pending or recorded answer, a whole-history walk; the window and
--                 the missing event are kept), counting the re-arm. A healed row comes back flagged, so the caller counts
--                 its close and does not ask for it. 404's function keeps its name and result for a release that calls it.
--              5. wh_integrity_claim_type_lane_recheck_rearming (new): 856's type-lane claim under a new name with the
--                 same re-arm delta (a type lane keeps the window it holds and is asked for it again). 856's keeps its
--                 name and result.
--              6. Once per database (gated by the wh_settings key integrity_given_up_rows_rearmed, README rule 6), every
--                 row marked unhealable or exhausted and not awaiting an answer is given a fresh ladder and one counted
--                 re-arm. Re-running this file (an upgrade re-runs it under the redefinition closure, rule 11) re-arms
--                 nothing again. A row at the budget with no mark (it predates 320's mark) is not known here, because the
--                 budget is an option; the re-check re-arms it once its back-off passes.
--
--              Cost: no statement per claimed row. The per-stream claim reads each lane's keys as 404 does (two bounded
--              reads, SKIP LOCKED) and writes them in one statement: a DELETE of the healed rows and an UPDATE of the
--              rest, by primary key. The judgment adds, per claimed row that gave up and only for it, one primary-key
--              probe of wh_stream_lifecycle and, for an archived stream, 798's primary-key read of wh_stream_digests.
--              The type-lane claim keeps 856's single statement and folds the re-arm into its UPDATE. The upgrade is one
--              UPDATE over the ledger (capped, 090), once.
--
--              Number 881: 880 is the highest on develop.
--
-- Reversal: lossy (the down file drops the five functions and given_up_rearms; rows already re-armed or healed stay so,
--           and the upgrade's marker is kept, so a later upgrade does not re-arm again)
-- Dependencies: 028 (wh_settings), 090 (wh_integrity_ledger, first_seen_at), 097 (window_from, window_until),
--               249 (unhealable_at), 260 (wh_stream_lifecycle), 320 (exhausted_at, answer_pending_until, answered_at),
--               348 (rechecked_at), 404 (wh_integrity_claim_ledger_recheck, copied with the delta above),
--               405 (the reopened accounting), 793 (walk_after, walk_request_id), 798 (_wh_integrity_local_matches_origin),
--               855 (the stored-digest heal on an answer), 856 (wh_integrity_claim_type_lane_recheck, copied with the
--               delta above)
-- Objects: wh_integrity_ledger, _wh_integrity_gave_up, _wh_integrity_rearm_due, _wh_integrity_archived_stream_heals,
--          wh_integrity_claim_ledger_recheck_rearming, wh_integrity_claim_type_lane_recheck_rearming
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_ledger ADD COLUMN IF NOT EXISTS given_up_rearms INTEGER NOT NULL DEFAULT 0;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_ledger.given_up_rearms IS
'881 (#2742): how often the idle re-check gave this row a fresh repair ladder after repair gave up on it; the wait before the next re-arm doubles with it, up to a cap.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_gave_up: whether repair gave up on a ledger row (881).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_gave_up');

-- Whether repair gave up on a row: marked unhealable or exhausted, or at p_max_attempts attempts.
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_ARowAtTheBudgetWithNoMark_IsReArmedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_LeavesARowStillBeingRepaired_ARowAwaitingItsAnswer_AndOneInItsBackOffAloneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_gave_up(
  p_unhealable_at   TIMESTAMPTZ,
  p_exhausted_at    TIMESTAMPTZ,
  p_repair_attempts INTEGER,
  p_max_attempts    INTEGER
) RETURNS BOOLEAN
LANGUAGE sql IMMUTABLE
AS $$
  SELECT p_unhealable_at IS NOT NULL OR p_exhausted_at IS NOT NULL OR p_repair_attempts >= p_max_attempts;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_gave_up(TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER) IS
'881 (#2742): whether repair gave up on a ledger row: marked unhealable or exhausted, or at p_max_attempts attempts.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_rearm_due: whether a row repair gave up on is due a fresh ladder (881).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_rearm_due');

-- Whether a row repair gave up on (_wh_integrity_gave_up) is due a fresh ladder at p_now: no answer is still awaited,
-- and p_first * 2^p_given_up_rearms, at most p_max, has passed since it gave up (the latest of its exhausted mark, its
-- unhealable mark and its last repair; its first sighting when it has none). A row still being repaired is never due.
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_ARowReArmedBefore_WaitsTwiceAsLongPerReArm_UpToTheCapAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_LeavesARowStillBeingRepaired_ARowAwaitingItsAnswer_AndOneInItsBackOffAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimTypeLaneRecheck_AGivenUpTypeLaneInItsBackOff_IsReCheckedButNotReArmedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_rearm_due(
  p_unhealable_at        TIMESTAMPTZ,
  p_exhausted_at         TIMESTAMPTZ,
  p_repair_attempts      INTEGER,
  p_last_repair_at       TIMESTAMPTZ,
  p_answer_pending_until TIMESTAMPTZ,
  p_first_seen_at        TIMESTAMPTZ,
  p_given_up_rearms      INTEGER,
  p_max_attempts         INTEGER,
  p_first                INTERVAL,
  p_max                  INTERVAL,
  p_now                  TIMESTAMPTZ
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT __SCHEMA__._wh_integrity_gave_up(p_unhealable_at, p_exhausted_at, p_repair_attempts, p_max_attempts)
     AND (p_answer_pending_until IS NULL OR p_answer_pending_until <= p_now)
     AND COALESCE(GREATEST(p_exhausted_at, p_unhealable_at, p_last_repair_at), p_first_seen_at)
           + LEAST(p_first * power(2, LEAST(GREATEST(p_given_up_rearms, 0), 20)), p_max) <= p_now;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_rearm_due(TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL, TIMESTAMPTZ) IS
'881 (#2742): whether a row repair gave up on is due a fresh ladder at p_now: no answer awaited, and p_first doubled per earlier re-arm (at most p_max) has passed since it gave up (latest of its marks and its last repair, else its first sighting).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- _wh_integrity_archived_stream_heals: #2722's stored-digest heal, for a stream archived here (881).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_archived_stream_heals');

-- Whether a per-stream bucket is on a stream archived here (its wh_stream_lifecycle row is Archived) and this service's
-- stored digest of the whole stream equals the origin digest given (798's _wh_integrity_local_matches_origin, the equality
-- #2722 heals on an answer): it then holds exactly the events that digest covers, so nothing in it is missing, whatever
-- window the row carries. A type lane (the empty stream) never. One primary-key probe, and the stored-digest read only
-- for an archived stream.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AGivenUpRowOnAStreamArchivedHere_WhoseStoredDigestMatches_IsHealed_WindowOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_OnlyAGivenUpRowOnAnArchivedStreamWithAnEqualStoredDigest_IsHealedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_archived_stream_heals(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT CASE
    WHEN p_stream_id = __EMPTY_UUID__::uuid THEN false
    WHEN NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = p_stream_id AND sl.state = 'Archived') THEN false
    ELSE COALESCE(__SCHEMA__._wh_integrity_local_matches_origin(
           p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, p_origin_lo, p_origin_hi), false)
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_archived_stream_heals(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT) IS
'881 (#2742): whether a per-stream bucket is on a stream archived here and this service''s stored whole-stream digest equals the origin digest given (_wh_integrity_local_matches_origin, #2722''s heal), window or not. A type lane never. Reads only.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_ledger_recheck_rearming: 404's per-stream claim, healing or re-arming a row repair gave up on (881).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_ledger_recheck_rearming');

-- Claims up to p_limit per-stream ledger rows for the idle re-check exactly as 404's wh_integrity_claim_ledger_recheck
-- does (first the rows answered and not re-checked since the answer, oldest answer first; then rows last reported before
-- p_reported_before and not re-checked since, oldest report first; never the type lane; SKIP LOCKED), stamping each as
-- 404 does. Then, for each claimed row repair gave up on (_wh_integrity_gave_up): when
-- _wh_integrity_archived_stream_heals holds, the row is removed as healed (healed true; was_open says it was not marked
-- unhealable, one close); otherwise, when _wh_integrity_rearm_due says so, it takes a fresh ladder (attempts, last
-- repair, both marks, a pending or recorded answer, a whole-history walk; window and missing event kept) and one more
-- given_up_rearms (rearmed true; reopened says an unhealable mark was lifted). Every other claimed row is only stamped.
-- <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnExhaustedRowPastItsBackOff_IsReArmed_AndRepairAsksAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnUnhealableRowPastItsBackOff_IsReArmed_AndCountedReopenedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_ARowReArmedBefore_WaitsTwiceAsLongPerReArm_UpToTheCapAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_LeavesARowStillBeingRepaired_ARowAwaitingItsAnswer_AndOneInItsBackOffAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnAnsweredRowRepairGaveUpOn_IsReArmedFromTheAnsweredLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AGivenUpRowOnAStreamArchivedHere_WhoseStoredDigestMatches_IsHealed_WindowOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AnUnhealableRowOnAStreamArchivedHere_IsHealed_WithoutClosingItAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_ARecentlyReportedRowWhoseRepairWasAnswered_IsClaimedBeforeOlderStaleRowsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_ARowReCheckedBeforeItsAnswer_IsClaimedAgainOnTheNextPassAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnAnsweredRowReCheckedSinceItsAnswer_WaitsLikeAnyOtherRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnsweredRecheckSqlTests.cs:Claim_AnsweredRows_ComeOldestAnswerFirst_AndOnlyForTheOriginsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_TakesTheStalestRowsFirst_BoundedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_ARowItClaimed_IsNotClaimedAgainUntilTheThresholdPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_SkipsRowsItCannotAsk_AndSpendsNothingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRecheckSqlTests.cs:Claim_ARowWithNoWindow_IsClaimed_AndComesBackWithoutOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(
  p_origin_ids      UUID[],
  p_reported_before TIMESTAMPTZ,
  p_now             TIMESTAMPTZ,
  p_limit           INTEGER,
  p_max_attempts    INTEGER,
  p_rearm_first     INTERVAL,
  p_rearm_max       INTERVAL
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
  -- 404 (#2259): the answered lane first. Its predicate is idx_integrity_ledger_answered_unrechecked's.
  SELECT array_agg(a.origin_service_id), array_agg(a.tenant_scope), array_agg(a.event_type), array_agg(a.stream_id)
  INTO v_origins, v_tenants, v_types, v_streams
  FROM (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.answered_at IS NOT NULL
      AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at)
    ORDER BY l.answered_at ASC, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  ) a;
  v_claimed := COALESCE(cardinality(v_streams), 0);

  -- The rest of the bound: the stale rows, as 375 claims them. SKIP LOCKED does not skip the rows this call just locked,
  -- so the answered lane's rows are left out by its predicate: with room left, that lane took every row it could.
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
        AND (l.rechecked_at IS NULL OR l.rechecked_at < p_reported_before)
        AND NOT (l.answered_at IS NOT NULL AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at))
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

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_ledger_recheck_rearming(UUID[], TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, INTEGER, INTERVAL, INTERVAL) IS
'881 (#2742): claims per-stream ledger rows for the idle re-check exactly as 404''s wh_integrity_claim_ledger_recheck does, then removes as healed each claimed row repair gave up on that is on a stream archived here with a stored whole-stream digest equal to the origin digest it recorded (healed, was_open), and gives each other one whose back-off has passed a fresh ladder (rearmed, reopened when an unhealable mark was lifted). Rows still being repaired or in their back-off are only stamped.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_claim_type_lane_recheck_rearming: 856's type-lane claim, re-arming a row whose back-off has passed (881).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_type_lane_recheck_rearming');

-- Claims up to p_limit type-lane rows (the empty stream) of the given origins that repair gave up on and were not
-- re-checked since p_rechecked_before, exactly as 856's wh_integrity_claim_type_lane_recheck does, stamping each
-- re-checked at p_now. A claimed row whose back-off has passed (_wh_integrity_rearm_due) also takes a fresh ladder in the
-- same UPDATE, keeping the window it holds, so the grant that follows asks for that window again (rearmed; reopened says
-- an unhealable mark was lifted).
-- <docs>resilience/stream-integrity#a-type-lane-repair-gave-up-on-is-rechecked-over-the-whole-history</docs>
-- <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityTypeLaneRearmSqlTests.cs:ClaimTypeLaneRecheck_ClaimsTheTypeLanesRepairGaveUpOn_OncePerIntervalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimTypeLaneRecheck_AGivenUpTypeLanePastItsBackOff_IsReArmed_InTheWindowItHolds_AndGrantedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimTypeLaneRecheck_AGivenUpTypeLaneInItsBackOff_IsReCheckedButNotReArmedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_claim_type_lane_recheck_rearming(
  p_origin_ids        UUID[],
  p_rechecked_before  TIMESTAMPTZ,
  p_max_attempts      INTEGER,
  p_now               TIMESTAMPTZ,
  p_limit             INTEGER,
  p_rearm_first       INTERVAL,
  p_rearm_max         INTERVAL
) RETURNS TABLE (
  origin_service_id UUID,
  tenant_scope      TEXT,
  event_type        TEXT,
  rearmed           BOOLEAN,
  reopened          BOOLEAN
)
LANGUAGE plpgsql
AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH given_up AS (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type,
           l.unhealable_at IS NOT NULL AS was_unhealable,
           __SCHEMA__._wh_integrity_rearm_due(
             l.unhealable_at, l.exhausted_at, l.repair_attempts, l.last_repair_at, l.answer_pending_until, l.first_seen_at,
             l.given_up_rearms, p_max_attempts, p_rearm_first, p_rearm_max, p_now) AS due
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = ANY(p_origin_ids)
      AND l.stream_id = __EMPTY_UUID__::uuid
      AND __SCHEMA__._wh_integrity_gave_up(l.unhealable_at, l.exhausted_at, l.repair_attempts, p_max_attempts)
      AND (l.rechecked_at IS NULL OR l.rechecked_at < p_rechecked_before)
    ORDER BY l.rechecked_at ASC NULLS FIRST, l.first_seen_at ASC
    LIMIT p_limit
    FOR UPDATE SKIP LOCKED
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET rechecked_at         = p_now,
      repair_attempts      = CASE WHEN g.due THEN 0 ELSE l.repair_attempts END,
      last_repair_at       = CASE WHEN g.due THEN NULL ELSE l.last_repair_at END,
      unhealable_at        = CASE WHEN g.due THEN NULL ELSE l.unhealable_at END,
      exhausted_at         = CASE WHEN g.due THEN NULL ELSE l.exhausted_at END,
      answer_pending_until = CASE WHEN g.due THEN NULL ELSE l.answer_pending_until END,
      answered_at          = CASE WHEN g.due THEN NULL ELSE l.answered_at END,
      walk_after           = CASE WHEN g.due THEN NULL ELSE l.walk_after END,
      walk_request_id      = CASE WHEN g.due THEN NULL ELSE l.walk_request_id END,
      given_up_rearms      = l.given_up_rearms + CASE WHEN g.due THEN 1 ELSE 0 END,
      last_touched         = CASE WHEN g.due THEN p_now ELSE l.last_touched END
  FROM given_up g
  WHERE l.origin_service_id = g.origin_service_id
    AND l.tenant_scope = g.tenant_scope
    AND l.event_type = g.event_type
    AND l.stream_id = __EMPTY_UUID__::uuid
  RETURNING l.origin_service_id, l.tenant_scope, l.event_type, g.due, g.due AND g.was_unhealable;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_claim_type_lane_recheck_rearming(UUID[], TIMESTAMPTZ, INTEGER, TIMESTAMPTZ, INTEGER, INTERVAL, INTERVAL) IS
'881 (#2742): claims type lanes repair gave up on for the idle re-check exactly as 856''s wh_integrity_claim_type_lane_recheck does, and gives each one whose back-off has passed a fresh ladder in the same UPDATE, keeping its window (rearmed; reopened when an unhealable mark was lifted).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Once per database: every row given up before this fix gets one fresh attempt (881).
DO $once$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_given_up_rows_rearmed') THEN
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET repair_attempts      = 0,
        last_repair_at       = NULL,
        unhealable_at        = NULL,
        exhausted_at         = NULL,
        answer_pending_until = NULL,
        answered_at          = NULL,
        walk_after           = NULL,
        walk_request_id      = NULL,
        given_up_rearms      = l.given_up_rearms + 1,
        last_touched         = NOW()
    WHERE (l.unhealable_at IS NOT NULL OR l.exhausted_at IS NOT NULL)
      AND (l.answer_pending_until IS NULL OR l.answer_pending_until <= NOW());
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('integrity_given_up_rows_rearmed', 'true', 'boolean',
            'Set when migration 881 gave every integrity ledger row repair had given up on one fresh attempt (#2742). Gates that one-time re-arm.',
            NOW(), 'migration:881_ARepairGivenUpOnIsAskedAgainOnABackOff')
    ON CONFLICT (setting_key) DO NOTHING;
  END IF;
END
$once$;
