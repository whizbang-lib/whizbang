-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1341_AnIdentityDifferenceIsUnresolvedUntilItsChildrenAreAsked.sql
-- Date: 2026-12-12
-- Description: A settled identity difference is identity unresolved, not a loss, until the placed-child re-ask spends its
--              asks; then it is a recorded loss with its reason (#3070).
--
--              1304 recorded an equal-count, different-fold stream seen the same way twice as a loss (lost_reason
--              identity). The origin can still name each child's id, and the re-ask (1305, 1308, 1309) exists to resolve
--              it, so the ledger and the gauges reported thousands of losses that were an identity-map gap. Owner's
--              decision: stricter than before, never looser.
--
--                1. The seal never passes an unresolved event: the row keeps the unhealable and lost marks a loss has, so
--                   the window is never sealed over and repair never runs.
--                2. The re-ask resolves it: the origin names the id, the fill records it (1192), and the row is released.
--                3. It is bounded: once each child of the stream was asked p_max_asks times and the last ask's wait passed
--                   with no id named, the row is a recorded loss (lost_reason identity). A stream with no child to ask is
--                   one at once. An origin that never announced it names ids (#3067) is never asked, so its rows stay
--                   unresolved, holding the seal, with no timeout; the fill step names such an origin to an operator.
--                4. It is counted apart: the unhealable gauge leaves it out, and wh_integrity_identity_unresolved_by_origin
--                   counts it by origin and whether the origin names ids.
--
--                wh_integrity_ledger.lost_reason   'identity_unresolved' (new value); rows recorded 'identity' before this
--                                 migration were never resolved either and become unresolved, once (setting
--                                 identity_rows_unresolved_1341).
--                idx_integrity_ledger_identity_unresolved   (new) replaces 1308's index: the unresolved rows the re-ask reads.
--                wh_integrity_record_settled_identity_differences   1304's, copied whole, recording identity_unresolved.
--                wh_integrity_window_mismatch_is_uncomparable   1305's, copied whole, reading unresolved rows too.
--                wh_integrity_release_identity_rows   1305's, copied whole, releasing unresolved and lost rows.
--                wh_placed_child_reask_ask   1309's, copied whole, reading unresolved rows only and recording a spent stream.
--                wh_integrity_ledger_gauges   406's, copied whole, leaving unresolved identities out of the unhealable count.
--                wh_integrity_identity_unresolved_by_origin   (new) the unresolved rows by origin, for the gauge and warning.
--
--              Cost: the spent-stream read takes at most p_max_read markers a call, each through the stream index and the
--              re-ask table's primary key; nothing on the emit, claim, inbox or apply path.
--
--              Rolling deploys: an earlier release's audit records 'identity', which this release reads as a loss and an
--              earlier one as before; the one-time conversion reaches rows recorded before the migration only.
--
-- Reversal: reversible (the down file restores each function's previous definition and 1308's index, and turns
--           unresolved rows back into identity rows)
-- Dependencies: 1304, 1305, 1308, 1309, 406
-- Objects: wh_integrity_record_settled_identity_differences, wh_integrity_window_mismatch_is_uncomparable,
--          wh_integrity_release_identity_rows, wh_placed_child_reask_ask, wh_integrity_ledger_gauges,
--          wh_integrity_identity_unresolved_by_origin, idx_integrity_ledger_identity_unresolved
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings WHERE setting_key = 'identity_rows_unresolved_1341') THEN
    UPDATE __SCHEMA__.wh_integrity_ledger SET lost_reason = 'identity_unresolved' WHERE lost_reason = 'identity';
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type)
    VALUES ('identity_rows_unresolved_1341', 'true', 'boolean');
  END IF;
END $$;

