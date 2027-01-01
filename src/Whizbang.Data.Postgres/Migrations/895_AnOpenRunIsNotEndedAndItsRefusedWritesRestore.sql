-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 895_AnOpenRunIsNotEndedAndItsRefusedWritesRestore.sql
-- Date: 2026-12-03
-- Description: An open run's stream is never ended by the end-of-life policy, and a write an archived stream refused
--              under Refuse restores once the stream's type restores (#2765).
--
--              Run streams. A run stream type (a saga run's stream, registered by the framework that owns the run) is
--              open until its retained closed claim exists: the claim key is the type's closed claim prefix followed by
--              the stream id (saga-closed:{sagaName}:{sagaId}). wh_stream_policy_candidates takes one prefix per policy
--              (NULL for a type that is not a run) as a new last argument that defaults to NULL. A run stream is picked by IdleTtl, MaxAge or
--              TenantByteCap, which end the whole stream, only once its closed claim exists: a quiet or old open run is a
--              stall its watchdog and abandon deadline resolve, and archiving it left the run unable to record its own
--              completion. VersionCap still applies, because a prefix cut leaves the stream active and appendable.
--
--              Refused writes. wh_requeue_archived_dead_letters moves up to p_limit dead letters that an archived stream
--              refused under Refuse (failure_reason 26, StreamArchived), still pending or held for review, with no
--              operator disposition, whose stream's type now declares AutoRestore, onto the AutoRestore path: reason 27
--              (AwaitingRestore). A stream still archived (and not sealed) gets its restore request queued and the dead
--              letter is held by it, exactly as a write refused under AutoRestore is; a stream already back makes the dead
--              letter due now. The restore step calls it every cycle before it claims requests, so the runs a version
--              before this one left stuck recover after the upgrade with no operator step. A sealed stream, a type that
--              still refuses and an operator's hold are left alone.
--
--              Cost. With no run type (every prefix NULL) the candidates read the lifecycle ledger alone, as before; a run
--              type adds one primary-key probe of wh_unique_emission_claims per stream a whole-stream trigger would pick.
--              The requeue reads wh_dead_letters through wh_dead_letters_reason_status_idx (failure_reason,
--              recovery_status, partial on recovered_at IS NULL), so a cycle with nothing to move is one index probe. Both
--              are maintenance paths; neither touches a claim, inbox, outbox or emit path, and nothing here adds a write
--              to one.
--
--              Rolling deploys. The candidates function keeps a single overload: every framework function has exactly
--              one, and a second makes every startup run the duplicate-overload sweep, so no restart takes the fast path.
--              The new argument defaults to NULL, so an instance that has not upgraded still calls it with 7 arguments
--              and gets the candidates it always got. The requeue function is only called by this version. A dead letter moved here is one an
--              older instance holds for review anyway.
--
--              Number 895: above develop's 890 and every open pull request's migration (882).
--
-- Dependencies: 050 (wh_dead_letters), 060 (wh_unique_emission_claims), 260 (wh_stream_lifecycle), 271
--               (wh_stream_type_policies, wh_archive_restore_requests, _wh_queue_archive_restores), 280
--               (disposition_due_at), 297 (wh_stream_policy_candidates, redefined here with an 8th argument that defaults to NULL)
-- Objects: wh_stream_policy_candidates, wh_requeue_archived_dead_letters
-- Reversal: reversible (the down file restores 297's candidates function and drops the requeue; they hold no data)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life trigger picks, as 297's 7-argument function picks them, except that a stream of a run
-- type (p_closed_claim_prefixes not NULL for its policy) is picked by IdleTtl, MaxAge or TenantByteCap only once the claim
-- prefix || stream id exists. Reads the lifecycle ledger, and the claims only for a run type.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_stream_policy_candidates(
  p_now TIMESTAMPTZ,
  p_limit INTEGER,
  p_stream_types TEXT[],
  p_idle_ttl_us BIGINT[],
  p_max_age_us BIGINT[],
  p_keep_tail_versions BIGINT[],
  p_tenant_byte_caps BIGINT[],
  p_closed_claim_prefixes TEXT[] DEFAULT NULL)
RETURNS TABLE(candidate_stream_id UUID, candidate_stream_type TEXT, end_of_life_trigger INTEGER, candidate_last_version BIGINT,
              through_version BIGINT) AS $$
BEGIN
  RETURN QUERY
  WITH policy AS (
    SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap, p.closed_prefix
    FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps, p_closed_claim_prefixes)
      AS p(stream_type, idle_us, age_us, keep_tail, byte_cap, closed_prefix)
  ),
  open_stream AS (
    SELECT l.stream_id, l.stream_type, l.tenant, l.first_appended_at, l.last_appended_bucket, l.last_version, l.approx_bytes,
           l.truncated_through_version, p.idle_us, p.age_us, p.keep_tail, p.byte_cap, p.closed_prefix
    FROM __SCHEMA__.wh_stream_lifecycle l
    JOIN policy p ON p.stream_type = l.stream_type
    WHERE l.state = 'Active'
      AND l.sealed_at IS NULL
      AND l.disposition_due_at IS NULL
  ),
  kept AS (
    -- Per type and tenant, the bytes of each stream and every stream appended after it: the streams whose running total
    -- passes the cap are the ones that must go for the newer ones to fit.
    SELECT s.stream_id,
           SUM(s.approx_bytes) OVER (
             PARTITION BY s.stream_type, s.tenant
             ORDER BY s.last_appended_bucket DESC, s.first_appended_at DESC, s.stream_id DESC) AS running_bytes,
           s.byte_cap
    FROM open_stream s
    WHERE s.byte_cap IS NOT NULL
  ),
  picked AS (
    -- A CASE evaluates its conditions in order and stops at the first that holds, so the claim is probed only for a stream
    -- of a run type that a whole-stream trigger would otherwise pick.
    SELECT s.stream_id, s.stream_type, s.last_appended_bucket, s.last_version, s.keep_tail,
           CASE
             WHEN s.idle_us IS NOT NULL
                  AND s.last_appended_bucket + INTERVAL '1 hour' <= p_now - s.idle_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefix IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = s.closed_prefix || s.stream_id::text)) THEN 1
             WHEN s.age_us IS NOT NULL
                  AND s.first_appended_at <= p_now - s.age_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefix IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = s.closed_prefix || s.stream_id::text)) THEN 2
             WHEN k.running_bytes > k.byte_cap
                  AND (s.closed_prefix IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = s.closed_prefix || s.stream_id::text)) THEN 3
             WHEN s.keep_tail IS NOT NULL
                  AND s.last_version - COALESCE(s.truncated_through_version, 0) > s.keep_tail THEN 4
           END AS end_of_life_trigger
    FROM open_stream s
    LEFT JOIN kept k ON k.stream_id = s.stream_id
  )
  SELECT pk.stream_id,
         pk.stream_type,
         pk.end_of_life_trigger,
         pk.last_version,
         CASE WHEN pk.end_of_life_trigger = 4 THEN pk.last_version - pk.keep_tail END
  FROM picked pk
  WHERE pk.end_of_life_trigger IS NOT NULL
  ORDER BY pk.last_appended_bucket, pk.stream_id
  LIMIT p_limit;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, 4 VersionCap '
  '(with the prefix''s last version), least recently appended first. A stream of a run type (a closed claim prefix given '
  'for its policy) is picked by 1, 2 or 3 only once its closed claim (prefix || stream id) exists. Reads the lifecycle '
  'ledger, and the claims only for a run type.';

