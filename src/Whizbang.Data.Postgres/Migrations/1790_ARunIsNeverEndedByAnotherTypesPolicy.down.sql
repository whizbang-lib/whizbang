-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 1790_ARunIsNeverEndedByAnotherTypesPolicy.sql (#3359): wh_stream_policy_candidates as 896 defined it,
-- wh_due_stream_dispositions as 900 did and wh_seal_stream_if_unchanged as 911 did, each whole, and the run stream
-- declarations with their functions dropped. A stream type 1790 corrected stays corrected.

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life trigger picks, as 895's function picks them, except that the closed claim prefixes come
-- as pairs: p_closed_claim_prefixes[i] belongs to the stream type p_closed_claim_types[i], or, with p_closed_claim_types
-- NULL (an instance of 895), to p_stream_types[i]. A stream of a type with at least one prefix (a run type) is picked by
-- IdleTtl, MaxAge or TenantByteCap only once one of its type's prefixes || stream id exists as a claim. Reads the lifecycle
-- ledger, and the claims only for a run type.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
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
  p_closed_claim_prefixes TEXT[] DEFAULT NULL,
  p_closed_claim_types TEXT[] DEFAULT NULL)
RETURNS TABLE(candidate_stream_id UUID, candidate_stream_type TEXT, end_of_life_trigger INTEGER, candidate_last_version BIGINT,
              through_version BIGINT) AS $$
BEGIN
  RETURN QUERY
  WITH run_claim AS (
    -- Each closed claim prefix with the stream type it belongs to; with no types given, the policy at the same position.
    SELECT r.stream_type, r.closed_prefix
    FROM unnest(COALESCE(p_closed_claim_types, p_stream_types), p_closed_claim_prefixes) AS r(stream_type, closed_prefix)
    WHERE r.stream_type IS NOT NULL
      AND r.closed_prefix IS NOT NULL
  ),
  policy AS (
    -- closed_prefixes is NULL for a type that is not a run.
    SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap,
           (SELECT array_agg(DISTINCT rc.closed_prefix) FROM run_claim rc WHERE rc.stream_type = p.stream_type) AS closed_prefixes
    FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
      AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
  ),
  open_stream AS (
    SELECT l.stream_id, l.stream_type, l.tenant, l.first_appended_at, l.last_appended_bucket, l.last_version, l.approx_bytes,
           l.truncated_through_version, p.idle_us, p.age_us, p.keep_tail, p.byte_cap, p.closed_prefixes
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
    -- A CASE evaluates its conditions in order and stops at the first that holds, so the claims are probed only for a
    -- stream of a run type that a whole-stream trigger would otherwise pick: one primary key probe for all its keys.
    SELECT s.stream_id, s.stream_type, s.last_appended_bucket, s.last_version, s.keep_tail,
           CASE
             WHEN s.idle_us IS NOT NULL
                  AND s.last_appended_bucket + INTERVAL '1 hour' <= p_now - s.idle_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefixes IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                    WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 1
             WHEN s.age_us IS NOT NULL
                  AND s.first_appended_at <= p_now - s.age_us * INTERVAL '1 microsecond'
                  AND (s.closed_prefixes IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                    WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 2
             WHEN k.running_bytes > k.byte_cap
                  AND (s.closed_prefixes IS NULL OR EXISTS (
                    SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                    WHERE c.claim_key = ANY (ARRAY(SELECT x || s.stream_id::text FROM unnest(s.closed_prefixes) AS x)))) THEN 3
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

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765, #2772): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, '
  '4 VersionCap (with the prefix''s last version), least recently appended first. Closed claim prefixes come as pairs with '
  'p_closed_claim_types (NULL: parallel to p_stream_types, as 895 passed them); a stream of a type with at least one prefix '
  '(a run type) is picked by 1, 2 or 3 only once one of its type''s prefixes || stream id exists as a claim. Reads the '
  'lifecycle ledger, and the claims only for a run type.';

SELECT __SCHEMA__.drop_all_overloads('wh_due_stream_dispositions');

-- The streams whose disposition is due at p_now, oldest first, from idx_stream_lifecycle_due, each with whether it can go,
-- as StreamDispositionReadiness numbers it: 3 (Done) when it is no longer Sealed (archived already), 1 (Blocked) while a
-- perspective owes one of its events, 2 (Held) while an active destruction hold covers one, 4 (AwaitingReplay, 900) while
-- it waits for the replay of appends it was restored for, else 0 (Ready), and with its
-- type. The same gates a whole-stream archive applies, read first so the final snapshot is taken only once every
-- perspective has consumed the stream.
-- <docs>fundamentals/events/stream-end-of-life#scheduled-disposition</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDispositionSqlTests.cs:GetDue_ReturnsTheDueStreamsOldestFirst_WithWhetherEachCanGo_AndOnlyUpToItsLimitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDispositionSqlTests.cs:Step_ArchivesASealedStreamWhole_OnceItsGraceHasPassed_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:GetDue_CarriesEachStreamsType_SoItsDispositionIsTheTypesActionAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:Readiness_OfAStreamWithAReplayDue_IsAwaitingReplay_AndOfAStreamWithNoneIsReadyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_due_stream_dispositions(p_now TIMESTAMPTZ, p_limit INTEGER)
RETURNS TABLE(due_stream_id UUID, readiness INTEGER, due_stream_type TEXT) AS $$
BEGIN
  RETURN QUERY
  SELECT d.stream_id,
         CASE
           WHEN d.state <> 'Sealed' THEN 3
           WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
             WHERE pe.stream_id = d.stream_id AND pe.processed_at IS NULL) THEN 1
           WHEN EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_event_destruction_hold h
             JOIN __SCHEMA__.wh_event_store es ON es.event_id = h.event_id
             WHERE es.stream_id = d.stream_id AND h.hold_until > NOW()) THEN 2
           WHEN __SCHEMA__._wh_stream_awaits_replay(d.stream_id) THEN 4
           ELSE 0
         END,
         d.stream_type
  FROM (
    SELECT l.stream_id, l.state, l.disposition_due_at, l.stream_type
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.disposition_due_at <= p_now
    ORDER BY l.disposition_due_at, l.stream_id
    LIMIT p_limit
  ) d
  ORDER BY d.disposition_due_at, d.stream_id;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_due_stream_dispositions(TIMESTAMPTZ, INTEGER) IS
  'The streams whose disposition is due, oldest first, each 0 Ready, 1 Blocked (a perspective owes an event), 2 Held (an '
  'active destruction hold), 3 Done (no longer Sealed) (#1734) or 4 AwaitingReplay (900, #2802), with its type (#1740). Reads only.';

