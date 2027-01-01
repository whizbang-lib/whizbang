-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1315_TheLedgerTrimKeepsOpenWorkAndOpeningWaitsAtTheCap.sql
-- Date: 2026-12-12
-- Description: The integrity ledger is a bounded work queue whose work can be re-derived: its trim never deletes an open
--              row, and open rows are bounded by backpressure instead (#3083, owner's decision).
--
--              090's trim deleted every row past the integrity_ledger_max_entries most recently touched, whatever its
--              state, so under a flood open divergences were dropped with their repair state (attempts, answers, walk
--              cursors), found again by the next audit, opened and dropped again, and the ledger read a flat cap that hid
--              the real backlog.
--
--                wh_integrity_ledger_trim   (redefined) removes only settled rows (lost or unhealable) past the cap,
--                                 least recently touched first, and never an open one. It then records the backpressure:
--                                 an origin whose open stream rows reached the cap.
--                wh_integrity_ledger_backpressure   (new) one row per origin under backpressure: since when (kept while it
--                                 lasts), its open stream rows, and the cap, for the gauge and the single alert.
--                wh_integrity_report_outcome, wh_integrity_repair_outcome   (copied whole) open no new stream row for an
--                                 origin under backpressure: they answer 0 (not reported, refused) and record nothing.
--                                 Rows the origin holds are worked as before, so its queue drains; the audit recomputes
--                                 every difference from digests, so what waited is opened by the first audit after the
--                                 backpressure lifts. Type rows still open, so the audit can still drill down.
--
--              Upgrade: rows the previous trim deleted are found again by the audit; no backfill is needed.
--
--              Cost: the trim reads the ledger it caps once per maintenance run, grouped by origin; the outcomes add one
--              primary-key probe of a small table to the path that opens a row. Nothing on the emit, claim, inbox or apply
--              path.
--
--              Rolling deploys: an instance of an earlier release runs its own outcomes, which open rows regardless, and
--              its trim, the old one, until it is gone; the cap holds again once every instance runs this release.
--
-- Reversal: reversible (the down file restores 090's trim and the outcomes' previous definitions and drops the table)
-- Dependencies: 090 (wh_integrity_ledger, the trim), 405 (wh_integrity_repair_outcome), 979 (wh_integrity_report_outcome)
-- Objects: wh_integrity_ledger_backpressure, wh_integrity_ledger_trim, wh_integrity_report_outcome,
--          wh_integrity_repair_outcome
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_ledger_backpressure (
  origin_service_id UUID        NOT NULL PRIMARY KEY,
  since             TIMESTAMPTZ NOT NULL,
  open_rows         BIGINT      NOT NULL,
  max_entries       INTEGER     NOT NULL,
  updated_at        TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_ledger_backpressure IS
  '1315 (#3083): the origins whose open stream rows reached the integrity ledger''s cap. While an origin is here, its audit opens no new stream row; the trim records and lifts it.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_ledger_trim');
-- ── wh_integrity_ledger_trim: 090's, redefined; 1315 never deletes an open row and records the backpressure ──
-- <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRetentionSqlTests.cs:Trim_PastTheCap_KeepsEveryOpenRow_AndRemovesOnlySettledOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRetentionSqlTests.cs:AtTheCap_TheAuditOpensNoNewStreamRow_LosingNothing_AndTheNextAuditAfterTheDrainOpensItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRetentionSqlTests.cs:Backpressure_KeepsTheTimeItBegan_WhileItLastsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LedgerRetentionSqlTests.cs:IntegrityLedger_IsTrimmedToTheConfiguredCount_NewestKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_ledger_trim(p_max_entries INTEGER DEFAULT 100000)
RETURNS BIGINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_over    BIGINT;
  v_deleted BIGINT := 0;
BEGIN
  SELECT count(*) - GREATEST(p_max_entries, 0) INTO v_over FROM __SCHEMA__.wh_integrity_ledger;
  IF v_over > 0 THEN
    WITH doomed AS (
      SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM __SCHEMA__.wh_integrity_ledger l
      WHERE l.lost_at IS NOT NULL OR l.unhealable_at IS NOT NULL
      ORDER BY l.last_touched
      LIMIT v_over
    )
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING doomed d
    WHERE l.origin_service_id = d.origin_service_id AND l.tenant_scope = d.tenant_scope
      AND l.event_type = d.event_type AND l.stream_id = d.stream_id;
    GET DIAGNOSTICS v_deleted = ROW_COUNT;
  END IF;

  -- The backpressure, from the open stream rows each origin holds now: kept (with the time it began) while they are at the
  -- cap, lifted once they drop below it.
  WITH open_rows AS (
    SELECT l.origin_service_id, count(*) AS n
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.stream_id <> __EMPTY_UUID__::uuid AND l.lost_at IS NULL AND l.unhealable_at IS NULL
    GROUP BY l.origin_service_id
    HAVING count(*) >= GREATEST(p_max_entries, 1)
  ),
  lifted AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger_backpressure b
    WHERE NOT EXISTS (SELECT 1 FROM open_rows o WHERE o.origin_service_id = b.origin_service_id)
    RETURNING 1
  )
  INSERT INTO __SCHEMA__.wh_integrity_ledger_backpressure (origin_service_id, since, open_rows, max_entries, updated_at)
  SELECT o.origin_service_id, NOW(), o.n, p_max_entries, NOW() FROM open_rows o
  ON CONFLICT (origin_service_id) DO UPDATE
  SET open_rows = EXCLUDED.open_rows, max_entries = EXCLUDED.max_entries, updated_at = EXCLUDED.updated_at;

  RETURN v_deleted;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_ledger_trim(INTEGER) IS
  '1315 (#3083): removes settled rows (lost or unhealable) past p_max_entries, least recently touched first, and never an open one; then records the origins whose open stream rows reached p_max_entries in wh_integrity_ledger_backpressure (keeping when it began) and lifts the rest. Returns the rows removed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_report_outcome');