SELECT __SCHEMA__.drop_all_overloads('wh_requeue_archived_dead_letters');

-- Moves up to p_limit held StreamArchived dead letters whose stream's type now restores onto the AutoRestore path, oldest
-- first, skipping rows another session holds. Returns how many moved.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:Requeue_AHeldStreamArchivedDeadLetter_WhoseTypeNowRestores_AwaitsItsQueuedRestoreAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:Requeue_LeavesATypeThatStillRefuses_AnOperatorsHold_AndASealedStreamAloneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:Requeue_IsBoundedPerCall_AndIdempotentAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:Requeue_AStreamAlreadyBack_MakesTheDeadLetterDueAtOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:Step_MovesTheHeldWrite_RestoresItsStream_AndTheRecoveryServiceRedrivesItIntoTheStreamAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_requeue_archived_dead_letters(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  c_reason_archived CONSTANT INTEGER := 26;   -- MessageFailureReason.StreamArchived
  c_reason_awaiting CONSTANT INTEGER := 27;   -- MessageFailureReason.AwaitingRestore
  v_ids UUID[];
  v_archived UUID[];
  v_back UUID[];
  v_restore_streams UUID[];
BEGIN
  SELECT array_agg(m.dead_letter_id),
         array_agg(m.dead_letter_id) FILTER (WHERE m.archived),
         array_agg(m.dead_letter_id) FILTER (WHERE NOT m.archived),
         array_agg(DISTINCT m.stream_id) FILTER (WHERE m.archived)
    INTO v_ids, v_archived, v_back, v_restore_streams
  FROM (
    SELECT dl.dead_letter_id, dl.stream_id, l.state = 'Archived' AS archived
    FROM __SCHEMA__.wh_dead_letters dl
    JOIN __SCHEMA__.wh_stream_lifecycle l ON l.stream_id = dl.stream_id
    JOIN __SCHEMA__.wh_stream_type_policies p ON p.stream_type = l.stream_type
    WHERE dl.failure_reason = c_reason_archived
      AND dl.recovery_status IN (0, 2)       -- Pending, HoldForReview
      AND dl.recovered_at IS NULL
      AND dl.operator_disposition = 0        -- None: an operator's choice is left alone
      AND l.sealed_at IS NULL
      AND p.append_to_archived = 'AutoRestore'
    ORDER BY dl.dead_lettered_at, dl.dead_letter_id
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE OF dl SKIP LOCKED
  ) m;

  IF v_ids IS NULL THEN
    RETURN 0;
  END IF;

  -- The requests first, so each dead letter below is held by its request's state, as the AutoRestore refusal holds it.
  IF v_restore_streams IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_archive_restores(v_restore_streams, p_now);
    UPDATE __SCHEMA__.wh_dead_letters dl
    SET failure_reason = c_reason_awaiting,
        recovery_status = 2,  -- HoldForReview
        operator_disposition = CASE WHEN r.state IN ('Pending', 'Restoring') THEN 2 ELSE 0 END  -- HoldIndefinitely by the request
    FROM __SCHEMA__.wh_archive_restore_requests r
    WHERE dl.dead_letter_id = ANY(v_archived)
      AND r.stream_id = dl.stream_id;
  END IF;

  -- A stream that is already back has nothing to wait for: the write is due for the recovery worker now.
  IF v_back IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_dead_letters dl
    SET failure_reason = c_reason_awaiting,
        recovery_status = 0,  -- Pending
        next_recovery_at = p_now
    WHERE dl.dead_letter_id = ANY(v_back);
  END IF;

  RETURN cardinality(v_ids);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_requeue_archived_dead_letters(INTEGER, TIMESTAMPTZ) IS
  'Moves up to p_limit dead letters an archived stream refused under Refuse (26), pending or held for review with no operator '
  'disposition, whose stream''s type now declares AutoRestore and whose stream is not sealed, onto the AutoRestore path (27, '
  '#2765): an archived stream''s restore is queued and the dead letter held by it; a stream already back makes it due now. '
  'Oldest first, rows held by another session skipped. Returns how many moved.';
