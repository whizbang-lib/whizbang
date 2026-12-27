-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1790_ARunIsNeverEndedByAnotherTypesPolicy.sql
-- Date: 2026-12-27
-- Description: A stream that holds an event of a run is a run, whatever the lifecycle ledger recorded it as, and only the
--              run's own policy may end it (#3359).
--
--              The ledger types a stream by the first event stored for it. A run whose stream was stored with an item event
--              first was typed as an item stream, so an application's "purge item streams after N idle days" policy deleted
--              the whole run, and the closed claim that protects an open run (895, 896) was never asked for.
--
--              What is a run is now stored in wh_run_stream_declarations: the run stream types, every other event type each
--              run stores on its stream, the event types and name endings that mark a run of no one type, and each type's
--              closed claim prefixes. The maintenance step declares what its process has registered before it decides
--              anything. A declaration is only ever added, so a run type an application has since retired stays known.
--
--              The type is checked where a destruction is decided, never where an event is stored:
--                wh_stream_policy_candidates   896's pick, unchanged, moved whole into _wh_pick_policy_streams; a picked
--                                       stream that is a run under another type is corrected and not returned. First, the
--                                       open streams typed by another event of a run are corrected, which no policy picked.
--                wh_due_stream_dispositions    900's, returning a sealed stream's corrected type.
--                wh_seal_stream_if_unchanged   911's, refusing a run under another type. An open stream is purged or
--                                       compacted by a policy only once this has sealed it.
--              wh_correct_run_stream_types_batch walks the rows that exist, a batch a call, once per set of declarations.
--
--              When a stream is a run but its type cannot be told (a retired run type, an event several runs share), it is
--              kept: no policy is offered it again for a day, and a warning names it. A corrected open stream is held for a
--              day too, so an instance that picked it by its old type before the correction cannot go on to seal and purge it.
--
--              Rolling deploys. An instance of an earlier version calls the same three functions with the same arguments,
--              so it is held by them too. Until an instance of this version has declared the run types, the three answer
--              "nothing to do": a policy waits, it never guesses.
--
--              Cost. None on an emit, claim, inbox or append path. With no run declared, each of the three functions adds
--              one read of an empty table and one of its single row. With runs, a candidate query adds one read of the
--              ledger, and one index range of wh_event_store per picked stream that is not of a run type, at most p_limit.
--
-- Dependencies: 060 (wh_unique_emission_claims), 085 (wh_event_archive), 260 (wh_stream_lifecycle), 896
--               (wh_stream_policy_candidates), 900 (wh_due_stream_dispositions, _wh_stream_awaits_replay), 911
--               (wh_seal_stream_if_unchanged)
-- Objects: wh_run_stream_declarations, _wh_run_streams_among, _wh_correct_run_stream_types, wh_declare_run_streams,
--          wh_correct_run_stream_types_batch, _wh_pick_policy_streams, wh_stream_policy_candidates, wh_due_stream_dispositions, wh_seal_stream_if_unchanged
-- Reversal: lossy (the down file restores the three functions and drops the declarations, so a retired run type is no longer
--           known; a corrected stream type stays corrected)
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

-- ===========================================================================================
-- What a run is
-- ===========================================================================================

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_run_stream_declarations (
  stream_type TEXT NOT NULL,
  kind TEXT NOT NULL,
  name TEXT NOT NULL,
  declared_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  PRIMARY KEY (stream_type, kind, name),
  CONSTRAINT ck_run_stream_declarations_kind CHECK (kind IN ('Declared', 'Event', 'EventSuffix', 'ClosedClaim'))
);

COMMENT ON TABLE __SCHEMA__.wh_run_stream_declarations IS
  '1790 (#3359): what makes a stream a run. Event: name is an event type stored only on a run of stream_type (the type''s own '
  'row has name = stream_type), or on a run of any type when stream_type is empty. EventSuffix: an event type ending in name '
  'is a run''s. ClosedClaim: name || stream id is the closed claim of a run of stream_type. Declared: one row, there once an '
  'instance has declared its runs, even none. Only added to, so a retired run type stays known; an operator may delete a row.';

