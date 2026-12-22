-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1578_ASurplusInASealedEpochIsAskedAboutAndWhatTheOriginLostIsReported.sql
-- Date: 2026-12-22
-- Description: A consumer that holds more of a bucket in a sealed epoch than the origin folded asks the origin about the
--              bucket's events, and the events the origin answers it does not hold are reported to an operator (#3266).
--
--              An origin can lose events it delivered with positions, before it seals their epoch and with no purge or
--              position record. The consumer's fold of that epoch is then the origin's plus those events: the seal stops at
--              the epoch, and nothing acted on it. The held-subset search acts only on a deficit, the position fill asks only
--              about events without a position, the duplicate rule needs the origin's copy in the stream, and the ledger rows
--              of a surplus are neither repaired with auto-repair off nor exhausted, so the health line said nothing gave up.
--
--                wh_origin_surplus_buckets (new): per origin, tenant, type and sealed epoch, the surplus the audit found (the
--                  origin's count and this service's), what it did about it, and when: a bucket whose counts hold is not read
--                  again.
--                wh_origin_surplus_checks (new): the bucket's positioned events in the epoch to ask the origin about, and the
--                  origin's answer: it holds the event (1), or it answered it does not (2: lost).
--                wh_origin_surplus_record (new): the audit's call for a window that is one sealed epoch. Each bucket this
--                  service holds more of than the origin folded has its positioned events in the epoch that the fold counts
--                  recorded to ask about, at most p_max_events of them (past it nothing is recorded and the outcome says so),
--                  and only when they outnumber the origin's count: a surplus in no positioned event (a removal booked
--                  here) is nothing the origin can be asked about.
--                wh_origin_surplus_ask (new): the position fill's re-ask source. It first lets go of the checks the seal has
--                  passed, or whose event an operator excluded or is gone, and states the fact; then takes one audited
--                  origin's next checks not confirmed held and not asked within the recheck interval, and marks them asked.
--                  A lost one is asked again on that interval: an origin can come to hold what it could not (an archive it
--                  indexes later).
--                wh_origin_surplus_answer (new): the fill's record of an answer: each event the origin holds (a position, or
--                  not stamped yet) is confirmed held, each it answered unknown is lost, and the origin's fact is stated.
--                _wh_origin_lost_state (new): the health fact origin_lost_positioned_events per origin: the events the origin
--                  answered it does not hold, still held and not excluded, in epochs its seal has not passed. Written only
--                  when a count changes.
--
--              Nothing is excluded. The remedy stays the operator's, through the reversible exclusion path; once the excluded
--              events leave the fold, the epoch matches and the seal passes it.
--
--              Cost: nothing on the emit, claim, inbox or apply paths. The audit reads a surplus bucket's events in the epoch
--              by the origin lane index once while its counts hold, at most p_max_events and one more; the fill reads at most
--              one batch of checks a call; an answer updates only the checks it names, by primary key, and states the fact
--              only when a check changed.
--
--              Rolling deploys: new objects only. An earlier release neither records nor asks, and answers a surplus ask as
--              any position ask: an origin answers by id, and a positioned event's answer changes nothing else here (the fill
--              fills, records and escalates only events held without a position). An unknown answer counts as lost only from
--              an origin at the level that names composite children's ids, so an earlier origin's answer is no evidence.
--
--              Number 1578: in the range reserved for #3266 and #3267 (1577 to 1579).
--
-- Reversal: reversible (1578_ASurplusInASealedEpochIsAskedAboutAndWhatTheOriginLostIsReported.down.sql drops the tables, the
--           functions and the fact's rows; nothing else was changed)
-- Dependencies: 1560 (the one-epoch window rule), 1420 (wh_integrity_health_facts), 460 (_wh_epoch_width), 092
--               (wh_integrity_seals), 155 (idx_event_store_origin_lane)
-- Objects: wh_origin_surplus_buckets, wh_origin_surplus_checks, idx_origin_surplus_checks_due, _wh_origin_lost_state,
--          wh_origin_surplus_record, wh_origin_surplus_ask, wh_origin_surplus_answer
-- Constants: the double-underscore tokens in this file (the digest eligibility rule among them) are substituted at apply time
--            (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_origin_surplus_buckets (
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  epoch_id          BIGINT      NOT NULL,
  epoch_until       BIGINT      NOT NULL,
  origin_count      INTEGER     NOT NULL,
  held_count        INTEGER     NOT NULL,
  outcome           TEXT        NOT NULL,
  recorded_at       TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, epoch_id)
);

COMMENT ON TABLE __SCHEMA__.wh_origin_surplus_buckets IS
'1578 (#3266): per origin, tenant, type and sealed epoch, a surplus the audit found: the origin''s count and this service''s, and what it did (asked: its events are recorded to ask about; over-bound: more than the bound, none recorded). A bucket whose counts hold is not read again. Let go once the seal passes the epoch.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_origin_surplus_checks (
  event_id               UUID        PRIMARY KEY,
  origin_service_id      UUID        NOT NULL,
  scope_tenant           TEXT        NOT NULL,
  event_type             TEXT        NOT NULL,
  epoch_id               BIGINT      NOT NULL,
  epoch_until            BIGINT      NOT NULL,
  origin_commit_sequence BIGINT      NOT NULL,
  recorded_at            TIMESTAMPTZ NOT NULL,
  asked_at               TIMESTAMPTZ,
  answer                 SMALLINT,
  answered_at            TIMESTAMPTZ
);