-- ── wh_integrity_report_outcome: 979's, copied whole; 1315 opens no new stream row under backpressure ──

-- 320's report decision, answering what it did: 0 not reported, 1 reported, 2 reported and recorded (opened), 3 reported
-- and the unhealable mark lifted by a changed local digest (reopened).
-- <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
-- <docs>resilience/stream-integrity#what-resets-the-repair-ladder</docs>
-- <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Windows.cs:Report_AlternatingWindowsOfABucketShortInTwo_NeitherResetTheLadderNorReportAgain_AndAWindowsOwnChangeDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBacklogSqlTests.cs:TheSingleKeyPaths_CountTheRowsTheyOpenAndCloseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBacklogSqlTests.cs:AnUnhealableBucketWhoseLocalSideChanges_IsReopenedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Report_TheLocalDigestMoved_ResetsTheLadder_AndLiftsTheMarkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnhealableSqlTests.cs:TryBeginReport_ASignatureChange_LiftsTheMarkAndRepairResumesAsync</tests>
-- <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRetentionSqlTests.cs:AtTheCap_TheAuditOpensNoNewStreamRow_LosingNothing_AndTheNextAuditAfterTheDrainOpensItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_report_outcome(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT,
  p_local_lo          BIGINT,
  p_local_hi          BIGINT,
  p_now               TIMESTAMPTZ,
  p_cooldown_seconds  INTEGER
) RETURNS SMALLINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_scope         TEXT := COALESCE(p_tenant_scope, '');
  v_row           __SCHEMA__.wh_integrity_ledger%ROWTYPE;
  v_changed       BOOLEAN;
  v_local_changed BOOLEAN;
  v_report        BOOLEAN;
  v_window_unchanged BOOLEAN;