COMMENT ON COLUMN __SCHEMA__.wh_stream_lifecycle.stream_type IS
  'The aggregate_type of the stream''s first event (the stream type, decision 1 of the stream end-of-life plan). Written once, '
  'and corrected to the run''s type when the stream turns out to be a run (1790, #3359).';

SELECT __SCHEMA__.drop_all_overloads('_wh_run_streams_among');

-- Which of p_stream_ids are runs, and of which type; a stream that is no run has no row. Read from what the stream holds,
-- hot or archived in the database, never from its recorded type. In order: the first event of a run stream type it holds; the
-- run whose closed claim exists for it; the one run type its other events belong to. '' when it is a run of a type that
-- cannot be told. Reads each stream's own index range.
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunStoredWithAnItemEventFirst_IsNotPurgedByTheItemPolicy_HoweverOldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AStreamHoldingAnotherEventOfTheRun_IsTheRunAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AStreamWhoseRunTypeCannotBeTold_IsKept_AndLoggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AnArchivedPrefix_StillTellsThatTheStreamIsARunAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_run_streams_among(p_stream_ids UUID[])
RETURNS TABLE(run_stream_id UUID, run_stream_type TEXT) AS $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind <> 'Declared') THEN
    RETURN;
  END IF;

  RETURN QUERY
  SELECT u.sid, COALESCE(e.own_type, k.claim_type, e.member_type, '')
  FROM unnest(p_stream_ids) AS u(sid)
  CROSS JOIN LATERAL (
    SELECT (array_agg(m.stream_type ORDER BY m.first_version) FILTER (WHERE m.own))[1] AS own_type,
           CASE WHEN COUNT(DISTINCT m.stream_type) FILTER (WHERE m.stream_type <> '') = 1 THEN MAX(m.stream_type) END AS member_type,
           COUNT(*) AS found
    FROM (
      SELECT d.stream_type, d.kind = 'Event' AND d.name = d.stream_type AS own, h.first_version
      FROM (
        -- The stream's distinct event types, so a long stream is compared with the declarations once per type.
        SELECT x.aggregate_type, MIN(x.version) AS first_version
        FROM (
          SELECT es.aggregate_type::TEXT AS aggregate_type, es.version::BIGINT AS version
          FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = u.sid
          UNION ALL
          SELECT a.aggregate_type::TEXT, a.version::BIGINT
          FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = u.sid
        ) x
        GROUP BY x.aggregate_type
      ) h
      JOIN __SCHEMA__.wh_run_stream_declarations d
        ON (d.kind = 'Event' AND d.name = h.aggregate_type)
        OR (d.kind = 'EventSuffix' AND right(h.aggregate_type, length(d.name)) = d.name)
    ) m
  ) e
  CROSS JOIN LATERAL (
    -- One primary key probe per closed claim prefix. A prefix two run types share names neither.
    SELECT CASE WHEN COUNT(DISTINCT d.stream_type) = 1 THEN MAX(d.stream_type) END AS claim_type, COUNT(*) AS found
    FROM __SCHEMA__.wh_run_stream_declarations d
    WHERE d.kind = 'ClosedClaim'
      AND (SELECT TRUE FROM __SCHEMA__.wh_unique_emission_claims c WHERE c.claim_key = d.name || u.sid::text)
  ) k
  WHERE e.found > 0 OR k.found > 0;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_run_streams_among(UUID[]) IS
  '1790 (#3359): which of the streams are runs and of which type, from what each holds and its closed claim, never from its '
  'recorded type. An empty type: a run whose type cannot be told. Reads only.';

SELECT __SCHEMA__.drop_all_overloads('_wh_correct_run_stream_types');