DROP INDEX IF EXISTS __SCHEMA__.idx_integrity_ledger_identity;
CREATE INDEX IF NOT EXISTS idx_integrity_ledger_identity_unresolved
  ON __SCHEMA__.wh_integrity_ledger (origin_service_id, stream_id)
  WHERE lost_reason = 'identity_unresolved';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_settled_identity_differences');
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:Record_MarksOnlyARowReportedBeforeWithTheSameDigests_AsALossNoRepairChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:AStreamOfPlaceableLegacyChildren_IsRecordedAsIdentityUnresolved_NotLost_AndHoldsAsALossDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_settled_identity_differences(
  p_origin_service_id UUID,
  p_tenant_scopes     TEXT[],
  p_event_types       TEXT[],
  p_stream_ids        UUID[],
  p_origin_los        BIGINT[],
  p_origin_his        BIGINT[],
  p_local_los         BIGINT[],
  p_local_his         BIGINT[],
  p_window_from       BIGINT,
  p_window_until      BIGINT,
  p_now               TIMESTAMPTZ
) RETURNS TABLE(tenant_scope TEXT, event_type TEXT, stream_id UUID, recorded_now BOOLEAN) AS $$
#variable_conflict use_column
BEGIN
  RETURN QUERY
  WITH given AS (
    SELECT COALESCE(x.t, '') AS t, x.e, x.s, x.olo, x.ohi, x.llo, x.lhi
    FROM unnest(p_tenant_scopes, p_event_types, p_stream_ids, p_origin_los, p_origin_his, p_local_los, p_local_his)
           AS x(t, e, s, olo, ohi, llo, lhi)
    WHERE x.s <> __EMPTY_UUID__::uuid
  ),
  marked AS (
  UPDATE __SCHEMA__.wh_integrity_ledger AS l
  SET last_reported_at = p_now, last_touched = p_now, is_deficit = FALSE,
      window_from = p_window_from, window_until = p_window_until,
      window_parts_from = NULL, window_parts_until = NULL, window_parts_deficit = NULL,
      window_parts_origin_lo = NULL, window_parts_origin_hi = NULL, window_parts_local_lo = NULL,
      window_parts_local_hi = NULL, window_parts_unhealable_at = NULL,
      -- 1341 (#3070): unresolved, not lost: the origin can still name the children's ids. Held exactly as a loss is.
      unhealable_at = p_now, lost_at = p_now, lost_reason = 'identity_unresolved'
  FROM given x
  WHERE l.origin_service_id = p_origin_service_id
    AND l.tenant_scope = x.t AND l.event_type = x.e AND l.stream_id = x.s
    AND l.origin_lo = x.olo AND l.origin_hi = x.ohi AND l.local_lo = x.llo AND l.local_hi = x.lhi
    AND NOT COALESCE(l.is_deficit, FALSE) AND l.lost_at IS NULL
    AND l.last_reported_at < p_now
  RETURNING l.tenant_scope, l.event_type, l.stream_id
  )
  SELECT m.tenant_scope, m.event_type, m.stream_id, TRUE FROM marked m
  UNION ALL
  -- Recorded by an earlier call with the same digests: named again, so the caller leaves it out of its report again,
  -- and warns only about the rows marked now. (The statement's snapshot reads the rows marked above as before the
  -- update, with no loss, so none is named twice.)
  SELECT l.tenant_scope, l.event_type, l.stream_id, FALSE
  FROM __SCHEMA__.wh_integrity_ledger l
  JOIN given x ON l.tenant_scope = x.t AND l.event_type = x.e AND l.stream_id = x.s
  WHERE l.origin_service_id = p_origin_service_id AND l.lost_reason IN ('identity_unresolved', 'identity') AND l.lost_at IS NOT NULL
    AND l.origin_lo = x.olo AND l.origin_hi = x.ohi AND l.local_lo = x.llo AND l.local_hi = x.lhi;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_settled_identity_differences(UUID, TEXT[], TEXT[], UUID[], BIGINT[], BIGINT[], BIGINT[], BIGINT[], BIGINT, BIGINT, TIMESTAMPTZ) IS
'1341 (#3070): as 1304 (#3010, #3054), recording identity_unresolved. Marks each given equal-count, different-fold stream bucket whose ledger row an earlier audit reported with exactly the same origin and local digests (neither a deficit nor a loss yet) as a difference no repair changes: unhealable and lost (lost_reason identity_unresolved, a loss once the re-ask spends its asks), with the window, as 1278 marks a stream the origin cannot compare. Returns the rows it marked (recorded_now) and the given rows an earlier call marked with the same digests.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_window_mismatch_is_uncomparable');
-- ── wh_integrity_window_mismatch_is_uncomparable: 1305's, copied whole; 1341 reads unresolved identity rows too ──
-- <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UncomparableStreamSqlTests.cs:WindowMismatch_IsLearnedOnceTheDrillDownIsDone_AndForgottenWhenItChangesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:AnIdentityRow_ExplainsItsWindow_AsAnUncomparableRowDoesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:AStreamOfPlaceableLegacyChildren_IsRecordedAsIdentityUnresolved_NotLost_AndHoldsAsALossDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_window_mismatch_is_uncomparable(
  p_origin_service_id UUID,
  p_tenant_scope      TEXT,
  p_event_type        TEXT,
  p_since             BIGINT,
  p_until             BIGINT,
  p_difference_lo     BIGINT,
  p_difference_hi     BIGINT,
  p_difference_count  BIGINT
) RETURNS BOOLEAN AS $$
DECLARE
  v_tenant TEXT := COALESCE(p_tenant_scope, '');
  v_learned __SCHEMA__.wh_integrity_uncomparable_windows%ROWTYPE;
