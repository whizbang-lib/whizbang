-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1520 (#3223): wh_mark_doubled_digest_buckets and wh_doubled_digest_bucket_counts go back to 1312's, which walk
-- every stream and do not say what is left. The index of rolled-off buckets is the framework's (built after the
-- migrations) and stays; nothing reads it after this reversal.
-- Objects: wh_mark_doubled_digest_buckets, wh_doubled_digest_bucket_counts
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_mark_doubled_digest_buckets');

-- ── wh_mark_doubled_digest_buckets: 1312's, verbatim ──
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

SELECT __SCHEMA__.drop_all_overloads('wh_doubled_digest_bucket_counts');

-- ── wh_doubled_digest_bucket_counts: 1312's, verbatim ──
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
