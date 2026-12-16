-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1319_ARestoredEventsRemovalIsGivenBackWhereItsCutPutIt.sql
-- Date: 2026-12-13
-- Description: The events a restore before 1255 left counted as removed while it held them live are given back, per
--              (lane, tenant, type) group, where their cut put them, decided by digest and verified; and a removed count
--              with no event behind it is reported (#3074, the epoch half of #3072).
--
--              A cut counts what it removes twice over: in the stream's bucket (its carried part: the bucket's count and
--              digest less the events it still holds) and in the removed row of the epoch the event sat in (epoch -1 for a
--              received event cut without its origin position; a placement moves that part to its epoch later, 801). So
--              for every group the removed rows over every epoch, -1 included, sum to the carried parts of its buckets,
--              by count and by digest. A restore before 1255 of a stream whose carried detail had rolled off broke that:
--              it folded the events back into the bucket (doubling it, 1312 repairs it) and left them counted as removed
--              where their cut put them, which the position the fill gave them since does not name. 1312 now records the
--              events it folds out (wh_unreturned_removed_events) instead of taking them out of the epoch their position
--              names.
--
--                _wh_removed_group_parts   the group's sums: its removed rows, its buckets' carried parts (those that ever
--                                 carried), the carried parts on wholly live streams (1312's rule), and the recorded
--                                 events. One read of the group's buckets and of the events of the streams that carried.
--                wh_check_removed_row_group   the audit's two shapes of a removed count with no event behind it:
--                                 held-live (a carried part on a wholly live stream: events counted as removed that the
--                                 store holds) and unbalanced (the removed rows do not sum to the carried parts and the
--                                 recorded events). A finding names the group, the count, the streams, the candidate
--                                 epochs (-1 and the epochs of the held events' positions) and, for each, the removed
--                                 count no placement record explains. Kept in wh_removed_row_findings until the group
--                                 balances again.
--                wh_check_removed_row_groups   the bounded walk that checks every group once after the upgrade, from a
--                                 cursor, as 1312's mark walks streams; the maintenance step continues it.
--                wh_give_back_unreturned_removed   per group, once its marked buckets are repaired: the precondition
--                                 (removed rows = carried parts with the recorded events, no held-live part), then each
--                                 epoch the recorded events' positions name is decided by digest: their removal sits there
--                                 when the row less its placement records is exactly their fold, at epoch -1 when the row
--                                 is exactly its placement records. Every epoch it takes from must then hold exactly what
--                                 its placement records name (epoch -1: the carried events not placed yet). Only then are
--                                 the rows written, the sealed epochs refolded and the records deleted, in one
--                                 transaction. A group it cannot decide is queued for the rebuild from the archive (1320);
--                                 an unbalanced one keeps its records and is reported.
--
--              Cost: per group, one read of its buckets and of the events of its streams that carried; bounded per call.
--              Never on the emit, claim, inbox or apply path.
--
--              Rolling deploys: the functions and tables are new; only this release's maintenance step calls them. A give-
--              back takes the group's removed rows under lock, as every writer of them does.
--
-- Reversal: reversible (the down file drops the functions, the tables and the walk's settings)
-- Dependencies: 460 (wh_digest_epoch_removed, the carried columns, _wh_epoch_width), 592 (_wh_refold_epoch_if_drifted),
--               801 (wh_unplaced_carried_events), 1312 (wh_unreturned_removed_events, _wh_stream_is_wholly_live)
-- Objects: wh_removed_row_findings, wh_removed_rebuilds, _wh_removed_group_parts, wh_check_removed_row_group,
--          wh_check_removed_row_groups, wh_give_back_unreturned_removed; wh_settings rows removed_row_check_version and
--          removed_row_check_cursor
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_removed_row_findings (
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  shape             TEXT        NOT NULL,   -- held-live | unbalanced
  events            INTEGER     NOT NULL,   -- held-live: the events held live yet counted as removed; unbalanced: removed less carried
  streams           INTEGER     NOT NULL,
  candidate_epochs  BIGINT[]    NOT NULL,
  unrecorded        INTEGER[]   NOT NULL,   -- per candidate epoch: its removed count less its placement records
  found_at          TIMESTAMPTZ NOT NULL,
  updated_at        TIMESTAMPTZ NOT NULL,
  reported          BOOLEAN     NOT NULL DEFAULT false,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type)
);

COMMENT ON TABLE __SCHEMA__.wh_removed_row_findings IS
  '1319 (#3074): the groups whose removed counts have no event behind them: held-live (a carried part on a wholly live stream) or unbalanced (the removed rows do not sum to the carried parts and the recorded events). A row stays until the group balances again; reported once.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_removed_rebuilds (
  origin_service_id UUID        NOT NULL,
  scope_tenant      TEXT        NOT NULL,
  event_type        TEXT        NOT NULL,
  queued_at         TIMESTAMPTZ NOT NULL,
  listed            BOOLEAN     NOT NULL DEFAULT false,  -- the streams to read are listed (1320)
  refused_reason    TEXT        NULL,      -- NULL = waiting for the rebuild
  refused_at        TIMESTAMPTZ NULL,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type)
);