BEGIN
  -- 1305 (#3010): a stream recorded as a settled identity difference (1304) explains a window as one the origin cannot
  -- compare does; 1341 (#3070): unresolved or lost.
  IF NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
      AND l.stream_id <> __EMPTY_UUID__::uuid
      AND l.lost_reason IN ('uncomparable', 'identity', 'identity_unresolved') AND l.lost_at IS NOT NULL AND l.unhealable_at IS NOT NULL
      AND COALESCE(l.window_from, p_since) < p_until AND COALESCE(l.window_until, p_until) > p_since) THEN
    -- Nothing here the origin cannot compare: whatever was learned of the type is stale.
    DELETE FROM __SCHEMA__.wh_integrity_uncomparable_windows w
    WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type;
    RETURN FALSE;
  END IF;

  SELECT * INTO v_learned FROM __SCHEMA__.wh_integrity_uncomparable_windows w
  WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type
    AND w.window_from = p_since AND w.window_until = p_until;
  IF FOUND THEN
    IF v_learned.difference_lo = p_difference_lo AND v_learned.difference_hi = p_difference_hi
       AND v_learned.difference_count = p_difference_count THEN
      RETURN TRUE;
    END IF;
    -- The window moved: drill it again, and learn its difference afresh once that drill-down is done.
    DELETE FROM __SCHEMA__.wh_integrity_uncomparable_windows w
    WHERE w.origin_service_id = p_origin_service_id AND w.tenant_scope = v_tenant AND w.event_type = p_event_type
      AND w.window_from = p_since AND w.window_until = p_until;
    RETURN FALSE;
  END IF;

  -- Learned only once the window's drill-down is done: no stream row of the (tenant, type) in it still open, and no walk
  -- of it stopped part way.
  IF EXISTS (
       SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
       WHERE l.origin_service_id = p_origin_service_id AND l.tenant_scope = v_tenant AND l.event_type = p_event_type
         AND l.stream_id <> __EMPTY_UUID__::uuid AND l.unhealable_at IS NULL
         AND COALESCE(l.window_from, p_since) < p_until AND COALESCE(l.window_until, p_until) > p_since)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_drill_cursors c
                WHERE c.origin_service_id = p_origin_service_id AND c.window_since = p_since)
     OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_drill_type_cursors c
                WHERE c.origin_service_id = p_origin_service_id AND c.window_since = p_since
                  AND c.event_type = p_event_type) THEN
    RETURN FALSE;
  END IF;

  INSERT INTO __SCHEMA__.wh_integrity_uncomparable_windows
    (origin_service_id, tenant_scope, event_type, window_from, window_until, difference_lo, difference_hi, difference_count)
  VALUES (p_origin_service_id, v_tenant, p_event_type, p_since, p_until, p_difference_lo, p_difference_hi, p_difference_count)
  ON CONFLICT (origin_service_id, tenant_scope, event_type, window_from, window_until) DO UPDATE SET
    difference_lo = EXCLUDED.difference_lo, difference_hi = EXCLUDED.difference_hi,
    difference_count = EXCLUDED.difference_count, recorded_at = NOW();
  RETURN TRUE;
