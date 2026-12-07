-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration: 942_EveryRowDecisionCoversItsWholeWindow.down.sql
-- Restores the digest stamp, the six-argument stamp and the proof to their last word before 942 (934), the archived
-- heals to theirs (881, 855), drops the two functions 942 added and its three columns. Rows keep their windows.
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_forget_undecided_within_window');

-- The stamps and the proof: their last word before 942 (934).
-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_window_digests: the stamp with the window's digests (934: the window widens; its digest is
-- kept when known).
-- Exactly one overload per framework function (OverloadGuardsCoverEveryDefinitionSiteTests).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_window_digests');

-- Stamps the compared window [p_window_from, p_window_until) onto the keyed ledger rows: the dispatch context the paced
-- repair drain sends with. A row that has a window keeps the union of it and the stamped one, so a bucket short in two
-- windows is asked, marked and healed over both. p_origin_los and p_origin_his, element i for key i, are the origin's
-- digest of the stamped window; recorded as the row's window digest when the stamped window is the whole resulting
-- window, and cleared with the named missing event otherwise. Only rows that exist are touched (the report upserts first
-- in the same handler). Each row is found by its primary key, and the union is computed on the row as the update finds
-- it, so two comparisons stamping one row widen it in either order.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:RecordBundleAnswer_ARedeliveryOfOneWindowsStoredSlice_DoesNotMarkABucketThatDivergedInTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Heal.cs:Stamp_AWindowThatJoinsTheRowsWindow_ClearsTheNamedEvent_AndAWindowThatContainsItKeepsItsDigestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityStampRepairWindows_WithTheLedgerUnavailable_DoesNotThrowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_origin_los        BIGINT[],   -- the origin's digest of the stamped window, per key; NULL = not stated
  p_origin_his        BIGINT[]
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET window_from      = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL THEN p_window_from
                              ELSE LEAST(l.window_from, p_window_from) END,
      window_until     = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL THEN p_window_until
                              ELSE GREATEST(l.window_until, p_window_until) END,
      -- The stamped window is the whole resulting window: it had none, or the stamped one contains it.
      window_lo        = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
                                   OR (p_window_from <= l.window_from AND p_window_until >= l.window_until)
                              THEN k.lo END,
      window_hi        = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
                                   OR (p_window_from <= l.window_from AND p_window_until >= l.window_until)
                              THEN k.hi END,
      missing_event_id = CASE WHEN l.window_from IS NULL OR l.window_until IS NULL
                                   OR (p_window_from <= l.window_from AND p_window_until >= l.window_until)
                              THEN l.missing_event_id END
  FROM (
    SELECT COALESCE(u.scope, '') AS tenant_scope, u.event_type, u.stream_id, u.lo, u.hi
    FROM UNNEST(p_tenant_scopes, p_event_types, p_stream_ids,
                COALESCE(p_origin_los, ARRAY[]::bigint[]), COALESCE(p_origin_his, ARRAY[]::bigint[]))
      AS u(scope, event_type, stream_id, lo, hi)
    WHERE u.stream_id IS NOT NULL
  ) k
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = k.tenant_scope
    AND l.event_type = k.event_type
    AND l.stream_id = k.stream_id;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_window_digests(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT, BIGINT[], BIGINT[]) IS
'934 (#2861): stamps the compared [from, until) origin-sequence window onto the keyed ledger rows, keeping the union with the window a row already has, so a bucket short in several windows is asked, marked and healed over all of them; records the origin''s digest of the stamped window (p_origin_los, p_origin_his) when the stamped window is the row''s whole window, and otherwise clears the window digest and the named missing event. 097: the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_stamp_repair_windows: 097's signature, copied with the 934 delta (the window widens), as the stamp above
-- with no digests, so a release that calls it stamps by the same rule.
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stamp_repair_windows');
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:Stamp_ABucketThatDivergesInTwoWindows_KeepsOneWindowCoveringBothAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:ProveRecheckWindow_AWindowWidenedWhileTheProofWaitsOnTheRow_KeepsTheRowAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_window_from       BIGINT,
  p_window_until      BIGINT
) RETURNS VOID
LANGUAGE plpgsql
AS $$
BEGIN
  PERFORM __SCHEMA__.wh_integrity_stamp_repair_window_digests(
    p_origin_service_id, p_tenant_scopes, p_event_types, p_stream_ids, p_window_from, p_window_until, NULL, NULL);
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_stamp_repair_windows(UUID, TEXT[], TEXT[], UUID[], BIGINT, BIGINT) IS
'934 (#2861): wh_integrity_stamp_repair_window_digests with no digests: the stamped window joins the row''s window (a row with no window takes it), and no window digest is recorded. 097: persists the compared [from, until) origin-sequence window onto the keyed ledger rows, the dispatch context the paced repair drain sends with.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_integrity_prove_recheck_window: 907's, copied with the 934 delta (each row judged as it stands when reached).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_prove_recheck_window');

