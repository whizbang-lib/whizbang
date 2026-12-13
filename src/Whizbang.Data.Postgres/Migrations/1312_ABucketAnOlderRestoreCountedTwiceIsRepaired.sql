-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1312_ABucketAnOlderRestoreCountedTwiceIsRepaired.sql
-- Date: 2026-12-12
-- Description: A digest bucket that a restore on a release before 1255 counted twice is found on upgrade and repaired in
--              the background, bounded, from the stream's own events (#3072).
--
--              Before 1255 a restore of a stream whose carried detail had rolled off judged the bucket short and took
--              the legacy path: it folded the restored events into the bucket a second time (their hashes cancel, their
--              count doubles), left them in their epochs' removed rows and refolded those epochs, so each event counted
--              twice in the bucket and in its sealed epoch. 1255 stops new damage and repairs none, and nothing else
--              heals it: the heal leaves a bucket whose detail rolled off alone (460), a per-stream surplus is never
--              repaired, and a redelivery cannot take a count away. A consumer holding such buckets never seals past
--              their epoch.
--
--                wh_doubled_digest_buckets      (new) the buckets found, one row each; a row the repair refused keeps
--                                               its reason for the report and is not taken again
--                _wh_stream_is_wholly_live      the candidate's stream: its lifecycle Active, nothing of it in the
--                                               archive or the archived-position index, its lowest version 1
--                wh_mark_doubled_digest_buckets the detection: the next p_limit streams after its cursor, in stream id
--                                               order; a bucket whose carried detail rolled off, on a wholly live
--                                               stream, whose stored digest is not its events' fold, is marked. Bounded
--                                               per call; this migration runs one call, and the maintenance step
--                                               continues from the cursor until the walk is recorded as done
--                wh_repair_doubled_digest_buckets the repair: at most p_limit marked buckets per call, each under its
--                                               stream's append lock. It recomputes the bucket from the stream's events
--                                               and verifies before it writes: the stored digest must be exactly the
--                                               fresh fold with the stream's oldest k events (by arrival, else by
--                                               version) folded in again (k the surplus count), and each of their epochs' removed rows must still hold
--                                               them. Then the bucket becomes the fresh fold, the events leave their
--                                               epochs' removed rows, and each sealed epoch they sit in is refolded. Any
--                                               other difference is never written: the row stays, refused, with its
--                                               reason
--                wh_doubled_digest_bucket_counts the gauge's reading: pending and refused rows, and whether the walk is
--                                               done
--
--              Cost: the detection walks stream ids through idx_stream_digests_stream (301) and reads each candidate
--              stream's events by idx_event_store_stream; a stream with no rolled-off bucket costs its index probe. The
--              repair reads one stream's events per bucket. Neither runs on the emit, claim, inbox or apply path.
--
--              Rolling deploys: the functions are new and only the maintenance step of this release calls them; an
--              instance of an older release neither marks nor repairs, and a repair takes the same append lock every
--              digest writer takes.
--
--              Number 1312: 1308 to 1329 are integrity round 11's.
--
-- Reversal: reversible (the down file drops the functions, the table and the walk's settings; repaired buckets stay
--           repaired, which is what their events fold to)
-- Dependencies: 460 (the carried columns, wh_digest_epoch_removed, _wh_epoch_width), 461 (_wh_fold_stream_digests),
--               592 (_wh_refold_epoch_if_drifted),
--               800 (wh_archive_manifest), 1255 (the fixed restore)
-- Objects: wh_doubled_digest_buckets, _wh_stream_is_wholly_live, wh_mark_doubled_digest_buckets,
--          wh_repair_doubled_digest_buckets, wh_doubled_digest_bucket_counts; wh_settings rows
--          doubled_digest_scan_version and doubled_digest_scan_cursor
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_doubled_digest_buckets (
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  stream_id         UUID        NOT NULL,
  marked_at         TIMESTAMPTZ NOT NULL,
  refused_reason    TEXT        NULL,      -- NULL = waiting for the repair
  refused_at        TIMESTAMPTZ NULL,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, stream_id)
);

COMMENT ON TABLE __SCHEMA__.wh_doubled_digest_buckets IS
  '1312 (#3072): digest buckets found to differ from their events'' fold on a wholly live stream whose carried detail rolled off, as a restore before 1255 left them. A row waits for the background repair, which deletes it once the bucket is its events'' fold, or keeps it refused with its reason.';

INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
VALUES ('doubled_digest_scan_version', '0', 'integer',
        'Gates the walk that marks digest buckets a restore before 1255 counted twice (#3072). 0 = to do, 1 = done.',
        NOW(), 'migration:1312_ABucketAnOlderRestoreCountedTwiceIsRepaired'),
       ('doubled_digest_scan_cursor', __EMPTY_UUID__, 'string',
        'The last stream id the doubled-bucket walk committed; the next call starts after it (#3072, migration 1312).',
        NOW(), 'migration:1312_ABucketAnOlderRestoreCountedTwiceIsRepaired')
ON CONFLICT (setting_key) DO NOTHING;

SELECT __SCHEMA__.drop_all_overloads('_wh_stream_is_wholly_live');

-- ── _wh_stream_is_wholly_live: every event of the stream is in the store ──
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBuckets.cs:AWhollyLiveStream_WhoseRolledOffBucketCountsTwice_IsMarkedByTheUpgradeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_stream_is_wholly_live(p_stream_id UUID)
RETURNS BOOLEAN AS $$
  SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = p_stream_id AND l.state = 'Active')
     AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = p_stream_id)
     AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = p_stream_id)
     AND (SELECT MIN(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = p_stream_id) = 1;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_stream_is_wholly_live(UUID) IS
  '1312 (#3072): whether every event of the stream is in the store: its lifecycle Active, nothing of it in the archive or the archived-position index (its manifest), its lowest version 1.';

SELECT __SCHEMA__.drop_all_overloads('wh_mark_doubled_digest_buckets');

-- ── wh_mark_doubled_digest_buckets: the bounded detection ──
-- Returns visited = the streams the call walked (0 when nothing is left; a slice shorter than p_limit or an empty one
-- records the walk as done; -1 when another caller holds the cursor) and marked = the buckets it marked.
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBuckets.cs:AWhollyLiveStream_WhoseRolledOffBucketCountsTwice_IsMarkedByTheUpgradeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBuckets.cs:TheDetection_WalksABoundedSliceOfStreamsPerCall_AndResumesFromItsCursorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_mark_doubled_digest_buckets(p_limit INTEGER)
RETURNS TABLE(visited INTEGER, marked INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_version_key CONSTANT TEXT := 'doubled_digest_scan_version';
  c_cursor_key CONSTANT TEXT := 'doubled_digest_scan_cursor';
  v_cursor_text TEXT;
  v_streams UUID[];
  v_marked INTEGER;
BEGIN
  IF COALESCE((SELECT s.setting_value::INTEGER FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_version_key), 0) >= 1 THEN
    RETURN QUERY SELECT 0, 0;
    RETURN;
  END IF;

  -- One caller walks the cursor at a time; one that finds it held returns at once.
  SELECT s.setting_value INTO v_cursor_text
  FROM __SCHEMA__.wh_settings s
  WHERE s.setting_key = c_cursor_key
  FOR UPDATE SKIP LOCKED;
  IF NOT FOUND THEN
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key) THEN
      RETURN QUERY SELECT -1, 0;
      RETURN;
    END IF;
    -- The cursor row is gone (an operator removed it): start again, which is safe because a mark is idempotent.
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_cursor_key, __EMPTY_UUID__, 'string',
            'The last stream id the doubled-bucket walk committed; the next call starts after it (#3072, migration 1312).',
            NOW(), 'wh_mark_doubled_digest_buckets')
    ON CONFLICT (setting_key) DO NOTHING;
    SELECT s.setting_value INTO v_cursor_text
    FROM __SCHEMA__.wh_settings s
    WHERE s.setting_key = c_cursor_key
    FOR UPDATE SKIP LOCKED;
    IF NOT FOUND THEN
      RETURN QUERY SELECT -1, 0;
      RETURN;
    END IF;
  END IF;

  WITH RECURSIVE walk AS (
    (SELECT d.stream_id
     FROM __SCHEMA__.wh_stream_digests d
     WHERE d.stream_id > v_cursor_text::UUID
     ORDER BY d.stream_id
     LIMIT 1)
    UNION ALL
    SELECT (SELECT d.stream_id
            FROM __SCHEMA__.wh_stream_digests d
            WHERE d.stream_id > w.stream_id
            ORDER BY d.stream_id
            LIMIT 1)
    FROM walk w
    WHERE w.stream_id IS NOT NULL
  )
  SELECT array_agg(b.stream_id ORDER BY b.stream_id) INTO v_streams
  FROM (SELECT w.stream_id FROM walk w WHERE w.stream_id IS NOT NULL LIMIT GREATEST(p_limit, 1)) b;

  IF v_streams IS NULL THEN
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_version_key, '1', 'integer',
            'Gates the walk that marks digest buckets a restore before 1255 counted twice (#3072). 0 = to do, 1 = done.',
            NOW(), 'wh_mark_doubled_digest_buckets')
    ON CONFLICT (setting_key) DO UPDATE
    SET setting_value = '1', updated_at = NOW(), updated_by = 'wh_mark_doubled_digest_buckets';
    RETURN QUERY SELECT 0, 0;
    RETURN;
  END IF;

  WITH candidates AS (
    SELECT d.origin_service_id AS o, d.scope_tenant AS t, d.event_type AS ty, d.stream_id AS s,
           d.digest_lo, d.digest_hi, d.event_count
    FROM __SCHEMA__.wh_stream_digests d
    WHERE d.stream_id = ANY(v_streams)
      AND d.carried_lo IS NULL AND d.carried_at IS NOT NULL
      AND __SCHEMA__._wh_stream_is_wholly_live(d.stream_id)
  ),
  fresh AS (
    SELECT COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS o, COALESCE(es.scope ->> 't', '') AS t,
           CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END AS ty,
           es.stream_id AS s,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1)) AS hi,
           COUNT(*)::int AS n
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id IN (SELECT c.s FROM candidates c)
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
    GROUP BY 1, 2, 3, 4
  ),
  marks AS (
    INSERT INTO __SCHEMA__.wh_doubled_digest_buckets (origin_service_id, scope_tenant, event_type, stream_id, marked_at)
    SELECT c.o, c.t, c.ty, c.s, NOW()
    FROM candidates c
    LEFT JOIN fresh f ON f.o = c.o AND f.t = c.t AND f.ty = c.ty AND f.s = c.s
    WHERE c.digest_lo <> COALESCE(f.lo, 0) OR c.digest_hi <> COALESCE(f.hi, 0) OR c.event_count <> COALESCE(f.n, 0)
    ORDER BY 1, 2, 3, 4
    ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO NOTHING
    RETURNING 1
  )
  SELECT COUNT(*)::int INTO v_marked FROM marks;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = v_streams[cardinality(v_streams)]::text, updated_at = NOW(), updated_by = 'wh_mark_doubled_digest_buckets'
  WHERE setting_key = c_cursor_key;

  -- A slice shorter than asked reached the end of the walk: recorded as done now, not one call later.
  IF cardinality(v_streams) < GREATEST(p_limit, 1) THEN
    UPDATE __SCHEMA__.wh_settings
    SET setting_value = '1', updated_at = NOW(), updated_by = 'wh_mark_doubled_digest_buckets'
    WHERE setting_key = c_version_key;
  END IF;

  RETURN QUERY SELECT cardinality(v_streams), v_marked;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_mark_doubled_digest_buckets(INTEGER) IS
  '1312 (#3072): one bounded slice of the walk that marks digest buckets a restore before 1255 counted twice: the next p_limit streams after the cursor; a rolled-off bucket on a wholly live stream whose stored digest is not its events'' fold is marked in wh_doubled_digest_buckets. Returns visited (0 when done, -1 when another caller holds the cursor) and marked.';