END;
$$ LANGUAGE plpgsql;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_release_identity_rows');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Release_RemovesOnlyTheIdentityRowsOfTheGivenEventsStreamsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_release_identity_rows(p_origin UUID, p_event_ids UUID[])
RETURNS INTEGER AS $$
  WITH released AS (
    DELETE FROM __SCHEMA__.wh_integrity_ledger l
    USING (SELECT DISTINCT es.stream_id FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ANY(p_event_ids)) s
    WHERE l.origin_service_id = p_origin AND l.stream_id = s.stream_id AND l.lost_reason IN ('identity_unresolved', 'identity')
    RETURNING 1
  )
  SELECT count(*)::int FROM released;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_release_identity_rows(UUID, UUID[]) IS
'1341 (#3070): as 1305 (#3010), removes the settled identity rows (lost_reason identity_unresolved, or identity) of the streams of the given events, once the fill recorded their origin ids: the audit compares those streams again.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_placed_child_reask_ask');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_TakesThePlacedChildrenOfAnIdentityStream_AtMostThreeTimes_WithADoublingWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AChildHeldAloneUnderItsCompositePrefix_IsAskedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ReadsAtMostItsBoundOfHeldEventsPerCall_AndGoesOnWhereItStoppedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AStreamReadToItsEnd_IsReadAgainOnlyOnceItsIdentityIsRecordedAgainAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_OnALargeOriginLane_ReadsTheIdentityStreamsByTheStreamIndex_NeverTheOriginLaneAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginWhoseHelloAnnouncedItNamesIds_IsAsked_BeforeAnyAnswerAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ANewCopyAnnounces_WhileAnOldCopyAnswers_TheOldCopysAnswersSpendNothing_AndTheNewCopysSettlesItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnUnresolvedRow_BecomesARecordedLoss_OnceItsChildrenWereAskedTheBoundedTimes_AndTheLastAnswerHadItsWaitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnOriginThatNeverAnnounces_KeepsItsRowsUnresolved_WithNoTimeoutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_AnUnresolvedStreamWithNoChildToAsk_IsARecordedLossOnceItWasReadAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_placed_child_reask_ask(
  p_batch INTEGER,
  p_recheck INTERVAL,
  p_now TIMESTAMPTZ,
  p_max_asks INTEGER DEFAULT 3,
  p_max_read INTEGER DEFAULT 2000
) RETURNS TABLE(origin_service_id UUID, event_ids UUID[]) AS $$
#variable_conflict use_column
DECLARE
  v_left INTEGER := GREATEST(p_max_read, 1);
  v_stream RECORD;
  v_read INTEGER;
  v_last INTEGER;
  v_more BOOLEAN;
  v_origin UUID;
  v_ids UUID[];
  v_present UUID[];
