-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1830_TheStreamsPastTheirPolicyAreCounted.sql
-- Date: 2026-12-28
-- Description: How many streams wait for the end-of-life step, and since when (#3378).
--
--              The step takes a batch a run (wh_due_stream_dispositions, wh_stream_policy_candidates), and nothing said how
--              many streams were left, so a backlog weeks long looked like cleanup that keeps up.
--
--                wh_stream_policy_backlog  new. The streams those two would return with no limit, counted up to a cap, and
--                                 when the first of them came due. The conditions are theirs (1790): a due stream that is not
--                                 archived already, by its disposition time; an open one with no disposition time that a
--                                 trigger of its recorded type picks, a run only once its closed claim exists. A stream that
--                                 was put off has a disposition time ahead, so it is not counted until its next try.
--
--              It counts by the recorded type and does not check it (#3359): it is read only and answers with a number, so a
--              run recorded as another type is at most one too many, until the pick corrects it.
--
--              Cost: a maintenance path, once a run of the step, after its streams. The due streams come from
--              idx_stream_lifecycle_due, in order, up to the cap. The others come from idx_stream_lifecycle_open_type (built by
--              the framework after the migrations, #3383): of each policy's type, the open streams first appended to early
--              enough to be past it, so with nothing waiting it reads the index's few pages, and it stops at the cap. A type
--              with a version cap or a tenant byte cap is read whole, because only its rows can say, and a byte cap adds the
--              window over its type's streams. A run past a trigger adds one primary key probe for its closed claim, as the pick
--              does. Until that index is valid it is one unsorted pass over wh_stream_lifecycle, which stops at the cap.
--
-- Reversal: reversible (the down file drops the function; it holds no data)
-- Dependencies: 060 (wh_unique_emission_claims), 260 (wh_stream_lifecycle, idx_stream_lifecycle_due), 1790 (the two picks
--               it counts for)
-- Objects: wh_stream_policy_backlog
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_stream_policy_backlog');

-- <docs>operations/observability/metrics#stream-end-of-life</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs:ItCountsExactlyWhatThePicksWouldReturn_EachTriggerOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs:TheTenantByteCap_IsCountedAsItIsPickedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs:TheOldest_IsWhenTheFirstCameDue_ByWhicheverPathItCameAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs:TheCount_StopsAtTheCap_AndSaysSo_AndAtExactlyTheCapDoesNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs:AnOpenRun_IsNotWaiting_UntilItsClosedClaimExistsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs:ItsReads_StopAtTheCap_AndWithNoPolicyTheLedgerIsNotScannedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_stream_policy_backlog(
  p_now TIMESTAMPTZ,
  p_cap INTEGER,
  p_stream_types TEXT[],
  p_idle_ttl_us BIGINT[],
  p_max_age_us BIGINT[],
  p_keep_tail_versions BIGINT[],
  p_tenant_byte_caps BIGINT[],
  p_closed_claim_types TEXT[],
  p_closed_claim_prefixes TEXT[])
RETURNS TABLE(waiting BIGINT, capped BOOLEAN, oldest_due_at TIMESTAMPTZ) AS $$
DECLARE
  v_has_policies CONSTANT BOOLEAN := cardinality(p_stream_types) > 0;
  v_has_byte_caps CONSTANT BOOLEAN := EXISTS (SELECT 1 FROM unnest(p_tenant_byte_caps) AS c(byte_cap) WHERE c.byte_cap IS NOT NULL);
  v_due BIGINT;
  v_due_oldest TIMESTAMPTZ;
  v_picked BIGINT := 0;
  v_picked_oldest TIMESTAMPTZ;
BEGIN
  -- One past the cap, so a count that stops there is told from one that ends there.
  SELECT count(*), MIN(d.disposition_due_at) INTO v_due, v_due_oldest
  FROM (
    SELECT l.disposition_due_at
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.disposition_due_at <= p_now
      AND l.state <> 'Archived'
    ORDER BY l.disposition_due_at, l.stream_id
    LIMIT p_cap::bigint + 1
  ) d;

  IF v_has_policies AND v_due <= p_cap AND EXISTS (
       SELECT 1 FROM pg_index i
       WHERE i.indexrelid = to_regclass('__SCHEMA__.idx_stream_lifecycle_open_type') AND i.indisvalid AND i.indisready) THEN
    -- 1835 (#3383): once the framework has built the index, an index range per policy. A wrong estimate would read the whole
    -- ledger instead; this function's own setting ends with it (its SET clause).
    PERFORM set_config('enable_seqscan', 'off', TRUE);
    WITH policy AS (
      -- closed_prefixes is NULL for a type that is not a run.
      SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap,
             (SELECT array_agg(DISTINCT r.prefix)
              FROM unnest(p_closed_claim_types, p_closed_claim_prefixes) AS r(stream_type, prefix)
              WHERE r.stream_type = p.stream_type) AS closed_prefixes,
             -- 1835's bound: a stream's newest append is never before its first, so no stream first appended to after this is
             -- idle or old enough; a version cap and a byte cap reach every open stream of the type.
             CASE WHEN p.keep_tail IS NOT NULL OR p.byte_cap IS NOT NULL THEN 'infinity'::timestamptz
                  ELSE GREATEST(p_now - p.idle_us * INTERVAL '1 microsecond', p_now - p.age_us * INTERVAL '1 microsecond') END AS reach
      FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
        AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
    ),
    over_cap AS (
      -- As the pick: per type and tenant, the streams that must go for the ones appended after them to fit.
      SELECT k.stream_id
      FROM (
        SELECT l.stream_id, p.byte_cap,
               SUM(l.approx_bytes) OVER (
                 PARTITION BY p.stream_type, l.tenant
                 ORDER BY l.last_appended_bucket DESC, l.first_appended_at DESC, l.stream_id DESC) AS running_bytes
        FROM policy p
        CROSS JOIN LATERAL (
          SELECT o.stream_id, o.tenant, o.approx_bytes, o.last_appended_bucket, o.first_appended_at
          FROM __SCHEMA__.wh_stream_lifecycle o
          WHERE o.stream_type = p.stream_type
            AND o.state = 'Active'
            AND o.sealed_at IS NULL
            AND o.disposition_due_at IS NULL
          OFFSET 0
        ) l
        WHERE p.byte_cap IS NOT NULL
      ) k
      WHERE k.running_bytes > k.byte_cap
    ),
    past AS (
      SELECT CASE t.whole_stream_trigger
               WHEN 1 THEN l.last_appended_bucket + INTERVAL '1 hour' + p.idle_us * INTERVAL '1 microsecond'
               WHEN 2 THEN l.first_appended_at + p.age_us * INTERVAL '1 microsecond'
             END AS due_at
      FROM policy p
      -- OFFSET 0 keeps the read an index range per policy.
      CROSS JOIN LATERAL (
        SELECT f.stream_id, f.first_appended_at, f.last_appended_bucket, f.last_version, f.truncated_through_version
        FROM __SCHEMA__.wh_stream_lifecycle f
        WHERE f.stream_type = p.stream_type
          AND f.state = 'Active'
          AND f.sealed_at IS NULL
          AND f.disposition_due_at IS NULL
          AND f.first_appended_at <= p.reach
        OFFSET 0
      ) l
      LEFT JOIN over_cap o ON o.stream_id = l.stream_id
      CROSS JOIN LATERAL (
        SELECT CASE
                 WHEN l.last_appended_bucket + INTERVAL '1 hour' <= p_now - p.idle_us * INTERVAL '1 microsecond' THEN 1
                 WHEN l.first_appended_at <= p_now - p.age_us * INTERVAL '1 microsecond' THEN 2
                 WHEN o.stream_id IS NOT NULL THEN 3
               END AS whole_stream_trigger
      ) t
      -- A CASE stops at the first condition that holds, so a claim is probed only for a run a whole-stream trigger picks.
      WHERE CASE
              WHEN l.last_version - COALESCE(l.truncated_through_version, 0) > p.keep_tail THEN TRUE
              WHEN t.whole_stream_trigger IS NULL THEN FALSE
              WHEN p.closed_prefixes IS NULL THEN TRUE
              ELSE EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                WHERE c.claim_key = ANY (ARRAY(SELECT x || l.stream_id::text FROM unnest(p.closed_prefixes) AS x)))
            END
      LIMIT p_cap::bigint + 1 - v_due
    )
    SELECT count(*), MIN(s.due_at) INTO v_picked, v_picked_oldest FROM past s;
  ELSIF v_has_policies AND v_due <= p_cap THEN
    WITH policy AS (
      -- closed_prefixes is NULL for a type that is not a run.
      SELECT p.stream_type, p.idle_us, p.age_us, p.keep_tail, p.byte_cap,
             (SELECT array_agg(DISTINCT r.prefix)
              FROM unnest(p_closed_claim_types, p_closed_claim_prefixes) AS r(stream_type, prefix)
              WHERE r.stream_type = p.stream_type) AS closed_prefixes
      FROM unnest(p_stream_types, p_idle_ttl_us, p_max_age_us, p_keep_tail_versions, p_tenant_byte_caps)
        AS p(stream_type, idle_us, age_us, keep_tail, byte_cap)
    ),
    over_cap AS (
      -- As the pick: per type and tenant, the streams that must go for the ones appended after them to fit.
      SELECT k.stream_id
      FROM (
        SELECT l.stream_id, p.byte_cap,
               SUM(l.approx_bytes) OVER (
                 PARTITION BY l.stream_type, l.tenant
                 ORDER BY l.last_appended_bucket DESC, l.first_appended_at DESC, l.stream_id DESC) AS running_bytes
        FROM __SCHEMA__.wh_stream_lifecycle l
        JOIN policy p ON p.stream_type = l.stream_type
        WHERE v_has_byte_caps
          AND p.byte_cap IS NOT NULL
          AND l.state = 'Active'
          AND l.sealed_at IS NULL
          AND l.disposition_due_at IS NULL
      ) k
      WHERE k.running_bytes > k.byte_cap
    ),
    past AS (
      SELECT CASE t.whole_stream_trigger
               WHEN 1 THEN l.last_appended_bucket + INTERVAL '1 hour' + p.idle_us * INTERVAL '1 microsecond'
               WHEN 2 THEN l.first_appended_at + p.age_us * INTERVAL '1 microsecond'
             END AS due_at
      FROM __SCHEMA__.wh_stream_lifecycle l
      JOIN policy p ON p.stream_type = l.stream_type
      LEFT JOIN over_cap o ON o.stream_id = l.stream_id
      CROSS JOIN LATERAL (
        SELECT CASE
                 WHEN l.last_appended_bucket + INTERVAL '1 hour' <= p_now - p.idle_us * INTERVAL '1 microsecond' THEN 1
                 WHEN l.first_appended_at <= p_now - p.age_us * INTERVAL '1 microsecond' THEN 2
                 WHEN o.stream_id IS NOT NULL THEN 3
               END AS whole_stream_trigger
      ) t
      WHERE l.state = 'Active'
        AND l.sealed_at IS NULL
        AND l.disposition_due_at IS NULL
        -- A CASE stops at the first condition that holds, so a claim is probed only for a run a whole-stream trigger picks.
        AND CASE
              WHEN l.last_version - COALESCE(l.truncated_through_version, 0) > p.keep_tail THEN TRUE
              WHEN t.whole_stream_trigger IS NULL THEN FALSE
              WHEN p.closed_prefixes IS NULL THEN TRUE
              ELSE EXISTS (
                SELECT 1 FROM __SCHEMA__.wh_unique_emission_claims c
                WHERE c.claim_key = ANY (ARRAY(SELECT x || l.stream_id::text FROM unnest(p.closed_prefixes) AS x)))
            END
      LIMIT p_cap::bigint + 1 - v_due
    )
    SELECT count(*), MIN(s.due_at) INTO v_picked, v_picked_oldest FROM past s;
  END IF;

  RETURN QUERY SELECT LEAST(v_due + v_picked, p_cap::bigint), v_due + v_picked > p_cap, LEAST(v_due_oldest, v_picked_oldest);
END;
$$ LANGUAGE plpgsql STABLE SET enable_seqscan = on;

COMMENT ON FUNCTION __SCHEMA__.wh_stream_policy_backlog(
  TIMESTAMPTZ, INTEGER, TEXT[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], TEXT[], TEXT[]) IS
  '1830 (#3378): how many streams wait for the end-of-life step, up to p_cap, whether there are more, and when the first of '
  'those counted came due (NULL for one only a version cap or a tenant byte cap picks). Counts what wh_due_stream_dispositions '
  'and wh_stream_policy_candidates would return with no limit, by the recorded stream type. Reads only.';
