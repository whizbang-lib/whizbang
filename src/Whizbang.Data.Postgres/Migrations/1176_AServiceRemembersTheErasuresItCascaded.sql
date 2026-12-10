-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1176_AServiceRemembersTheErasuresItCascaded.sql
-- Date: 2026-12-09
-- Description: A service keeps its own cursor into the subject key store's erasure feed and an audit tombstone of each
--              erasure it cascaded (#2980).
--
--              Erasing a data subject destroys their keys in the shared key store, which appends the erasure to an
--              ordered feed. Every service follows the feed and clears what it holds itself: cached keys, projections
--              that hold a protected member in plaintext, hashed lookups, snapshots, ephemeral rows. A service that was
--              down resumes from its cursor when it starts, so nothing is lost when a notification is missed.
--
--              1. wh_subject_erasure_cursor (new): one row, the last feed sequence this service cascaded. The instance
--                 that cascades holds the row (FOR UPDATE SKIP LOCKED) in an open transaction, so exactly one instance
--                 cascades each erasure and the claim ends with its connection; the tombstone and the cursor's move
--                 commit in that transaction.
--              2. wh_subject_erasure_tombstones (new): one row per erasure cascaded, with no personal data: how many
--                 subjects the selector named (never which), the classes and purposes it named (labels), the counts of
--                 keys, subjects, streams, rebuilds, purged and redacted rows, cleared hashes and redacted snapshots, and the
--                 times. Kept: it is the service's record that the erasure reached it.
--
--              3. _wh_row_subject_ids (new): the subject ids a stored perspective document names under the given member
--                 names, as UUID[]; NULL when it names none.
--              4. wh_perspective_row_subject_ids (new): the trigger function that keeps a perspective row's subject_ids
--                 on every insert and every update of its data, whatever writes the row; each argument names where a
--                 subject id is stored, in the document (j:name) or in a column of its own (c:column, a physical field). The PerspectiveSubjectIds startup step adds the column, its
--                 GIN index and the trigger to each protected read model's table, so the read model is its own erasure
--                 locator: the cascade finds a subject's rows by it, whatever stream a row is keyed by.
--              5. wh_restore_archived_stream: 929's definition copied whole, with the delta: a restored event's
--                 subject_ids are taken back out of its metadata (ds, as 932 reads it on write), so the cascade
--                 reaches a restored stream.
--
--              Rolling deploys: new tables and functions; an earlier release neither reads nor writes them, and its
--              restore leaves subject_ids NULL as it always did.
--
--              Cost: the cursor is one row; a tombstone is written once per erasure.
--
-- Reversal: reversible (the down file drops both tables)
-- Dependencies: 929 (wh_restore_archived_stream, copied with the delta above), 932 (_wh_subject_ids, subject_ids)
-- Objects: wh_subject_erasure_cursor, wh_subject_erasure_tombstones, _wh_row_subject_ids, wh_perspective_row_subject_ids,
--          wh_restore_archived_stream
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_subject_erasure_cursor (
  id         BOOLEAN     NOT NULL PRIMARY KEY DEFAULT TRUE,
  sequence   BIGINT      NOT NULL DEFAULT 0,
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  CONSTRAINT ck_subject_erasure_cursor_single CHECK (id),
  CONSTRAINT ck_subject_erasure_cursor_sequence CHECK (sequence >= 0)
);

INSERT INTO __SCHEMA__.wh_subject_erasure_cursor (id, sequence) VALUES (TRUE, 0) ON CONFLICT (id) DO NOTHING;

COMMENT ON TABLE __SCHEMA__.wh_subject_erasure_cursor IS
'1176 (#2980): the last sequence of the subject key store''s erasure feed this service has cascaded; one row. The cascading instance holds it FOR UPDATE SKIP LOCKED in an open transaction, which commits the tombstone and the move together.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_subject_erasure_tombstones (
  sequence               BIGINT      NOT NULL PRIMARY KEY,
  selector_subject_count INTEGER,
  selector_classes       TEXT[],
  selector_purposes      TEXT[],
  keys_removed           INTEGER     NOT NULL,
  subjects_removed       INTEGER     NOT NULL,
  streams_located        INTEGER     NOT NULL,
  streams_rebuilt        INTEGER     NOT NULL,
  rows_purged            INTEGER     NOT NULL,
  rows_redacted          INTEGER     NOT NULL,
  hashes_cleared         INTEGER     NOT NULL,
  snapshots_redacted     INTEGER     NOT NULL,
  erased_at              TIMESTAMPTZ NOT NULL,
  cascaded_at            TIMESTAMPTZ NOT NULL
);