SELECT __SCHEMA__.drop_all_overloads('wh_seal_stream_if_unchanged');

-- Seals an open stream under its append lock, but only when it is still Active, unsealed and at p_last_version, the version
-- an end-of-life policy saw when it picked it. Returns whether this call sealed it. A purge or a compaction by policy seals
-- first, so an append between the pick and the purge is either stored before the seal (and the seal refused, the stream
-- being alive again) or refused by it. 911 (#2808): nor while the stream waits for the replay of appends it was restored
-- for (_wh_stream_awaits_replay): the seal would refuse them with another reason than their restore.
-- <docs>fundamentals/events/stream-end-of-life#policies</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:SealIfUnchanged_SealsAnOpenStreamAtTheVersionSeen_AndNotOneAppendedSinceOrAlreadySealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamEndOfLifePolicySqlTests.cs:SealIfUnchanged_WaitsForTheStreamsAppendLockAsync</tests>
-- <docs>fundamentals/events/archive-store#restore-requests</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:ClosingTheBooks_OrASealByPolicy_OfAStreamWhoseRestoreRequestIsOpen_WaitsAwaitingReplay_AndSealsNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_seal_stream_if_unchanged(p_stream_id UUID, p_last_version BIGINT, p_reason TEXT, p_now TIMESTAMPTZ)
RETURNS BOOLEAN AS $$
BEGIN
  -- The append lock every write path takes (266), so the version compared is the version stored.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  -- 911 (#2808): the restore wait rule (900), read under the lock, so a restore queued after the policy read readiness is
  -- still seen.
  IF __SCHEMA__._wh_stream_awaits_replay(p_stream_id) THEN
    RETURN FALSE;
  END IF;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET state = 'Sealed',
      sealed_at = p_now,
      sealed_reason = p_reason
  WHERE l.stream_id = p_stream_id
    AND l.state = 'Active'
    AND l.sealed_at IS NULL
    AND l.last_version = p_last_version;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_seal_stream_if_unchanged(UUID, BIGINT, TEXT, TIMESTAMPTZ) IS
  'Seals an open stream under its append lock only when its newest version is still p_last_version (#1740). Returns whether '
  'it sealed. 911 (#2808): false while the stream waits for the replay of appends it was restored for.';

SELECT __SCHEMA__.drop_all_overloads('wh_correct_run_stream_types_batch');
SELECT __SCHEMA__.drop_all_overloads('wh_declare_run_streams');
SELECT __SCHEMA__.drop_all_overloads('_wh_pick_policy_streams');
SELECT __SCHEMA__.drop_all_overloads('_wh_correct_run_stream_types');
SELECT __SCHEMA__.drop_all_overloads('_wh_run_streams_among');
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'run_stream_type_walk_cursor';
DROP TABLE IF EXISTS __SCHEMA__.wh_run_stream_declarations;

COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.stream_type IS
  'The aggregate_type of the stream''s first event (the stream type, decision 1 of the stream end-of-life plan). Written once.';