COMMENT ON TABLE __SCHEMA__.wh_origin_surplus_checks IS
'1578 (#3266): a positioned event of a sealed epoch''s surplus bucket to ask its origin about by id: answer null until answered, 1 the origin holds it, 2 the origin answered it does not (lost: counted in the origin_lost_positioned_events health fact). An operator excludes the lost ones through the reversible exclusion path. Let go once the seal passes the epoch, or the event is excluded or gone.';

-- The fill's read: an origin's checks not confirmed held, least recently asked first.
CREATE INDEX IF NOT EXISTS idx_origin_surplus_checks_due
  ON __SCHEMA__.wh_origin_surplus_checks (origin_service_id, asked_at NULLS FIRST)
  WHERE answer IS DISTINCT FROM 1;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- States the health fact origin_lost_positioned_events for p_origin, or for every origin when it is null: the checks the
-- origin answered lost whose event is still held and not excluded, in epochs its seal has not passed; zero for an origin
-- with none that stated a count. Writes a fact only when its count changed.
SELECT __SCHEMA__.drop_all_overloads('_wh_origin_lost_state');
-- <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Surplus_TheOriginsAnswers_ReportWhatItLost_AsAHealthFact_UntilAnOperatorExcludesItOrTheSealPassesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_origin_lost_state(p_origin UUID, p_now TIMESTAMPTZ)
RETURNS VOID AS $$
  WITH counted AS (
    SELECT c.origin_service_id AS origin, count(*)::bigint AS lost
    FROM __SCHEMA__.wh_origin_surplus_checks c
    JOIN __SCHEMA__.wh_event_store es ON es.event_id = c.event_id
    LEFT JOIN __SCHEMA__.wh_integrity_seals s ON s.origin_service_id = c.origin_service_id
    WHERE c.answer = 2
      AND (p_origin IS NULL OR c.origin_service_id = p_origin)
      AND COALESCE(es.flags, 0) & 256 = 0
      AND c.epoch_until > COALESCE(s.sealed_through, 0)
    GROUP BY c.origin_service_id
  ),
  stated AS (
    INSERT INTO __SCHEMA__.wh_integrity_health_facts AS f (origin_service_id, fact, value, recorded_at)
    SELECT n.origin, 'origin_lost_positioned_events', n.lost, p_now FROM counted n
    ON CONFLICT (origin_service_id, fact) DO UPDATE SET value = EXCLUDED.value, recorded_at = EXCLUDED.recorded_at
    WHERE f.value IS DISTINCT FROM EXCLUDED.value
    RETURNING 1
  )
  UPDATE __SCHEMA__.wh_integrity_health_facts f
  SET value = 0, recorded_at = p_now
  WHERE f.fact = 'origin_lost_positioned_events'
    AND f.value <> 0
    AND (p_origin IS NULL OR f.origin_service_id = p_origin)
    AND NOT EXISTS (SELECT 1 FROM counted n WHERE n.origin = f.origin_service_id);