-- The streams of p_stream_ids that are runs recorded in the ledger as something else, each with its run type ('' when it
-- cannot be told), after correcting the recorded type of each whose type is known. With p_hold_from, an open one is offered to
-- no policy until a day after it: one whose type is not known, so it is not asked about on every cycle, and one just corrected,
-- because an instance may have picked it by its old type and not ended it yet; wh_seal_stream_if_unchanged refuses a stream
-- held so. The caller must leave every returned stream alone, whether or
-- not its row could be written: a row another session holds is passed over, so this waits for no append while it holds rows.
-- A stream recorded under a run stream type, or under the name of a run's opening event nobody declared (EventSuffix), is
-- what its type says and is not returned: a policy set for that very type is meant for it.
-- A warning says what was corrected and what was kept (PostgresStreamDispositionLedger logs it).
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunStoredWithAnItemEventFirst_IsNotPurgedByTheItemPolicy_HoweverOldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ALedgerRowTypedWronglyBeforeTheChange_IsCorrectedBeforeAnyPolicyCanActOnItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AStreamWhoseRunTypeCannotBeTold_IsKept_AndLoggedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunWhoseLedgerRowAnAppendHolds_IsLeftAlone_WithoutWaitingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_correct_run_stream_types(p_stream_ids UUID[], p_hold_from TIMESTAMPTZ)
RETURNS TABLE(run_stream_id UUID, run_stream_type TEXT) AS $$
DECLARE
  v_ids UUID[];
  v_types TEXT[];
  v_count INTEGER;
  v_text TEXT;
BEGIN
  SELECT array_agg(r.run_stream_id ORDER BY r.run_stream_id), array_agg(r.run_stream_type ORDER BY r.run_stream_id)
    INTO v_ids, v_types
  FROM __SCHEMA__._wh_run_streams_among(ARRAY(
    SELECT l.stream_id
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id = ANY(p_stream_ids)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d
        WHERE (d.kind = 'Event' AND d.name = l.stream_type AND d.stream_type = l.stream_type)
           OR (d.kind = 'EventSuffix' AND right(l.stream_type, length(d.name)) = d.name)))) r;
  IF v_ids IS NULL THEN
    RETURN;
  END IF;

  WITH locked AS MATERIALIZED (
    SELECT l.stream_id, l.stream_type AS was, r.run_type
    FROM __SCHEMA__.wh_stream_lifecycle l
    JOIN unnest(v_ids, v_types) AS r(sid, run_type) ON r.sid = l.stream_id
    WHERE r.run_type <> ''
    ORDER BY l.stream_id
    FOR UPDATE OF l SKIP LOCKED
  ),
  corrected AS (
    UPDATE __SCHEMA__.wh_stream_lifecycle l
    SET stream_type = k.run_type,
        disposition_due_at = CASE WHEN l.state = 'Active' AND l.sealed_at IS NULL AND p_hold_from IS NOT NULL
                                  THEN GREATEST(l.disposition_due_at, p_hold_from + INTERVAL '1 day')
                                  ELSE l.disposition_due_at END
    FROM locked k
    WHERE l.stream_id = k.stream_id
    RETURNING l.stream_id, k.was, k.run_type
  ),
  numbered AS (
    SELECT c.stream_id, c.was, c.run_type, ROW_NUMBER() OVER (ORDER BY c.stream_id) AS n FROM corrected c
  )
  SELECT COUNT(*), string_agg(format('%s (%s, is %s)', c.stream_id, c.was, c.run_type), ', ' ORDER BY c.n) FILTER (WHERE c.n <= 20)
    INTO v_count, v_text
  FROM numbered c;
  IF v_count > 0 THEN
    RAISE WARNING 'whizbang run streams: corrected the recorded type of % streams that are runs, so only the run''s own policy ends them (#3359): %',
      v_count, v_text;
  END IF;

  IF p_hold_from IS NOT NULL THEN
    WITH locked AS MATERIALIZED (
      SELECT l.stream_id
      FROM __SCHEMA__.wh_stream_lifecycle l
      JOIN unnest(v_ids, v_types) AS r(sid, run_type) ON r.sid = l.stream_id
      WHERE r.run_type = '' AND l.state = 'Active' AND l.sealed_at IS NULL
      ORDER BY l.stream_id
      FOR UPDATE OF l SKIP LOCKED
    ),
    held AS (
      UPDATE __SCHEMA__.wh_stream_lifecycle l
      SET disposition_due_at = GREATEST(l.disposition_due_at, p_hold_from + INTERVAL '1 day')
      FROM locked k
      WHERE l.stream_id = k.stream_id
      RETURNING l.stream_id, l.stream_type
    ),
    numbered AS (
      SELECT h.stream_id, h.stream_type, ROW_NUMBER() OVER (ORDER BY h.stream_id) AS n FROM held h
    )
    SELECT COUNT(*), string_agg(format('%s (%s)', h.stream_id, h.stream_type), ', ' ORDER BY h.n) FILTER (WHERE h.n <= 20)
      INTO v_count, v_text
    FROM numbered h;
    IF v_count > 0 THEN
      RAISE WARNING 'whizbang run streams: kept % streams that hold a run''s events but not which run''s, so no policy ends them until their run type is declared (#3359): %',
        v_count, v_text;
    END IF;
  END IF;

  RETURN QUERY SELECT r.sid, r.run_type FROM unnest(v_ids, v_types) AS r(sid, run_type);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_correct_run_stream_types(UUID[], TIMESTAMPTZ) IS
  '1790 (#3359): corrects the recorded type of the streams that are runs under another type and returns every one of them, '
  'which the caller must leave alone. p_hold_from: an open one is offered to no policy, and refused by the seal, until a day '
  'after it. Raises a warning naming up to 20 of each. Waits for no row.';

