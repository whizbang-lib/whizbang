-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 931_EachServiceKeepsAConsumerDirectory.sql
-- Date: 2026-12-05
-- Description: Addressed delivery's consumer directory (#2847, phase 1, dark): what each instance of this service keeps
--              at its receive boundary, the service's fleet keep set built from them, and the entries this service heard
--              from every service on the control topic.
--
--              1. wh_keep_sets: one row per distinct keep set (fingerprint, types, namespaces). Every instance of one
--                 release computes the same fingerprint, so they share one row.
--              2. wh_instance_keep_sets: each instance's keep set and protocol level, written when the instance starts
--                 and when a runtime registration changes what it keeps. Never on the heartbeat: the hot heartbeat
--                 UPSERT is not touched.
--              3. wh_keep_set_advertisers and wh_keep_set_members: the service's advertisement window (one claim per
--                 interval, by row lock) and its fleet keep set. A member any live instance keeps is stamped with the
--                 database clock at every claim; a member no live instance keeps leaves only after the dwell, so a
--                 rolling deploy followed by a rollback never shrinks the entry. The generation moves when the set does.
--                 Integrity cleanup (#2060) reads the same members and their age.
--              4. wh_consumer_directory: the newest generation heard from each service, with when it was last heard by
--                 this database's clock. An older generation never replaces a newer one; a repeat of the held
--                 generation only refreshes when it was heard. Silence removes nothing: only an operator's retirement,
--                 or automatic retirement when a service opts into it.
--
--              Cost: a few small rows per service and instance. Writes happen at instance start, on a keep-set change,
--              once per advertisement window per service, and once per heard advertisement. Nothing here is on the
--              claim, inbox, outbox or publish paths: the publisher reads an in-memory copy.
--
--              Number 931: the next free number after the ones taken on develop (930) and in open pull requests.
--
-- Reversal: lossy (the down file drops the functions and the tables; the next start re-registers each instance's keep
--           set and the next advertisements rebuild the directory)
-- Dependencies: 316 (wh_live_instance_ids)
-- Objects: wh_keep_sets, wh_instance_keep_sets, wh_keep_set_advertisers, wh_keep_set_members, wh_consumer_directory,
--          wh_register_keep_set, wh_claim_keep_set_advertisement, wh_read_keep_set_members,
--          wh_record_consumer_directory_advertisement, wh_load_consumer_directory, wh_retire_consumer_directory_entry,
--          wh_retire_silent_consumer_directory_entries
-- Constants: none.

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_keep_sets (
  fingerprint TEXT PRIMARY KEY,
  types TEXT[] NOT NULL,
  namespaces TEXT[] NOT NULL,
  created_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

COMMENT ON TABLE __SCHEMA__.wh_keep_sets IS
  '931 (#2847): each distinct keep set (the payload types and namespaces a receive gate keeps), shared by the instances of one release.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_instance_keep_sets (
  instance_id UUID PRIMARY KEY,
  service_name TEXT NOT NULL,
  fingerprint TEXT NOT NULL REFERENCES __SCHEMA__.wh_keep_sets (fingerprint),
  protocol_level INTEGER NOT NULL,
  registered_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS idx_instance_keep_sets_service ON __SCHEMA__.wh_instance_keep_sets (service_name);

COMMENT ON TABLE __SCHEMA__.wh_instance_keep_sets IS
  '931 (#2847): what each instance keeps and the protocol level it speaks; written at start and on a change, never on the heartbeat.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_keep_set_advertisers (
  service_name TEXT PRIMARY KEY,
  generation BIGINT NOT NULL DEFAULT 0,
  fingerprint TEXT NOT NULL DEFAULT '',
  claimed_at TIMESTAMPTZ NULL
);

COMMENT ON TABLE __SCHEMA__.wh_keep_set_advertisers IS
  '931 (#2847): the service''s advertisement window and the generation and fingerprint of the entry it last built.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_keep_set_members (
  service_name TEXT NOT NULL,
  kind TEXT NOT NULL CHECK (kind IN ('type', 'namespace')),
  name TEXT NOT NULL,
  last_kept_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (service_name, kind, name)
);

COMMENT ON TABLE __SCHEMA__.wh_keep_set_members IS
  '931 (#2847): the service''s fleet keep set; last_kept_at is the database clock at the last claim a live instance kept the member.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_consumer_directory (
  service_name TEXT PRIMARY KEY,
  generation BIGINT NOT NULL,
  protocol_level INTEGER NOT NULL,
  types TEXT[] NOT NULL,
  namespaces TEXT[] NOT NULL,
  addressed_topics TEXT[] NOT NULL,
  applied JSONB NOT NULL,
  complete BOOLEAN NOT NULL,
  last_heard_at TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_consumer_directory IS
  '931 (#2847): the newest advertised entry heard from each service; silence never removes a row.';