BEGIN
  -- 1308: the identity streams of origins that answer ids, in order, from where each was last read for the identity row
  -- it holds now; a stream read to its end for that row is passed.
  FOR v_stream IN
    SELECT d.origin_service_id AS origin, d.stream_id AS stream, d.lost_at AS lost_at,
           CASE WHEN m.lost_at = d.lost_at THEN m.read_through END AS after_version
    FROM (SELECT l.origin_service_id, l.stream_id, max(l.lost_at) AS lost_at
          FROM __SCHEMA__.wh_integrity_ledger l
          -- 1341 (#3070): only what is still unresolved; a recorded loss is asked no more.
          WHERE l.lost_reason = 'identity_unresolved' AND l.lost_at IS NOT NULL AND l.stream_id <> __EMPTY_UUID__::uuid
          GROUP BY l.origin_service_id, l.stream_id) d
    LEFT JOIN __SCHEMA__.wh_placed_child_reask_streams m
      ON m.origin_service_id = d.origin_service_id AND m.stream_id = d.stream_id
    -- 1309 (#3067): an origin that answered as a release naming ids does, or whose hello announced it.
    WHERE __SCHEMA__.wh_origin_names_child_ids(d.origin_service_id)
      AND (m.stream_id IS NULL OR m.lost_at <> d.lost_at OR NOT m.done)
    ORDER BY d.origin_service_id, d.stream_id
  LOOP
    EXIT WHEN v_left <= 0;
    -- One more row than the budget, through the stream index, says whether the stream goes on past it.
    WITH page AS MATERIALIZED (
      SELECT s.event_id, s.version, s.origin_service_id AS origin, s.origin_commit_sequence AS position,
             COALESCE(s.flags, 0) AS flags, row_number() OVER (ORDER BY s.version) AS rn
      FROM (SELECT es.event_id, es.version, es.origin_service_id, es.origin_commit_sequence, es.flags
            FROM __SCHEMA__.wh_event_store es
            WHERE es.stream_id = v_stream.stream
              AND es.version > COALESCE(v_stream.after_version, -2147483648)
            ORDER BY es.version
            LIMIT v_left + 1) s
    ), taken AS (
      INSERT INTO __SCHEMA__.wh_placed_child_reasks (event_id, origin_service_id)
      SELECT p.event_id, p.origin FROM page p
      WHERE p.rn <= v_left AND p.origin = v_stream.origin AND p.position IS NOT NULL
        AND p.flags & 4 <> 0 AND p.flags & 256 = 0
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_placed_child_origin_ids o WHERE o.event_id = p.event_id)
      ON CONFLICT (event_id) DO NOTHING
      RETURNING 1
    )
    SELECT count(*) FILTER (WHERE p.rn <= v_left), max(p.version) FILTER (WHERE p.rn <= v_left),
           COALESCE(bool_or(p.rn > v_left), false)
    INTO v_read, v_last, v_more
    FROM page p;

    INSERT INTO __SCHEMA__.wh_placed_child_reask_streams (origin_service_id, stream_id, lost_at, read_through, done)
    VALUES (v_stream.origin, v_stream.stream, v_stream.lost_at, COALESCE(v_last, v_stream.after_version), NOT v_more)
    ON CONFLICT (origin_service_id, stream_id) DO UPDATE SET
      lost_at = EXCLUDED.lost_at, read_through = EXCLUDED.read_through, done = EXCLUDED.done;
    -- A stream with nothing left still costs one, so the loop always ends.
    v_left := v_left - GREATEST(v_read, 1);
  END LOOP;

  -- 1341 (#3070): an unresolved stream whose asks are spent becomes a recorded loss, with its reason: read to its end for
  -- the identity row it holds, of an origin that names ids, and no child of it from that origin with an ask to come or an
  -- answer still awaited (the last ask's wait not passed). An origin that never named ids is never asked, so nothing is
  -- spent: its rows stay unresolved, holding the seal. At most p_max_read streams a call, through their markers.
  WITH spent AS (
    SELECT m.origin_service_id, m.stream_id
    FROM __SCHEMA__.wh_placed_child_reask_streams m
    WHERE m.done
      AND EXISTS (SELECT 1 FROM __SCHEMA__.wh_integrity_ledger l
                  WHERE l.origin_service_id = m.origin_service_id AND l.stream_id = m.stream_id
                    AND l.lost_reason = 'identity_unresolved' AND l.lost_at <= m.lost_at)
      AND __SCHEMA__.wh_origin_names_child_ids(m.origin_service_id)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es
        JOIN __SCHEMA__.wh_placed_child_reasks r ON r.event_id = es.event_id
        WHERE es.stream_id = m.stream_id AND es.origin_service_id = m.origin_service_id
          AND (r.asks < GREATEST(p_max_asks, 0) OR (r.next_ask_at > p_now AND r.next_ask_at <> 'infinity'::timestamptz)))
    ORDER BY m.origin_service_id, m.stream_id
    LIMIT GREATEST(p_max_read, 1)
  )
  UPDATE __SCHEMA__.wh_integrity_ledger l
  SET lost_reason = 'identity'
  FROM spent x
  WHERE l.origin_service_id = x.origin_service_id AND l.stream_id = x.stream_id AND l.lost_reason = 'identity_unresolved';

  -- 1308: a child whose origin id is recorded is forgotten (a join of two tables bounded by the legacy children). A due
  -- child gone from the store since (archived or purged) is forgotten when its batch is read, by the store's primary key:
  -- nothing here reads the store but the asked ids.
  DELETE FROM __SCHEMA__.wh_placed_child_reasks r
  USING __SCHEMA__.wh_placed_child_origin_ids p
  WHERE p.event_id = r.event_id;

  LOOP
    v_origin := NULL;
    SELECT r.origin_service_id INTO v_origin
    FROM __SCHEMA__.wh_placed_child_reasks r
    WHERE r.asks < GREATEST(p_max_asks, 0) AND (r.next_ask_at IS NULL OR r.next_ask_at <= p_now)
    ORDER BY r.origin_service_id
    LIMIT 1;
    IF v_origin IS NULL THEN
      RETURN;
    END IF;

    SELECT array_agg(x.event_id ORDER BY x.event_id) INTO v_ids
    FROM (
      SELECT r.event_id FROM __SCHEMA__.wh_placed_child_reasks r
      WHERE r.origin_service_id = v_origin AND r.asks < GREATEST(p_max_asks, 0)
        AND (r.next_ask_at IS NULL OR r.next_ask_at <= p_now)
      ORDER BY r.event_id
      LIMIT GREATEST(p_batch, 1)
    ) x;

    SELECT COALESCE(array_agg(es.event_id ORDER BY es.event_id), ARRAY[]::UUID[]) INTO v_present
    FROM __SCHEMA__.wh_event_store es
    WHERE es.event_id = ANY(v_ids);
    IF cardinality(v_present) < cardinality(v_ids) THEN
      DELETE FROM __SCHEMA__.wh_placed_child_reasks r
      WHERE r.event_id = ANY(v_ids) AND NOT (r.event_id = ANY(v_present));
    END IF;

    IF cardinality(v_present) > 0 THEN
      UPDATE __SCHEMA__.wh_placed_child_reasks r
      SET asks = r.asks + 1, next_ask_at = p_now + p_recheck * power(2, r.asks)
      WHERE r.event_id = ANY(v_present);
      RETURN QUERY SELECT v_origin, v_present;
      RETURN;
    END IF;
    -- Every child of the batch was gone and is forgotten now: the next batch is read.
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_placed_child_reask_ask(INTEGER, INTERVAL, TIMESTAMPTZ, INTEGER, INTEGER) IS
'1341 (#3070): as 1309 (#3067), of unresolved identity rows only, recording a stream lost once its asks are spent. The next batch of one origin''s composite children (EventFlags.NoRebroadcast) held placed without an origin id, in streams recorded as a settled identity difference, of an origin that answered as a release naming ids does, or whose addressed-delivery hello announced it; each asked at most p_max_asks times, waiting p_recheck * 2^asks between asks. Each call reads at most p_max_read held events of the identity streams, through the stream index, going on where the last call stopped.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_ledger_gauges');
-- 406's gauges, copied whole; 1341 (#3070) leaves unresolved identities out of the unhealable buckets.
-- <docs>resilience/stream-integrity#unhealed-buckets-by-kind</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBucketKindGaugesSqlTests.cs:Summary_SplitsTheUnhealedBucketsByKind_AndTheKindsAddUpToTheTotalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerBucketKindGaugesSqlTests.cs:Summary_OfAnEmptyLedger_ReadsZeroForEveryKindAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerHealRemainingGaugesSqlTests.cs:Summary_SumsTheDeficitOfRepairableBuckets_AndCountsTheUnhealableOnesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityRepairAnswerSqlTests.cs:Summary_CountsBucketsAwaitingAnAnswer_AnsweredBuckets_AndTheIntegrityDeliveriesWaitingAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:AStreamOfPlaceableLegacyChildren_IsRecordedAsIdentityUnresolved_NotLost_AndHoldsAsALossDoesAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_ledger_gauges(p_max_attempts INTEGER)
RETURNS TABLE (
  unhealed_buckets         BIGINT,
  repair_exhausted         BIGINT,
  oldest_unhealed_secs     DOUBLE PRECISION,
  answer_pending_buckets   BIGINT,
  answered_buckets         BIGINT,
  deliveries_pending       BIGINT,
  oldest_delivery_secs     DOUBLE PRECISION,
  unhealed_deficit_events  BIGINT,
  unhealable_buckets       BIGINT,
  deficit_buckets          BIGINT,
  surplus_buckets          BIGINT,
  digest_mismatch_buckets  BIGINT,
  unknown_kind_buckets     BIGINT
)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  SELECT
    l.unhealed, l.exhausted, l.oldest, l.pending, l.answered, d.pending, d.oldest, l.deficit_events, l.unhealable,
    l.deficits, l.surpluses, l.mismatches, l.unhealed - l.deficits - l.surpluses - l.mismatches
  FROM (
    SELECT
      COUNT(*)::BIGINT AS unhealed,
      COUNT(*) FILTER (WHERE x.repair_attempts >= p_max_attempts OR x.exhausted_at IS NOT NULL)::BIGINT AS exhausted,
      COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN(x.first_seen_at))), 0)::DOUBLE PRECISION AS oldest,
      COUNT(*) FILTER (WHERE x.answer_pending_until > NOW())::BIGINT AS pending,
      COUNT(*) FILTER (WHERE x.answered_at IS NOT NULL)::BIGINT AS answered,
      COALESCE(SUM(x.deficit_events) FILTER (
        WHERE x.is_deficit AND x.unhealable_at IS NULL AND x.exhausted_at IS NULL), 0)::BIGINT AS deficit_events,
      -- 1341 (#3070): an unresolved identity is counted apart (wh_integrity_identity_unresolved_by_origin).
      COUNT(*) FILTER (WHERE x.unhealable_at IS NOT NULL AND x.lost_reason IS DISTINCT FROM 'identity_unresolved')::BIGINT AS unhealable,
      -- 406 (#2260): the kinds; whatever none of the three names is unknown.
      COUNT(*) FILTER (WHERE x.is_deficit)::BIGINT AS deficits,
      COUNT(*) FILTER (WHERE NOT x.is_deficit AND x.deficit_events < 0)::BIGINT AS surpluses,
      COUNT(*) FILTER (WHERE NOT x.is_deficit AND x.deficit_events = 0)::BIGINT AS mismatches
    FROM __SCHEMA__.wh_integrity_ledger x
  ) l
  CROSS JOIN (
    SELECT
      COUNT(*)::BIGINT AS pending,
      GREATEST(COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN(q.queued_at))), 0), 0)::DOUBLE PRECISION AS oldest
    FROM __SCHEMA__.wh_integrity_deliveries q
  ) d;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_ledger_gauges(INTEGER) IS