SELECT __SCHEMA__.drop_all_overloads('wh_declare_run_streams');

-- Adds what an instance knows of its runs, given as parallel arrays, and records that an instance has declared. Never
-- removes one, so an older instance, or a version that retired a run type, takes nothing away. A new declaration starts the
-- walk over the existing rows again. Nothing new: nothing is written. Returns how many were new.
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:Declaring_AddsWhatIsNew_NeverRemoves_AndWalksTheRowsAgainOnlyForSomethingNewAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:UntilAnInstanceHasDeclaredItsRuns_NothingIsOffered_Due_OrSealedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_declare_run_streams(p_stream_types TEXT[], p_kinds TEXT[], p_names TEXT[])
RETURNS INTEGER AS $$
DECLARE
  v_new INTEGER;
BEGIN
  INSERT INTO __SCHEMA__.wh_run_stream_declarations (stream_type, kind, name)
  SELECT DISTINCT r.stream_type, r.kind, r.name
  FROM unnest(p_stream_types, p_kinds, p_names) AS r(stream_type, kind, name)
  ORDER BY r.stream_type, r.kind, r.name
  ON CONFLICT DO NOTHING;
  GET DIAGNOSTICS v_new = ROW_COUNT;

  IF v_new > 0 THEN
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('run_stream_type_walk_cursor', __EMPTY_UUID__, 'string',
            'The last stream id whose recorded type was checked against the declared runs, or done (#3359, migration 1790).',
            NOW(), 'wh_declare_run_streams')
    ON CONFLICT (setting_key) DO UPDATE SET
      setting_value = EXCLUDED.setting_value, updated_at = EXCLUDED.updated_at, updated_by = EXCLUDED.updated_by;
  END IF;

  INSERT INTO __SCHEMA__.wh_run_stream_declarations (stream_type, kind, name) VALUES ('', 'Declared', '')
  ON CONFLICT DO NOTHING;
  RETURN v_new;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_declare_run_streams(TEXT[], TEXT[], TEXT[]) IS
  '1790 (#3359): adds an instance''s run stream declarations (parallel arrays: stream type, kind, name) and records that an '
  'instance has declared, which the end-of-life functions wait for. Never removes one. Returns how many were new.';

SELECT __SCHEMA__.drop_all_overloads('wh_correct_run_stream_types_batch');