-- ---------------------------------------------------------------------------------------------
-- wh_register_keep_set: an instance records what it keeps, replacing what it kept before.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Claim_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs:TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_register_keep_set(
  p_instance_id UUID,
  p_service_name TEXT,
  p_fingerprint TEXT,
  p_types TEXT[],
  p_namespaces TEXT[],
  p_protocol_level INTEGER
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_keep_sets (fingerprint, types, namespaces)
  VALUES (p_fingerprint, p_types, p_namespaces)
  ON CONFLICT (fingerprint) DO NOTHING;

  INSERT INTO __SCHEMA__.wh_instance_keep_sets (instance_id, service_name, fingerprint, protocol_level, registered_at)
  VALUES (p_instance_id, p_service_name, p_fingerprint, p_protocol_level, now())
  ON CONFLICT (instance_id) DO UPDATE
    SET service_name = EXCLUDED.service_name,
        fingerprint = EXCLUDED.fingerprint,
        protocol_level = EXCLUDED.protocol_level,
        registered_at = EXCLUDED.registered_at;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_claim_keep_set_advertisement: one claim per window per service. The winner rebuilds the fleet keep set from the
-- live instances (union), keeps a member no live instance keeps until the dwell passes, moves the generation when the
-- set changed, and returns the entry. A claim inside the window returns no row unless forced.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Claim_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Claim_OnePerInterval_UnlessForcedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Advertiser_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs:TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_claim_keep_set_advertisement(
  p_service_name TEXT,
  p_interval INTERVAL,
  p_dwell INTERVAL,
  p_force BOOLEAN
) RETURNS TABLE (generation BIGINT, protocol_level INTEGER, types TEXT[], namespaces TEXT[])
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := now();
  v_claimed_at TIMESTAMPTZ;
  v_generation BIGINT;
  v_fingerprint TEXT;
  v_types TEXT[];
  v_namespaces TEXT[];
  v_level INTEGER;
  v_new_fingerprint TEXT;
BEGIN
  INSERT INTO __SCHEMA__.wh_keep_set_advertisers (service_name) VALUES (p_service_name)
  ON CONFLICT (service_name) DO NOTHING;

  -- One claimer at a time: the row lock orders concurrent claims, so one wins each window.
  SELECT a.claimed_at, a.generation, a.fingerprint INTO v_claimed_at, v_generation, v_fingerprint
  FROM __SCHEMA__.wh_keep_set_advertisers a
  WHERE a.service_name = p_service_name
  FOR UPDATE;

  IF NOT p_force AND v_claimed_at IS NOT NULL AND v_claimed_at > v_now - p_interval THEN
    RETURN;
  END IF;

  -- Instances gone from the registry leave no keep set behind.
  DELETE FROM __SCHEMA__.wh_instance_keep_sets k
  WHERE k.service_name = p_service_name
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances i WHERE i.instance_id = k.instance_id);

  INSERT INTO __SCHEMA__.wh_keep_set_members (service_name, kind, name, last_kept_at)
  SELECT DISTINCT p_service_name, m.kind, m.name, v_now
  FROM __SCHEMA__.wh_instance_keep_sets k
  JOIN __SCHEMA__.wh_keep_sets s ON s.fingerprint = k.fingerprint
  CROSS JOIN LATERAL (
    SELECT 'type'::TEXT AS kind, t AS name FROM unnest(s.types) t
    UNION ALL
    SELECT 'namespace'::TEXT, n FROM unnest(s.namespaces) n
  ) m
  WHERE k.service_name = p_service_name
    AND k.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l)
  ON CONFLICT (service_name, kind, name) DO UPDATE SET last_kept_at = EXCLUDED.last_kept_at;

  DELETE FROM __SCHEMA__.wh_keep_set_members m
  WHERE m.service_name = p_service_name AND m.last_kept_at < v_now - p_dwell;

  SELECT
    coalesce(array_agg(m.name ORDER BY m.name COLLATE "C") FILTER (WHERE m.kind = 'type'), ARRAY[]::TEXT[]),
    coalesce(array_agg(m.name ORDER BY m.name COLLATE "C") FILTER (WHERE m.kind = 'namespace'), ARRAY[]::TEXT[])
  INTO v_types, v_namespaces
  FROM __SCHEMA__.wh_keep_set_members m
  WHERE m.service_name = p_service_name;

  SELECT coalesce(min(k.protocol_level), 0) INTO v_level
  FROM __SCHEMA__.wh_instance_keep_sets k
  WHERE k.service_name = p_service_name
    AND k.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  v_new_fingerprint := md5(array_to_string(v_types, E'\n') || E'\n--\n' || array_to_string(v_namespaces, E'\n'));
  IF v_new_fingerprint IS DISTINCT FROM v_fingerprint THEN
    v_generation := v_generation + 1;
  END IF;

  UPDATE __SCHEMA__.wh_keep_set_advertisers a
  SET claimed_at = v_now, generation = v_generation, fingerprint = v_new_fingerprint
  WHERE a.service_name = p_service_name;

  -- Keep sets no instance holds any more are not kept.
  DELETE FROM __SCHEMA__.wh_keep_sets s
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_instance_keep_sets k WHERE k.fingerprint = s.fingerprint);

  RETURN QUERY SELECT v_generation, v_level, v_types, v_namespaces;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_read_keep_set_members: the service's fleet keep set, with how long ago (database clock) a live instance kept each