SELECT __SCHEMA__.drop_all_overloads('wh_repair_doubled_digest_buckets');

-- ── wh_repair_doubled_digest_buckets: the bounded, verified repair ──
-- One row per bucket it took: outcome repaired (written), already-true or gone (the row is deleted, nothing written), or
-- a refusal kept on the row: not-wholly-live, unrecognized (the difference is not the double fold of the stream's
-- oldest events), unpositioned (one of them has no position to name its epoch) or removed-short (an epoch's removed row
-- no longer holds them).
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBuckets.cs:AMarkedBucket_IsRecomputedFromTheStreamsEvents_AndVerifiedBeforeItIsWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBuckets.cs:TheRepair_RewritesAtMostItsCapPerCycleAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_repair_doubled_digest_buckets(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(outcome TEXT, origin_service_id UUID, scope_tenant TEXT, event_type TEXT, stream_id UUID,
              stored_lo BIGINT, stored_hi BIGINT, stored_count INTEGER,
              repaired_lo BIGINT, repaired_hi BIGINT, repaired_count INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_o UUID[];
  v_t TEXT[];
  v_ty TEXT[];
  v_s UUID[];
  v_i INTEGER;
  v_bucket RECORD;
  v_fresh RECORD;
  v_prefix RECORD;
  v_outcome TEXT;
  v_surplus INTEGER;
  v_slots UUID[];     -- the bucket's events counted once (a superseding key as its slot), oldest first
  v_lanes UUID[];
  v_pos BIGINT[];
  v_order INTEGER;    -- 1: arrival (insert) order, 2: version order
BEGIN
  -- The marks this call takes, held so a concurrent call takes others; then their streams' append locks, in stream id
  -- order (the emit chain's order), so no fold is in flight while a bucket is recomputed.
  SELECT array_agg(m.origin_service_id ORDER BY m.stream_id, m.origin_service_id, m.scope_tenant, m.event_type),
         array_agg(m.scope_tenant ORDER BY m.stream_id, m.origin_service_id, m.scope_tenant, m.event_type),
         array_agg(m.event_type ORDER BY m.stream_id, m.origin_service_id, m.scope_tenant, m.event_type),
         array_agg(m.stream_id ORDER BY m.stream_id, m.origin_service_id, m.scope_tenant, m.event_type)
    INTO v_o, v_t, v_ty, v_s
  FROM (
    SELECT w.origin_service_id, w.scope_tenant, w.event_type, w.stream_id
    FROM __SCHEMA__.wh_doubled_digest_buckets w
    WHERE w.refused_reason IS NULL
    ORDER BY w.marked_at, w.origin_service_id, w.scope_tenant, w.event_type, w.stream_id
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE SKIP LOCKED
  ) m;
  IF v_s IS NULL THEN
    RETURN;
  END IF;

  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || l.s::text))
  FROM (SELECT DISTINCT u.s FROM unnest(v_s) AS u(s) ORDER BY u.s) AS l;

  FOR v_i IN 1 .. cardinality(v_s) LOOP
    v_outcome := NULL;
    SELECT d.digest_lo, d.digest_hi, d.event_count, d.id_lo, d.id_hi, d.carried_lo, d.carried_at INTO v_bucket
    FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = v_o[v_i] AND d.scope_tenant = v_t[v_i] AND d.event_type = v_ty[v_i] AND d.stream_id = v_s[v_i]
    FOR UPDATE;
    IF NOT FOUND THEN
      v_outcome := 'gone';
    ELSIF v_bucket.carried_lo IS NOT NULL OR v_bucket.carried_at IS NULL OR NOT __SCHEMA__._wh_stream_is_wholly_live(v_s[v_i]) THEN
      v_outcome := 'not-wholly-live';
    END IF;

    IF v_outcome IS NULL THEN
      -- The doubled events are the ones the legacy restore folded in again: every event the stream held when it was
      -- archived. They are the oldest in arrival order (a restore keeps each event's insert order, and an event a repair
      -- delivered after the restore arrives later), or, for a prefix archive, the oldest by version. Each order is tried,
      -- arrival first; the verification below decides, and only an exact match is ever written.
      FOR v_order IN 1 .. 2 LOOP
        SELECT COALESCE(array_agg(e.slot ORDER BY e.k, e.version), ARRAY[]::UUID[]),
               COALESCE(array_agg(e.lane ORDER BY e.k, e.version), ARRAY[]::UUID[]),
               COALESCE(array_agg(e.pos ORDER BY e.k, e.version), ARRAY[]::BIGINT[])
          INTO v_slots, v_lanes, v_pos
        FROM (
          SELECT es.version, CASE WHEN v_order = 1 THEN es.insert_order ELSE es.version::bigint END AS k,
                 CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END AS slot,
                 COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) AS lane,
                 COALESCE(es.supersede_slot_at, CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) AS pos
          FROM __SCHEMA__.wh_event_store es
          WHERE es.stream_id = v_s[v_i]
            AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = v_o[v_i]
            AND COALESCE(es.scope ->> 't', '') = v_t[v_i]
            AND CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END = v_ty[v_i]
            AND __DIGEST_ELIGIBLE_V2__(es)
            AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
        ) e;

        SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 0)), 0) AS lo,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 1)), 0) AS hi,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 2)), 0) AS ilo,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 3)), 0) AS ihi,
               COUNT(*)::int AS n
          INTO v_fresh
        FROM unnest(v_slots) AS u(slot);

        v_surplus := v_bucket.event_count - v_fresh.n;
        IF v_bucket.digest_lo = v_fresh.lo AND v_bucket.digest_hi = v_fresh.hi AND v_surplus = 0 THEN
          v_outcome := 'already-true';
          EXIT;
        ELSIF v_surplus <= 0 OR v_surplus > v_fresh.n THEN
          v_outcome := 'unrecognized';
          EXIT;
        END IF;
        -- The verification: the stored digest is the fresh fold with those v_surplus events folded in once more, in
        -- every lane it holds. Nothing else is written.
        SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 0)), 0) AS lo,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 1)), 0) AS hi,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 2)), 0) AS ilo,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 3)), 0) AS ihi,
               COALESCE(bool_or(u.pos IS NULL), false) AS unpositioned
          INTO v_prefix
        FROM unnest(v_slots[1:v_surplus], v_pos[1:v_surplus]) AS u(slot, pos);
        IF v_bucket.digest_lo = v_fresh.lo # v_prefix.lo AND v_bucket.digest_hi = v_fresh.hi # v_prefix.hi
           AND (v_bucket.id_lo IS NULL OR v_bucket.id_lo = v_fresh.ilo # v_prefix.ilo)
           AND (v_bucket.id_hi IS NULL OR v_bucket.id_hi = v_fresh.ihi # v_prefix.ihi) THEN
          v_outcome := NULL;
          EXIT;
        END IF;
        v_outcome := 'unrecognized';
      END LOOP;

      -- Nested, not joined with AND: a record never assigned (no candidate order reached the verification) cannot be
      -- read at all.
      IF v_outcome IS NOT NULL THEN
        NULL;
      ELSIF v_prefix.unpositioned THEN
        v_outcome := 'unpositioned';
      ELSIF EXISTS (
        SELECT 1
        FROM (
          SELECT u.pos / __SCHEMA__._wh_epoch_width(u.lane) AS epoch, COUNT(*)::int AS n
          FROM unnest(v_lanes[1:v_surplus], v_pos[1:v_surplus]) AS u(lane, pos)
          GROUP BY 1
        ) x
        LEFT JOIN __SCHEMA__.wh_digest_epoch_removed r
          ON r.origin_service_id = v_o[v_i] AND r.scope_tenant = v_t[v_i] AND r.event_type = v_ty[v_i]
         AND r.epoch_id = x.epoch
        WHERE r.removed_count IS NULL OR r.removed_count < x.n) THEN
        v_outcome := 'removed-short';
      END IF;
    END IF;

    IF v_outcome IS NULL THEN
      -- The events folded in a second time are folded out once, through the shared fold (#2106): the bucket becomes the
      -- fresh fold just verified. Their ids are already their slots, so the fold takes them as they are.
      PERFORM __SCHEMA__._wh_fold_stream_digests(
        array_fill(v_o[v_i], ARRAY[v_surplus]), array_fill(v_t[v_i], ARRAY[v_surplus]),
        array_fill(v_ty[v_i], ARRAY[v_surplus]), array_fill(v_s[v_i], ARRAY[v_surplus]),
        v_slots[1:v_surplus], 'unfold', p_now, TRUE);

      -- The events are live, so their epochs no longer count them as removed; each sealed epoch they sit in is refolded.
      UPDATE __SCHEMA__.wh_digest_epoch_removed r
      SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
          updated_at = p_now
      FROM (
        SELECT u.pos / __SCHEMA__._wh_epoch_width(u.lane) AS epoch,
               bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(u.slot, 1)) AS hi,
               COUNT(*)::int AS n
        FROM unnest(v_slots[1:v_surplus], v_lanes[1:v_surplus], v_pos[1:v_surplus]) AS u(slot, lane, pos)
        GROUP BY 1
      ) x
      WHERE r.origin_service_id = v_o[v_i] AND r.scope_tenant = v_t[v_i] AND r.event_type = v_ty[v_i]
        AND r.epoch_id = x.epoch;

      DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = v_o[v_i] AND r.scope_tenant = v_t[v_i] AND r.event_type = v_ty[v_i]
        AND r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

      PERFORM __SCHEMA__._wh_refold_epoch_if_drifted(v_o[v_i], x.epoch, f.epoch_width, p_now)
      FROM (
        SELECT DISTINCT u.pos / __SCHEMA__._wh_epoch_width(u.lane) AS epoch
        FROM unnest(v_lanes[1:v_surplus], v_pos[1:v_surplus]) AS u(lane, pos)
      ) x
      JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = v_o[v_i]
      WHERE x.epoch <= f.closed_through_epoch
      ORDER BY x.epoch;

      v_outcome := 'repaired';
    END IF;

    IF v_outcome IN ('repaired', 'already-true', 'gone') THEN
      DELETE FROM __SCHEMA__.wh_doubled_digest_buckets m
      WHERE m.origin_service_id = v_o[v_i] AND m.scope_tenant = v_t[v_i] AND m.event_type = v_ty[v_i]
        AND m.stream_id = v_s[v_i];
    ELSE
      UPDATE __SCHEMA__.wh_doubled_digest_buckets m
      SET refused_reason = v_outcome, refused_at = p_now
      WHERE m.origin_service_id = v_o[v_i] AND m.scope_tenant = v_t[v_i] AND m.event_type = v_ty[v_i]
        AND m.stream_id = v_s[v_i];
    END IF;

    -- The stored values (0 for a bucket gone), and the repaired ones (0 unless it was repaired).
    RETURN QUERY SELECT v_outcome, v_o[v_i], v_t[v_i], v_ty[v_i], v_s[v_i],
                        COALESCE(v_bucket.digest_lo, 0), COALESCE(v_bucket.digest_hi, 0), COALESCE(v_bucket.event_count, 0),
                        CASE WHEN v_outcome = 'repaired' THEN v_fresh.lo ELSE 0 END,
                        CASE WHEN v_outcome = 'repaired' THEN v_fresh.hi ELSE 0 END,
                        CASE WHEN v_outcome = 'repaired' THEN v_fresh.n ELSE 0 END;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_repair_doubled_digest_buckets(INTEGER, TIMESTAMPTZ) IS
  '1312 (#3072): repairs at most p_limit buckets wh_doubled_digest_buckets marked, each under its stream''s append lock. Writes only a bucket whose stored digest is exactly its events'' fold with the stream''s oldest surplus events folded in again, and whose epochs'' removed rows still hold them: the bucket becomes its events'' fold, the events leave the removed rows and the sealed epochs they sit in are refolded. Any other difference is refused and kept with its reason. One row per bucket taken, with the stored and repaired values.';

SELECT __SCHEMA__.drop_all_overloads('wh_doubled_digest_bucket_counts');

-- ── wh_doubled_digest_bucket_counts: the gauge's reading ──
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs:TheStep_RepairsMarkedBuckets_ReportsEachAndGaugesWhatIsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_doubled_digest_bucket_counts()
RETURNS TABLE(pending BIGINT, refused BIGINT, scan_done BOOLEAN) AS $$
  SELECT COUNT(*) FILTER (WHERE m.refused_reason IS NULL),
         COUNT(*) FILTER (WHERE m.refused_reason IS NOT NULL),
         COALESCE((SELECT s.setting_value::INTEGER >= 1 FROM __SCHEMA__.wh_settings s
                   WHERE s.setting_key = 'doubled_digest_scan_version'), false)
  FROM __SCHEMA__.wh_doubled_digest_buckets m;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_doubled_digest_bucket_counts() IS
  '1312 (#3072): the doubled-bucket repair''s reading: the marked buckets waiting, those refused, and whether the walk that marks them is done.';

-- The upgrade's own slice of the walk: a small store is walked whole here, a large one is continued by the maintenance
-- step from the cursor this leaves.
SELECT * FROM __SCHEMA__.wh_mark_doubled_digest_buckets(2000);