COMMENT ON TABLE __SCHEMA__.wh_removed_rebuilds IS
  '1319 (#3074): the groups whose recorded events the give-back could not place by digest, queued for the rebuild of their removed rows from the archive (1320). A refused rebuild keeps its reason for the report.';

INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
VALUES ('removed_row_check_version', '0', 'integer',
        'Gates the walk that checks every group''s removed rows against its carried parts once (#3074). 0 = to do, 1 = done.',
        NOW(), 'migration:1319_ARestoredEventsRemovalIsGivenBackWhereItsCutPutIt'),
       ('removed_row_check_cursor', '[]', 'string',
        'The last group the removed-row walk checked, as a JSON array [lane, tenant, type] (#3074, migration 1319).',
        NOW(), 'migration:1319_ARestoredEventsRemovalIsGivenBackWhereItsCutPutIt')
ON CONFLICT (setting_key) DO NOTHING;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('_wh_removed_group_parts');
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:LegitimateRemovals_RaiseNoFindingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_removed_group_parts(p_origin UUID, p_tenant TEXT, p_type TEXT)
RETURNS TABLE(removed_n BIGINT, removed_lo BIGINT, removed_hi BIGINT,
              carried_n BIGINT, carried_lo BIGINT, carried_hi BIGINT,
              live_n BIGINT, live_lo BIGINT, live_hi BIGINT, live_streams INTEGER,
              recorded_n BIGINT, recorded_lo BIGINT, recorded_hi BIGINT) AS $$
  WITH buckets AS (
    SELECT d.stream_id, d.event_count, d.digest_lo, d.digest_hi
    FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL
  ),
  held AS (
    SELECT es.stream_id,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 0)) AS lo,
           bit_xor(__SCHEMA__._wh_digest_lane(CASE WHEN es.supersede_key IS NULL THEN es.event_id ELSE __SCHEMA__._wh_slot_id(es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key) END, 1)) AS hi,
           COUNT(*) AS n
    FROM __SCHEMA__.wh_event_store es
    WHERE es.stream_id IN (SELECT b.stream_id FROM buckets b)
      AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_origin
      AND COALESCE(es.scope ->> 't', '') = p_tenant
      AND CASE WHEN es.supersede_key IS NULL THEN es.event_type ELSE COALESCE(es.supersede_slot_type, es.event_type) END = p_type
      AND __DIGEST_ELIGIBLE_V2__(es)
      AND (es.supersede_key IS NULL OR __SCHEMA__._wh_is_slot_anchor(es.event_id, es.stream_id, COALESCE(es.supersede_group, es.event_type), es.supersede_key, es.origin_service_id, es.origin_commit_sequence, es.version))
    GROUP BY 1
  ),
  parts AS (
    SELECT b.stream_id, b.event_count - COALESCE(h.n, 0) AS n, b.digest_lo # COALESCE(h.lo, 0) AS lo,
           b.digest_hi # COALESCE(h.hi, 0) AS hi
    FROM buckets b LEFT JOIN held h ON h.stream_id = b.stream_id
  ),
  live AS (
    SELECT p.* FROM parts p
    WHERE (p.n <> 0 OR p.lo <> 0 OR p.hi <> 0) AND __SCHEMA__._wh_stream_is_wholly_live(p.stream_id)
  )
  SELECT (SELECT COALESCE(SUM(r.removed_count), 0)::bigint FROM __SCHEMA__.wh_digest_epoch_removed r
          WHERE r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type),
         (SELECT COALESCE(bit_xor(r.removed_lo), 0) FROM __SCHEMA__.wh_digest_epoch_removed r
          WHERE r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type),
         (SELECT COALESCE(bit_xor(r.removed_hi), 0) FROM __SCHEMA__.wh_digest_epoch_removed r
          WHERE r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type),
         (SELECT COALESCE(SUM(p.n), 0)::bigint FROM parts p),
         (SELECT COALESCE(bit_xor(p.lo), 0) FROM parts p),
         (SELECT COALESCE(bit_xor(p.hi), 0) FROM parts p),
         (SELECT COALESCE(SUM(l.n), 0)::bigint FROM live l),
         (SELECT COALESCE(bit_xor(l.lo), 0) FROM live l),
         (SELECT COALESCE(bit_xor(l.hi), 0) FROM live l),
         (SELECT COUNT(*)::int FROM live l),
         (SELECT COUNT(*)::bigint FROM __SCHEMA__.wh_unreturned_removed_events u
          WHERE u.origin_service_id = p_origin AND u.scope_tenant = p_tenant AND u.event_type = p_type),
         (SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.digest_id, 0)), 0) FROM __SCHEMA__.wh_unreturned_removed_events u
          WHERE u.origin_service_id = p_origin AND u.scope_tenant = p_tenant AND u.event_type = p_type),
         (SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(u.digest_id, 1)), 0) FROM __SCHEMA__.wh_unreturned_removed_events u
          WHERE u.origin_service_id = p_origin AND u.scope_tenant = p_tenant AND u.event_type = p_type);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_removed_group_parts(UUID, TEXT, TEXT) IS
  '1319 (#3074): a (lane, tenant, type) group''s sums: its removed rows over every epoch, the carried parts of its buckets that ever carried (count and digest less the events the store holds), the carried parts on wholly live streams, and the events 1312 recorded.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_group');
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedCountForEventsHeldLive_IsReported_WithItsCandidateEpochsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ARemovedRowNoBucketCarried_IsReportedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:LegitimateRemovals_RaiseNoFindingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_group(
  p_origin UUID, p_tenant TEXT, p_type TEXT, p_now TIMESTAMPTZ
) RETURNS TABLE(shape TEXT, events INTEGER, streams INTEGER, candidate_epochs BIGINT[], unrecorded INTEGER[]) AS $$
#variable_conflict use_column
DECLARE
  v_parts RECORD;
  v_shape TEXT := 'none';
  v_events INTEGER := 0;
  v_streams INTEGER := 0;
  v_epochs BIGINT[] := ARRAY[]::BIGINT[];
  v_unrecorded INTEGER[] := ARRAY[]::INTEGER[];
  v_width BIGINT := __SCHEMA__._wh_epoch_width(p_origin);
