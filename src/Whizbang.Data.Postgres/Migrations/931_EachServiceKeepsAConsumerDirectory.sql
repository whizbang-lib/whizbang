-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 931_EachServiceKeepsAConsumerDirectory.sql
-- Date: 2026-12-06
-- Description: Addressed delivery's consumer directory (#2847, phase 1, dark): what each instance of this service keeps
--              at its receive boundary, the service's own set built from them, and the entries this service heard from
--              every service in the handshake on the addressed-delivery control topic.
--
--              1. wh_keep_sets: one row per distinct keep set (fingerprint, types, namespaces). Every instance of one
--                 release computes the same fingerprint, so they share one row.
--              2. wh_instance_keep_sets: each instance's keep set and protocol level, written when the instance starts
--                 and when a runtime registration changes what it keeps. Never on the heartbeat: the hot heartbeat
--                 UPSERT is not touched.
--              3. wh_service_keep_sets and wh_keep_set_members: the service's own set and its generation. A member any
--                 live instance keeps is stamped with the database clock at every rebuild; a member no live instance
--                 keeps leaves only after the dwell, so a rolling deploy followed by a rollback never shrinks the set.
--                 The generation moves when the set does, and only the rebuild that moved it reports the change (the
--                 row lock orders concurrent rebuilds), so one change is announced once. Integrity cleanup (#2060)
--                 reads the same members and their age.
--              4. wh_consumer_directory: per service and kind (consumed; authored is allowed and unused until #2059), the
--                 newest generation heard, its keep-set hash, and when it was last heard by this database's clock. An
--                 older generation never replaces a newer one; a repeat of the held generation only refreshes when it
--                 was heard. Silence removes nothing: only a retirement does.
--
--              Cost: a few small rows per service and instance. Writes happen at instance start, on a keep-set change,
--              and once per handshake message heard. Nothing here is on the claim, inbox, outbox or publish paths: the
--              publisher reads an in-memory copy.
--
--              Number 931: the next free number after the ones taken on develop (930) and in open pull requests.
--
-- Reversal: lossy (the down file drops the functions and the tables; the next start re-registers each instance's keep
--           set and the next handshake rebuilds the directory)
-- Dependencies: 316 (wh_live_instance_ids)
-- Objects: wh_keep_sets, wh_instance_keep_sets, wh_service_keep_sets, wh_keep_set_members, wh_consumer_directory,
--          wh_register_keep_set, wh_build_service_keep_set, wh_read_keep_set_members, wh_record_consumer_directory_entry,
--          wh_note_consumer_directory_heard, wh_load_consumer_directory, wh_retire_consumer_directory_entry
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

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_service_keep_sets (
  service_name TEXT PRIMARY KEY,
  generation BIGINT NOT NULL DEFAULT 0,
  fingerprint TEXT NOT NULL DEFAULT '',
  built_at TIMESTAMPTZ NULL
);

COMMENT ON TABLE __SCHEMA__.wh_service_keep_sets IS
  '931 (#2847): the generation and fingerprint of the service''s own set as last built.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_keep_set_members (
  service_name TEXT NOT NULL,
  kind TEXT NOT NULL CHECK (kind IN ('type', 'namespace')),
  name TEXT NOT NULL,
  last_kept_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (service_name, kind, name)
);

COMMENT ON TABLE __SCHEMA__.wh_keep_set_members IS
  '931 (#2847): the service''s own set; last_kept_at is the database clock at the last rebuild a live instance kept the member.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_consumer_directory (
  service_name TEXT NOT NULL,
  kind TEXT NOT NULL CHECK (kind IN ('consumed', 'authored')),
  generation BIGINT NOT NULL,
  keep_set_hash TEXT NOT NULL,
  protocol_level INTEGER NOT NULL,
  types TEXT[] NOT NULL,
  namespaces TEXT[] NOT NULL,
  complete BOOLEAN NOT NULL,
  last_heard_at TIMESTAMPTZ NOT NULL,
  PRIMARY KEY (service_name, kind)
);

COMMENT ON TABLE __SCHEMA__.wh_consumer_directory IS
  '931 (#2847): the newest set heard from each service, per kind (consumed; authored unused until #2059), with its hash; silence never removes a row.';

