-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2002_AMessageOfALaterVersionWaitsForTheBuildThatHasIt.sql
-- Date: 2027-01-01
-- Description: A message of a later version than the build that received it is released by the first build that has the
--              version (#3375).
--
--              A service that is not deployed yet can receive a message in a version it doesn't have. When it can't read it,
--              the message is held under a reason of its own (MessageFailureReason.WrittenByALaterVersion, 37). The replay after
--              a deploy (1540) offers a held row again once, to the next build, which need not be the one with the version.
--
--                wh_release_readable_dead_letters  new: releases every held row of p_reason whose message and version are
--                                 among p_keys and p_versions (one pair an entry: the latest version of the message this
--                                 build has), with its recovery attempts cleared and its due time staggered across
--                                 p_stagger_minutes, and returns how many. Which version a row needs is read from what is
--                                 stored with it: the contract (cv) in an inbox row's envelope, or in the event's own
--                                 metadata for a perspective's row. A contract without a key is that of the message's type
--                                 name. A row that an operator holds, or that says no version, is left.
--
--                wh_messages_waiting_for_a_version  new: how many held rows of p_reason wait, since when, and the message of the
--                                 oldest, for the health of the service. What an operator holds or gave up isn't counted.
--
--              Nothing loops: a row released is readable by its version, so a second failure is another reason's.
--
--              Cost: the release is called once per recovery worker start and the count once per recovery scan (every ten
--              minutes by default), never on a hot path. The held rows of the reason are found through
--              wh_dead_letters_reason_status_idx (failure_reason, recovery_status).
--
--              Rolling deploys: new functions, so an instance on an earlier release never calls them. That release has no rule
--              for reason 37 and recovers such a row under its Unknown rule.
--
-- Reversal: reversible (the down file drops the functions)
-- Dependencies: 050 (wh_dead_letters), 971 (held_by_operator), 2001 (the contract in a stored event's metadata)
-- Objects: wh_release_readable_dead_letters, wh_messages_waiting_for_a_version
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_release_readable_dead_letters');

-- wh_release_readable_dead_letters: new in 2002 (#3375).
-- <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaterVersionReleaseSqlTests.cs:AHeldRow_IsReleased_OnceABuildHasItsVersionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaterVersionReleaseSqlTests.cs:ARowOutlivesEveryBuildThatCanNotReadItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaterVersionReleaseSqlTests.cs:ARowThatDoesNotWaitForAVersion_IsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_release_readable_dead_letters(
  p_current_generation TEXT,
  p_reason INTEGER,
  p_keys TEXT[],
  p_versions INTEGER[],
  p_stagger_minutes INTEGER DEFAULT 0
) RETURNS INTEGER AS $$
DECLARE
  v_count INTEGER;
BEGIN
  WITH held AS (
    SELECT dl.dead_letter_id,
           CASE WHEN dl.source_table = 'wh_perspective_events' THEN es.event_type ELSE dl.message_type END AS message_type,
           CASE WHEN dl.source_table = 'wh_perspective_events' THEN eb.metadata -> 'cv'
                ELSE dl.envelope -> 'event_data' -> 'cv' END AS contract
    FROM __SCHEMA__.wh_dead_letters dl
    LEFT JOIN __SCHEMA__.wh_event_store es
      ON dl.source_table = 'wh_perspective_events' AND es.event_id = (dl.envelope ->> 'event_id')::uuid
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE dl.failure_reason = p_reason
      AND dl.recovery_status = 2  -- HoldForReview
      AND dl.recovered_at IS NULL
      AND dl.operator_disposition NOT IN (2, 3)  -- HoldIndefinitely, MarkPermanentlyFailed
      AND NOT dl.held_by_operator
  ),
  readable AS (
    SELECT h.dead_letter_id
    FROM held h
    JOIN unnest(p_keys, p_versions) AS has(key, version)
      ON has.key = COALESCE(h.contract ->> 'k', split_part(__SCHEMA__.normalize_event_type(h.message_type), ',', 1))
    -- As text, so a version that is no number leaves its row held rather than failing every other's release.
    WHERE h.contract ->> 'v' ~ '^[0-9]{1,9}$'
      AND has.version >= (CASE WHEN h.contract ->> 'v' ~ '^[0-9]{1,9}$' THEN h.contract ->> 'v' END)::INTEGER
  )
  UPDATE __SCHEMA__.wh_dead_letters dl
  SET recovery_status = 0,  -- Pending
      recovery_attempts = 0,
      next_recovery_at = NOW() + (random() * make_interval(mins => GREATEST(p_stagger_minutes, 0))),
      retried_on_generations = array_append(dl.retried_on_generations, p_current_generation)
  FROM readable r
  WHERE dl.dead_letter_id = r.dead_letter_id;
  GET DIAGNOSTICS v_count = ROW_COUNT;
  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_release_readable_dead_letters(TEXT, INTEGER, TEXT[], INTEGER[], INTEGER) IS
  'Releases held dead letters that waited for a version of their message this build has (2002, #3375): each held row of '
  'p_reason whose stored contract (cv) names a message in p_keys at no later a version than its entry in p_versions, '
  'attempts cleared and due time staggered. Operator holds are never touched. Returns the rows released. Called on '
  'recovery worker startup beside wh_replay_held_dead_letters_for_generation.';

SELECT __SCHEMA__.drop_all_overloads('wh_messages_waiting_for_a_version');

-- wh_messages_waiting_for_a_version: new in 2002 (#3375).
-- <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaterVersionReleaseSqlTests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_messages_waiting_for_a_version(
  p_reason INTEGER
) RETURNS TABLE (waiting BIGINT, oldest TIMESTAMPTZ, oldest_message TEXT) AS $$
BEGIN
  RETURN QUERY
  WITH held AS (
    SELECT dl.dead_lettered_at, dl.dead_letter_id, dl.source_table, dl.message_type, dl.envelope
    FROM __SCHEMA__.wh_dead_letters dl
    WHERE dl.failure_reason = p_reason
      AND dl.recovery_status = 2  -- HoldForReview
      AND dl.recovered_at IS NULL
      AND dl.operator_disposition NOT IN (2, 3)  -- HoldIndefinitely, MarkPermanentlyFailed
      AND NOT dl.held_by_operator
  ),
  first AS (
    SELECT h.* FROM held h ORDER BY h.dead_lettered_at, h.dead_letter_id LIMIT 1
  )
  SELECT (SELECT count(*) FROM held), f.dead_lettered_at, COALESCE(es.event_type, f.message_type)::TEXT
  FROM first f
  -- A perspective's row names only its event.
  LEFT JOIN __SCHEMA__.wh_event_store es
    ON f.source_table = 'wh_perspective_events' AND es.event_id = (f.envelope ->> 'event_id')::uuid;
END;
$$ LANGUAGE plpgsql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_messages_waiting_for_a_version(INTEGER) IS
  'The held dead letters of p_reason that wait for a version of their message (2002, #3375): how many, since when, and the '
  'message of the oldest. No row when none waits. What an operator holds or gave up is not counted.';