BEGIN
  SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(p_origin, p_tenant, p_type);

  IF v_parts.live_streams > 0 THEN
    v_shape := 'held-live';
    v_events := v_parts.live_n::int;
    v_streams := v_parts.live_streams;
  ELSIF v_parts.removed_n <> v_parts.carried_n + v_parts.recorded_n
     OR v_parts.removed_lo <> v_parts.carried_lo # v_parts.recorded_lo
     OR v_parts.removed_hi <> v_parts.carried_hi # v_parts.recorded_hi THEN
    v_shape := 'unbalanced';
    v_events := (v_parts.removed_n - v_parts.carried_n - v_parts.recorded_n)::int;
  END IF;

  IF v_shape = 'none' THEN
    DELETE FROM __SCHEMA__.wh_removed_row_findings f
    WHERE f.origin_service_id = p_origin AND f.scope_tenant = p_tenant AND f.event_type = p_type;
    RETURN QUERY SELECT v_shape, 0, 0, ARRAY[]::BIGINT[], ARRAY[]::INTEGER[];
    RETURN;
  END IF;

  -- The candidate epochs: -1, and the epochs the held events' positions name (where a placement may have moved their
  -- part before the restore deleted its record); for an unbalanced group, every epoch holding a removed row. For each,
  -- the removed count no placement record explains.
  WITH held_epochs AS (
    SELECT DISTINCT COALESCE(es.supersede_slot_at,
                             CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) / v_width AS epoch
    FROM __SCHEMA__.wh_stream_digests d
    JOIN __SCHEMA__.wh_event_store es ON es.stream_id = d.stream_id
    WHERE v_shape = 'held-live'
      AND d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL
      AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = p_origin
      AND COALESCE(es.scope ->> 't', '') = p_tenant
      AND __SCHEMA__._wh_stream_is_wholly_live(d.stream_id)
  ),
  epochs AS (
    SELECT -1::bigint AS epoch
    UNION
    SELECT h.epoch FROM held_epochs h WHERE h.epoch IS NOT NULL
    UNION
    SELECT r.epoch_id FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE v_shape = 'unbalanced' AND r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type
  ),
  counted AS (
    SELECT e.epoch,
           COALESCE((SELECT r.removed_count FROM __SCHEMA__.wh_digest_epoch_removed r
                     WHERE r.origin_service_id = p_origin AND r.scope_tenant = p_tenant AND r.event_type = p_type
                       AND r.epoch_id = e.epoch), 0)
           - (SELECT COUNT(*) FROM __SCHEMA__.wh_unplaced_carried_events u
              WHERE u.origin_service_id = p_origin AND u.scope_tenant = p_tenant AND u.event_type = p_type
                AND CASE WHEN u.placed_position IS NULL THEN -1 ELSE u.placed_position / v_width END = e.epoch) AS unrecorded
    FROM epochs e
  )
  SELECT array_agg(c.epoch ORDER BY c.epoch), array_agg(c.unrecorded::int ORDER BY c.epoch) INTO v_epochs, v_unrecorded
  FROM counted c;

  IF v_shape = 'unbalanced' THEN
    SELECT COUNT(DISTINCT d.stream_id)::int INTO v_streams
    FROM __SCHEMA__.wh_stream_digests d
    WHERE d.origin_service_id = p_origin AND d.scope_tenant = p_tenant AND d.event_type = p_type AND d.carried_at IS NOT NULL;
  END IF;

  INSERT INTO __SCHEMA__.wh_removed_row_findings AS f
    (origin_service_id, scope_tenant, event_type, shape, events, streams, candidate_epochs, unrecorded, found_at, updated_at)
  VALUES (p_origin, p_tenant, p_type, v_shape, v_events, v_streams, v_epochs, v_unrecorded, p_now, p_now)
  ON CONFLICT (origin_service_id, scope_tenant, event_type) DO UPDATE SET
    reported = f.reported AND f.shape = EXCLUDED.shape AND f.events = EXCLUDED.events,
    shape = EXCLUDED.shape, events = EXCLUDED.events, streams = EXCLUDED.streams,
    candidate_epochs = EXCLUDED.candidate_epochs, unrecorded = EXCLUDED.unrecorded, updated_at = EXCLUDED.updated_at;

  RETURN QUERY SELECT v_shape, v_events, v_streams, v_epochs, v_unrecorded;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_group(UUID, TEXT, TEXT, TIMESTAMPTZ) IS
  '1319 (#3074): checks one group for a removed count with no event behind it: held-live (a carried part on a wholly live stream) or unbalanced (its removed rows do not sum to its carried parts and recorded events). Records or clears the finding; returns the shape (none when balanced), the count, the streams, the candidate epochs and each one''s removed count no placement record explains.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_check_removed_row_groups');