$$ LANGUAGE sql VOLATILE;

COMMENT ON FUNCTION __SCHEMA__._wh_origin_lost_state(UUID, TIMESTAMPTZ) IS
'Internal (1578, #3266): states the origin_lost_positioned_events health fact for one origin (or every origin): the surplus checks the origin answered lost, still held, not excluded, in epochs its seal has not passed. Written only when a count changes.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- For a window that is one sealed epoch of p_origin, records each bucket's positioned events in the epoch to ask the origin
-- about, for every bucket this service holds more of (p_held_counts) than the origin folded (p_origin_counts). A bucket
-- whose recorded counts hold is not read again; one holding more than p_max_events events in the epoch records none.
-- Outcomes per bucket: not-one-epoch, no-surplus, unchanged, over-bound, not-positioned (its positioned events in the epoch
-- are no more than the origin folded, so the surplus is in none of them and none is asked about), asked (with the events
-- recorded).
SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_record');
-- <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Surplus_AnEpochsSurplus_RecordsEachOfTheBucketsEventsToAsk_OnceWhileItsCountsHoldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Surplus_ABucketHoldingMoreThanTheBound_RecordsNothing_AndSaysSoAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_surplus_record(
  p_origin        UUID,
  p_since         BIGINT,
  p_until         BIGINT,
  p_tenants       TEXT[],
  p_types         TEXT[],
  p_origin_counts INTEGER[],
  p_held_counts   INTEGER[],
  p_max_events    INTEGER,
  p_now           TIMESTAMPTZ
) RETURNS TABLE (scope_tenant TEXT, event_type TEXT, outcome TEXT, recorded INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_width  BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
  v_one    BOOLEAN;
  v_epoch  BIGINT;
  v_bucket RECORD;
  v_ids    UUID[];
  v_seqs   BIGINT[];
  v_known  BOOLEAN;
BEGIN
  -- The one-epoch window rule of the held-subset search (1560), through the epoch grid's own functions.
  v_epoch := __SCHEMA__.wh_epoch_of(p_since, v_width);
  v_one := p_since >= 0 AND p_since = __SCHEMA__.wh_epoch_start(v_epoch, v_width) AND p_until = p_since + v_width;
  FOR v_bucket IN
    SELECT COALESCE(m.te, '') AS te, m.ty, m.origin_n, m.held_n
    FROM unnest(p_tenants, p_types, p_origin_counts, p_held_counts) AS m(te, ty, origin_n, held_n)
  LOOP
    scope_tenant := v_bucket.te;
    event_type := v_bucket.ty;
    recorded := 0;
    IF NOT v_one THEN
      outcome := 'not-one-epoch';
    ELSIF v_bucket.held_n <= v_bucket.origin_n THEN
      outcome := 'no-surplus';
    ELSE
      SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_origin_surplus_buckets b
                     WHERE b.origin_service_id = p_origin AND b.scope_tenant = v_bucket.te AND b.event_type = v_bucket.ty
                       AND b.epoch_id = v_epoch AND b.origin_count = v_bucket.origin_n AND b.held_count = v_bucket.held_n)
      INTO v_known;
      IF v_known THEN
        outcome := 'unchanged';
      ELSE
        SELECT array_agg(x.event_id ORDER BY x.seq), array_agg(x.seq ORDER BY x.seq) INTO v_ids, v_seqs
        FROM (
          SELECT es.event_id, es.origin_commit_sequence AS seq
          FROM __SCHEMA__.wh_event_store es
          WHERE es.origin_service_id = p_origin
            AND es.origin_commit_sequence >= p_since AND es.origin_commit_sequence < p_until
            AND COALESCE(es.scope ->> 't', '') = v_bucket.te AND es.event_type = v_bucket.ty
            AND __DIGEST_ELIGIBLE_V2__(es)
          LIMIT GREATEST(p_max_events, 1) + 1
        ) x;
        IF COALESCE(cardinality(v_ids), 0) > GREATEST(p_max_events, 1) THEN
          outcome := 'over-bound';
        ELSIF COALESCE(cardinality(v_ids), 0) <= v_bucket.origin_n THEN
          -- The surplus is in no positioned event (a removal booked here, a held event placed by verification): asking
          -- the origin about the events it can name would settle nothing.
          outcome := 'not-positioned';
        ELSE
          outcome := 'asked';
          WITH added AS (
            INSERT INTO __SCHEMA__.wh_origin_surplus_checks AS c
              (event_id, origin_service_id, scope_tenant, event_type, epoch_id, epoch_until, origin_commit_sequence, recorded_at)
            SELECT u.id, p_origin, v_bucket.te, v_bucket.ty, v_epoch, p_until, u.seq, p_now
            FROM unnest(COALESCE(v_ids, ARRAY[]::UUID[]), COALESCE(v_seqs, ARRAY[]::BIGINT[])) AS u(id, seq)
            ON CONFLICT (event_id) DO NOTHING
            RETURNING 1
          )
          SELECT count(*)::int INTO recorded FROM added;
        END IF;
        INSERT INTO __SCHEMA__.wh_origin_surplus_buckets AS b
          (origin_service_id, scope_tenant, event_type, epoch_id, epoch_until, origin_count, held_count, outcome, recorded_at)
        VALUES (p_origin, v_bucket.te, v_bucket.ty, v_epoch, p_until, v_bucket.origin_n, v_bucket.held_n, outcome, p_now)
        ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
          origin_count = EXCLUDED.origin_count, held_count = EXCLUDED.held_count, outcome = EXCLUDED.outcome,
          recorded_at = EXCLUDED.recorded_at;
      END IF;
    END IF;
    RETURN NEXT;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_surplus_record(UUID, BIGINT, BIGINT, TEXT[], TEXT[], INTEGER[], INTEGER[], INTEGER, TIMESTAMPTZ) IS