-- ---------------------------------------------------------------------------------------------
-- wh_register_keep_set: an instance records what it keeps, replacing what it kept before.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Build_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync</tests>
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
-- wh_build_service_keep_set: rebuilds the service's own set from its live instances (union), keeps a member no live
-- instance keeps until the dwell passes, moves the generation when the set changed (a service's first set is generation
-- 1; an empty set before any is no change), and returns the set, whether THIS call moved the generation, and when the
-- next pending shrink is due (NULL when none is pending). The row lock orders concurrent rebuilds.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Build_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Build_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs:TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_build_service_keep_set(
  p_service_name TEXT,
  p_dwell INTERVAL
) RETURNS TABLE (generation BIGINT, changed BOOLEAN, protocol_level INTEGER, types TEXT[], namespaces TEXT[], shrink_due_in INTERVAL)
LANGUAGE plpgsql
AS $$
DECLARE
  v_now TIMESTAMPTZ := now();
  v_generation BIGINT;
  v_fingerprint TEXT;
  v_types TEXT[];
  v_namespaces TEXT[];
  v_level INTEGER;
  v_new_fingerprint TEXT;
  v_changed BOOLEAN := FALSE;
  v_shrink_due_in INTERVAL;
BEGIN
  INSERT INTO __SCHEMA__.wh_service_keep_sets (service_name) VALUES (p_service_name)
  ON CONFLICT (service_name) DO NOTHING;

  -- One rebuild at a time per service: the row lock orders them, so exactly one sees each change.
  SELECT s.generation, s.fingerprint INTO v_generation, v_fingerprint
  FROM __SCHEMA__.wh_service_keep_sets s
  WHERE s.service_name = p_service_name
  FOR UPDATE;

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
  WHERE m.service_name = p_service_name AND m.last_kept_at < v_now AND m.last_kept_at <= v_now - p_dwell;

  SELECT
    coalesce(array_agg(m.name ORDER BY m.name COLLATE "C") FILTER (WHERE m.kind = 'type'), ARRAY[]::TEXT[]),
    coalesce(array_agg(m.name ORDER BY m.name COLLATE "C") FILTER (WHERE m.kind = 'namespace'), ARRAY[]::TEXT[]),
    min(m.last_kept_at) FILTER (WHERE m.last_kept_at < v_now) + p_dwell - v_now
  INTO v_types, v_namespaces, v_shrink_due_in
  FROM __SCHEMA__.wh_keep_set_members m
  WHERE m.service_name = p_service_name;

  SELECT coalesce(min(k.protocol_level), 0) INTO v_level
  FROM __SCHEMA__.wh_instance_keep_sets k
  WHERE k.service_name = p_service_name
    AND k.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  v_new_fingerprint := md5(array_to_string(v_types, E'\n') || E'\n--\n' || array_to_string(v_namespaces, E'\n'));
  IF v_new_fingerprint IS DISTINCT FROM v_fingerprint
     AND (cardinality(v_types) + cardinality(v_namespaces) > 0 OR v_generation > 0) THEN
    v_generation := v_generation + 1;
    v_changed := TRUE;
  END IF;

  UPDATE __SCHEMA__.wh_service_keep_sets s
  SET built_at = v_now, generation = v_generation,
      fingerprint = CASE WHEN v_changed THEN v_new_fingerprint ELSE s.fingerprint END
  WHERE s.service_name = p_service_name;

  -- Keep sets no instance holds any more are not kept.
  DELETE FROM __SCHEMA__.wh_keep_sets s
  WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_instance_keep_sets k WHERE k.fingerprint = s.fingerprint);

  RETURN QUERY SELECT v_generation, v_changed, v_level, v_types, v_namespaces, v_shrink_due_in;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_read_keep_set_members: the service's own set, with how long ago (database clock) a live instance kept each