BEGIN
  -- Lock the row for the duration so concurrent replicas serialize on this bucket and exactly one
  -- of them is told to report. This is the part in-memory state could never provide.
  SELECT * INTO v_row FROM __SCHEMA__.wh_integrity_ledger
  WHERE origin_service_id = p_origin_service_id AND tenant_scope = v_scope
    AND event_type = p_event_type AND stream_id = p_stream_id
  FOR UPDATE;

  IF NOT FOUND THEN
    -- 1315 (#3083): at the cap, an origin's audit opens no new stream row; the difference is found again once rows close.
    IF p_stream_id <> __EMPTY_UUID__::uuid AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_integrity_ledger_backpressure b WHERE b.origin_service_id = p_origin_service_id) THEN
      RETURN 0;
    END IF;
    INSERT INTO __SCHEMA__.wh_integrity_ledger (
      origin_service_id, tenant_scope, event_type, stream_id,
      origin_lo, origin_hi, local_lo, local_hi, last_reported_at, repair_attempts, last_touched,
      first_seen_at)
    VALUES (p_origin_service_id, v_scope, p_event_type, p_stream_id,
            p_origin_lo, p_origin_hi, p_local_lo, p_local_hi, p_now, 0, p_now,
            p_now)
    ON CONFLICT (origin_service_id, tenant_scope, event_type, stream_id) DO NOTHING;
    -- A racing replica may have inserted first; only the winner reports, and only the winner opened the bucket.
    IF FOUND THEN
      RETURN 2;
    END IF;
    RETURN 0;
  END IF;

  -- 979 (#2861): a row that joins several windows keeps each window's last digests. A report whose pair of digests is
  -- one the row holds for a window is that window's state, unchanged: comparisons of different windows taking turns
  -- neither reset the repair ladder nor report again. Any other pair (a window's own local digest moved, or a window
  -- the row did not hold) is compared with the row's last digests, as before; a row with no windows recorded (one an
  -- older release stamped) is compared with them always, its last report being its latest window's.
  v_window_unchanged := EXISTS (
    SELECT 1 FROM unnest(v_row.window_parts_origin_lo, v_row.window_parts_origin_hi,
                         v_row.window_parts_local_lo, v_row.window_parts_local_hi) AS w(olo, ohi, llo, lhi)
    WHERE w.olo = p_origin_lo AND w.ohi = p_origin_hi AND w.llo = p_local_lo AND w.lhi = p_local_hi);
  v_local_changed := NOT v_window_unchanged
                 AND (v_row.local_lo IS DISTINCT FROM p_local_lo
                      OR v_row.local_hi IS DISTINCT FROM p_local_hi);
  v_changed := NOT v_window_unchanged
           AND (v_local_changed
                OR v_row.origin_lo IS DISTINCT FROM p_origin_lo
                OR v_row.origin_hi IS DISTINCT FROM p_origin_hi);

  -- 249: a bucket repair cannot change was reported once, when it was marked; the cooldown does not repeat it.
  v_report := v_row.last_reported_at IS NULL
           OR v_changed
           OR (v_row.unhealable_at IS NULL
               AND (p_now - v_row.last_reported_at) >= make_interval(secs => p_cooldown_seconds));

  UPDATE __SCHEMA__.wh_integrity_ledger
  SET origin_lo            = p_origin_lo,
      origin_hi            = p_origin_hi,
      local_lo             = p_local_lo,
      local_hi             = p_local_hi,
      -- 320 (#2030): only a change on this side is a fresh incident for repair. The origin's digest moves with every
      -- event it appends, and that alone tells nothing about what a redelivery can do here.
      repair_attempts      = CASE WHEN v_local_changed THEN 0 ELSE v_row.repair_attempts END,
      last_repair_at       = CASE WHEN v_local_changed THEN NULL ELSE v_row.last_repair_at END,
      unhealable_at        = CASE WHEN v_local_changed THEN NULL ELSE v_row.unhealable_at END,
      exhausted_at         = CASE WHEN v_local_changed THEN NULL ELSE v_row.exhausted_at END,
      answer_pending_until = CASE WHEN v_local_changed THEN NULL ELSE v_row.answer_pending_until END,
      -- 320 (#2029): a comparison re-sighted the bucket, so the answer it was waiting on has been judged.
      answered_at          = NULL,
      last_reported_at     = CASE WHEN v_report THEN p_now ELSE v_row.last_reported_at END,
      -- 251: the kind described the event sets the old signature digested; the caller that knows it states it.
      is_deficit           = CASE WHEN v_changed THEN NULL ELSE v_row.is_deficit END,
      last_touched         = p_now
  WHERE origin_service_id = p_origin_service_id AND tenant_scope = v_scope
    AND event_type = p_event_type AND stream_id = p_stream_id;

  -- 405 (#2256): a local change always reports (v_changed), so a lifted mark is always a reported outcome.
  IF v_local_changed AND v_row.unhealable_at IS NOT NULL THEN
    RETURN 3;
  END IF;
  RETURN CASE WHEN v_report THEN 1 ELSE 0 END;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_report_outcome(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT, BIGINT, BIGINT, TIMESTAMPTZ, INTEGER) IS
'1315 (#3083): opens no new stream row (answers 0) for an origin under ledger backpressure. 979 (#2861): a report whose digests are the state the row holds for one of its windows is that window unchanged (no ladder reset, no report inside the cooldown); any other is compared with the row''s last digests as before. 405 (#2256): whether a divergence should be reported now (first sighting, changed signature, or cooldown elapsed while repair can still change it), as an outcome: 0 not reported, 1 reported, 2 reported and the row recorded, 3 reported and the unhealable mark lifted. Row-locked so concurrent replicas cannot both report the same bucket. A changed LOCAL digest resets the repair ladder (attempts, the unhealable and exhausted marks, a pending answer); a change on the origin''s side alone does not (320). Any sighting clears the answered state, and a changed signature clears the recorded kind (251).';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_repair_outcome');
-- ── wh_integrity_repair_outcome: 405's, copied whole; 1315 opens no new stream row under backpressure ──

-- 320's repair grant, answering what it did: 0 refused, 1 granted, 2 granted and the row recorded (opened).
-- <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
-- <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBacklogSqlTests.cs:TheSingleKeyPaths_CountTheRowsTheyOpenAndCloseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:TryBeginRepair_PastTheAttemptBudget_IsRefusedForGoodAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:TryBeginRepair_WhileItsOwnAnswerIsPending_IsRefusedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:TryBeginRepair_OnTheTypeLane_StandsDown_WhilePerStreamRowsOfTheTypeAwaitTheirAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerUnhealableSqlTests.cs:TryBeginRepair_AnUnhealableBucket_IsRefusedPastItsTerminalCadenceAsync</tests>
-- <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerRetentionSqlTests.cs:AtTheCap_TheAuditOpensNoNewStreamRow_LosingNothing_AndTheNextAuditAfterTheDrainOpensItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_repair_outcome(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_now               TIMESTAMPTZ,
  p_base_backoff_secs INTEGER,
  p_max_attempts      INTEGER
) RETURNS SMALLINT
LANGUAGE plpgsql
AS $$
DECLARE
  v_scope     TEXT := COALESCE(p_tenant_scope, '');
  v_row       __SCHEMA__.wh_integrity_ledger%ROWTYPE;
  v_doublings INTEGER;
BEGIN
  -- 320 (#2034): a type-lane ask (bulk, checkpoint) re-ships every stream of the type; while per-stream requests of the
  -- type are waiting for their answers, those answers are already on the way.
  IF p_stream_id = __EMPTY_UUID__::uuid AND EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_integrity_ledger s
       WHERE s.origin_service_id = p_origin_service_id AND s.tenant_scope = v_scope
         AND s.event_type = p_event_type AND s.stream_id <> __EMPTY_UUID__::uuid
         AND s.answer_pending_until > p_now) THEN
    RETURN 0;
  END IF;

  SELECT * INTO v_row FROM __SCHEMA__.wh_integrity_ledger
  WHERE origin_service_id = p_origin_service_id AND tenant_scope = v_scope
    AND event_type = p_event_type AND stream_id = p_stream_id
  FOR UPDATE;

  IF NOT FOUND THEN
    -- 1315 (#3083): at the cap, an origin's audit opens no new stream row; the difference is found again once rows close.
    IF p_stream_id <> __EMPTY_UUID__::uuid AND EXISTS (
         SELECT 1 FROM __SCHEMA__.wh_integrity_ledger_backpressure b WHERE b.origin_service_id = p_origin_service_id) THEN
      RETURN 0;
    END IF;
    INSERT INTO __SCHEMA__.wh_integrity_ledger (
      origin_service_id, tenant_scope, event_type, stream_id,
      origin_lo, origin_hi, local_lo, local_hi, repair_attempts, last_repair_at, last_touched, exhausted_at)
    VALUES (p_origin_service_id, v_scope, p_event_type, p_stream_id,
            -9223372036854775808, -9223372036854775808, -9223372036854775808, -9223372036854775808,
            1, p_now, p_now, CASE WHEN 1 >= p_max_attempts THEN p_now END)
    ON CONFLICT (origin_service_id, tenant_scope, event_type, stream_id) DO NOTHING;
    RETURN CASE WHEN FOUND THEN 2 ELSE 0 END;
  END IF;

  -- 249: a redelivery already showed repair cannot change this bucket; asking again ships the same events again.
  -- 320: nor while the answer to the last request is on the way, nor once the budget is spent.
  IF v_row.unhealable_at IS NOT NULL
     OR v_row.exhausted_at IS NOT NULL
     OR v_row.repair_attempts >= p_max_attempts
     OR v_row.answer_pending_until > p_now THEN
    RETURN 0;
  END IF;

  IF v_row.last_repair_at IS NOT NULL THEN
    -- Capped at 6 doublings so the wait cannot overflow, matching the in-memory ladder.
    v_doublings := LEAST(GREATEST(v_row.repair_attempts - 1, 0), 6);
    IF (p_now - v_row.last_repair_at) < make_interval(secs => p_base_backoff_secs * POWER(2, v_doublings)) THEN
      RETURN 0;
    END IF;
  END IF;

  UPDATE __SCHEMA__.wh_integrity_ledger
  SET repair_attempts = v_row.repair_attempts + 1,
      last_repair_at  = p_now,
      exhausted_at    = CASE WHEN v_row.repair_attempts + 1 >= p_max_attempts THEN p_now ELSE NULL END,
      answered_at     = NULL,
      last_touched    = p_now
  WHERE origin_service_id = p_origin_service_id AND tenant_scope = v_scope
    AND event_type = p_event_type AND stream_id = p_stream_id;

  RETURN 1;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_repair_outcome(UUID, TEXT, TEXT, UUID, TIMESTAMPTZ, INTEGER, INTEGER) IS
'1315 (#3083): opens no new stream row (answers 0) for an origin under ledger backpressure. 405 (#2256): whether a repair should be requested now, as an outcome: 0 refused, 1 granted, 2 granted and the row recorded. On an exponential ladder (6 doublings at most) that ends at p_max_attempts: the grant that spends the last attempt marks the bucket exhausted and none follows until a reset (320). Never while the answer to the last request is pending, never for a bucket marked unhealable (249), and never on the type lane while per-stream rows of the type await their answers.';