'1578 (#3266): for a window that is one sealed epoch, records the positioned events of each bucket this service holds more of than the origin folded, to ask the origin about by id; once while the bucket''s counts hold, and none past p_max_events.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The position fill's re-ask source for surplus checks. Lets go of the checks the seal has passed, whose event is excluded
-- or gone, and the buckets the seal has passed; states the health fact; then takes one audited origin's next checks not
-- confirmed held and not asked within p_recheck (at most p_batch, least recently asked first) and marks them asked.
SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_ask');
-- <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Surplus_TheOriginsAnswers_ReportWhatItLost_AsAHealthFact_UntilAnOperatorExcludesItOrTheSealPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Step_AsksTheOriginAboutASealedEpochsSurplus_AmongItsReasksAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_surplus_ask(p_batch INTEGER, p_recheck INTERVAL, p_now TIMESTAMPTZ)
RETURNS TABLE (origin_service_id UUID, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_origin UUID;
  v_ids    UUID[];
BEGIN
  DELETE FROM __SCHEMA__.wh_origin_surplus_checks c
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_store es
                    WHERE es.event_id = c.event_id AND COALESCE(es.flags, 0) & 256 = 0)
     OR c.epoch_until <= (SELECT s.sealed_through FROM __SCHEMA__.wh_integrity_seals s
                          WHERE s.origin_service_id = c.origin_service_id);
  DELETE FROM __SCHEMA__.wh_origin_surplus_buckets b
  WHERE b.epoch_until <= (SELECT s.sealed_through FROM __SCHEMA__.wh_integrity_seals s
                          WHERE s.origin_service_id = b.origin_service_id);
  PERFORM __SCHEMA__._wh_origin_lost_state(NULL, p_now);

  SELECT c.origin_service_id INTO v_origin
  FROM __SCHEMA__.wh_origin_surplus_checks c
  JOIN __SCHEMA__.wh_integrity_known_origins k
    ON k.origin_service_id = c.origin_service_id AND NULLIF(k.request_topic, '') IS NOT NULL
  WHERE c.answer IS DISTINCT FROM 1 AND (c.asked_at IS NULL OR c.asked_at <= p_now - p_recheck)
  ORDER BY c.asked_at NULLS FIRST, c.origin_service_id
  LIMIT 1;
  IF v_origin IS NULL THEN
    RETURN;
  END IF;

  WITH due AS (
    SELECT c.event_id
    FROM __SCHEMA__.wh_origin_surplus_checks c
    WHERE c.origin_service_id = v_origin AND c.answer IS DISTINCT FROM 1
      AND (c.asked_at IS NULL OR c.asked_at <= p_now - p_recheck)
    ORDER BY c.asked_at NULLS FIRST, c.event_id
    LIMIT GREATEST(p_batch, 1)
  ),
  marked AS (
    UPDATE __SCHEMA__.wh_origin_surplus_checks c
    SET asked_at = p_now
    FROM due d
    WHERE c.event_id = d.event_id
    RETURNING c.event_id
  )
  SELECT array_agg(m.event_id ORDER BY m.event_id) INTO v_ids FROM marked m;

  RETURN QUERY SELECT v_origin, v_ids;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_surplus_ask(INTEGER, INTERVAL, TIMESTAMPTZ) IS