COMMENT ON TABLE __SCHEMA__.wh_subject_erasure_tombstones IS
'1176 (#2980): one audit row per erasure this service cascaded, keyed by its feed sequence. No personal data: the selector''s shape (a subject count, never the subjects; class and purpose labels), the counts of what the cascade did, and the times.';

-- ── _wh_row_subject_ids: new ──
-- <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs:ARowKeyedByAnotherStream_IsFoundByTheSubjectsItsModelNames_AndItsPlaintextIsGoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_row_subject_ids(p_data JSONB, p_names TEXT[])
RETURNS UUID[] AS $$
  SELECT NULLIF(ARRAY(
    SELECT DISTINCT (p_data ->> n)::uuid
    FROM unnest(p_names) AS n
    -- CASE, not AND: the cast runs only on a value shaped like a UUID.
    WHERE CASE WHEN (p_data ->> n) ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
      THEN (p_data ->> n)::uuid <> __EMPTY_UUID__::uuid ELSE FALSE END), ARRAY[]::UUID[]);
$$ LANGUAGE sql IMMUTABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__._wh_row_subject_ids(JSONB, TEXT[]) IS
  '1176 (#2980): the subject ids a stored perspective document names under the given member names, as UUID[]; NULL when it names none.';

-- ── wh_perspective_row_subject_ids: new ──
-- <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs:ARowKeyedByAnotherStream_IsFoundByTheSubjectsItsModelNames_AndItsPlaintextIsGoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_perspective_row_subject_ids()
RETURNS trigger AS $$
DECLARE
  v_row JSONB;
  v_values JSONB := '{}'::jsonb;
  v_source TEXT;
BEGIN
  -- Each argument says where a subject id is stored: 'j:' and its name in the document, or 'c:' and its column (a
  -- physical field kept out of the document). The row is turned to JSON only when a column is named.
  FOREACH v_source IN ARRAY TG_ARGV LOOP
    IF left(v_source, 2) = 'c:' THEN
      v_row := COALESCE(v_row, to_jsonb(NEW));
      v_values := v_values || jsonb_build_object(v_source, v_row -> substr(v_source, 3));
    ELSE
      v_values := v_values || jsonb_build_object(v_source, NEW.data -> substr(v_source, 3));
    END IF;
  END LOOP;
  NEW.subject_ids := __SCHEMA__._wh_row_subject_ids(v_values, TG_ARGV);
  RETURN NEW;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_perspective_row_subject_ids() IS
  '1176 (#2980): keeps a protected read model row''s subject_ids on every insert and update of its data; each argument is j:<name in the document> or c:<column> for a subject id kept in a column of its own. The read model''s own erasure locator.';

-- ── wh_restore_archived_stream: last word 929, copied whole; 1176: subject_ids from the metadata ──

-- <docs>resilience/stream-integrity#one-digest-fold</docs>
-- <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
-- <tests>tests/Whizbang.Data.Postgres.DataProtection.Integration.Tests/ErasureCascadeTests.cs:ARestoredArchivedStream_NamesItsSubjectsAgain_SoTheCascadeReachesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:ArchiveWhole_KeepsTheBucketCarried_AndARestoreTakesItBack_NothingBumpedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.cs:Restore_OfAStreamArchivedBeforeCutsCarried_FoldsItBackAsBeforeAsync</tests>
-- <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionCategorySqlTests.cs:ARestoredEvent_IsComparedLikeAHotOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_restore_archived_stream(p_stream_id UUID)
RETURNS TABLE(restore_status TEXT, events_restored BIGINT, origin_generation BIGINT) AS $$
DECLARE
  v_legacy BOOLEAN;   -- 460: restoring a stream archived before cuts carried
  v_generation BIGINT;
  v_ids UUID[];
  v_lanes UUID[];
  v_mins BIGINT[];
  v_maxs BIGINT[];
  v_i INTEGER;
  v_bytes BIGINT;
  v_hot_bytes BIGINT;
  v_type TEXT;
  v_tenant TEXT;
  v_first_at TIMESTAMPTZ;
  v_bucket TIMESTAMPTZ;
  v_last BIGINT;
  c_flag_ephemeral CONSTANT INTEGER := 8;
  c_flag_at_most_once CONSTANT INTEGER := 32;
  c_flags_off_the_ledger CONSTANT INTEGER := 24;  -- ephemeral (8) or a compaction origin (16): no ledger row (260)