-- The walk: the next p_limit groups after its cursor, in (lane, tenant, type) order, from the groups any bucket that ever
-- carried or any removed row names. visited 0 when the walk is done, -1 when another caller holds the cursor.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs:TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_check_removed_row_groups(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(visited INTEGER, found INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_version_key CONSTANT TEXT := 'removed_row_check_version';
  c_cursor_key CONSTANT TEXT := 'removed_row_check_cursor';
  v_cursor JSONB;
  v_o UUID;
  v_t TEXT;
  v_ty TEXT;
  v_next RECORD;
  v_visited INTEGER := 0;
  v_found INTEGER := 0;
  v_shape TEXT;
BEGIN
  IF COALESCE((SELECT s.setting_value::INTEGER FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_version_key), 0) >= 1 THEN
    RETURN QUERY SELECT 0, 0;
    RETURN;
  END IF;
  SELECT s.setting_value::jsonb INTO v_cursor
  FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key
  FOR UPDATE SKIP LOCKED;
  IF NOT FOUND THEN
    IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_settings s WHERE s.setting_key = c_cursor_key) THEN
      RETURN QUERY SELECT -1, 0;
      RETURN;
    END IF;
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_cursor_key, '[]', 'string',
            'The last group the removed-row walk checked, as a JSON array [lane, tenant, type] (#3074, migration 1319).',
            NOW(), 'wh_check_removed_row_groups')
    ON CONFLICT (setting_key) DO NOTHING;
    v_cursor := '[]'::jsonb;
  END IF;
  IF jsonb_array_length(v_cursor) = 3 THEN
    v_o := (v_cursor ->> 0)::uuid;
    v_t := v_cursor ->> 1;
    v_ty := v_cursor ->> 2;
  ELSE
    v_o := __EMPTY_UUID__::uuid;
    v_t := '';
    v_ty := '';
  END IF;

  LOOP
    EXIT WHEN v_visited >= GREATEST(p_limit, 1);
    SELECT g.o, g.t, g.ty INTO v_next
    FROM (
      (SELECT d.origin_service_id AS o, d.scope_tenant AS t, d.event_type AS ty
       FROM __SCHEMA__.wh_stream_digests d
       WHERE (d.origin_service_id, d.scope_tenant, d.event_type) > (v_o, v_t, v_ty)
       ORDER BY d.origin_service_id, d.scope_tenant, d.event_type
       LIMIT 1)
      UNION ALL
      (SELECT r.origin_service_id, r.scope_tenant, r.event_type
       FROM __SCHEMA__.wh_digest_epoch_removed r
       WHERE (r.origin_service_id, r.scope_tenant, r.event_type) > (v_o, v_t, v_ty)
       ORDER BY r.origin_service_id, r.scope_tenant, r.event_type
       LIMIT 1)
    ) g
    ORDER BY g.o, g.t, g.ty
    LIMIT 1;
    EXIT WHEN NOT FOUND;
    v_o := v_next.o;
    v_t := v_next.t;
    v_ty := v_next.ty;
    v_visited := v_visited + 1;
    SELECT c.shape INTO v_shape FROM __SCHEMA__.wh_check_removed_row_group(v_o, v_t, v_ty, p_now) c;
    IF v_shape <> 'none' THEN
      v_found := v_found + 1;
    END IF;
  END LOOP;

  UPDATE __SCHEMA__.wh_settings
  SET setting_value = jsonb_build_array(v_o, v_t, v_ty)::text, updated_at = NOW(), updated_by = 'wh_check_removed_row_groups'
  WHERE setting_key = c_cursor_key AND v_visited > 0;

  IF v_visited < GREATEST(p_limit, 1) THEN
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES (c_version_key, '1', 'integer',
            'Gates the walk that checks every group''s removed rows against its carried parts once (#3074). 0 = to do, 1 = done.',
            NOW(), 'wh_check_removed_row_groups')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1', updated_at = NOW(), updated_by = 'wh_check_removed_row_groups';
  END IF;

  RETURN QUERY SELECT v_visited, v_found;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_check_removed_row_groups(INTEGER, TIMESTAMPTZ) IS
  '1319 (#3074): one bounded slice of the walk that checks every (lane, tenant, type) group once for a removed count with no event behind it (wh_check_removed_row_group), from its cursor. Returns visited (0 when done, -1 when another caller holds the cursor) and found.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_give_back_unreturned_removed');