-- What one windowed comparison's answer proves of the origin's per-stream ledger rows (#2815). Answers one row per row it
-- removed (healed true, with the row's age in seconds and whether it was still open) and one per row it moved on (healed
-- false). 934 (#2861): the removal and the move each judge the row's window again as they reach the row, so a row a
-- comparison widened while this answer waited for it keeps what this slice did not prove. The matched buckets are read
-- by primary key; the origin's rows are scanned (090 caps the ledger) only for a page that judges unnamed streams.
-- <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:ADeficitHealedPastTheFirstSlice_IsWalkedToItsEnd_AndClosesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:ASliceProvesOnlyTheRowsItCovers_AndLeavesTheRestAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:AStreamOutsideThePagesBounds_IsNotJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:WithoutPageBounds_NoUnnamedRowIsJudgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRecheckWindowSqlTests.cs:WithOnlySomeStreamsAsked_OnlyTheirRowsAreJudgedBySilenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:ProveRecheckWindow_ASliceCoveringOneWindow_KeepsARowThatDivergedInTwoAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.cs:ProveRecheckWindow_AWindowWidenedWhileTheProofWaitsOnTheRow_KeepsTheRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityProveRecheckWindow_WithTheLedgerUnavailable_ReturnsNullAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_prove_recheck_window(
  p_origin_service_id UUID,
  p_since             BIGINT,
  p_through           BIGINT,
  p_tenant_scopes     TEXT[],   -- the matched buckets, one element each
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_unnamed_types     TEXT[],   -- the asked types whose unnamed rows the page judges
  p_page_after        UUID,     -- the page's exclusive lower stream bound; NULL judges no unnamed row
  p_page_through      UUID,     -- the page's inclusive upper stream bound; NULL runs to the last stream
  p_present_streams   UUID[],   -- every stream the page named
  p_only_streams      UUID[]    -- the streams the answer was asked for; NULL = every stream inside the page's bounds
) RETURNS TABLE (healed BOOLEAN, age_seconds DOUBLE PRECISION, was_open BOOLEAN)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH proven AS (
    -- A bucket that matched in the slice, found by its primary key.
    SELECT l.tenant_scope, l.event_type, l.stream_id
    FROM (SELECT DISTINCT COALESCE(k.tenant_scope, '') AS tenant_scope, k.event_type, k.stream_id
          FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids) AS k(tenant_scope, event_type, stream_id)) m
    JOIN __SCHEMA__.wh_integrity_ledger l
      ON l.origin_service_id = p_origin_service_id AND l.tenant_scope = m.tenant_scope
     AND l.event_type = m.event_type AND l.stream_id = m.stream_id
    WHERE l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_from >= p_since AND l.window_from < p_through
    UNION
    -- On a page with stated bounds, a row of an asked type the page did not name.
    SELECT l.tenant_scope, l.event_type, l.stream_id
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE p_page_after IS NOT NULL
      AND l.origin_service_id = p_origin_service_id
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_from >= p_since AND l.window_from < p_through
      AND l.event_type = ANY(COALESCE(p_unnamed_types, ARRAY[]::text[]))
      AND l.stream_id > p_page_after
      AND (p_page_through IS NULL OR l.stream_id <= p_page_through)
      AND NOT (l.stream_id = ANY(COALESCE(p_present_streams, ARRAY[]::uuid[])))
      AND (p_only_streams IS NULL OR l.stream_id = ANY(p_only_streams))
      AND (l.is_deficit IS TRUE
           OR NOT EXISTS (
             SELECT 1 FROM __SCHEMA__.wh_stream_digests d
             WHERE d.origin_service_id = l.origin_service_id AND d.scope_tenant = l.tenant_scope
               AND d.event_type = l.event_type AND d.stream_id = l.stream_id AND d.event_count > 0))
  ),
  cured AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING proven p
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
      -- 934 (#2861): judged on the row as the removal finds it, which a comparison may have widened since it was read.
      AND l.window_from >= p_since AND l.window_until <= p_through
    RETURNING l.first_seen_at, l.unhealable_at
  ),
  moved AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET window_from      = p_through,
        -- 934 (#2861): both described the window before the move.
        window_lo        = NULL,
        window_hi        = NULL,
        missing_event_id = NULL
    FROM proven p
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = p.tenant_scope
      AND l.event_type = p.event_type AND l.stream_id = p.stream_id
      -- 934 (#2861): as above; a row whose window now starts before the slice was not proven from its start.
      AND l.window_from >= p_since AND l.window_from < p_through AND l.window_until > p_through
    RETURNING l.stream_id
  )
  SELECT TRUE, GREATEST(EXTRACT(EPOCH FROM (NOW() - c.first_seen_at)), 0)::DOUBLE PRECISION, c.unhealable_at IS NULL
  FROM cured c
  UNION ALL
  SELECT FALSE, NULL::DOUBLE PRECISION, NULL::BOOLEAN
  FROM moved;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_prove_recheck_window(UUID, BIGINT, BIGINT, TEXT[], TEXT[], UUID[], TEXT[], UUID, UUID, UUID[], UUID[]) IS
'934 (#2861): the removal and the move judge each proven row''s window as they reach it, so a row widened after the proof read it keeps the gap the slice did not prove; a moved row loses its window digest and named missing event; matched buckets are found by primary key. 907 (#2815): of the origin''s per-stream ledger rows whose window starts inside a comparison answer''s slice, removes as healed the rows the slice proves over their whole window and moves the window start of the rest it proves to the slice''s end; a row is proven by a bucket that matched in the slice, or, inside a page with stated bounds, by not being named when it is a deficit or this service holds nothing of its stream.';

-- _wh_integrity_archived_stream_heals: its last word before 942 (881).
SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_archived_stream_heals');

-- Whether a per-stream bucket is on a stream archived here (its wh_stream_lifecycle row is Archived) and this service's
-- stored digest of the whole stream equals the origin digest given (798's _wh_integrity_local_matches_origin, the equality
-- #2722 heals on an answer): it then holds exactly the events that digest covers, so nothing in it is missing, whatever
-- window the row carries. A type lane (the empty stream) never. One primary-key probe, and the stored-digest read only
-- for an archived stream.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_AGivenUpRowOnAStreamArchivedHere_WhoseStoredDigestMatches_IsHealed_WindowOrNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs:ClaimLedgerRecheck_OnlyAGivenUpRowOnAnArchivedStreamWithAnEqualStoredDigest_IsHealedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_integrity_archived_stream_heals(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_stream_id         UUID,
  p_origin_lo         BIGINT,
  p_origin_hi         BIGINT
) RETURNS BOOLEAN
LANGUAGE sql STABLE
AS $$
  SELECT CASE
    WHEN p_stream_id = __EMPTY_UUID__::uuid THEN false
    WHEN NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle sl WHERE sl.stream_id = p_stream_id AND sl.state = 'Archived') THEN false
    ELSE COALESCE(__SCHEMA__._wh_integrity_local_matches_origin(
           p_origin_service_id, p_tenant_scope, p_event_type, p_stream_id, p_origin_lo, p_origin_hi), false)
  END;
$$;

COMMENT ON FUNCTION __SCHEMA__._wh_integrity_archived_stream_heals(UUID, TEXT, TEXT, UUID, BIGINT, BIGINT) IS
'881 (#2742): whether a per-stream bucket is on a stream archived here and this service''s stored whole-stream digest equals the origin digest given (_wh_integrity_local_matches_origin, #2722''s heal), window or not. A type lane never. Reads only.';


-- wh_integrity_record_bundle_answer_healing_archived: its last word before 942 (855).
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_bundle_answer_healing_archived');

-- Records a committed redelivery bundle's answer exactly as wh_integrity_record_bundle_answer_with_heals (798) does, with
-- the same arguments and result. Then, for each per-stream ledger row of a bucket the bundle carried a child of that the
-- receive refused because the stream is archived here (wh_inbox_state.error = __REPAIR_REFUSED_ARCHIVED__), it compares
-- this service's stored digest of the whole stream with the origin digest the row recorded, and removes the row as healed
-- when they are equal, whatever window the row carries. The rows are locked in primary key order and the equality is
-- checked again under the lock. healed on the bucket's result row says the row was removed: true when it was still open
-- (one close), false when a mark had already closed it. A bundle with no such child reads the bundle's inbox rows once
-- and writes nothing more.
-- <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfAStreamArchivedHere_IsNotDeadLettered_AndHealsTheWindowedRowWhoseStoredDigestMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityArchivedStreamRepairSqlTests.cs:ARepairOfAStreamArchivedHere_WhoseStoredDigestDiffers_IsAnswered_NotHealedNorMarkedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityHealPathsSqlTests.cs:RecordBundleAnswer_APerStreamRowComparedOverTheWholeHistory_IsHealedWhenItsFoldMatchesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:RecordBundleAnswer_ABundleWhoseEventsWereAllStoredAlready_MarksTheBucketAtCommitAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_healing_archived(
  p_origin_service_id UUID,
  p_event_ids         UUID[],
  p_commit_sequences  BIGINT[],
  p_now               TIMESTAMPTZ,
  p_answer_window_known BOOLEAN DEFAULT false,
  p_answer_from       BIGINT DEFAULT NULL,
  p_answer_to         BIGINT DEFAULT NULL,
  p_partial_streams   UUID[] DEFAULT NULL,
  p_answer_continues  BOOLEAN DEFAULT false,
  p_answer_id         UUID DEFAULT NULL,
  p_bundle_index      INTEGER DEFAULT NULL,
  p_bundle_count      INTEGER DEFAULT NULL,
  p_answers_whole_type BOOLEAN DEFAULT false
) RETURNS TABLE(stream_id UUID, tenant_scope TEXT, event_type TEXT, present_count INTEGER, absent_count INTEGER,
                refused_truncated_count INTEGER, adoptable_count INTEGER, marked TEXT, healed BOOLEAN) AS $$
#variable_conflict use_column
DECLARE
  v_r_streams   UUID[];
  v_r_tenants   TEXT[];
  v_r_types     TEXT[];
  v_r_present   INTEGER[];
  v_r_absent    INTEGER[];
  v_r_refused   INTEGER[];
  v_r_adoptable INTEGER[];
  v_r_marked    TEXT[];
  v_r_healed    BOOLEAN[];
  v_a_tenants   TEXT[];
  v_a_types     TEXT[];
  v_a_streams   UUID[];
  v_c_tenants   TEXT[];
  v_c_types     TEXT[];
  v_c_streams   UUID[];
  v_c_open      BOOLEAN[];
BEGIN
  -- The answer, as 798 records it.
  SELECT array_agg(r.sid ORDER BY r.n), array_agg(r.tenant ORDER BY r.n), array_agg(r.etype ORDER BY r.n),
         array_agg(r.present ORDER BY r.n), array_agg(r.absent ORDER BY r.n), array_agg(r.refused ORDER BY r.n),
         array_agg(r.adoptable ORDER BY r.n), array_agg(r.mark ORDER BY r.n), array_agg(r.cured ORDER BY r.n)
  INTO v_r_streams, v_r_tenants, v_r_types, v_r_present, v_r_absent, v_r_refused, v_r_adoptable, v_r_marked, v_r_healed
  FROM __SCHEMA__.wh_integrity_record_bundle_answer_with_heals(
         p_origin_service_id, p_event_ids, p_commit_sequences, p_now, p_answer_window_known, p_answer_from, p_answer_to,
         p_partial_streams, p_answer_continues, p_answer_id, p_bundle_index, p_bundle_count, p_answers_whole_type)
       WITH ORDINALITY AS r(sid, tenant, etype, present, absent, refused, adoptable, mark, cured, n);

  -- The rows of the buckets whose child the archived stream refused, and whose stored whole-stream digest equals the
  -- origin digest the row recorded. Keyed as every digest fold keys the inbox row (798).
  SELECT array_agg(l.tenant_scope), array_agg(l.event_type), array_agg(l.stream_id)
  INTO v_a_tenants, v_a_types, v_a_streams
  FROM (SELECT DISTINCT COALESCE(i.scope ->> 't', '') AS tenant, __SCHEMA__.normalize_event_type(i.message_type) AS etype,
               i.stream_id AS sid
        FROM unnest(p_event_ids) AS e(eid)
        JOIN __SCHEMA__.wh_inbox_state ist ON ist.message_id = e.eid
        JOIN __SCHEMA__.wh_inbox i ON i.message_id = e.eid
        WHERE ist.error = __REPAIR_REFUSED_ARCHIVED__
          AND i.stream_id IS NOT NULL AND i.stream_id <> __EMPTY_UUID__::uuid) b
  JOIN __SCHEMA__.wh_integrity_ledger l
    ON l.origin_service_id = p_origin_service_id
   AND l.tenant_scope = b.tenant AND l.event_type = b.etype AND l.stream_id = b.sid
  WHERE __SCHEMA__._wh_integrity_local_matches_origin(
          p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi);

  IF v_a_streams IS NOT NULL THEN
    -- Locked in primary key order, as 798 locks the rows it writes, and checked again under the lock.
    PERFORM COUNT(*) FROM (
      SELECT 1
      FROM unnest(v_a_tenants, v_a_types, v_a_streams) AS h(tenant_scope, event_type, sid)
      JOIN __SCHEMA__.wh_integrity_ledger l
        ON l.origin_service_id = p_origin_service_id
       AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
      ORDER BY l.tenant_scope, l.event_type, l.stream_id
      FOR UPDATE OF l
    ) cured_locked;

    WITH cured AS (
      DELETE FROM __SCHEMA__.wh_integrity_ledger l
      USING unnest(v_a_tenants, v_a_types, v_a_streams) AS h(tenant_scope, event_type, sid)
      WHERE l.origin_service_id = p_origin_service_id
        AND l.tenant_scope = h.tenant_scope AND l.event_type = h.event_type AND l.stream_id = h.sid
        AND __SCHEMA__._wh_integrity_local_matches_origin(
              p_origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.origin_lo, l.origin_hi)
      RETURNING l.tenant_scope AS tenant, l.event_type AS etype, l.stream_id AS sid, l.unhealable_at IS NULL AS was_open
    )
    SELECT array_agg(c.tenant), array_agg(c.etype), array_agg(c.sid), array_agg(c.was_open)
    INTO v_c_tenants, v_c_types, v_c_streams, v_c_open
    FROM cured c;
  END IF;

  RETURN QUERY
  SELECT r.sid, r.tenant, r.etype, r.present, r.absent, r.refused, r.adoptable, r.mark, COALESCE(c.was_open, r.cured)
  FROM unnest(v_r_streams, v_r_tenants, v_r_types, v_r_present, v_r_absent, v_r_refused, v_r_adoptable, v_r_marked, v_r_healed)
         WITH ORDINALITY AS r(sid, tenant, etype, present, absent, refused, adoptable, mark, cured, n)
  LEFT JOIN unnest(v_c_tenants, v_c_types, v_c_streams, v_c_open) AS c(tenant, etype, sid, was_open)
    ON c.sid = r.sid AND c.tenant = r.tenant AND c.etype = r.etype
  ORDER BY r.n;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_bundle_answer_healing_archived(UUID, UUID[], BIGINT[], TIMESTAMPTZ, BOOLEAN, BIGINT, BIGINT, UUID[], BOOLEAN, UUID, INTEGER, INTEGER, BOOLEAN) IS
'855 (#2722): records a redelivery bundle''s answer as wh_integrity_record_bundle_answer_with_heals (798) does, same arguments and result; then removes as healed each per-stream row of a bucket whose child the receive refused because the stream is archived here (the archived-stream refusal reason in wh_inbox_state.error) when this service''s stored digest of the whole stream equals the origin digest the row recorded, window or not (healed: true when the row was still open, false when a mark had already closed it).';


SELECT __SCHEMA__.drop_all_overloads('_wh_integrity_stored_digest_proves_row');

-- RECLAIM: not required: the three array columns hold a few elements per row stamped after 942, and the ledger is capped
--          (090), so the dropped bytes are bounded by the cap.
ALTER TABLE __SCHEMA__.wh_integrity_ledger
  DROP COLUMN IF EXISTS window_parts_from,
  DROP COLUMN IF EXISTS window_parts_until,
  DROP COLUMN IF EXISTS window_parts_deficit;