'1578 (#3266): the position fill''s re-ask of surplus checks: lets go of what the seal passed, what an operator excluded and what is gone, states the origin_lost_positioned_events fact, then takes one audited origin''s next checks not confirmed held and not asked within the interval, and marks them asked.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- Records an origin's answer to surplus checks: each named in p_held (it answered a position, or holds it unstamped) is
-- confirmed held; each named in p_lost (it answered unknown, from a release that can say so) is lost. States the origin's
-- fact when a check changed. Returns the checks this answer recorded lost. Writes nothing for an answer naming no check.
SELECT __SCHEMA__.drop_all_overloads('wh_origin_surplus_answer');
-- <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Surplus_TheOriginsAnswers_ReportWhatItLost_AsAHealthFact_UntilAnOperatorExcludesItOrTheSealPassesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.Surplus.cs:Fill_AnAnswerFromAnOriginThatCanSay_RecordsTheSurplusEventsItDoesNotHoldAsLost_AndChangesNothingElseAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_surplus_answer(p_origin UUID, p_held UUID[], p_lost UUID[], p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  v_held INTEGER;
  v_lost INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_origin_surplus_checks c
  SET answer = 1, answered_at = p_now
  WHERE c.event_id = ANY(COALESCE(p_held, ARRAY[]::UUID[])) AND c.origin_service_id = p_origin;
  GET DIAGNOSTICS v_held = ROW_COUNT;
  UPDATE __SCHEMA__.wh_origin_surplus_checks c
  SET answer = 2, answered_at = p_now
  WHERE c.event_id = ANY(COALESCE(p_lost, ARRAY[]::UUID[])) AND c.origin_service_id = p_origin;
  GET DIAGNOSTICS v_lost = ROW_COUNT;
  IF v_held + v_lost > 0 THEN
    PERFORM __SCHEMA__._wh_origin_lost_state(p_origin, p_now);
  END IF;
  RETURN v_lost;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_surplus_answer(UUID, UUID[], UUID[], TIMESTAMPTZ) IS
'1578 (#3266): records an origin''s answer to surplus checks (held, or lost) and states its origin_lost_positioned_events fact when a check changed; returns the checks recorded lost. Excludes nothing: the remedy is an operator''s, through the reversible exclusion path.';