-- One row per group it took: given-back (written), undecided (queued for the rebuild from the archive) or unbalanced
-- (the precondition failed: nothing written, the records kept). events = the group's recorded events.
-- <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:ADoubledEventCutWithoutItsPosition_IsGivenBackFromTheOpenWindow_NotFromTheEpochItsPositionNowNamesAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:AGroupWhoseEpochsDecideByDigest_GivesEachEventBackWhereItsRemovalSits_AndVerifiesTheTotalAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:AGroupItCannotDecide_IsRebuiltFromTheArchive_AndVerifiedBeforeItIsWrittenAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_give_back_unreturned_removed(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(outcome TEXT, origin_service_id UUID, scope_tenant TEXT, event_type TEXT, events INTEGER) AS $$
#variable_conflict use_column
DECLARE
  v_group RECORD;
  v_parts RECORD;
  v_width BIGINT;
  v_outcome TEXT;
  v_n INTEGER;
  v_bad INTEGER;
  v_ids UUID[];        -- the plan: each recorded event, where its removal sits, and whether that was decided
  v_epochs BIGINT[];
  v_decided BOOLEAN[];
BEGIN
  FOR v_group IN
    SELECT g.o, g.t, g.ty
    FROM (
      SELECT DISTINCT u.origin_service_id AS o, u.scope_tenant AS t, u.event_type AS ty
      FROM __SCHEMA__.wh_unreturned_removed_events u
    ) g
    WHERE NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_doubled_digest_buckets m
        WHERE m.origin_service_id = g.o AND m.scope_tenant = g.t AND m.event_type = g.ty AND m.refused_reason IS NULL)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_removed_rebuilds b
        WHERE b.origin_service_id = g.o AND b.scope_tenant = g.t AND b.event_type = g.ty)
    ORDER BY g.o, g.t, g.ty
    LIMIT GREATEST(p_limit, 0)
  LOOP
    v_width := __SCHEMA__._wh_epoch_width(v_group.o);
    -- Every writer of the group's removed rows (a cut, a placement, a restore) waits while the group is decided.
    PERFORM 1 FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
    ORDER BY r.epoch_id
    FOR UPDATE;
    SELECT COUNT(*)::int INTO v_n FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;

    SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(v_group.o, v_group.t, v_group.ty);
    IF v_parts.live_streams > 0
       OR v_parts.removed_n <> v_parts.carried_n + v_parts.recorded_n
       OR v_parts.removed_lo <> v_parts.carried_lo # v_parts.recorded_lo
       OR v_parts.removed_hi <> v_parts.carried_hi # v_parts.recorded_hi THEN
      RETURN QUERY SELECT 'unbalanced'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    -- Where each recorded event's removal sits: decided per epoch its position names, by digest; an event with no
    -- position, or whose epoch's row is exactly its placement records, at -1.
    WITH ghosts AS (
      SELECT u.digest_id,
             COALESCE(es.supersede_slot_at,
                      CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END) / v_width AS epoch,
             es.event_id IS NOT NULL AS live
      FROM __SCHEMA__.wh_unreturned_removed_events u
      LEFT JOIN __SCHEMA__.wh_event_store es ON es.event_id = u.event_id
      WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty
    ),
    per_epoch AS (
      SELECT g.epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(g.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(g.digest_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM ghosts g WHERE g.epoch IS NOT NULL GROUP BY 1
    ),
    decided AS (
      SELECT x.epoch,
             CASE
               WHEN (COALESCE(r.removed_lo, 0) # pl.lo) = x.lo AND (COALESCE(r.removed_hi, 0) # pl.hi) = x.hi
                    AND COALESCE(r.removed_count, 0) - pl.n = x.n THEN x.epoch
               WHEN COALESCE(r.removed_lo, 0) = pl.lo AND COALESCE(r.removed_hi, 0) = pl.hi
                    AND COALESCE(r.removed_count, 0) = pl.n THEN -1
             END AS sits_at
      FROM per_epoch x
      LEFT JOIN __SCHEMA__.wh_digest_epoch_removed r
        ON r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty AND r.epoch_id = x.epoch
      CROSS JOIN LATERAL (
        SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 0)), 0) AS lo,
               COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 1)), 0) AS hi,
               COUNT(*)::int AS n
        FROM __SCHEMA__.wh_unplaced_carried_events c
        WHERE c.origin_service_id = v_group.o AND c.scope_tenant = v_group.t AND c.event_type = v_group.ty
          AND c.placed_position IS NOT NULL AND c.placed_position / v_width = x.epoch
      ) pl
    )
    SELECT array_agg(g.digest_id ORDER BY g.digest_id),
           array_agg(CASE WHEN g.epoch IS NULL THEN -1 ELSE d.sits_at END ORDER BY g.digest_id),
           array_agg(g.live AND (g.epoch IS NULL OR d.sits_at IS NOT NULL) ORDER BY g.digest_id)
      INTO v_ids, v_epochs, v_decided
    FROM ghosts g
    LEFT JOIN decided d ON d.epoch = g.epoch;

    -- Every epoch it takes from must then hold exactly what its records name: a placed epoch its placement records, epoch
    -- -1 the carried events not placed yet.
    SELECT COUNT(*)::int INTO v_bad
    FROM (
      SELECT p.epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM unnest(v_ids, v_epochs, v_decided) AS p(digest_id, epoch, decided)
      WHERE p.decided
      GROUP BY 1
    ) x
    LEFT JOIN __SCHEMA__.wh_digest_epoch_removed r
      ON r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty AND r.epoch_id = x.epoch
    CROSS JOIN LATERAL (
      SELECT COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 0)), 0) AS lo,
             COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(c.digest_id, 1)), 0) AS hi,
             COUNT(*)::int AS n
      FROM __SCHEMA__.wh_unplaced_carried_events c
      WHERE c.origin_service_id = v_group.o AND c.scope_tenant = v_group.t AND c.event_type = v_group.ty
        AND CASE WHEN c.placed_position IS NULL THEN -1 ELSE c.placed_position / v_width END = x.epoch
    ) rec
    WHERE (COALESCE(r.removed_lo, 0) # x.lo) <> rec.lo OR (COALESCE(r.removed_hi, 0) # x.hi) <> rec.hi
       OR COALESCE(r.removed_count, 0) - x.n <> rec.n;

    IF false = ANY(v_decided) OR v_bad > 0 THEN
      INSERT INTO __SCHEMA__.wh_removed_rebuilds (origin_service_id, scope_tenant, event_type, queued_at)
      VALUES (v_group.o, v_group.t, v_group.ty, p_now)
      ON CONFLICT ON CONSTRAINT wh_removed_rebuilds_pkey DO NOTHING;
      RETURN QUERY SELECT 'undecided'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    UPDATE __SCHEMA__.wh_digest_epoch_removed r
    SET removed_lo = r.removed_lo # x.lo, removed_hi = r.removed_hi # x.hi, removed_count = r.removed_count - x.n,
        updated_at = p_now
    FROM (
      SELECT p.epoch,
             bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 0)) AS lo, bit_xor(__SCHEMA__._wh_digest_lane(p.digest_id, 1)) AS hi,
             COUNT(*)::int AS n
      FROM unnest(v_ids, v_epochs) AS p(digest_id, epoch) GROUP BY 1
    ) x
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty AND r.epoch_id = x.epoch;

    DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
      AND r.removed_count <= 0 AND r.removed_lo = 0 AND r.removed_hi = 0;

    -- Each sealed epoch a removal left is refolded, as a placement or a restore refolds the epoch it changes.
    PERFORM __SCHEMA__._wh_refold_epoch_if_drifted(v_group.o, x.epoch, f.epoch_width, p_now)
    FROM (SELECT DISTINCT p.epoch FROM unnest(v_epochs) AS p(epoch) WHERE p.epoch >= 0) x
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = v_group.o
    WHERE x.epoch <= f.closed_through_epoch
    ORDER BY x.epoch;

    DELETE FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;

    -- The group balances again: a finding it carried is cleared by the same check that recorded it.
    PERFORM 1 FROM __SCHEMA__.wh_check_removed_row_group(v_group.o, v_group.t, v_group.ty, p_now);

    RETURN QUERY SELECT 'given-back'::text, v_group.o, v_group.t, v_group.ty, v_n;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_give_back_unreturned_removed(INTEGER, TIMESTAMPTZ) IS
  '1319 (#3074): for at most p_limit groups whose recorded events (1312) wait and whose marked buckets are repaired: verifies the group balances, decides by digest where each recorded event''s removal sits (the epoch its position names, or -1), verifies every epoch it takes from then holds exactly what its records name, and only then takes them out, refolds the sealed epochs and deletes the records. Undecided groups are queued for the rebuild from the archive; unbalanced ones keep their records. One row per group taken.';

-- The upgrade's own slice of the walk; the maintenance step continues it from the cursor.
SELECT * FROM __SCHEMA__.wh_check_removed_row_groups(100, NOW());
