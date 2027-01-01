-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1333_AClosedRunWhoseTriggerDeadLetteredIsArmedAgain.sql
-- Date: 2026-12-12
-- Description: A closed saga run whose reclaim trigger was armed and then dead-lettered for good gives back its reclaim
--              claim, so the stranded-saga sweep arms it again in its tenant, a bounded number of times (#3077).
--
--              The failure. The reclaim claim (saga-reclaim:{saga}:{run}) is taken when the trigger is armed and doubles
--              as the "armed" mark: the closed-run scan (wh_scan_closed_saga_runs) and each saga service's own sweep skip
--              a run whose claim is held. A trigger stored with no security context (before #2864) was delivered, refused
--              for its context, and held for review; recovery re-drives the same envelope, which is refused the same way.
--              The claim stayed held, nothing re-armed the run, and its progress was kept forever.
--
--                wh_release_dead_lettered_saga_reclaims   for at most p_limit closed runs of the named sagas whose
--                                   reclaim claim is held, whose trigger (p_trigger_type, on the run's stream) has a dead
--                                   letter held for review or permanently failed and not held by an operator, with no copy
--                                   of it recovered or still being recovered (Pending or Recovering), no trigger waiting in
--                                   the outbox or an inbox, and fewer than p_max_rearms copies settled by an earlier
--                                   re-arm: settles those dead letters as superseded (PermanentlyFailed, operator_actor
--                                   'whizbang:saga-reclaim-rearm', a note saying why), deletes the reclaim claim, and
--                                   returns each run with its closed claim's time and the tenant and entity 972's scan
--                                   reads (the closing event's when it is hot, the stream ledger's tenant otherwise), for
--                                   the sweep to arm again. A run re-armed p_max_rearms times keeps its claim and its held
--                                   dead letter for an operator.
--
--              Cost. On the maintenance path only (the stranded-saga sweep, once per pass): a scan of the trigger type's
--              unrecovered dead letters, a primary-key probe of the two claims, probes of the outbox and inbox stream
--              indexes, and writes bounded by p_limit runs.
--
--              Rolling deploys. New function only. An instance before this version never calls it; a claim this version
--              releases is armed again by whichever instance's closed-run scan reaches it first, under the claim.
--
--              Number 1333: 1306 to 1329 are taken by the round's other branches, 1330 to 1332 by this branch.
--
-- Dependencies: 972 (wh_scan_closed_saga_runs, whose tenant rule this reads the same way), 971 (held_by_operator), 260
--               (wh_stream_lifecycle.tenant), 050 (wh_dead_letters)
-- Objects: wh_release_dead_lettered_saga_reclaims
-- Reversal: reversible (the down file drops the function; claims it released and dead letters it settled stay so)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_release_dead_lettered_saga_reclaims');

-- <docs>fundamentals/sagas/closing-the-books#a-trigger-that-dead-lettered</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs:Release_AClosedRunWhoseTriggerDeadLettered_IsNamedToBeArmedAgainInItsTenantAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_dead_lettered_saga_reclaims(
  p_trigger_type TEXT,
  p_saga_names TEXT[],
  p_closing_event_type TEXT,
  p_limit INTEGER,
  p_max_rearms INTEGER
) RETURNS TABLE(saga_name TEXT, run_id UUID, closed_at TIMESTAMPTZ, tenant_id TEXT, entity_id UUID)
LANGUAGE plpgsql AS $$
DECLARE
  c_rearm_actor CONSTANT TEXT := 'whizbang:saga-reclaim-rearm';
BEGIN
  RETURN QUERY
  WITH stranded AS (
    SELECT s.name AS saga, d.stream_id AS run, r.claim_key AS reclaim_key, c.claimed_at AS closed
    FROM (
      SELECT DISTINCT dl.stream_id
      FROM __SCHEMA__.wh_dead_letters dl
      WHERE strpos(dl.message_type, p_trigger_type) > 0   -- containment: a stored type may carry version metadata
        AND dl.stream_id IS NOT NULL
        AND dl.recovered_at IS NULL
        AND dl.recovery_status IN (2, 4)           -- held for review, or permanently failed
        AND NOT dl.held_by_operator
        AND dl.operator_actor IS DISTINCT FROM c_rearm_actor
    ) d
    CROSS JOIN unnest(p_saga_names) AS s(name)
    JOIN __SCHEMA__.wh_unique_emission_claims r
      ON r.claim_key = 'saga-reclaim:' || s.name || ':' || d.stream_id::TEXT
    JOIN __SCHEMA__.wh_unique_emission_claims c
      ON c.claim_key = 'saga-closed:' || s.name || ':' || d.stream_id::TEXT
    WHERE NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_dead_letters o
            WHERE o.stream_id = d.stream_id AND strpos(o.message_type, p_trigger_type) > 0
              AND (o.recovered_at IS NOT NULL OR o.recovery_status IN (0, 1)))   -- recovered, or recovery still trying
      AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_outbox ob
            WHERE ob.stream_id = d.stream_id AND ob.processed_at IS NULL AND strpos(ob.message_type, p_trigger_type) > 0)
      AND NOT EXISTS (
            SELECT 1 FROM __SCHEMA__.wh_inbox_state ist
            JOIN __SCHEMA__.wh_inbox ib ON ib.message_id = ist.message_id
            WHERE ist.stream_id = d.stream_id AND ist.processed_at IS NULL AND strpos(ib.message_type, p_trigger_type) > 0)
      AND (SELECT count(*) FROM __SCHEMA__.wh_dead_letters a
           WHERE a.stream_id = d.stream_id AND strpos(a.message_type, p_trigger_type) > 0
             AND a.operator_actor = c_rearm_actor) < GREATEST(p_max_rearms, 1)
    ORDER BY c.claimed_at, d.stream_id
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE OF r SKIP LOCKED
  ),
  settled AS (
    UPDATE __SCHEMA__.wh_dead_letters dl
    SET recovery_status = 4,                     -- PermanentlyFailed: superseded, never re-driven
        next_recovery_at = NULL,
        operator_actor = c_rearm_actor,
        operator_notes = COALESCE(dl.operator_notes || E'\n', '')
          || 'superseded: the stranded-saga sweep armed the run''s reclaim trigger again (#3077)'
    FROM stranded st
    WHERE dl.stream_id = st.run
      AND strpos(dl.message_type, p_trigger_type) > 0
      AND dl.recovered_at IS NULL
      AND dl.recovery_status IN (2, 4)
      AND NOT dl.held_by_operator
      AND dl.operator_actor IS DISTINCT FROM c_rearm_actor
    RETURNING dl.dead_letter_id
  ),
  released AS (
    DELETE FROM __SCHEMA__.wh_unique_emission_claims u
    USING stranded st
    WHERE u.claim_key = st.reclaim_key
    RETURNING st.saga, st.run, st.closed
  )
  SELECT rl.saga, rl.run, rl.closed,
         -- 972's rule: the closing event's tenant when it is hot, the stream ledger's otherwise.
         CASE WHEN e.found THEN NULLIF(e.scope ->> 't', '') ELSE NULLIF(l.tenant, '') END,
         CASE WHEN e.entity ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
              THEN e.entity::uuid END
  FROM released rl
  LEFT JOIN LATERAL (
    SELECT TRUE AS found, es.scope, COALESCE(b.event_data ->> 'EntityId', b.event_data ->> 'entityId') AS entity
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body b ON b.event_id = es.event_id
    WHERE es.stream_id = rl.run AND es.event_type = p_closing_event_type
    ORDER BY es.version DESC
    LIMIT 1
  ) e ON TRUE
  LEFT JOIN __SCHEMA__.wh_stream_lifecycle l ON e.found IS NULL AND l.stream_id = rl.run
  ORDER BY rl.closed, rl.run;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_release_dead_lettered_saga_reclaims(TEXT, TEXT[], TEXT, INTEGER, INTEGER) IS
'1333 (#3077): releases the reclaim claim of at most p_limit closed runs of the named sagas whose trigger dead-lettered for good (held or permanently failed, no copy recovered or recovering, none waiting), fewer than p_max_rearms times before; settles those dead letters as superseded and returns each run with its closed time, tenant and entity, for the stranded-saga sweep to arm again.';