BEGIN
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id) THEN
    -- 271 (#1738): a stream that is not archived any more (a concurrent restore put it back first) completes its restore
    -- request too, so a second restore of one stream ends the same way as the first. A tombstone whose archive was
    -- deleted is still Archived: nothing completes, and the caller reports the request Failed.
    IF NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = p_stream_id AND l.state = 'Archived') THEN
      PERFORM __SCHEMA__._wh_complete_archive_restore(p_stream_id);
    END IF;
    RETURN QUERY SELECT 'nothing_archived'::TEXT, 0::BIGINT, v_generation;
    RETURN;
  END IF;

  -- Two events at one version would break every reader of the stream: refuse and move nothing.
  IF EXISTS (
    SELECT 1
    FROM __SCHEMA__.wh_event_archive a
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = a.stream_id AND es.version = a.version AND es.event_id <> a.event_id
    WHERE a.stream_id = p_stream_id) THEN
    RETURN QUERY SELECT 'version_conflict'::TEXT, 0::BIGINT, v_generation;
    RETURN;
  END IF;

  -- Active again before the events go back. 266 (#1733): Sealed instead
  -- when the stream was sealed, so a restore never reopens a stream that ended.
  UPDATE __SCHEMA__.wh_stream_lifecycle l
  SET state = CASE WHEN l.state = 'Archived' THEN (CASE WHEN l.sealed_at IS NOT NULL THEN 'Sealed' ELSE 'Active' END)
                   ELSE l.state END,
      archive_locator = NULL
  WHERE l.stream_id = p_stream_id;

  -- Each event at its original version and position: a restored row with its commit sequence is not stamped again,
  -- so it is not read as new by anything that follows the lanes.
  WITH restored AS (
    INSERT INTO __SCHEMA__.wh_event_store
      (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, created_at,
       flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order, origin_stream_version, derivation_fingerprint,
       subject_ids)
    SELECT a.event_id, a.stream_id, a.aggregate_id, a.aggregate_type, a.event_type, a.scope, a.version,
           COALESCE(a.created_at, a.archived_at), COALESCE(a.flags, 0), a.commit_sequence, a.origin_service_id,
           a.origin_commit_sequence, COALESCE(a.insert_order, nextval('__SCHEMA__.wh_event_insert_order_seq')),
           a.origin_stream_version, a.derivation_fingerprint,
           -- 1176 (#2980): the subjects the event's metadata names (ds), as the write path stores them (932).
           __SCHEMA__._wh_subject_ids(a.metadata)
    FROM __SCHEMA__.wh_event_archive a
    WHERE a.stream_id = p_stream_id
    ORDER BY a.version
    ON CONFLICT DO NOTHING
    RETURNING event_id)
  SELECT COALESCE(array_agg(r.event_id), ARRAY[]::UUID[]) INTO v_ids FROM restored r;

  INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
  SELECT a.event_id, a.event_data, a.metadata
  FROM __SCHEMA__.wh_event_archive a
  WHERE a.stream_id = p_stream_id AND a.event_id = ANY(v_ids)
    AND a.event_data IS NOT NULL AND a.metadata IS NOT NULL
  ON CONFLICT DO NOTHING;

  -- 460 (#2363): the restored events are taken back out of what their archive carried, so every bucket's digest and every
  -- seal stays as it was. A stream archived before 460 carried nothing: its events fold back in, its covering epochs
  -- refold and the generation is bumped below, as before.
  v_legacy := NOT __SCHEMA__._wh_uncarry_restored(v_ids, NOW());
  IF v_legacy THEN
    -- Fold the restored rows back in with the chain's own predicates.
    PERFORM __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(es.scope ->> 't', '')),
      array_agg(es.event_type), array_agg(es.stream_id), array_agg(es.event_id), 'fold', NOW())
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids)
      AND __DIGEST_ELIGIBLE_V2__(es);

    SELECT array_agg(t.lane), array_agg(t.mn), array_agg(t.mx)
    INTO v_lanes, v_mins, v_maxs
    FROM (
      SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
             MIN(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mn,
             MAX(CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS mx
      FROM __SCHEMA__.wh_event_store es
      WHERE es.event_id = ANY(v_ids)
        AND __DIGEST_ELIGIBLE_V2__(es)
      GROUP BY 1
    ) t
    WHERE t.mn IS NOT NULL;

    IF v_lanes IS NOT NULL THEN
      FOR v_i IN 1 .. array_length(v_lanes, 1) LOOP
        PERFORM __SCHEMA__._wh_refold_epochs_covering(v_lanes[v_i], v_mins[v_i], v_maxs[v_i]);
      END LOOP;
    END IF;
  END IF;

  -- The parked cursors return as they were; a cursor a perspective has made since is kept.
  INSERT INTO __SCHEMA__.wh_perspective_cursors
  SELECT (jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, p.cursor_row)).*
  FROM __SCHEMA__.wh_event_archive_cursors p
  WHERE p.stream_id = p_stream_id
  ON CONFLICT DO NOTHING;

  DELETE FROM __SCHEMA__.wh_event_archive_cursors p WHERE p.stream_id = p_stream_id;
  -- 299 (#1739): the perspective rows the archive moved out of their tables come back with the events.
  PERFORM __SCHEMA__._wh_restore_archived_stream_rows(p_stream_id);
  DELETE FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id;

  IF v_legacy THEN
    PERFORM __SCHEMA__._wh_bump_origin_generation();
  END IF;
  SELECT (s.setting_value)::bigint INTO v_generation
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'integrity_origin_generation';

  -- The ledger row ends Active and counts the bytes that came back. A stream with no row gets one, by 260's rules.
  SELECT COALESCE(SUM(b.sz) FILTER (WHERE b.restored), 0), COALESCE(SUM(b.sz), 0) INTO v_bytes, v_hot_bytes
  FROM (
    SELECT es.event_id = ANY(v_ids) AS restored,
           COALESCE(pg_column_size(eb.event_data), 0) + COALESCE(pg_column_size(eb.metadata), 0) AS sz
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = p_stream_id AND COALESCE(es.flags, 0) & c_flags_off_the_ledger = 0
  ) b;
  SELECT es.aggregate_type, es.scope ->> 't', es.created_at INTO v_type, v_tenant, v_first_at
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY (COALESCE(es.flags, 0) & c_flags_off_the_ledger <> 0), es.version
  LIMIT 1;
  SELECT MAX(es.version), date_trunc('hour', MAX(es.created_at), 'UTC') INTO v_last, v_bucket
  FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id;

  INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
    (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes, state,
     archive_locator, origin_generation)
  VALUES (p_stream_id, v_type, v_tenant, v_first_at, v_bucket, v_last, v_hot_bytes, 'Active', NULL, v_generation)
  ON CONFLICT (stream_id) DO UPDATE SET
    state = CASE WHEN l.state = 'Archived' THEN (CASE WHEN l.sealed_at IS NOT NULL THEN 'Sealed' ELSE 'Active' END)
                 ELSE l.state END,
    last_version = GREATEST(l.last_version, EXCLUDED.last_version),
    last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
    approx_bytes = l.approx_bytes + v_bytes,

    archive_locator = NULL,
    origin_generation = EXCLUDED.origin_generation;

  -- 271 (#1738): whoever asked for this restore, the stream's restore request is Restored, its AwaitingRestore dead
  -- letters are due for the recovery worker, and its snapshots no longer read through an archive.
  PERFORM __SCHEMA__._wh_complete_archive_restore(p_stream_id);

  RETURN QUERY SELECT 'restored'::TEXT, cardinality(v_ids)::BIGINT, v_generation;
END;
$$ LANGUAGE plpgsql;
