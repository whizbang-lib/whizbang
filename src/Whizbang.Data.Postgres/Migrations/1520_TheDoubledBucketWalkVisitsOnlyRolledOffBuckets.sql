-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1520_TheDoubledBucketWalkVisitsOnlyRolledOffBuckets.sql
-- Date: 2026-12-19
-- Description: The walk that finds the digest buckets a restore before 1255 counted twice visits only the streams holding
--              a rolled-off bucket, once the framework has built their index, and says how many it has left (#3223).
--
--              1312's walk visited every stream of the store in stream id order, 2,000 per maintenance pass. On a store of
--              a million and a half streams with a pass every quarter of an hour that is weeks, and every doubled bucket it
--              had not reached kept its events counted twice: in the bucket, and as removed in the removed rows of the
--              epochs their cut put them in, which the consumer's sealed epochs fold. Its window then read more events than
--              its origin's for the same history, the type-level comparison never matched, and its seal never moved, while
--              the repair ladder gave up on a deficit row recorded before the restore.
--
--                idx_stream_digests_rolled_off   (new, built concurrently by the framework index step after the
--                                 migrations, ConcurrentIndexBuild.FrameworkIndexes) the buckets whose carried detail rolled
--                                 off (carried_at set, carried_lo NULL), by stream. A doubled bucket is always one of them
--                                 (1312's mark tests exactly that), and few buckets are.
--                wh_mark_doubled_digest_buckets   (last word 1312, copied whole) the delta: once the index is valid and
--                                 ready, a slice is the next p_limit streams after the cursor that hold a rolled-off bucket,
--                                 read from the index; until then, every stream in turn as before. The cursor, the marks,
--                                 the slice's bound and the done flag mean what they did, so a walk the upgrade started
--                                 goes on from where it is.
--                wh_doubled_digest_bucket_counts   (last word 1312) also answers unwalked: the rolled-off buckets
--                                 past the cursor (0 once the walk is done; NULL while the index is not built, when
--                                 counting them would read the whole store).
--
--              Cost: a slice reads at most p_limit index entries past the cursor and, as before, the candidate streams'
--              buckets and events. The count reads the index entries past the cursor. Neither runs on the emit, claim,
--              inbox or apply path; only the maintenance step calls them.
--
--              Rolling deploys: the walk's signature is unchanged, so every instance walks the same way. The counts gain a
--              column; an instance of the previous release reads its three by name.
--
--              Number 1520: the first of the range reserved for #3223 (1520 to 1524).
--
-- Reversal: reversible (the down file restores 1312's two functions verbatim; the index is the framework's and stays)
-- Dependencies: 1312 (wh_mark_doubled_digest_buckets, wh_doubled_digest_bucket_counts, wh_doubled_digest_buckets),
--               460 (wh_stream_digests.carried_at, carried_lo), 028 (wh_settings)
-- Objects: wh_mark_doubled_digest_buckets, wh_doubled_digest_bucket_counts
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_mark_doubled_digest_buckets');

-- ── wh_mark_doubled_digest_buckets: 1312's, whole, with 1520's walk of the rolled-off buckets ──
-- Returns visited = the streams the call walked (0 when nothing is left; a slice shorter than p_limit or an empty one
-- records the walk as done; -1 when another caller holds the cursor) and marked = the buckets it marked.
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketWalk.cs:TheDetection_VisitsOnlyRolledOffBuckets_SoADoubledBucketPastAnyNumberOfOrdinaryStreamsIsReachedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketWalk.cs:TheDetection_BeforeTheIndexIsBuilt_WalksEveryStreamAsBeforeAsync</tests>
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
  -- 1520 (#3223): the index of rolled-off buckets, once the framework index step has built it.
  v_indexed BOOLEAN := COALESCE((SELECT i.indisvalid AND i.indisready FROM pg_catalog.pg_index i
                                 WHERE i.indexrelid = to_regclass('__SCHEMA__.idx_stream_digests_rolled_off')), false);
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

  IF v_indexed THEN
    -- 1520 (#3223): a doubled bucket is always a rolled-off one, so the walk visits only the streams holding one, read
    -- from their index in stream id order: a pass is set by how many buckets rolled off, not by the size of the store.
    SELECT array_agg(b.stream_id ORDER BY b.stream_id) INTO v_streams
    FROM (SELECT DISTINCT d.stream_id
          FROM __SCHEMA__.wh_stream_digests d
          WHERE d.carried_at IS NOT NULL AND d.carried_lo IS NULL
            AND d.stream_id > v_cursor_text::UUID
          ORDER BY d.stream_id
          LIMIT GREATEST(p_limit, 1)) b;
  ELSE
    -- Until the index is built, every stream in turn (1312): a read of the rolled-off buckets alone would scan the store.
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
  END IF;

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
  '1520 (#3223): once the index of rolled-off buckets is built, the walk visits only the streams holding one; until then every stream. 1312 (#3072): one bounded slice of the walk that marks digest buckets a restore before 1255 counted twice: the next p_limit streams after the cursor; a rolled-off bucket on a wholly live stream whose stored digest is not its events'' fold is marked in wh_doubled_digest_buckets. Returns visited (0 when done, -1 when another caller holds the cursor) and marked.';

SELECT __SCHEMA__.drop_all_overloads('wh_doubled_digest_bucket_counts');

-- ── wh_doubled_digest_bucket_counts: the gauge's reading, with what the walk has left ──
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketWalk.cs:TheCounts_SayHowManyRolledOffBucketsTheWalkHasLeft_OnceTheIndexIsBuiltAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketWalk.cs:TheStep_ReportsHowFarTheWalkHasGot_AndGaugesWhatIsLeft_UntilItReachesTheDoubledBucketAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs:TheStep_RepairsMarkedBuckets_ReportsEachAndGaugesWhatIsLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_doubled_digest_bucket_counts()
RETURNS TABLE(pending BIGINT, refused BIGINT, scan_done BOOLEAN, unwalked BIGINT) AS $$
  WITH walk AS (
    SELECT COALESCE((SELECT s.setting_value::INTEGER >= 1 FROM __SCHEMA__.wh_settings s
                     WHERE s.setting_key = 'doubled_digest_scan_version'), false) AS done,
           COALESCE((SELECT s.setting_value FROM __SCHEMA__.wh_settings s
                     WHERE s.setting_key = 'doubled_digest_scan_cursor'), __EMPTY_UUID__)::UUID AS cursor_at,
           COALESCE((SELECT i.indisvalid AND i.indisready FROM pg_catalog.pg_index i
                     WHERE i.indexrelid = to_regclass('__SCHEMA__.idx_stream_digests_rolled_off')), false) AS indexed
  )
  SELECT (SELECT COUNT(*) FROM __SCHEMA__.wh_doubled_digest_buckets m WHERE m.refused_reason IS NULL),
         (SELECT COUNT(*) FROM __SCHEMA__.wh_doubled_digest_buckets m WHERE m.refused_reason IS NOT NULL),
         w.done,
         CASE
           WHEN w.done THEN 0::BIGINT
           WHEN w.indexed THEN (SELECT COUNT(*) FROM __SCHEMA__.wh_stream_digests d
                                WHERE d.carried_at IS NOT NULL AND d.carried_lo IS NULL AND d.stream_id > w.cursor_at)
         END
  FROM walk w;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_doubled_digest_bucket_counts() IS
  '1520 (#3223): also unwalked, the rolled-off buckets past the walk''s cursor (0 once the walk is done, NULL until the index of rolled-off buckets is built). 1312 (#3072): the doubled-bucket repair''s reading: the marked buckets waiting, those refused, and whether the walk that marks them is done.';