-- member. Integrity cleanup (#2060) applies its own dwell to it.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#from-instances-to-one-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Build_TypeLeavesOnlyAfterDwell_OnTheDatabaseClockAsync</tests>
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
-- wh_record_consumer_directory_entry: stores a peer's set when none of that kind is held or the held generation is
-- older (TRUE); a repeat of the held generation refreshes last_heard_at only; an older one changes nothing (FALSE).
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#the-directory</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperConsumerDirectoryStoreTests.cs:TheStore_KeepsTheDirectory_OnTheDapperSchemaAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_consumer_directory_entry(
  p_service_name TEXT,
  p_kind TEXT,
  p_generation BIGINT,
  p_keep_set_hash TEXT,
  p_protocol_level INTEGER,
  p_types TEXT[],
  p_namespaces TEXT[],
  p_complete BOOLEAN
) RETURNS BOOLEAN
LANGUAGE plpgsql
AS $$
BEGIN
  INSERT INTO __SCHEMA__.wh_consumer_directory AS d
    (service_name, kind, generation, keep_set_hash, protocol_level, types, namespaces, complete, last_heard_at)
  VALUES (p_service_name, p_kind, p_generation, p_keep_set_hash, p_protocol_level, p_types, p_namespaces, p_complete, now())
  ON CONFLICT (service_name, kind) DO UPDATE
    SET generation = EXCLUDED.generation,
        keep_set_hash = EXCLUDED.keep_set_hash,
        protocol_level = EXCLUDED.protocol_level,
        types = EXCLUDED.types,
        namespaces = EXCLUDED.namespaces,
        complete = EXCLUDED.complete,
        last_heard_at = EXCLUDED.last_heard_at
    WHERE d.generation < EXCLUDED.generation;
  IF FOUND THEN
    RETURN TRUE;
  END IF;

  UPDATE __SCHEMA__.wh_consumer_directory d
  SET last_heard_at = now()
  WHERE d.service_name = p_service_name AND d.kind = p_kind AND d.generation = p_generation;
  RETURN FALSE;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_note_consumer_directory_heard: a peer was heard with a hash: refreshes when it was heard and the protocol level
-- agreed with it, and returns how the hash compares with the one held: 'unknown' (none held), 'matches', 'differs'.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#the-handshake</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:NoteHeard_ComparesTheHash_AndRefreshesHeardAndTheProtocolAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_note_consumer_directory_heard(
  p_service_name TEXT,
  p_kind TEXT,
  p_keep_set_hash TEXT,
  p_protocol_level INTEGER
) RETURNS TEXT
LANGUAGE plpgsql
AS $$
DECLARE
  v_held TEXT;
BEGIN
  UPDATE __SCHEMA__.wh_consumer_directory d
  SET last_heard_at = now(), protocol_level = p_protocol_level
  WHERE d.service_name = p_service_name AND d.kind = p_kind
  RETURNING d.keep_set_hash INTO v_held;
  IF NOT FOUND THEN
    RETURN 'unknown';
  END IF;
  RETURN CASE WHEN v_held = p_keep_set_hash THEN 'matches' ELSE 'differs' END;
END;
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_load_consumer_directory: every entry, with how long ago (database clock) it was last heard.
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#the-directory</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Directory_SurvivesRestart_WithoutAnyHandshakeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_load_consumer_directory()
RETURNS TABLE (
  service_name TEXT, kind TEXT, generation BIGINT, keep_set_hash TEXT, protocol_level INTEGER, types TEXT[], namespaces TEXT[],
  complete BOOLEAN, heard_ago INTERVAL)
LANGUAGE sql
STABLE
AS $$
  SELECT d.service_name, d.kind, d.generation, d.keep_set_hash, d.protocol_level, d.types, d.namespaces, d.complete,
         now() - d.last_heard_at
  FROM __SCHEMA__.wh_consumer_directory d
  ORDER BY d.service_name COLLATE "C", d.kind COLLATE "C";
$$;

-- ---------------------------------------------------------------------------------------------
-- wh_retire_consumer_directory_entry: a service gone for good is retired, every kind of its entry (D3, fleet-wide).
-- ---------------------------------------------------------------------------------------------
-- <docs>messaging/addressed-delivery#retiring-an-entry</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConsumerDirectorySqlTests.cs:Retire_RemovesEveryKindOfTheService_AndSilenceRemovesNothingAsync</tests>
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
