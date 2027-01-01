-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1320_AGroupTheGiveBackCannotDecideIsRebuiltFromTheArchive.sql
-- Date: 2026-12-13
-- Description: A group whose restored events' removal the give-back cannot place by digest has its removed rows rebuilt
--              from the archive, read back only, verified before anything is written (#3074).
--
--              The give-back (1319) decides where a restored event's removal sits only when the database names it: an
--              epoch's row is exactly its placement records with or without the event. When a restore deleted the
--              placement records of events now held live, and an epoch also holds removals no record names (an event cut
--              with its position), only the archive still says where each removed event sat. So the group's removed rows
--              are rebuilt from what its archive holds: every event the group's carried buckets removed, at the epoch its
--              position at the cut names, else its placement record's, else -1. Nothing changes state: no stream is
--              restored.
--
--                wh_removed_rebuild_streams   (new) the streams of a queued group whose carried part an archive holds,
--                                 and where (the database archive, read here, or objects, read by the maintenance
--                                 step's read-back), and whether each is read
--                wh_removed_rebuild_lines     (new) each event read back for a group, at its epoch
--                wh_archive_manifest.removed_rebuild_owed   (new) an object a queued group needs read; the read-back walks
--                                 it with the objects that owe their positions or carried events
--                idx_archive_manifest_unindexed   908's walk index, with the new flag in its predicate
--                wh_record_removed_rebuild_lines   the read-back's record of one object's lines for every group that
--                                 needs its stream
--                wh_rebuild_removed_rows   per queued group: lists its streams once (a carried part no archive holds, a
--                                 superseding event, or one held live refuses the group), stages the database archive's
--                                 lines, and once every stream is read decides: the lines must sum to the group's
--                                 carried parts, and the rows they replace must differ from them by exactly the recorded
--                                 events, by count and by digest. Only then are the rows rewritten, the sealed epochs
--                                 that changed refolded, and the records deleted, in one transaction. Any other result is
--                                 never written: the group is refused with its reason, and stays reported.
--
--              Cost: one read of the group's archive, bounded per call by the groups taken; objects are read by the
--              read-back's existing walk, under its time budget. Never on the emit, claim, inbox or apply path.
--
--              Rolling deploys: the flag defaults to false, which an earlier release's read-back never reads; its walk's
--              predicate implies the new index's, so it still uses it.
--
-- Reversal: reversible (the down file drops the functions, the tables and the column, and restores 908's index)
-- Dependencies: 268 (wh_archive_manifest), 801 (wh_unplaced_carried_events), 908 (idx_archive_manifest_unindexed),
--               1312 (wh_unreturned_removed_events), 1319 (wh_removed_rebuilds, _wh_removed_group_parts)
-- Objects: wh_removed_rebuild_streams, wh_removed_rebuild_lines, wh_archive_manifest.removed_rebuild_owed,
--          idx_archive_manifest_unindexed, wh_record_removed_rebuild_lines, wh_rebuild_removed_rows
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_removed_rebuild_streams (
  origin_service_id UUID    NOT NULL,
  scope_tenant      TEXT    NOT NULL,
  event_type        TEXT    NOT NULL,
  stream_id         UUID    NOT NULL,
  source            TEXT    NOT NULL,   -- table (wh_event_archive) | object (wh_archive_manifest)
  read              BOOLEAN NOT NULL DEFAULT false,
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, stream_id)
);

CREATE INDEX IF NOT EXISTS idx_removed_rebuild_streams_stream ON __SCHEMA__.wh_removed_rebuild_streams (stream_id);

COMMENT ON TABLE __SCHEMA__.wh_removed_rebuild_streams IS
  '1320 (#3074): the streams of a group queued for the rebuild of its removed rows whose carried part an archive holds, where (table or object), and whether each is read back.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_removed_rebuild_lines (
  origin_service_id UUID   NOT NULL,
  scope_tenant      TEXT   NOT NULL,
  event_type        TEXT   NOT NULL,
  digest_id         UUID   NOT NULL,
  epoch             BIGINT NOT NULL,   -- where its removal sits: its position at the cut, else its placement, else -1
  PRIMARY KEY (origin_service_id, scope_tenant, event_type, digest_id)
);

COMMENT ON TABLE __SCHEMA__.wh_removed_rebuild_lines IS
  '1320 (#3074): each archived event read back for a group queued for the rebuild of its removed rows, at the epoch its removal sits in. Removed once the group is decided.';

ALTER TABLE __SCHEMA__.wh_archive_manifest ADD COLUMN IF NOT EXISTS removed_rebuild_owed BOOLEAN NOT NULL DEFAULT false;

COMMENT ON COLUMN __SCHEMA__.wh_archive_manifest.removed_rebuild_owed IS
  '1320 (#3074): a group queued for the rebuild of its removed rows needs this object read back; the archived-position read-back reads it and clears the flag.';

DROP INDEX IF EXISTS __SCHEMA__.idx_archive_manifest_unindexed;
CREATE INDEX IF NOT EXISTS idx_archive_manifest_unindexed
  ON __SCHEMA__.wh_archive_manifest (location_id, stream_id, first_version)
  WHERE NOT positions_indexed OR NOT carried_indexed OR removed_rebuild_owed;

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_record_removed_rebuild_lines');
-- The read-back's record of one object (p_stream_id, p_first_version): each line, received or written here, for every
-- queued group that needs the stream, at the epoch its removal sits in. Returns whether the object was still owed.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Rebuild_AGroupItCannotDecide_IsReadBackFromItsObjects_AndRebuiltAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_removed_rebuild_lines(
  p_stream_id UUID,
  p_first_version BIGINT,
  p_event_ids UUID[],
  p_origins UUID[],
  p_scopes TEXT[],
  p_event_types TEXT[],
  p_flags INTEGER[],
  p_positions BIGINT[]
) RETURNS BOOLEAN AS $$
DECLARE
  c_flag_superseding CONSTANT INTEGER := 128;  -- EventFlags.Superseding (1 << 7)
  v_marked INTEGER;
BEGIN
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  UPDATE __SCHEMA__.wh_archive_manifest m
  SET removed_rebuild_owed = false
  WHERE m.stream_id = p_stream_id AND m.first_version = p_first_version AND m.removed_rebuild_owed;
  GET DIAGNOSTICS v_marked = ROW_COUNT;
  IF v_marked = 0 THEN
    RETURN false;
  END IF;

  -- A superseding event counts as its key's slot, which a line does not carry: its group cannot be rebuilt.
  UPDATE __SCHEMA__.wh_removed_rebuilds b
  SET refused_reason = 'superseding', refused_at = NOW()
  FROM unnest(p_origins, p_scopes, p_event_types, p_flags) AS e(origin, scope, event_type, flags)
  JOIN __SCHEMA__.wh_removed_rebuild_streams s
    ON s.stream_id = p_stream_id AND s.origin_service_id = COALESCE(e.origin, __EMPTY_UUID__::uuid)
   AND s.scope_tenant = COALESCE(e.scope::jsonb ->> 't', '') AND s.event_type = e.event_type
  WHERE COALESCE(e.flags, 0) & c_flag_superseding <> 0
    AND b.origin_service_id = s.origin_service_id AND b.scope_tenant = s.scope_tenant AND b.event_type = s.event_type
    AND b.refused_reason IS NULL;

  INSERT INTO __SCHEMA__.wh_removed_rebuild_lines (origin_service_id, scope_tenant, event_type, digest_id, epoch)
  SELECT s.origin_service_id, s.scope_tenant, s.event_type, e.event_id,
         CASE WHEN e.pos IS NOT NULL THEN e.pos / __SCHEMA__._wh_epoch_width(s.origin_service_id)
              WHEN u.placed_position IS NOT NULL THEN u.placed_position / __SCHEMA__._wh_epoch_width(s.origin_service_id)
              ELSE -1 END
  FROM unnest(p_event_ids, p_origins, p_scopes, p_event_types, p_flags, p_positions)
    AS e(event_id, origin, scope, event_type, flags, pos)
  JOIN __SCHEMA__.wh_removed_rebuild_streams s
    ON s.stream_id = p_stream_id AND s.origin_service_id = COALESCE(e.origin, __EMPTY_UUID__::uuid)
   AND s.scope_tenant = COALESCE(e.scope::jsonb ->> 't', '') AND s.event_type = e.event_type
  LEFT JOIN __SCHEMA__.wh_unplaced_carried_events u ON u.event_id = e.event_id
  WHERE __DIGEST_ELIGIBLE_V2__(e) AND COALESCE(e.flags, 0) & c_flag_superseding = 0
  ORDER BY 1, 2, 3, 4
  ON CONFLICT (origin_service_id, scope_tenant, event_type, digest_id) DO NOTHING;

  UPDATE __SCHEMA__.wh_removed_rebuild_streams s
  SET read = true
  WHERE s.stream_id = p_stream_id AND s.source = 'object'
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = p_stream_id AND m.removed_rebuild_owed);
  RETURN true;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_removed_rebuild_lines(UUID, BIGINT, UUID[], UUID[], TEXT[], TEXT[], INTEGER[], BIGINT[]) IS
  '1320 (#3074): records the lines of one archived object for every group queued for the rebuild of its removed rows that needs the stream, each at the epoch its removal sits in (its position at the cut, else its placement record''s, else -1), and clears the object''s flag. FALSE when the object was no longer owed.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_rebuild_removed_rows');