-- One batch of the walk over the ledger rows that exist: checks the next p_limit streams after the cursor and corrects those
-- that are runs under another type. Returns the streams checked; 0 when there is nothing left, or nothing to look for, or the
-- ledger's own backfill (260), which writes each stream's type from its first event, has not finished; -1 when another caller
-- holds the cursor. Resumable and idempotent; each call is a transaction of its own.
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ALedgerRowTypedWronglyBeforeTheChange_IsCorrectedBeforeAnyPolicyCanActOnItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:TheWalk_IsBounded_Resumes_AndStepsAsideForAnotherCallerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:TheWalk_WaitsForTheLedgersOwnBackfillAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_correct_run_stream_types_batch(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS INTEGER AS $$
DECLARE
  c_cursor_key CONSTANT TEXT := 'run_stream_type_walk_cursor';
  c_done CONSTANT TEXT := 'done';
  v_cursor TEXT;
  v_streams UUID[];
BEGIN
  SELECT s.setting_value INTO v_cursor FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key;
  IF v_cursor IS NULL OR v_cursor = c_done
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s
                WHERE s.setting_key = 'stream_lifecycle_backfill_version' AND s.setting_value = '0') THEN
    RETURN 0;
  END IF;

  SELECT s.setting_value INTO v_cursor FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key FOR UPDATE SKIP LOCKED;
  IF NOT FOUND THEN
    RETURN -1;
  END IF;
  -- Another caller may have finished the walk between the two reads.
  IF v_cursor = c_done THEN
    RETURN 0;
  END IF;

  SELECT array_agg(b.stream_id ORDER BY b.stream_id) INTO v_streams
  FROM (
    SELECT l.stream_id FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id > v_cursor::UUID
    ORDER BY l.stream_id
    LIMIT p_limit
  ) b;

  IF v_streams IS NOT NULL THEN
    PERFORM 1 FROM __SCHEMA__._wh_correct_run_stream_types(v_streams, p_now);
  END IF;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = COALESCE(v_streams[cardinality(v_streams)]::text, c_done),
      updated_at = NOW(), updated_by = 'wh_correct_run_stream_types_batch'
  WHERE setting_key = c_cursor_key;
  RETURN COALESCE(cardinality(v_streams), 0);
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_correct_run_stream_types_batch(INTEGER, TIMESTAMPTZ) IS
  '1790 (#3359): one batch of the walk that corrects the ledger rows of runs recorded as another type. Returns the streams '
  'checked, 0 when done or not needed, -1 when another caller holds the cursor.';

-- ===========================================================================================
-- Where a destruction is decided
-- ===========================================================================================

SELECT __SCHEMA__.drop_all_overloads('_wh_pick_policy_streams');