-- member. Integrity cleanup (#2060) applies its own dwell to it.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Advertiser_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_read_keep_set_members(
  p_service_name TEXT
) RETURNS TABLE (kind TEXT, name TEXT, since_last_kept INTERVAL)
LANGUAGE sql
STABLE
AS $$
  SELECT m.kind, m.name, now() - m.last_kept_at
  FROM __SCHEMA__.wh_keep_set_members m
  WHERE m.service_name = p_service_name
  ORDER BY m.kind, m.name COLLATE "C";
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_record_consumer_directory_advertisement: stores a heard advertisement when its generation is newer than the one
-- held (TRUE); a repeat of the held generation refreshes last_heard_at only; an older one changes nothing (FALSE).
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#the-directory</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs:TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_consumer_directory_advertisement(
  p_service_name TEXT,
  p_generation BIGINT,
  p_protocol_level INTEGER,
  p_types TEXT[],
  p_namespaces TEXT[],
  p_addressed_topics TEXT[],
  p_applied JSONB,
  p_complete BOOLEAN
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_consumer_directory AS d
    (service_name, generation, protocol_level, types, namespaces, addressed_topics, applied, complete, last_heard_at)
  VALUES (p_service_name, p_generation, p_protocol_level, p_types, p_namespaces, p_addressed_topics, p_applied, p_complete, now())
  ON CONFLICT (service_name) DO UPDATE
    SET generation = EXCLUDED.generation,
        protocol_level = EXCLUDED.protocol_level,
        types = EXCLUDED.types,
        namespaces = EXCLUDED.namespaces,
        addressed_topics = EXCLUDED.addressed_topics,
        applied = EXCLUDED.applied,
        complete = EXCLUDED.complete,
        last_heard_at = EXCLUDED.last_heard_at
    WHERE d.generation < EXCLUDED.generation;
  IF FOUND THEN
    RETURN TRUE;
  END IF;

  UPDATE __SCHEMA__.wh_consumer_directory d
  SET last_heard_at = now()
  WHERE d.service_name = p_service_name AND d.generation = p_generation;
  RETURN FALSE;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_load_consumer_directory: every entry, with how long ago (database clock) it was last heard.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#the-directory</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Directory_SurvivesRestart_WithoutAnyAdvertisementAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_load_consumer_directory()
RETURNS TABLE (
  service_name TEXT, generation BIGINT, protocol_level INTEGER, types TEXT[], namespaces TEXT[], addressed_topics TEXT[],
  applied JSONB, complete BOOLEAN, heard_ago INTERVAL)
LANGUAGE sql
STABLE
AS $$
  SELECT d.service_name, d.generation, d.protocol_level, d.types, d.namespaces, d.addressed_topics, d.applied, d.complete,
         now() - d.last_heard_at
  FROM __SCHEMA__.wh_consumer_directory d
  ORDER BY d.service_name COLLATE "C";
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_retire_consumer_directory_entry: an operator retires a service gone for good (D3).
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#retiring-an-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Directory_AutomaticRetirement_RemovesOnlyEntriesSilentLongerThanTheLimitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_retire_consumer_directory_entry(
  p_service_name TEXT
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
BEGIN
  DELETE FROM __SCHEMA__.wh_consumer_directory d WHERE d.service_name = p_service_name;
  RETURN FOUND;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_retire_silent_consumer_directory_entries: automatic retirement, off by default (D3): removes every entry not heard
-- for p_silent_for and returns the services removed.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#retiring-an-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Directory_AutomaticRetirement_RemovesOnlyEntriesSilentLongerThanTheLimitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_retire_silent_consumer_directory_entries(
  p_silent_for INTERVAL
) RETURNS SETOF TEXT
LANGUAGE sql
AS $$
  DELETE FROM __SCHEMA__.wh_consumer_directory d
  WHERE d.last_heard_at < now() - p_silent_for
  RETURNING d.service_name;
$$;