'Ledger as a gauge: unhealed buckets, how many have exhausted their repair budget, the age of the oldest, the buckets awaiting the answer to a request and those answered and waiting for the next comparison (320); the integrity deliveries waiting for the maintainer with the age of the oldest (#2035); the deficit events left to heal in buckets repair can still act on, and the unhealable buckets (373, #2203); and the unhealed buckets by kind: deficit, surplus, digest mismatch and unknown, which add up to the total (406, #2260). 1341 (#3070): the unhealable buckets leave out unresolved identities, counted apart.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_identity_unresolved_by_origin');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SettledIdentityDifferenceSqlTests.cs:UnresolvedByOrigin_CountsEachOrigin_WhetherItNamesIds_AndItsOldestRowAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_identity_unresolved_by_origin()
RETURNS TABLE(origin_service_id UUID, origin_service_name TEXT, names_ids BOOLEAN, buckets BIGINT, oldest_lost_at TIMESTAMPTZ) AS $$
  -- The origin's name from its checkpoints, or its id when none was recorded.
  SELECT u.origin_service_id, COALESCE(k.origin_service_name, u.origin_service_id::text),
         __SCHEMA__.wh_origin_names_child_ids(u.origin_service_id), u.buckets, u.oldest
  FROM (SELECT l.origin_service_id, count(*)::bigint AS buckets, min(l.lost_at) AS oldest
        FROM __SCHEMA__.wh_integrity_ledger l
        WHERE l.lost_reason = 'identity_unresolved'
        GROUP BY l.origin_service_id) u
  LEFT JOIN __SCHEMA__.wh_integrity_known_origins k ON k.origin_service_id = u.origin_service_id;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_identity_unresolved_by_origin() IS
'1341 (#3070): the unresolved identity rows by origin: how many, the oldest, the origin''s name (its id when none was recorded), and whether it names its children''s ids (announced, or answered as such a release does).';