-- The streams a trigger picks by their recorded type: 896's wh_stream_policy_candidates, whole, under its own name. Only
-- wh_stream_policy_candidates may call it, because the recorded type of what it returns is not yet checked.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/RunStreamTypeGuardTests.cs:NoDestructionPath_TakesAStreamByItsRecordedTypeAloneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_pick_policy_streams(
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


COMMENT ON FUNCTION __SCHEMA__._wh_pick_policy_streams(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1790 (#3359): 896''s pick of the streams an end-of-life trigger picks, by their recorded type. Called by '
  'wh_stream_policy_candidates only, which checks that type before it returns a stream.';

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_candidates');

-- The open streams an end-of-life trigger picks (_wh_pick_policy_streams), less every one that is a run recorded as another
-- type: its type is corrected, so the run's own policy picks it once its hold of a day ends. The open streams typed by another
-- event of a run (its completion, stored first) are corrected first; no policy names such a type, so none ever picked them.
-- When a picked stream turned out to be a run, no stream is ended for its tenant's byte cap in this call: the run's bytes
-- were counted against it. Returns nothing until an instance has declared which stream types are runs.
-- <docs>fundamentals/events/archive-store#run-streams</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:ARunTypeSharedBySeveralRuns_PicksEachRunOnlyOnceOneOfTheirClosedClaimsExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AnInstanceOfTheVersionBefore_StillCallsTheCandidatesWithOnePrefixPerPolicy_AndGetsWhatItAlwaysGotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:AWholeStreamTrigger_LeavesAnOpenRun_AndPicksItOnceItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheVersionCap_StillCutsAnOpenRunsPrefix_WhichLeavesItAppendableAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:WithNoRunType_TheCandidatesReadOnlyTheLifecycleLedger_AndARunTypeAddsOnlyTheClaimsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedRunStreamSqlTests.cs:TheCandidateFunction_HasOneOverload_AndAnInstanceBeforeThisVersion_StillCallsItWithSevenArgumentsAsync</tests>
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunStoredWithAnItemEventFirst_IsNotPurgedByTheItemPolicy_HoweverOldAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:TheSameRun_IsArchivedByTheRunsOwnPolicy_OnceItIsClosedAndIdle_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AnOrdinaryItemStream_IsStillPurgedOnTime_AndNotBeforeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AnOlderInstanceRunningBesideANewerOne_CannotPurgeARunTheNewerOneCorrectedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunTypedByAnotherOfItsEvents_IsArchivedByTheRunsPolicyOnceClosedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunCountedAgainstTheItemsByteCap_EndsNoItemStreamAsync</tests>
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
DECLARE
  v_ids UUID[];
  v_types TEXT[];
  v_triggers INTEGER[];
  v_last_versions BIGINT[];
  v_through_versions BIGINT[];
  v_runs UUID[];
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Declared') THEN
    RETURN;
  END IF;

  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind <> 'Declared') THEN
    RETURN QUERY
    SELECT c.* FROM __SCHEMA__._wh_pick_policy_streams(p_now, p_limit, p_stream_types, p_idle_ttl_us, p_max_age_us,
      p_keep_tail_versions, p_tenant_byte_caps, p_closed_claim_prefixes, p_closed_claim_types) c;
    RETURN;
  END IF;

  PERFORM 1 FROM __SCHEMA__._wh_correct_run_stream_types(ARRAY(
    SELECT l.stream_id
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.state = 'Active'
      AND l.sealed_at IS NULL
      AND l.disposition_due_at IS NULL
      AND l.stream_type = ANY(ARRAY(
        SELECT d.name FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'
        EXCEPT
        SELECT d.stream_type FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Event'))
    LIMIT p_limit), p_now);

  SELECT array_agg(c.candidate_stream_id ORDER BY c.n), array_agg(c.candidate_stream_type ORDER BY c.n),
         array_agg(c.end_of_life_trigger ORDER BY c.n), array_agg(c.candidate_last_version ORDER BY c.n),
         array_agg(c.through_version ORDER BY c.n)
    INTO v_ids, v_types, v_triggers, v_last_versions, v_through_versions
  FROM __SCHEMA__._wh_pick_policy_streams(p_now, p_limit, p_stream_types, p_idle_ttl_us, p_max_age_us,
      p_keep_tail_versions, p_tenant_byte_caps, p_closed_claim_prefixes, p_closed_claim_types)
    WITH ORDINALITY AS c(candidate_stream_id, candidate_stream_type, end_of_life_trigger, candidate_last_version, through_version, n);

  v_runs := ARRAY(SELECT r.run_stream_id FROM __SCHEMA__._wh_correct_run_stream_types(v_ids, p_now) r);

  RETURN QUERY
  SELECT c.sid, c.stype, c.trig, c.last_version, c.through
  FROM unnest(v_ids, v_types, v_triggers, v_last_versions, v_through_versions) WITH ORDINALITY
    AS c(sid, stype, trig, last_version, through, n)
  WHERE c.sid <> ALL(v_runs)
    AND (c.trig <> 3 OR cardinality(v_runs) = 0)
  ORDER BY c.n;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_candidates(TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  'The open streams an end-of-life policy trigger picks (#1740, #2765, #2772): 1 IdleTtl, 2 MaxAge, 3 TenantByteCap, '
  '4 VersionCap (with the prefix''s last version), least recently appended first. A stream of a run type is picked by 1, 2 or '
  '3 only once one of its type''s closed claims exists. 1790 (#3359): never returns a run recorded as another type; it '
  'corrects the type instead. Returns nothing until an instance has declared which stream types are runs.';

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
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ASealedRunRecordedAsAnItem_IsArchived_NotPurgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ASealedRunWhoseTypeCannotBeTold_IsArchived_NotPurgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:UntilAnInstanceHasDeclaredItsRuns_NothingIsOffered_Due_OrSealedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_due_stream_dispositions(p_now TIMESTAMPTZ, p_limit INTEGER)
RETURNS TABLE(due_stream_id UUID, readiness INTEGER, due_stream_type TEXT) AS $$
DECLARE
  -- 1790 (#3359): the due streams that are runs under another type, and the run type of each ('' when it cannot be told).
  v_run_ids UUID[];
  v_run_types TEXT[];
BEGIN
  -- 1790 (#3359): until an instance has declared which stream types are runs, no type can be trusted, so nothing is due.
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Declared') THEN
    RETURN;
  END IF;

  -- 1790 (#3359): the disposition of a due stream is its type's action, which may purge it, so a run recorded as another
  -- type is corrected first. '' is a type no configuration can name, so such a stream takes the default action, Archive.
  IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind <> 'Declared') THEN
    SELECT array_agg(r.run_stream_id), array_agg(r.run_stream_type) INTO v_run_ids, v_run_types
    FROM __SCHEMA__._wh_correct_run_stream_types(ARRAY(
      SELECT l.stream_id
      FROM __SCHEMA__.wh_stream_lifecycle l
      WHERE l.disposition_due_at <= p_now
      ORDER BY l.disposition_due_at, l.stream_id
      LIMIT p_limit), NULL) r;
  END IF;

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
         COALESCE(r.run_stream_type, d.stream_type)
  FROM (
    SELECT l.stream_id, l.state, l.disposition_due_at, l.stream_type
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.disposition_due_at <= p_now
    ORDER BY l.disposition_due_at, l.stream_id
    LIMIT p_limit
  ) d
  LEFT JOIN unnest(v_run_ids, v_run_types) AS r(run_stream_id, run_stream_type) ON r.run_stream_id = d.stream_id
  ORDER BY d.disposition_due_at, d.stream_id;
END;
$$ LANGUAGE plpgsql;


COMMENT ON FUNCTION __SCHEMA__.wh_due_stream_dispositions(TIMESTAMPTZ, INTEGER) IS
  'The streams whose disposition is due, oldest first, each 0 Ready, 1 Blocked (a perspective owes an event), 2 Held (an '
  'active destruction hold), 3 Done (no longer Sealed) (#1734) or 4 AwaitingReplay (900, #2802), with its type (#1740). 1790 '
  '(#3359): a run recorded as another type is corrected first and returned with the run''s type, or with an empty one, which '
  'takes the default action, when its type cannot be told. Returns nothing until an instance has declared its runs.';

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
-- <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:AnOlderInstanceRunningBesideANewerOne_CannotPurgeARunTheNewerOneCorrectedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:ARunAnInstancePickedBeforeItWasKnownToBeOne_IsNotSealedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RunStreamTypedAsItemSqlTests.cs:UntilAnInstanceHasDeclaredItsRuns_NothingIsOffered_Due_OrSealedAsync</tests>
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

  -- 1790 (#3359): the seal is what lets a policy purge or compact an open stream, so a stream that is a run under another
  -- type is refused here, under the lock no append gets past, whoever picked it and however long ago. Refused too until an
  -- instance has declared which stream types are runs. One already corrected carries a hold (disposition_due_at), which the
  -- update below refuses: no policy picks a stream that has one, so whoever asks picked it before the correction.
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_run_stream_declarations d WHERE d.kind = 'Declared')
     OR EXISTS (SELECT 1 FROM __SCHEMA__._wh_correct_run_stream_types(ARRAY[p_stream_id], p_now)) THEN
    RETURN FALSE;
  END IF;

  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET state = 'Sealed',
      sealed_at = p_now,
      sealed_reason = p_reason
  WHERE l.stream_id = p_stream_id
    AND l.state = 'Active'
    AND l.sealed_at IS NULL
    AND l.disposition_due_at IS NULL
    AND l.last_version = p_last_version;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;


COMMENT ON FUNCTION __SCHEMA__.wh_seal_stream_if_unchanged(UUID, BIGINT, TEXT, TIMESTAMPTZ) IS
  'Seals an open stream under its append lock only when its newest version is still p_last_version (#1740). Returns whether '
  'it sealed. 911 (#2808): false while the stream waits for the replay of appends it was restored for. 1790 (#3359): false '
  'too for a run recorded as another type, which it corrects, and until an instance has declared its runs.';