-- One row per group it took: rebuilt (written), reading (objects still to be read back) or refused (kept with its
-- reason; nothing written). events = the group's recorded events.
-- <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.UnreturnedRemovals.cs:AGroupItCannotDecide_IsRebuiltFromTheArchive_AndVerifiedBeforeItIsWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchivedCarriedEventsTests.cs:Rebuild_AGroupItCannotDecide_IsReadBackFromItsObjects_AndRebuiltAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_rebuild_removed_rows(p_limit INTEGER, p_now TIMESTAMPTZ)
RETURNS TABLE(outcome TEXT, origin_service_id UUID, scope_tenant TEXT, event_type TEXT, events INTEGER) AS $$
#variable_conflict use_column
DECLARE
  c_flag_superseding CONSTANT INTEGER := 128;
  v_group RECORD;
  v_parts RECORD;
  v_lines RECORD;
  v_width BIGINT;
  v_reason TEXT;
  v_n INTEGER;
  v_epochs BIGINT[];   -- the rows the archive names, against the rows they replace
  v_los BIGINT[];
  v_his BIGINT[];
  v_ns INTEGER[];
  v_changed BOOLEAN[];
BEGIN
  FOR v_group IN
    SELECT b.origin_service_id AS o, b.scope_tenant AS t, b.event_type AS ty, b.listed
    FROM __SCHEMA__.wh_removed_rebuilds b
    WHERE b.refused_reason IS NULL
    ORDER BY b.queued_at, b.origin_service_id, b.scope_tenant, b.event_type
    LIMIT GREATEST(p_limit, 0)
    FOR UPDATE SKIP LOCKED
  LOOP
    v_width := __SCHEMA__._wh_epoch_width(v_group.o);
    v_reason := NULL;
    SELECT COUNT(*)::int INTO v_n FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;

    IF NOT v_group.listed THEN
      -- The streams whose carried part an archive must hold: the group's buckets that carried something not live.
      WITH buckets AS (
        SELECT d.stream_id, d.event_count, d.digest_lo, d.digest_hi
        FROM __SCHEMA__.wh_stream_digests d
        WHERE d.origin_service_id = v_group.o AND d.scope_tenant = v_group.t AND d.event_type = v_group.ty
          AND d.carried_at IS NOT NULL
      ),
      held AS (
        SELECT es.stream_id, bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 0)) AS lo,
               bit_xor(__SCHEMA__._wh_digest_lane(es.event_id, 1)) AS hi, COUNT(*) AS n
        FROM __SCHEMA__.wh_event_store es
        WHERE es.stream_id IN (SELECT b.stream_id FROM buckets b)
          AND COALESCE(es.origin_service_id, __EMPTY_UUID__::uuid) = v_group.o
          AND COALESCE(es.scope ->> 't', '') = v_group.t AND es.event_type = v_group.ty
          AND __DIGEST_ELIGIBLE_V2__(es)
        GROUP BY 1
      ),
      carried AS (
        SELECT b.stream_id,
               CASE WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive a WHERE a.stream_id = b.stream_id) THEN 'table'
                    WHEN EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest m WHERE m.stream_id = b.stream_id) THEN 'object'
               END AS source
        FROM buckets b LEFT JOIN held h ON h.stream_id = b.stream_id
        WHERE b.event_count - COALESCE(h.n, 0) <> 0 OR (b.digest_lo # COALESCE(h.lo, 0)) <> 0
           OR (b.digest_hi # COALESCE(h.hi, 0)) <> 0
      )
      INSERT INTO __SCHEMA__.wh_removed_rebuild_streams (origin_service_id, scope_tenant, event_type, stream_id, source)
      SELECT v_group.o, v_group.t, v_group.ty, c.stream_id, COALESCE(c.source, 'none')
      FROM carried c
      ORDER BY c.stream_id
      ON CONFLICT (origin_service_id, scope_tenant, event_type, stream_id) DO NOTHING;

      IF EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
                 WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
                   AND s.source = 'none') THEN
        v_reason := 'not-archived';
      ELSIF EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
                    WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
                      AND __SCHEMA__._wh_stream_is_wholly_live(s.stream_id)) THEN
        v_reason := 'held-live';
      ELSE
        UPDATE __SCHEMA__.wh_archive_manifest m
        SET removed_rebuild_owed = true
        FROM __SCHEMA__.wh_removed_rebuild_streams s
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'object' AND m.stream_id = s.stream_id;
        UPDATE __SCHEMA__.wh_removed_rebuilds b
        SET listed = true
        WHERE b.origin_service_id = v_group.o AND b.scope_tenant = v_group.t AND b.event_type = v_group.ty;
      END IF;
    END IF;

    IF v_reason IS NULL THEN
      -- The database archive is read here, each stream once.
      IF EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
        JOIN __SCHEMA__.wh_event_archive a ON a.stream_id = s.stream_id
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'table' AND NOT s.read
          AND COALESCE(a.origin_service_id, __EMPTY_UUID__::uuid) = v_group.o
          AND COALESCE(a.scope ->> 't', '') = v_group.t AND a.event_type = v_group.ty
          AND COALESCE(a.flags, 0) & c_flag_superseding <> 0) THEN
        v_reason := 'superseding';
      ELSE
        INSERT INTO __SCHEMA__.wh_removed_rebuild_lines (origin_service_id, scope_tenant, event_type, digest_id, epoch)
        SELECT v_group.o, v_group.t, v_group.ty, a.event_id,
               CASE WHEN COALESCE(CASE WHEN a.origin_service_id IS NULL THEN a.commit_sequence ELSE a.origin_commit_sequence END, -1) >= 0
                      THEN (CASE WHEN a.origin_service_id IS NULL THEN a.commit_sequence ELSE a.origin_commit_sequence END) / v_width
                    WHEN u.placed_position IS NOT NULL THEN u.placed_position / v_width
                    ELSE -1 END
        FROM __SCHEMA__.wh_removed_rebuild_streams s
        JOIN __SCHEMA__.wh_event_archive a ON a.stream_id = s.stream_id
        LEFT JOIN __SCHEMA__.wh_unplaced_carried_events u ON u.event_id = a.event_id
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'table' AND NOT s.read
          AND COALESCE(a.origin_service_id, __EMPTY_UUID__::uuid) = v_group.o
          AND COALESCE(a.scope ->> 't', '') = v_group.t AND a.event_type = v_group.ty
          AND __DIGEST_ELIGIBLE_V2__(a)
        ORDER BY 4
        ON CONFLICT (origin_service_id, scope_tenant, event_type, digest_id) DO NOTHING;
        UPDATE __SCHEMA__.wh_removed_rebuild_streams s
        SET read = true
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
          AND s.source = 'table' AND NOT s.read;
      END IF;
    END IF;

    IF v_reason IS NULL AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams s
        WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty AND NOT s.read) THEN
      RETURN QUERY SELECT 'reading'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    IF v_reason IS NULL THEN
      -- Every writer of the group's removed rows waits while it is decided.
      PERFORM 1 FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
      ORDER BY r.epoch_id
      FOR UPDATE;
      SELECT * INTO v_parts FROM __SCHEMA__._wh_removed_group_parts(v_group.o, v_group.t, v_group.ty);
      SELECT COALESCE(SUM(1), 0)::bigint AS n,
             COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 0)), 0) AS lo,
             COALESCE(bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 1)), 0) AS hi
        INTO v_lines
      FROM __SCHEMA__.wh_removed_rebuild_lines l
      WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty;
      -- What the archive holds must be exactly the carried parts, and what it replaces must differ from it by exactly the
      -- recorded events.
      IF v_parts.live_streams > 0
         OR v_lines.n <> v_parts.carried_n OR v_lines.lo <> v_parts.carried_lo OR v_lines.hi <> v_parts.carried_hi THEN
        v_reason := 'unverified';
      ELSIF v_parts.removed_n - v_lines.n <> v_parts.recorded_n
         OR (v_parts.removed_lo # v_lines.lo) <> v_parts.recorded_lo OR (v_parts.removed_hi # v_lines.hi) <> v_parts.recorded_hi THEN
        v_reason := 'unbalanced';
      END IF;
    END IF;

    IF v_reason IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_removed_rebuilds b
      SET refused_reason = v_reason, refused_at = p_now
      WHERE b.origin_service_id = v_group.o AND b.scope_tenant = v_group.t AND b.event_type = v_group.ty;
      UPDATE __SCHEMA__.wh_archive_manifest m
      SET removed_rebuild_owed = false
      FROM __SCHEMA__.wh_removed_rebuild_streams s
      WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty
        AND m.stream_id = s.stream_id AND m.removed_rebuild_owed
        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_removed_rebuild_streams o
                        JOIN __SCHEMA__.wh_removed_rebuilds q
                          ON q.origin_service_id = o.origin_service_id AND q.scope_tenant = o.scope_tenant
                         AND q.event_type = o.event_type AND q.refused_reason IS NULL
                        WHERE o.stream_id = s.stream_id
                          AND (o.origin_service_id, o.scope_tenant, o.event_type) <> (v_group.o, v_group.t, v_group.ty));
      DELETE FROM __SCHEMA__.wh_removed_rebuild_lines l
      WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty;
      DELETE FROM __SCHEMA__.wh_removed_rebuild_streams s
      WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty;
      RETURN QUERY SELECT 'refused'::text, v_group.o, v_group.t, v_group.ty, v_n;
      CONTINUE;
    END IF;

    -- The rows become what the archive holds, epoch by epoch; each sealed epoch whose row changed is refolded.
    SELECT array_agg(w.epoch ORDER BY w.epoch), array_agg(w.lo ORDER BY w.epoch), array_agg(w.hi ORDER BY w.epoch),
           array_agg(w.n ORDER BY w.epoch), array_agg(w.changed ORDER BY w.epoch)
      INTO v_epochs, v_los, v_his, v_ns, v_changed
    FROM (
    SELECT COALESCE(x.epoch, r.epoch_id) AS epoch, COALESCE(x.lo, 0) AS lo, COALESCE(x.hi, 0) AS hi, COALESCE(x.n, 0) AS n,
           r.epoch_id IS NULL OR x.epoch IS NULL OR r.removed_lo <> x.lo OR r.removed_hi <> x.hi OR r.removed_count <> x.n AS changed
    FROM (
      SELECT l.epoch, bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 0)) AS lo,
             bit_xor(__SCHEMA__._wh_digest_lane(l.digest_id, 1)) AS hi, COUNT(*)::int AS n
      FROM __SCHEMA__.wh_removed_rebuild_lines l
      WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty
      GROUP BY 1
    ) x
    FULL JOIN (
      SELECT r.* FROM __SCHEMA__.wh_digest_epoch_removed r
      WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
    ) r ON r.epoch_id = x.epoch
    ) w;

    DELETE FROM __SCHEMA__.wh_digest_epoch_removed r
    USING unnest(v_epochs, v_ns) AS w(epoch, n)
    WHERE r.origin_service_id = v_group.o AND r.scope_tenant = v_group.t AND r.event_type = v_group.ty
      AND r.epoch_id = w.epoch AND w.n = 0;
    INSERT INTO __SCHEMA__.wh_digest_epoch_removed AS r
      (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
    SELECT v_group.o, v_group.t, v_group.ty, w.epoch, w.lo, w.hi, w.n, p_now
    FROM unnest(v_epochs, v_los, v_his, v_ns, v_changed) AS w(epoch, lo, hi, n, changed)
    WHERE w.n > 0 AND w.changed
    ORDER BY w.epoch
    ON CONFLICT (origin_service_id, scope_tenant, event_type, epoch_id) DO UPDATE SET
      removed_lo = EXCLUDED.removed_lo, removed_hi = EXCLUDED.removed_hi, removed_count = EXCLUDED.removed_count,
      updated_at = EXCLUDED.updated_at;

    PERFORM __SCHEMA__._wh_refold_epoch_if_drifted(v_group.o, w.epoch, f.epoch_width, p_now)
    FROM unnest(v_epochs, v_changed) AS w(epoch, changed)
    JOIN __SCHEMA__.wh_digest_epoch_frontiers f ON f.origin_service_id = v_group.o
    WHERE w.changed AND w.epoch >= 0 AND w.epoch <= f.closed_through_epoch
    ORDER BY w.epoch;

    DELETE FROM __SCHEMA__.wh_unreturned_removed_events u
    WHERE u.origin_service_id = v_group.o AND u.scope_tenant = v_group.t AND u.event_type = v_group.ty;
    DELETE FROM __SCHEMA__.wh_removed_rebuild_lines l
    WHERE l.origin_service_id = v_group.o AND l.scope_tenant = v_group.t AND l.event_type = v_group.ty;
    DELETE FROM __SCHEMA__.wh_removed_rebuild_streams s
    WHERE s.origin_service_id = v_group.o AND s.scope_tenant = v_group.t AND s.event_type = v_group.ty;
    DELETE FROM __SCHEMA__.wh_removed_rebuilds b
    WHERE b.origin_service_id = v_group.o AND b.scope_tenant = v_group.t AND b.event_type = v_group.ty;
    PERFORM 1 FROM __SCHEMA__.wh_check_removed_row_group(v_group.o, v_group.t, v_group.ty, p_now);

    RETURN QUERY SELECT 'rebuilt'::text, v_group.o, v_group.t, v_group.ty, v_n;
  END LOOP;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_rebuild_removed_rows(INTEGER, TIMESTAMPTZ) IS
  '1320 (#3074): for at most p_limit groups queued for the rebuild: lists the streams whose carried part an archive holds (refusing a group whose carried part no archive holds or is held live), reads the database archive''s lines, and once every object is read back decides: the lines must sum to the group''s carried parts and differ from the rows they replace by exactly the recorded events, by count and digest. Only then are the rows rewritten, the changed sealed epochs refolded and the records deleted. Anything else is refused with its reason, never written.';
