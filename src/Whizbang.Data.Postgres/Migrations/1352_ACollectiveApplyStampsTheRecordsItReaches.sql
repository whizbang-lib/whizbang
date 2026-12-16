-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1352_ACollectiveApplyStampsTheRecordsItReaches.sql
-- Date: 2026-12-13
-- Description: A collective apply records its decision on every record it reaches (#3028, phase 1). The live batch
--              statement that updates a batch of records inserts one stamp per record in the same statement: the record,
--              its life, the apply, and the record's last folded event (its anchor), so a replay can fold the collective
--              where live applied it instead of deciding again. The apply's record keeps the options it resolved and the
--              fingerprints of what it ran.
--
--                wh_collective_stamp_seq   (new) the stamps' order, CACHE 1: a per-backend cache hands interleaved
--                                 blocks to two backends and the order on a record stops following time (#3028 E26)
--                wh_collective_models   (new) a small key per perspective model, so a stamp names its model in four
--                                 bytes; keyed by the model's CLR name, never its table, so a rebuild into a new table
--                                 folds the same stamps
--                wh_collective_stamps   (new) one row per (model, record, life, apply): the stamp's order, its anchor
--                                 event and the anchor's commit sequence (null where the record's store keeps none). The
--                                 life is the id of the event that started the record's life, stable across a delete
--                wh_collective_apply_progress   apply_id (identity, CACHE 1), model_key, tenant, coverage (the
--                                 treatments, two bits each), options (canonical JSON of the resolved options),
--                                 options_fp, predicate_fp and setters_fp (SHA-256), stamps (an upper bound of the
--                                 stamps it wrote), stamped (whether it stamps: decided when the record is created),
--                                 stamped_through_id (how far its batches stamped; behind through_id when an earlier
--                                 release ran a batch)
--                wh_perspective_snapshots.stamp_mark   (new column) the highest stamp seq a snapshot's record holds
--                wh_collective_apply_progress.payload_lost_at   (new column) when a replay first met the apply's
--                                 collective gone: applied before stamping, its stream archived and the archive deleted, or
--                                 purged. Recorded once, alerted once; replays leave it out (#3031, option b)
--                wh_perspective_cursors.history_changed_at   (new column, phase 3) the earliest event, by stream
--                                 version, where the history a flagged rewind replays changed: a late event, a
--                                 re-sequence, a rewrite, a repair that inserts an event. The rewind re-decides the
--                                 collectives whose cut is at or after it (#3028 I3); a rewind without it folds stamps only
--                _wh_emit_received_events, store_perspective_events, wh_resequence_stream_by_rule,
--                complete_perspective_cursor_work   (redefined, phase 3) each sets history_changed_at in the statement
--                                 that sets the rewind flag: the earliest late event, the lowest slot a re-sequence moved,
--                                 a straggler found at completion. Counted only while the flag is set
--                wh_complete_rebuilt_cursor, wh_complete_rebuilt_cursors, wh_complete_held_rebuilt_cursors   (redefined,
--                                 phase 3) a rebuild's cursor write keeps a rewind flag that carries a change point, so
--                                 the rewind still decides after the rebuild
--                _wh_hand_on_cursors   (redefined, phase 3) a removal that moves a cursor back flags the rewind and
--                                 records history_changed_at at the event it moved back to; a move forward records nothing
--                the marker       each heartbeat of this release writes collective_stamping_level 1 in the instance's
--                                 registry metadata (HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL); a release before it
--                                 writes none
--                wh_open_collective_stamping_gate   latches wh_settings collective_stamping = 1 once at least one
--                                 instance is live and every live instance records level 1 or higher. One-way. A
--                                 database no instance has registered in starts with it open
--                _wh_record_collective_stamping   once stamping is in force, a lossy row of wh_schema_migrations, so a
--                                 release before stamping stands down at startup, naming what to do
--                wh_collective_model_key(name)   the model's key, registered on first use
--                wh_collective_snapshot_fence   (redefined, phase 2) a collective the live sink stamps is never in
--                                 flight for a snapshot: the snapshot's stamp mark says which of its stamps it holds
--
--              Cost: on the batch statement, one stamp insert per record reached (a heap insert and one primary-key
--              insert), measured at about 235 bytes of WAL per record (#3028 section 5); the record write the batch
--              already makes carries the rest.
--
-- Reversal: reversible (the down file drops the tables, the sequence and the columns; every apply
--           is then legacy, which a replay folds by the rule before stamping).
-- Dependencies: 279 (wh_collective_apply_progress, wh_collective_snapshot_fence), 105 (wh_settings), 316 (wh_live_instance_ids),
--               1350 (the pattern)
-- Objects: wh_collective_stamp_seq, wh_collective_models, wh_collective_stamps, wh_collective_model_key,
--          _wh_collective_stamping_in_force, wh_open_collective_stamping_gate, _wh_record_collective_stamping,
--          _wh_collective_stamps_when_applied, wh_collective_snapshot_fence (last word 279)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

CREATE SEQUENCE IF NOT EXISTS __SCHEMA__.wh_collective_stamp_seq CACHE 1;

COMMENT ON SEQUENCE __SCHEMA__.wh_collective_stamp_seq IS
  'Issue #3028: the order of collective stamps. CACHE 1, so a record''s stamps are numbered in the order their record '
  'versions were written whichever backend wrote them.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_collective_models (
  model_key INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
  model_name TEXT NOT NULL UNIQUE,
  registered_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_collective_models IS
  'Issue #3028: the key a collective stamp names its perspective model by, one row per model CLR name, registered on '
  'the model''s first stamped apply. Never the table, so a rebuild into a new table folds the same stamps.';

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_collective_stamps (
  model_key INTEGER NOT NULL,
  row_id UUID NOT NULL,
  life_id UUID NOT NULL,
  apply_id BIGINT NOT NULL,
  seq BIGINT NOT NULL DEFAULT nextval('__SCHEMA__.wh_collective_stamp_seq'),
  anchor_event_id UUID,
  anchor_commit_sequence BIGINT,
  PRIMARY KEY (model_key, row_id, life_id, apply_id)
);

COMMENT ON TABLE __SCHEMA__.wh_collective_stamps IS
  'Issue #3028: a collective apply''s decision on one record: the record (model, stream, life), the apply, the stamp''s '
  'order, and the record''s last folded event when the apply reached it (its anchor). Written by the batch statement that '
  'updated the record; local to the service and never part of integrity.';

ALTER TABLE __SCHEMA__.wh_collective_apply_progress
  ADD COLUMN IF NOT EXISTS apply_id BIGINT GENERATED BY DEFAULT AS IDENTITY (CACHE 1),
  ADD COLUMN IF NOT EXISTS model_key INTEGER,
  ADD COLUMN IF NOT EXISTS tenant TEXT,
  ADD COLUMN IF NOT EXISTS coverage SMALLINT,
  ADD COLUMN IF NOT EXISTS options JSONB,
  ADD COLUMN IF NOT EXISTS options_fp BYTEA,
  ADD COLUMN IF NOT EXISTS predicate_fp BYTEA,
  ADD COLUMN IF NOT EXISTS setters_fp BYTEA,
  ADD COLUMN IF NOT EXISTS stamps BIGINT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS stamped BOOLEAN NOT NULL DEFAULT FALSE,
  ADD COLUMN IF NOT EXISTS stamped_through_id UUID;

CREATE UNIQUE INDEX IF NOT EXISTS ux_collective_apply_progress_apply_id
  ON __SCHEMA__.wh_collective_apply_progress (apply_id);

CREATE INDEX IF NOT EXISTS ix_collective_apply_progress_model_tenant
  ON __SCHEMA__.wh_collective_apply_progress (model_key, tenant, apply_id);

ALTER TABLE __SCHEMA__.wh_perspective_snapshots
  ADD COLUMN IF NOT EXISTS stamp_mark BIGINT;

-- #3031 (the owner's decision, option b): a collective applied before stamping whose payload is gone is recorded once on its
-- apply, when the first replay meets it; the replay leaves it out and runs. Found among the unstamped applies of a
-- model's handlers, so they are indexed.
ALTER TABLE __SCHEMA__.wh_collective_apply_progress
  ADD COLUMN IF NOT EXISTS payload_lost_at TIMESTAMPTZ;
CREATE INDEX IF NOT EXISTS ix_collective_apply_progress_unstamped
  ON __SCHEMA__.wh_collective_apply_progress (entry_key) WHERE NOT stamped;

-- Phase 3 (#3028 I3): where a flagged rewind's history changed, the earliest such event by stream version; null for a
-- rewind that changes no history (an operator rewind, a fan-out's late apply, a carried flag), which folds stamps only.
ALTER TABLE __SCHEMA__.wh_perspective_cursors
  ADD COLUMN IF NOT EXISTS history_changed_at UUID;

-- A database no instance has registered in yet is one this release creates: no earlier release can be live in it, so its
-- stamping gate starts open. Re-running this file never opens it for a database that has instances.
INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
SELECT 'collective_stamping', '1', 'integer',
       'Migration 1352 (#3028): the database had no registered instance when it was migrated, so no earlier release can '
       'be live in it. One-way.',
       NOW(), '1352_ACollectiveApplyStampsTheRecordsItReaches'
WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_service_instances)
ON CONFLICT (setting_key) DO NOTHING;

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_stamping_in_force');
SELECT __SCHEMA__.drop_all_overloads('wh_collective_model_key');

-- Whether collective applies stamp: every live instance stamps (wh_settings collective_stamping = 1). An apply decides it
-- once, when its record is created, and keeps it.
-- <docs>fundamentals/messaging/collective-events</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingSqlTests.cs:AFreshDatabase_StartsWithStampingInForceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_stamping_in_force()
RETURNS BOOLEAN AS $$
  SELECT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_settings s
    WHERE s.setting_key = 'collective_stamping' AND s.setting_value = '1');
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_stamping_in_force() IS
  'Issue #3028: whether collective applies stamp the records they reach (wh_settings collective_stamping = 1).';

-- The key of a perspective model, registered on its first use. A key once handed out never changes.
-- <docs>fundamentals/messaging/collective-events</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingSqlTests.cs:AModelKey_IsRegisteredOnce_AndKeptAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_model_key(p_model_name TEXT)
RETURNS INTEGER AS $$
DECLARE
  v_key INTEGER;
BEGIN
  SELECT m.model_key INTO v_key FROM __SCHEMA__.wh_collective_models m WHERE m.model_name = p_model_name;
  IF v_key IS NOT NULL THEN
    RETURN v_key;
  END IF;
  INSERT INTO __SCHEMA__.wh_collective_models (model_name) VALUES (p_model_name)
  ON CONFLICT (model_name) DO NOTHING
  RETURNING model_key INTO v_key;
  IF v_key IS NULL THEN
    SELECT m.model_key INTO v_key FROM __SCHEMA__.wh_collective_models m WHERE m.model_name = p_model_name;
  END IF;
  RETURN v_key;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_collective_model_key(TEXT) IS
  'Issue #3028: the key a collective stamp names the model by, registered on first use; read-only once registered.';

SELECT __SCHEMA__.drop_all_overloads('_wh_record_collective_stamping');
SELECT __SCHEMA__.drop_all_overloads('wh_open_collective_stamping_gate');

-- ── _wh_record_collective_stamping: stamping as a change in the migration ledger (as 1350 records lives) ──
-- One row of wh_schema_migrations, recorded as applied by the release that applied 1352, marked lossy, with a reverse
-- script that clears the latch. An instance of a release before stamping sees a change a newer version applied that it
-- cannot make, so its startup gate stands it down, naming the row, instead of continuing stamped applies unstamped. With
-- the platform's lossy rollback allowed, that release reverses the row and serves; every stamped apply it continues is
-- then legacy. The name holds the latch's own time, so the row is written once whichever call records it. Nothing is
-- written when the ledger is missing or records no 1352.
-- <docs>fundamentals/messaging/collective-events</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingGateTests.cs:OnceStampingIsInForce_TheReleaseBeforeIt_StandsDown_NamingItself_AndTheWaysOutAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingGateTests.cs:AnUpgradedDatabase_OnceEveryLiveInstanceStamps_Opens_AndRecordsStampingOnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_record_collective_stamping()
RETURNS BOOLEAN AS $$
DECLARE
  v_version INTEGER;
  v_since TIMESTAMPTZ;
  v_name TEXT;
BEGIN
  IF to_regclass('__SCHEMA__.wh_schema_migrations') IS NULL THEN
    RETURN FALSE;
  END IF;
  SELECT COALESCE(m.applied_version_id, m.version_id) INTO v_version
  FROM __SCHEMA__.wh_schema_migrations m
  WHERE m.file_name LIKE '1352\_%'
  ORDER BY m.file_name
  LIMIT 1;
  SELECT s.updated_at INTO v_since FROM __SCHEMA__.wh_settings s WHERE s.setting_key = 'collective_stamping';
  IF v_version IS NULL OR v_since IS NULL THEN
    RETURN FALSE;
  END IF;
  -- At most 200 characters (the ledger's name column). The '0000_' prefix sorts it first among the changes a release
  -- before it names, so its message always shows it; the gate appends who applied it.
  v_name := '0000_collective applies stamp since ' || to_char(v_since AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI"Z"')
    || ': deploy the release that stamps them or newer, or start this image once with '
    || 'Whizbang:Startup:Platform:AllowLossyRollback=true';
  INSERT INTO __SCHEMA__.wh_schema_migrations
    (file_name, content_hash, version_id, applied_version_id, status, status_description, reversal, down_sql)
  VALUES (v_name, md5(v_name), v_version, v_version, 1,
          'Migration 1352 (#3028): collective applies stamp the records they reach; a release before them stands down at startup',
          'lossy',
          'DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = ''collective_stamping'';')
  ON CONFLICT (file_name) DO NOTHING;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_record_collective_stamping() IS
  'Issue #3028: records collective stamping in wh_schema_migrations as a lossy change applied by the release that applied '
  '1352, whose name tells an operator what to do and whose reverse script clears the latch, so an instance of a release '
  'before it stands down at startup. Called by wh_open_collective_stamping_gate while stamping is in force and unrecorded.';

-- Opens the gate once every live instance stamps collective applies: at least one instance is live, and each live
-- instance's registry row says collective_stamping_level 1 or higher in its metadata (an earlier release writes none).
-- One-way. Returns 'opened' (this call), 'open' (already), 'open (n live instance(s) of an earlier release ...)' when an
-- earlier release started after the switch, or 'closed (n of m live instances stamp collective applies)'.
-- <docs>fundamentals/messaging/collective-events</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingGateTests.cs:AnUpgradedDatabase_WithAnEarlierReleaseLive_StaysClosedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingGateTests.cs:AnUpgradedDatabase_OnceEveryLiveInstanceStamps_Opens_AndRecordsStampingOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampingGateTests.cs:OnceOpen_AnEarlierReleaseThatStartsLater_IsReportedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_open_collective_stamping_gate()
RETURNS TEXT AS $$
DECLARE
  v_live BIGINT;
  v_ready BIGINT;
  v_opened BOOLEAN;
BEGIN
  SELECT count(*),
         count(*) FILTER (WHERE jsonb_typeof(si.metadata -> 'collective_stamping_level') = 'number'
                            AND (si.metadata ->> 'collective_stamping_level')::NUMERIC >= 1)
    INTO v_live, v_ready
  FROM __SCHEMA__.wh_service_instances si
  WHERE si.instance_id IN (SELECT l.instance_id FROM __SCHEMA__.wh_live_instance_ids() l);

  IF __SCHEMA__._wh_collective_stamping_in_force() THEN
    -- Recorded the first time stamping is found in force, by the call that latched it or, for a database that started with
    -- it in force, by the next call: one probe of the ledger while unrecorded, none after.
    IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_schema_migrations m
                   WHERE m.file_name LIKE '0000\_collective applies stamp%') THEN
      PERFORM __SCHEMA__._wh_record_collective_stamping();
    END IF;
    RETURN CASE WHEN v_ready < v_live
                THEN 'open (' || (v_live - v_ready) || ' live instance(s) of an earlier release do not stamp collective applies)'
                ELSE 'open' END;
  END IF;

  IF v_live = 0 OR v_ready < v_live THEN
    RETURN 'closed (' || v_ready || ' of ' || v_live || ' live instances stamp collective applies)';
  END IF;

  WITH latched AS (
    INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
    VALUES ('collective_stamping', '1', 'integer',
            'Migration 1352 (#3028): every live instance stamped collective applies when this was written. One-way.',
            NOW(), 'wh_open_collective_stamping_gate')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = '1', updated_at = NOW(), updated_by = EXCLUDED.updated_by
    WHERE __SCHEMA__.wh_settings.setting_value IS DISTINCT FROM '1'
    RETURNING 1
  )
  SELECT EXISTS (SELECT 1 FROM latched) INTO v_opened;

  -- Recorded in the same transaction as the latch, so neither is ever seen alone.
  IF v_opened THEN
    PERFORM __SCHEMA__._wh_record_collective_stamping();
  END IF;

  RETURN CASE WHEN v_opened THEN 'opened' ELSE 'open' END;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_open_collective_stamping_gate() IS
  'Issue #3028: latches wh_settings collective_stamping = 1 (one-way) once at least one instance is live and every live '
  'instance''s registry metadata says collective_stamping_level >= 1. Returns opened, open, open (n live instance(s) of an '
  'earlier release ...) or closed (n of m live instances stamp collective applies). Called by the collective-stamping-gate '
  'maintenance step.';

SELECT __SCHEMA__.drop_all_overloads('_wh_collective_stamps_when_applied');

-- Whether the live sink stamps every apply of a collective (#3028): stamping is in force and none of its applies was
-- recorded unstamped (an apply recorded before stamping, or partial).
-- <docs>fundamentals/perspectives/snapshots#collectives</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampedSnapshotFenceSqlTests.cs:Fence_WithStampingInForce_StillSeesACollectiveWithAnUnstampedApplyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_stamps_when_applied(p_event_id UUID, p_in_force BOOLEAN)
RETURNS BOOLEAN AS $$
  SELECT p_in_force AND NOT EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p WHERE p.event_id = p_event_id AND NOT p.stamped);
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__._wh_collective_stamps_when_applied(UUID, BOOLEAN) IS
  'Issue #3028: whether the live sink stamps every apply of the collective: stamping in force (passed in) and none of its '
  'applies recorded unstamped.';

-- ONE overload: the sweep force-replays by name and a second signature would be left behind.
SELECT __SCHEMA__.drop_all_overloads('wh_collective_snapshot_fence');

-- ────────────────────────────────────────────────────────────────────────────────────────────────
-- wh_collective_snapshot_fence, last word 279_CollectiveApplyProgress.sql, copied whole. The only change (#3028 phase 2):
-- a collective the live sink stamps is never in flight. Its stamps say exactly which of them a snapshot holds (the
-- snapshot's stamp mark), so a snapshot taken while it is queued, unsequenced, abandoned or sequenced past the mark is
-- not deferred for it. A collective stamps when stamping is in force and none of its applies was recorded unstamped; an
-- abandoned record counts only while it is unstamped.
-- <docs>fundamentals/perspectives/snapshots#collectives</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSnapshotFenceSqlTests.cs:Fence_WithNoCollectiveOfTheRowInFlight_IsQuiet_AndMarksTheStoresHighestCommitSequenceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveSnapshotFenceSqlTests.cs:Fence_WithACollectiveOfTheRowStillQueued_IsInFlightAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampedSnapshotFenceSqlTests.cs:Fence_WithStampingInForce_IgnoresACollectiveTheSinkStamps_QueuedUnsequencedOrPastTheMarkAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampedSnapshotFenceSqlTests.cs:Fence_WithStampingInForce_StillSeesACollectiveWithAnUnstampedApplyAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampedSnapshotFenceSqlTests.cs:Fence_IgnoresAnAbandonedStampedApply_AndSeesAnAbandonedUnstampedOneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_snapshot_fence(
  p_tenant TEXT,
  p_event_types TEXT[],
  p_after BIGINT
) RETURNS TABLE(
  out_complete_through BIGINT,
  out_in_flight BOOLEAN
) AS $$
  WITH stamping AS (SELECT __SCHEMA__._wh_collective_stamping_in_force() AS in_force)
  SELECT
    (SELECT max(es.commit_sequence)
     FROM __SCHEMA__.wh_event_store es
     WHERE es.commit_sequence IS NOT NULL),
    EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_perspective_events pe
      INNER JOIN __SCHEMA__.wh_event_store es
        ON es.stream_id = pe.stream_id
        AND es.event_id = pe.event_id
      WHERE pe.perspective_name = '__collective__'
        AND pe.processed_at IS NULL
        AND pe.stream_version IS NOT NULL
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant
        AND NOT __SCHEMA__._wh_collective_stamps_when_applied(es.event_id, (SELECT in_force FROM stamping)))
    OR EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.commit_sequence IS NULL
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant
        AND NOT __SCHEMA__._wh_collective_stamps_when_applied(es.event_id, (SELECT in_force FROM stamping)))
    OR EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_collective_apply_progress p
      INNER JOIN __SCHEMA__.wh_event_store es
        ON es.event_id = p.event_id
      WHERE p.abandoned
        AND NOT p.stamped
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant)
    OR (p_after IS NOT NULL AND EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.commit_sequence IS NOT NULL
        AND es.commit_sequence > p_after
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant
        AND NOT __SCHEMA__._wh_collective_stamps_when_applied(es.event_id, (SELECT in_force FROM stamping))));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_collective_snapshot_fence(TEXT, TEXT[], BIGINT) IS
  'The collective snapshot fence (#1963): the store''s highest commit sequence, and whether a collective of the tenant and '
  'types is in flight (its __collective__ work row unprocessed, its event unstamped, or, when p_after is given, stamped '
  'past it). Read before a snapshot''s row read and after its write; the snapshot records the mark only when neither '
  'read finds one in flight. One statement, so both answers come from one view. 279: a collective with an abandoned apply '
  'record (dead-lettered before it completed) is in flight until its dead letter is recovered or purged. 1352 (#3028): a '
  'collective the live sink stamps is never in flight, because a snapshot''s stamp mark says which of its stamps it holds.';


-- =============================================================================================================
-- Phase 3 (#3028 I3): every path that changes a stream's history records where, on the rewind flag it sets. Each
-- function is its latest definition, whole, with that one assignment added in the statement that sets the flag (no
-- statement or write of its own). A change point counts only while the flag is set: one a cleared flag left behind is
-- inert, and the next history change replaces it.
-- =============================================================================================================

-- _wh_emit_received_events: 1201's, plus the change point of a received event stored behind its cursor.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReconcileRewindDeclarationSqlTests.cs:AReceivedEventStoredBehindItsCursor_RecordsWhereTheHistoryChanged_TheEarliestWhileTheFlagIsSetAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_emit_received_events(
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000,
  -- 1142 (#2958): the streams to store; NULL stores every stream the instance holds, as the claim's pass does.
  p_stream_ids UUID[] DEFAULT NULL
) RETURNS INTEGER AS $$
DECLARE
  v_stored_event_ids UUID[];
  v_count INTEGER;
  v_local_service_id UUID;
  c_field_message_id CONSTANT TEXT := __ENVELOPE_FIELD_MESSAGE_ID__;
  c_field_hops CONSTANT TEXT := 'Hops';
  c_source_perspective CONSTANT TEXT := __CATEGORY_PERSPECTIVE__;
  -- Migration 061: collective routing sink + flag bit (EventFlags.Collective = 1 << 0).
  c_collective_sink CONSTANT TEXT := '__collective__';
  c_flag_collective CONSTANT INTEGER := 1;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  -- 260: EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  -- 228 (#1546): the rows this pass would copy, for the refusal before the copy.
  v_candidate_ids UUID[];
  v_candidate_streams UUID[];
  v_candidate_flags INTEGER[];
  v_candidate_types TEXT[];
  c_flag_terminal CONSTANT INTEGER := 64;  -- 266: EventFlags.Terminal (1 << 6)
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  v_superseding_ids UUID[];                -- 295: the stored events that carry a superseding key
  v_sealed_refused UUID[];                 -- 266: the rows a sealed stream refused
  v_any_sealed BOOLEAN;                    -- 271: a candidate's stream is sealed
  v_any_archived BOOLEAN;                  -- 271: a candidate's stream is archived (and not sealed)
  v_archived_refused UUID[];               -- 271: the rows an archived stream refused
  v_write_form TEXT;                       -- 285: Full, Slim or Linked
  v_full_for TEXT[];                       -- 285: the type names and namespaces kept full
  v_trim BOOLEAN;                          -- 537: the trim gate is open (wh_settings metadata_trim_row_values)
  v_pack BOOLEAN;                          -- 720: the packing gate is open (the packed-vectors conversion is journaled)
  v_keep_all BOOLEAN;                      -- 285: debug mode or the Full form keeps every row full
  v_any_collective BOOLEAN;                -- 367: an event this pass stored carries the collective flag
  -- 551 (#1630): the failure reasons a held-back row's state is read and written with (MessageFailureReason).
  c_reason_awaiting_stream_head CONSTANT INTEGER := 30;  -- AwaitingStreamHead
  c_reason_lease_expired CONSTANT INTEGER := 6;          -- LeaseExpired, as the claim's lapsed-lease branch records it
  c_reason_unknown CONSTANT INTEGER := 99;               -- Unknown, the column's default: a row that has not failed
  -- 853 (#1627): an order-critical event waiting, for a bounded time, for its predecessor (AwaitingPredecessor), and the
  -- rows this pass held back for that reason.
  c_reason_awaiting_predecessor CONSTANT INTEGER := 32;
  v_gap_waiting UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 928 (#2832): rows a stamp marked finished; more than this pass stored means some event was already in the store.
  v_stamped INTEGER;
  -- 1201 (#2994): stream order rule 2 is in force (wh_settings stream_order_rule), read once, after the pass knows it
  -- has events to store.
  v_version_first BOOLEAN;
BEGIN
  -- Migration 087: resolve the LOCAL service id once. store_inbox_messages (062) COALESCEs a
  -- missing envelope SourceServiceId to the local id, so a wh_inbox row attributed to SELF (or
  -- zero) is a locally-originated event (loopback), its origin_service_id must stay NULL,
  -- matching the 046 contract ("NULL for locally-originated events").
  SELECT service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config LIMIT 1;

  -- Phase H step 10 slice 2: per-stream advisory locks. Mirrors _emit_event_store_chain (lines
  -- 311-329). Without these, two concurrent claim_work calls (e.g., NOTIFY-driven wake racing
  -- a heartbeat-driven poll) can both read MAX(version)=N from wh_event_store for the same
  -- stream and both attempt INSERT at version=N+1, violating idx_event_store_stream
  -- UNIQUE(stream_id, version) (PG error 23505). Reproduced in production on a consumer's
  -- service during job creation. Lock order is hashtext(stream_id::text), sorted ASC,
  -- ensures deadlock-free nesting between any pair of transactions touching overlapping stream
  -- sets. pg_advisory_xact_lock auto-releases at commit/rollback.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || sid::text))
  FROM (
    -- 162: every column this pass reads is on wh_inbox_state, so the lock pass never touches the
    -- wide message row at all. chain_emitted_at moved here precisely so this predicate stays on one
    -- table and one partial index can cover it; see idx_inbox_state_chain_pending.
    SELECT DISTINCT ist.stream_id AS sid
    FROM __SCHEMA__.wh_inbox_state ist
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      -- 158: only rows this chain has never read (idx_inbox_state_chain_pending); every held row was
      -- read against the event store on every poll before, twice.
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
    ORDER BY ist.stream_id
  ) AS streams_to_lock;

  -- 367: no candidate, nothing to copy. The lock pass selects by the same predicate as every later read of this pass
  -- (the refusals' candidates, the copy's inbox_events), so when it locks nothing they find nothing, and only the stamp
  -- below has work: rows whose event is already stored. Each statement skipped is one not planned, and this function
  -- inherits claim_work's force_custom_plan. A row a concurrent claim commits after this read is not lost: it is still
  -- unstamped, so the next claim's guard runs this pass for it, as it would have after any pass that missed it.
  IF NOT FOUND THEN
    UPDATE __SCHEMA__.wh_inbox_state ist
    SET chain_emitted_at = p_now,
        -- 551 (#1630): a row that waited for its stream's head and is now stored no longer waits.
        -- 853 (#1627): so does a row that waited for its predecessor.
        failure_reason = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                              THEN c_reason_unknown ELSE ist.failure_reason END,
        error = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                     THEN NULL ELSE ist.error END
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      );
    -- 928 (#2832): every row stamped here found its id already stored; each is compared with the stored event.
    GET DIAGNOSTICS v_stamped = ROW_COUNT;
    IF v_stamped > 0 THEN
      PERFORM __SCHEMA__._wh_refuse_inbox_derived_id_collisions(p_instance_id, p_now, ARRAY[]::UUID[]);
    END IF;
    RETURN 0;
  END IF;

  -- 228 (#1546): a received event that would make its stream hold both ephemeral and Sourced events is refused
  -- before the copy. Nobody awaits a claim, so every refusal here is dead-lettered: recorded in wh_dead_letters and
  -- its lease row completed in place, so the copy below no longer sees it and the claim never offers it again. The
  -- message row is not touched here: this runs inside claim_work after the stream ledger, and wh_inbox comes first
  -- in the canonical lock order. The rows are the ones the copy reads, by the same predicate, under the locks taken
  -- above.
  --
  -- 574 (#2551): the candidates are listed in RECEIVE ORDER, the order this pass versions each stream in and the order
  -- the refusals judge "first" and "after" by (their position in these arrays). Never by id: an id is time-ordered,
  -- never stream position. Receive order is the order a replay folds the stream in (ReplayEventOrder, #2257), so what
  -- is stored and what a replay folds agree:
  --   * each origin's events in the origin's order: its commit sequence (the origin position the event carries);
  --   * an origin's event that carries no position (0: a fan-out child, or a redelivery that lost it) goes before the
  --     first of its origin's positioned events, in origin order, whose id sorts after its own, and after them all when
  --     none does. This is the replay's rule for it (#2379) and the one fallback to an id: nothing positional exists;
  --   * between origins, the arrival order: each origin's events are dealt, in the origin's order, into the arrival
  --     slots that origin holds (received_at, then origin, then the origin's own order breaking a tie).
  -- A received event of this service, or one with no origin, is one origin (the empty id), as the copy files it.
  --
  -- 1201 (#2994): under stream order rule 2 an origin's events that carry an origin stream version are the backbone, in
  -- version order (the id breaking a tie), whatever their commit sequences say: sequences stamped before migration 197
  -- can be inverted within a stream. An event without a version keeps, among the others without one, the order above,
  -- and goes before the first backbone event it precedes: by the commit sequences when both carry one, by id otherwise,
  -- and after the backbone when it precedes none. Under rule 1 no event is backbone and the order is the one above,
  -- unchanged. This is ReplayEventOrder's rule for each version, so what is stored and what a replay folds agree.
  v_version_first := __SCHEMA__._wh_stream_order_version_first();
  WITH cand AS (
    SELECT ist.message_id, ist.stream_id, i.flags, i.message_type, ist.received_at,
           CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                     OR i.source_service_id = v_local_service_id
                THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS origin,
           NULLIF(i.source_commit_sequence, 0) AS origin_seq,
           -- 913 (#2800): the origin stream version, the position of an event published before its stamp.
           i.source_stream_version AS origin_ver,
           -- 1201 (#2994): a backbone event of rule 2: it carries an origin stream version.
           (v_version_first AND i.source_stream_version IS NOT NULL) AS backbone
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- The origin-order key: a positioned event's own (position, id); for an unpositioned event, the (position, id) of the
  -- positioned event it goes just before (#2379), and none when it goes after them all. 913 (#2800): it goes before a
  -- positioned event by their origin stream versions when both carry one, and by id only otherwise.
  keyed AS (
    SELECT k.*,
           COALESCE(k.origin_seq, nx.origin_seq) AS origin_key,
           CASE WHEN k.origin_seq IS NOT NULL THEN k.message_id ELSE nx.message_id END AS origin_key_id
    FROM cand k
    LEFT JOIN LATERAL (
      SELECT p.origin_seq, p.message_id FROM cand p
      WHERE p.stream_id = k.stream_id AND p.origin = k.origin AND p.origin_seq IS NOT NULL
        -- 1201 (#2994): the events without a version are ordered among themselves; the backbone places them below.
        AND NOT p.backbone
        AND CASE WHEN k.origin_ver IS NOT NULL AND p.origin_ver IS NOT NULL THEN p.origin_ver > k.origin_ver
                 ELSE p.message_id > k.message_id END
      ORDER BY p.origin_seq, p.message_id
      LIMIT 1
    ) AS nx ON k.origin_seq IS NULL AND NOT k.backbone
  ),
  -- The event's rank in its origin's order: by the key, an unpositioned event just before the positioned one whose key it
  -- took, the id breaking what is left (the replay's tie-break). 913 (#2800): unpositioned events of one key go those
  -- without an origin version first, then by version, then by id (ReplayEventOrder).
  -- 1201 (#2994): that rank is the event's place among the events that are not backbone: every event under rule 1.
  others AS (
    SELECT r.*,
           row_number() OVER (PARTITION BY r.stream_id, r.origin
                              ORDER BY r.backbone, r.origin_key NULLS LAST, r.origin_key_id, (r.origin_seq IS NOT NULL),
                                       (r.origin_ver IS NOT NULL), r.origin_ver, r.message_id)
             AS other_rank
    FROM keyed r
  ),
  -- 1201 (#2994): rule 2's backbone, each origin's versioned events in version order, the id breaking a tie.
  backbone AS (
    SELECT b.message_id, b.stream_id, b.origin, b.origin_seq,
           row_number() OVER (PARTITION BY b.stream_id, b.origin ORDER BY b.origin_ver, b.message_id) AS backbone_rank
    FROM cand b
    WHERE b.backbone
  ),
  -- 1201 (#2994): a backbone event takes its backbone rank; an event without a version goes just before the first
  -- backbone event it precedes (by the commit sequences when both carry one, by id otherwise) and after the backbone when
  -- it precedes none; events placed before the same one keep the order they have among themselves. Under rule 1 there is
  -- no backbone, the lateral is never run, and the rank is the one above.
  ranked AS (
    SELECT r.*,
           row_number() OVER (PARTITION BY r.stream_id, r.origin
                              ORDER BY COALESCE(own.backbone_rank, nb.backbone_rank) NULLS LAST, r.backbone, r.other_rank)
             AS origin_rank
    FROM others r
    LEFT JOIN backbone own ON r.backbone AND own.message_id = r.message_id
    LEFT JOIN LATERAL (
      SELECT p.backbone_rank FROM backbone p
      WHERE p.stream_id = r.stream_id AND p.origin = r.origin
        AND CASE WHEN r.origin_ver IS NULL AND r.origin_seq IS NOT NULL AND p.origin_seq IS NOT NULL
                 THEN p.origin_seq > r.origin_seq
                 ELSE p.message_id > r.message_id END
      ORDER BY p.backbone_rank
      LIMIT 1
    ) AS nb ON v_version_first AND NOT r.backbone
  ),
  -- The arrival slots, and each slot's rank among its origin's slots.
  slotted AS (
    SELECT s.*,
           row_number() OVER (PARTITION BY s.stream_id ORDER BY s.received_at, s.origin, s.origin_rank) AS slot
    FROM ranked s
  ),
  -- The event of origin rank n takes its origin's n-th slot. Each side is numbered over the whole batch in (stream,
  -- origin, rank) order, so the n-th event and the n-th slot of an origin share one number and the two meet on a single
  -- key: a join on (stream, origin) with the rank as a filter compared every pair of an origin's rows.
  events AS (
    SELECT e.message_id, e.stream_id, e.flags, e.message_type,
           row_number() OVER (ORDER BY e.stream_id, e.origin, e.origin_rank) AS pair
    FROM slotted e
  ),
  slots AS (
    SELECT p.slot, row_number() OVER (ORDER BY p.stream_id, p.origin, p.slot) AS pair
    FROM slotted p
  )
  SELECT array_agg(e.message_id ORDER BY e.stream_id, place.slot), array_agg(e.stream_id ORDER BY e.stream_id, place.slot),
         array_agg(e.flags ORDER BY e.stream_id, place.slot), array_agg(e.message_type ORDER BY e.stream_id, place.slot)
    INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
  FROM events e
  JOIN slots place ON place.pair = e.pair;
  -- 266 (#1733): a sealed stream refuses every append, so its rows are dead-lettered and completed in place first, as
  -- the mixed-stream refusal does, and leave the candidates.
  -- 271 (#1738): so does an archived stream, by its type's AppendToArchived policy, after the seal. One probe per stream
  -- of idx_stream_lifecycle_closed, which holds only the sealed and the archived streams, answers both, so the common
  -- case (none of either, no terminal event) costs what 266's probe cost.
  IF v_candidate_ids IS NOT NULL THEN
    SELECT COALESCE(bool_or(l.sealed_at IS NOT NULL), false),
           COALESCE(bool_or(l.sealed_at IS NULL AND l.state = 'Archived'), false)
      INTO v_any_sealed, v_any_archived
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id = ANY(v_candidate_streams)
      AND (l.sealed_at IS NOT NULL OR l.state = 'Archived');
    IF v_any_sealed OR EXISTS (
         SELECT 1 FROM unnest(v_candidate_flags) AS f(bits)
         WHERE COALESCE(f.bits, 0) & c_flag_terminal <> 0
           AND COALESCE(f.bits, 0) & c_flags_off_the_ledger = 0) THEN
      v_sealed_refused := __SCHEMA__._wh_refuse_sealed_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
      IF cardinality(v_sealed_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_sealed_refused);
      END IF;
    END IF;
    IF v_any_archived AND v_candidate_ids IS NOT NULL THEN
      v_archived_refused := __SCHEMA__._wh_refuse_archived_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, p_instance_id, p_now);
      IF cardinality(v_archived_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_archived_refused);
      END IF;
      -- 296 (#1734): the archived streams the refusal left alone start their new generation.
      IF v_candidate_ids IS NOT NULL THEN
        PERFORM __SCHEMA__._wh_start_new_generations(v_candidate_streams);
      END IF;
    END IF;
  END IF;
  IF v_candidate_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refuse_mixed_stream_inbox_events(
      v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
  END IF;

  -- 285 (#1725): the stored-metadata settings, read once for the whole batch.
  SELECT s.write_form, s.full_for, s.keep_all INTO v_write_form, v_full_for, v_keep_all
  FROM __SCHEMA__._wh_metadata_write_settings() s;
  -- 537 (#2323): the trim gate, read once for the whole batch, beside the settings.
  v_trim := __SCHEMA__._wh_metadata_trim_on();
  -- 720 (#2625): the packing gate, read once for the whole batch, beside the trim gate.
  v_pack := __SCHEMA__._wh_vector_packing_on();

  -- Auto-create event_store rows for inbox rows owned by this instance that:
  --   - are events (is_event = true)
  --   - have a stream_id
  --   - aren't yet in wh_event_store (idempotent, ON CONFLICT swallows duplicates)
  -- Bounded by lease ownership so we don't scan the whole inbox every tick.
  -- 574 (#2551): versions follow the candidates' receive order (their position in v_candidate_ids), never the id.
  -- Migration 061: i.flags carried into wh_event_store.flags (was dropped here previously).
  WITH inbox_events AS (
    SELECT
      i.message_id,
      ist.stream_id,
      i.message_type,
      i.event_data,
      i.metadata,
      i.scope,
      i.flags,
      i.source_service_id,
      i.source_commit_sequence,
      -- 913 (#2800): the origin stream version, stored with the event and a tie-break of the receive-order key.
      i.source_stream_version,
      -- 928 (#2832): the fingerprint of the inputs the event's id was derived from, from the stored envelope.
      (i.event_data::jsonb ->> 'dfp')::INTEGER AS derivation_fingerprint,
      -- 853 (#1627): what an order-critical event waits for (852); NULL for every other row.
      i.source_predecessor_sequence,
      i.predecessor_wait_ms,
      ist.received_at,
      -- 574 (#2551): the event's place in receive order, and its receive-order key (arrival, origin, origin position;
      -- an unpositioned event sorts after its origin's positioned events of the same arrival, then by id, the one
      -- fallback where nothing positional exists), which the hold-back below compares with a row this pass does not hold.
      cand.position AS receive_position,
      CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                OR i.source_service_id = v_local_service_id
           THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS receive_origin,
      COALESCE(NULLIF(i.source_commit_sequence, 0), 9223372036854775807) AS receive_seq,
      COALESCE(i.source_stream_version, 9223372036854775807) AS receive_ver
    -- 162: this pass needs the message body, so both tables. The LEASE table drives the join, so
    -- selection happens on the narrow table and the wide row is fetched only for the rows that
    -- survive it, which is the opposite of scanning the wide row to apply the same predicate.
    -- 574: a row the candidates do not list (committed by a concurrent claim after they were read) is left for the
    -- next pass, unstamped, as a row that pass would have missed.
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    JOIN unnest(v_candidate_ids) WITH ORDINALITY AS cand(message_id, position) ON cand.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL  -- 158: see the lock pass above
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- 230 (#1607): a received stream is stored in its receive order, however many claims carry it. A claim numbers
  -- the rows it holds after the stream's tail, so a claim that holds a stream's later events and reaches this pass
  -- first would number them ahead of the head another claim leased earlier and has not stored yet. The head is visible
  -- here as a pending event of the stream that this pass does not hold: not yet in the event store, and not leased to
  -- this instance under a live lease (a peer's lease, an expired one, none, or a lease a concurrent claim has not
  -- committed). A row of this batch waits when such an event comes before it, and so does every row after it in the
  -- batch's receive order: it is not stored and not stamped, so the next claim re-reads it, and fetch_inbox_batch does
  -- not hand it to the dispatcher before it is stored. Rows before it are stored now, so the head never waits.
  --
  -- 574 (#2551): "comes before" is the receive-order key (arrival, origin, origin position, then the id for an
  -- unpositioned event), never the id alone. The key is a strict total order, so two claims of one stream can never
  -- each wait for the other. An event of another origin that arrived after this row is never its head: between origins
  -- the arrival order stands.
  --
  -- One probe per stream, over idx_inbox_state_stream_order (stream_id, received_at, message_id), bounded by the
  -- batch: only rows received no later than the batch's newest row can hold it back. In a stream's FIFO backlog that
  -- range is the batch and the rows before it, never the rows queued behind it, and the lease test is answered from the
  -- index, so only a row this pass does not hold reads the heap (and its message row, for the origin). No index is
  -- added: wh_inbox_state's index count is a gated design property (InboxStateWriteCostScenarioTests).
  batch_streams AS (
    SELECT ie.stream_id, MAX(ie.received_at) AS newest_received_at
    FROM inbox_events ie
    GROUP BY ie.stream_id
  ),
  held_back_from AS (
    SELECT s.stream_id, h.received_at, h.origin, h.seq, h.ver, h.message_id
    FROM batch_streams s
    CROSS JOIN LATERAL (
      SELECT b.received_at,
             CASE WHEN bi.source_service_id IS NULL OR bi.source_service_id = __EMPTY_UUID__::uuid
                       OR bi.source_service_id = v_local_service_id
                  THEN __EMPTY_UUID__::uuid ELSE bi.source_service_id END AS origin,
             COALESCE(NULLIF(bi.source_commit_sequence, 0), 9223372036854775807) AS seq,
             -- 913 (#2800): then the origin version, read from the message row this probe already joins.
             COALESCE(bi.source_stream_version, 9223372036854775807) AS ver,
             b.message_id
      FROM __SCHEMA__.wh_inbox_state b
      JOIN __SCHEMA__.wh_inbox bi ON bi.message_id = b.message_id
      WHERE b.stream_id = s.stream_id
        AND b.processed_at IS NULL
        AND b.received_at <= s.newest_received_at
        AND NOT COALESCE(b.instance_id = p_instance_id AND b.lease_expiry > p_now, false)
        AND b.is_event = true
        AND b.chain_emitted_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = b.message_id
        )
      ORDER BY b.received_at, 2, 3, 4, b.message_id
      LIMIT 1
    ) AS h
  ),
  -- 853 (#1627): an order-critical event whose predecessor (an event of its origin, at the position the producer named,
  -- of a type this service consumes) is not stored yet waits for it, until its wait runs out (received_at plus
  -- predecessor_wait_ms, against this claim's clock). The predecessor ends the wait once it is stored, or when this pass
  -- stores it ahead of the event (an earlier row of the same origin and stream at that position: the batch is ranked in
  -- origin order, so it comes first). A row of another origin at the same number is not it: positions number one
  -- origin's commits. Only a row that recorded a predecessor is tested at all, so the normal flow reads nothing new; for
  -- such a row, one probe of idx_event_store_origin_lane (origin_service_id, origin_commit_sequence). At the bound the
  -- event is stored, and when the predecessor arrives later the rewind declared below corrects the read model, so a lost,
  -- at-most-once or filtered predecessor never stalls the stream. A received event of this service (the empty origin)
  -- never waits.
  gap_waiting AS (
    SELECT ie.stream_id, ie.receive_position, ie.message_id
    FROM inbox_events ie
    WHERE ie.source_predecessor_sequence IS NOT NULL
      AND ie.predecessor_wait_ms IS NOT NULL
      AND ie.receive_origin <> __EMPTY_UUID__::uuid
      AND ie.received_at + ie.predecessor_wait_ms * INTERVAL '1 millisecond' > p_now
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store pe
        WHERE pe.origin_service_id = ie.receive_origin
          AND pe.origin_commit_sequence = ie.source_predecessor_sequence
      )
      AND NOT EXISTS (
        SELECT 1 FROM inbox_events pb
        WHERE pb.stream_id = ie.stream_id
          AND pb.receive_origin = ie.receive_origin
          AND pb.receive_seq = ie.source_predecessor_sequence
          AND pb.receive_position < ie.receive_position
      )
  ),
  -- Per stream, the first row (in receive order) that the unheld head comes before, or (853) that waits for its
  -- predecessor; it and every row after it wait.
  first_waiting AS (
    SELECT w.stream_id, MIN(w.position) AS position
    FROM (
      SELECT ie.stream_id, ie.receive_position AS position
      FROM inbox_events ie
      JOIN held_back_from h ON h.stream_id = ie.stream_id
      WHERE (h.received_at, h.origin, h.seq, h.ver, h.message_id)
            < (ie.received_at, ie.receive_origin, ie.receive_seq, ie.receive_ver, ie.message_id)
      UNION ALL
      SELECT g.stream_id, g.receive_position
      FROM gap_waiting g
    ) w
    GROUP BY w.stream_id
  ),
  storable_events AS (
    SELECT ie.*,
           ROW_NUMBER() OVER (PARTITION BY ie.stream_id ORDER BY ie.receive_position) AS row_num
    FROM inbox_events ie
    LEFT JOIN first_waiting w ON w.stream_id = ie.stream_id
    WHERE w.position IS NULL OR ie.receive_position < w.position
  ),
  -- Phase H step 10 slice 3: version computed via correlated subquery rather than a
  -- pre-materialized CTE. Inside the per-stream advisory lock the values are equivalent, but
  -- the per-row form is defensive, see _emit_event_store_chain above for the rationale.
  -- Migration 072: materialize the extracted payload + built metadata ONCE (see outbox fn above).
  computed_full AS (
    SELECT
      ie.message_id,
      ie.stream_id,
      SPLIT_PART(__SCHEMA__.normalize_event_type(ie.message_type), ',', 1) AS aggregate_type,
      __SCHEMA__.normalize_event_type(ie.message_type) AS event_type,
      -- 720 (#2625): once the packing gate is open, the stored body holds the vectors of a type with registered paths
      -- packed binary32. The wire form (ie.event_data) is unchanged. An event of a type with no paths runs nothing new.
      CASE WHEN vp.paths IS NULL THEN COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload')
           ELSE __SCHEMA__._wh_pack_vectors(COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload'), vp.paths)
      END AS body_data,
      COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb) AS hops,
      jsonb_build_object(
        c_field_message_id, COALESCE(ie.event_data::jsonb -> 'id', ie.event_data::jsonb -> c_field_message_id, ie.event_data::jsonb -> 'messageId'),
        c_field_hops, COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb)
      ) || CASE
        WHEN ie.metadata IS NOT NULL
             AND jsonb_typeof(ie.metadata::jsonb -> 'ett') = 'number'
        THEN jsonb_build_object('ephemeral_expires_at',
               p_now + ((ie.metadata::jsonb ->> 'ett')::int * INTERVAL '1 second'))
        ELSE '{}'::jsonb
      END AS full_meta,
      ie.scope,
      ie.row_num,
      ie.flags,
      -- 295 (#1729): a superseding event's key, from the metadata the dispatch or receive path stamped it in. Only
      -- a row carrying the flag gets one, so a stray 'sk' on another event is never read.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sk' END AS supersede_key,
      -- 352 (#2124): and the superseding group the receive path stamped beside the key, on a flagged row only.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sg' END AS supersede_group,
      -- Migration 087: normalize the received origin, self/zero means locally-originated (NULL).
      CASE
        WHEN ie.source_service_id IS NULL
             OR ie.source_service_id = __EMPTY_UUID__::uuid
             OR ie.source_service_id = v_local_service_id
        THEN NULL
        ELSE ie.source_service_id
      END AS origin_service_id,
      NULLIF(ie.source_commit_sequence, 0) AS origin_commit_sequence,
      ie.source_stream_version AS origin_stream_version,
      ie.derivation_fingerprint,
      -- 932 (#2850): the subjects a protected event's values belong to, stamped in its metadata ('ds') on receipt.
      __SCHEMA__._wh_subject_ids(ie.metadata::jsonb) AS subject_ids
    FROM storable_events ie
    -- 720 (#2625): the type's vector paths, read only while the gate is open (a one-time filter: closed, no scan).
    LEFT JOIN LATERAL (
      SELECT p.paths FROM __SCHEMA__.wh_event_vector_paths p
      WHERE v_pack AND p.event_type = __SCHEMA__.normalize_event_type(ie.message_type)
    ) vp ON true
  ),
  -- 285 (#1725): each event's route id, and the metadata its row keeps: the full form (plus the route id) under debug
  -- mode, under the Full form or for a listed type, otherwise the slim form. Pure CPU on values already in hand.
  -- Materialized, so each event's route id is computed once however many times the next step reads it.
  computed_routes AS MATERIALIZED (
    SELECT cf.*, __SCHEMA__._wh_route_id(split_part(cf.event_type, ',', 1), cf.hops) AS route_id
    FROM computed_full cf
  ),
  computed AS (
    SELECT cr.*,
      CASE
        WHEN v_keep_all OR __SCHEMA__._wh_metadata_kept_full(split_part(cr.event_type, ',', 1), v_full_for)
        THEN cr.full_meta || jsonb_build_object('rid', cr.route_id)
        -- 537 (#2323): once the trim gate is open, less what the row holds in its own columns, its event id and scope.
        WHEN v_trim THEN __SCHEMA__._wh_trim_row_values(
               __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id), cr.message_id, cr.scope::jsonb)
        ELSE __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id)
      END AS body_meta
    FROM computed_routes cr
  ),
  stored_events AS (
    INSERT INTO __SCHEMA__.wh_event_store (
      event_id, stream_id, aggregate_id, aggregate_type, event_type,
      scope, version, created_at, flags, origin_service_id, origin_commit_sequence, supersede_key, supersede_group,
      origin_stream_version, derivation_fingerprint, subject_ids
    )
    SELECT
      c.message_id,
      c.stream_id,
      c.stream_id,
      c.aggregate_type,
      c.event_type,
      c.scope,
      -- 296 (#1734): see _emit_event_store_chain.
      COALESCE((SELECT MAX(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = c.stream_id),
               CASE WHEN v_any_archived THEN
                 (SELECT l.last_version FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = c.stream_id)
               END,
               0) + c.row_num,
      p_now,
      c.flags,
      -- Migration 087: stamp the origin identity the transport delivered (046 columns were never
      -- populated by the emit chain before this, consumer-side origin-keyed verification needs them).
      c.origin_service_id,
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_commit_sequence END,
      c.supersede_key,
      c.supersede_group,
      -- 913 (#2800): the origin's version of a received event; a local one keeps none (its own version is the origin's).
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_stream_version END,
      -- 928 (#2832): written by the insert that writes the row.
      c.derivation_fingerprint,
      -- 932 (#2850): and the subjects, by the same insert.
      c.subject_ids
    FROM computed c
    -- Phase H step 10 slice 4: DO NOTHING with NO constraint specifier so PG handles BOTH the
    -- event_id PK conflict (idempotent re-store) AND the idx_event_store_stream (stream_id, version)
    -- UNIQUE conflict gracefully. Conflicting rows are silently skipped; the next claim_work cycle
    -- re-attempts them with a fresh MAX(version) snapshot.
    ON CONFLICT DO NOTHING
    RETURNING event_id, stream_id, version, supersede_key, flags
  ),
  -- Migration 077 (full split): offload EVERY body (see outbox fn above).
  stored_bodies AS (
    INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
    SELECT c.message_id, c.body_data, c.body_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    -- Constraint-LESS form (event_id PK is wh_event_body's only constraint, so semantics are
    -- identical), keeps the emit-chain source free of constraint-specific ON CONFLICT forms,
    -- which the version-ordering regression lock forbids (a specific-constraint form on
    -- wh_event_store once let idx_event_store_stream conflicts bubble up as PG 23505).
    ON CONFLICT DO NOTHING
    RETURNING event_id
  ),
  -- 285 (#1725): under the Linked form, the full form is appended to the staging table for maintenance to distill into
  -- routes and traces. Append-only: the key is new for every stored event, so there is nothing to check.
  staged_metadata AS (
    INSERT INTO __SCHEMA__.wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
    SELECT c.message_id, p_now, c.route_id, split_part(c.event_type, ',', 1), c.full_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE v_write_form = 'Linked'
  ),
  -- Migration 087 (A1c): incrementally fold the just-stored events into wh_stream_digests.
  -- Bucket + predicates mirror ComputeStreamDigestsAsync (the full-sweep recompute) exactly:
  -- ephemeral (flags & 8) and at-most-once occurrences are excluded; XOR is self-inverse, so
  -- ON CONFLICT folds new hashes in by XOR. Joined to stored_events so an idempotent re-store
  -- (ON CONFLICT DO NOTHING above) never double-folds. Bucket conflicts across concurrent
  -- transactions are impossible here: the bucket key contains stream_id and the per-stream
  -- advisory locks serialize same-stream emits; ORDER BY is belt-and-suspenders lock ordering.
  -- The zero-uuid origin bucket = locally-originated events; a non-zero origin = events
  -- received FROM that origin (inbox flavor only).
  digest_folds AS (
    -- 336 (#2106): every lane, through the one fold helper. Referenced by the statement's final SELECT, so it
    -- always runs (a CTE that writes nothing runs only when read).
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(c.scope::jsonb ->> 't', '')), array_agg(c.event_type),
      array_agg(c.stream_id),
      -- 461 (#2364): a superseding copy counts as its key's slot, once: only when the store holds no copy of its key yet,
      -- and only the first such copy of this batch. The slot is passed already: the rows this statement stores are not
      -- visible to it, so the helper could not read them back.
      array_agg(CASE WHEN c.supersede_key IS NULL THEN c.message_id
                     ELSE __SCHEMA__._wh_slot_id(c.stream_id, COALESCE(c.supersede_group, c.event_type), c.supersede_key) END),
      'fold', p_now, TRUE) AS folded
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE __DIGEST_ELIGIBLE_V2__(c)
      AND (c.supersede_key IS NULL
           OR (NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = c.stream_id
                   AND COALESCE(o.supersede_group, o.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND o.supersede_key = c.supersede_key
                   -- 987: in the copy's own lane; a copy of another lane is counted in that lane.
                   AND o.origin_service_id IS NOT DISTINCT FROM c.origin_service_id)
               -- 989: nor a key a cut carried for this lane, which stands for its oldest copy.
               AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_carried_slots cs
                 WHERE cs.lane = COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid) AND cs.stream_id = c.stream_id
                   AND cs.slot_group = COALESCE(c.supersede_group, c.event_type) AND cs.slot_key = c.supersede_key)
               AND NOT EXISTS (
                 SELECT 1 FROM computed c2
                 JOIN stored_events se2 ON se2.event_id = c2.message_id
                 WHERE c2.stream_id = c.stream_id
                   AND COALESCE(c2.supersede_group, c2.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND c2.supersede_key = c.supersede_key
                   AND c2.origin_service_id IS NOT DISTINCT FROM c.origin_service_id
                   AND se2.version < se.version)))
  ),
  -- 260 (#1732): the stream lifecycle ledger. One row per stream this call stored a Sourced event on, in the same
  -- statement as the copy: one set-based upsert per batch, grouped by stream (never a write per event), in stream id
  -- order under the per-stream advisory locks taken above, so it can wait only on a batch that holds the same stream.
  -- An event that is ephemeral or a compaction origin (flags & 24) does not count, and neither does a stream-less event:
  -- an ephemeral stream is reaped by its time to live and never reaches end of life. The update touches no indexed
  -- column (last_version, approx_bytes, and a bucket that changes only when the UTC hour does), so it stays heap-only.
  -- 266 (#1733): a terminal event among them seals the stream in this statement (see _emit_event_store_chain).
  lifecycle_upsert AS (
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
       state, sealed_at, sealed_reason)
    SELECT
      se.stream_id,
      (array_agg(c.aggregate_type ORDER BY se.version))[1],
      (array_agg(c.scope::jsonb ->> 't' ORDER BY se.version))[1],
      p_now,
      date_trunc('hour', p_now, 'UTC'),
      MAX(se.version),
      SUM(COALESCE(pg_column_size(c.body_data), 0) + COALESCE(pg_column_size(c.body_meta), 0)),
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN 'Sealed' ELSE 'Active' END,
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN p_now END,
      (array_agg(__SCHEMA__._wh_terminal_seal_reason(c.aggregate_type, c.message_id) ORDER BY se.version)
         FILTER (WHERE COALESCE(c.flags, 0) & c_flag_terminal <> 0))[1]
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE COALESCE(c.flags, 0) & c_flags_off_the_ledger = 0
      AND se.stream_id <> __EMPTY_UUID__::uuid
    GROUP BY se.stream_id
    ORDER BY se.stream_id
    ON CONFLICT (stream_id) DO UPDATE SET
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = l.approx_bytes + EXCLUDED.approx_bytes,
      last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
      state = CASE WHEN EXCLUDED.sealed_at IS NOT NULL AND l.sealed_at IS NULL AND l.state = 'Active'
                   THEN 'Sealed' ELSE l.state END,
      sealed_reason = CASE WHEN l.sealed_at IS NULL THEN EXCLUDED.sealed_reason ELSE l.sealed_reason END,
      sealed_at = COALESCE(l.sealed_at, EXCLUDED.sealed_at)
  )
  SELECT array_agg(event_id), array_agg(event_id) FILTER (WHERE supersede_key IS NOT NULL),
         -- 367: whether the collective routing below has anything to route, from the rows this statement stored.
         COALESCE(bool_or((COALESCE(flags, 0) & c_flag_collective) = c_flag_collective), false),
         -- 853 (#1627): the rows held back for their predecessor, for the state the refund below records.
         (SELECT array_agg(g.message_id) FROM gap_waiting g)
    INTO v_stored_event_ids, v_superseding_ids, v_any_collective, v_gap_waiting
  FROM stored_events CROSS JOIN digest_folds;
  v_stored_event_ids := COALESCE(v_stored_event_ids, '{}');
  v_count := cardinality(v_stored_event_ids);

  -- 295 (#1729): a stored superseding event queues the older events of its stream, type and key for the reaper. A
  -- separate statement, so it sees every event this batch stored as well as the ones before it. Skipped outright when
  -- the batch stored none, so an ordinary batch pays nothing; otherwise one probe of idx_event_store_superseding per
  -- superseding event.
  IF v_superseding_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_superseded_events(v_superseding_ids, p_now);
  END IF;

  -- 158: stamp the held rows the chain is finished with, so the next poll reads none of them.
  -- "Finished" is the row's event being in the event store: either this pass inserted it, or it was
  -- already there and the pass above excluded the row for exactly that reason. A row whose insert hit
  -- ON CONFLICT DO NOTHING has no event-store row, so it stays unstamped and the next poll re-attempts
  -- it with a fresh version snapshot, which is the contract that conflict clause states. The stamp runs
  -- before the nothing-was-stored return below, because that return is the steady state of a busy
  -- instance (every held event already chained) and the case the stamp exists for. The stamp and the
  -- inserts share this transaction, so a failure leaves both undone.
  -- 162: the stamp is the write this migration helps most. It used to rewrite a row carrying the
  -- whole message body across twenty-four indexes to set one timestamp, measured at about 41 blocks
  -- per row stamped with only 30 of those spent finding the rows. It now writes the narrow table,
  -- and the predicate that finds them is local to it.
  UPDATE __SCHEMA__.wh_inbox_state ist
  SET chain_emitted_at = p_now,
      -- 551 (#1630): a row that waited for its stream's head and is now stored no longer waits.
      -- 853 (#1627): so does a row that waited for its predecessor.
      failure_reason = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                            THEN c_reason_unknown ELSE ist.failure_reason END,
      error = CASE WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
                   THEN NULL ELSE ist.error END
  WHERE ist.instance_id = p_instance_id
    -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
    AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
    AND ist.lease_expiry > p_now
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );
  -- 928 (#2832): a row stamped beyond those this pass stored found its event already in the store: the copy above left it
  -- out for that reason. Only then is it compared with the stored event: the same fingerprint (a redelivery the
  -- deduplication no longer remembered) stays the silent duplicate it was; a different one is another emission that
  -- derived the same id, dead-lettered (reason 34) and completed in place, never dispatched as if it were stored.
  GET DIAGNOSTICS v_stamped = ROW_COUNT;
  IF v_stamped > v_count THEN
    PERFORM __SCHEMA__._wh_refuse_inbox_derived_id_collisions(p_instance_id, p_now, v_stored_event_ids);
  END IF;

  -- 411 (#2120): a row this claim leased (its lease is the one this claim set) that the pass above held back keeps the
  -- attempt the claim counted for it. The claim charges an attempt to every row it acquires (claim_orphaned_inbox), but
  -- a held-back row is not stored, so the re-offer never hands it to the drain (349) and the attempt bought nothing:
  -- waiting behind an earlier event its stream needs first is not failing. Only rows this claim acquired are refunded; a
  -- row held back since an earlier claim was refunded by that claim's pass.
  UPDATE __SCHEMA__.wh_inbox_state ist
  -- 551 (#1630): and shows that it waits for its stream's head (MessageFailureReason.AwaitingStreamHead), so a waiting row
  -- is told apart from a fresh one and from a failing one. The error names the stream and when the wait began; a row
  -- already waiting keeps the time it began, however many claims re-lease it. The state replaces the claim's lapsed-lease
  -- record (an unstored row was never dispatched, so a lease that ran out on it was a wait, not a dispatch cut off), and
  -- nothing else a row recorded: that failure is the better diagnostic. Once a row shows it waits, the claim's
  -- lapsed-lease branch (guarded on error IS NULL) leaves it as it is. The stamps above clear the state when the row is
  -- stored. The same statement as the refund, on the same rows: no extra read.
  -- 1144 (#2958): either pass (the claim's or the drain's) gives back only the charge of a row going into the held-back
  -- state; a row already waiting (30 or 32) was refunded when it went in, and no claim charges it again (1121's
  -- no-charge rule for a re-acquired held-back row), so a second refund would undercount attempts that really ran.
  SET attempts = CASE
        WHEN ist.failure_reason IN (c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
        THEN ist.attempts
        ELSE GREATEST(ist.attempts - 1, 0)
      END,
      -- 853 (#1627): a row held back for its own predecessor shows that wait instead (AwaitingPredecessor), naming the
      -- position and when the wait ends; a row behind it shows the stream-head wait, as before. Its predecessor is read
      -- only for such a row.
      failure_reason = CASE
        WHEN ist.message_id = ANY(v_gap_waiting)
             AND (ist.error IS NULL
                  OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head, c_reason_awaiting_predecessor))
        THEN c_reason_awaiting_predecessor
        WHEN ist.error IS NULL
             OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head, c_reason_awaiting_predecessor)
        THEN c_reason_awaiting_stream_head
        ELSE ist.failure_reason
      END,
      error = CASE
        WHEN ist.message_id = ANY(v_gap_waiting) AND ist.failure_reason = c_reason_awaiting_predecessor THEN ist.error
        WHEN ist.message_id = ANY(v_gap_waiting)
             AND (ist.error IS NULL OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_stream_head))
        THEN (SELECT 'Waiting for its predecessor since ' || p_now::text || ': the event of origin '
                     || i.source_service_id::text || ' at position ' || i.source_predecessor_sequence::text
                     || ', of a type this service consumes, is not yet stored, so this event is held back, unstored and'
                     || ' undispatched, until it is or until '
                     || (i.received_at + i.predecessor_wait_ms * INTERVAL '1 millisecond')::text
                     || '. The wait is not charged an attempt.'
              FROM __SCHEMA__.wh_inbox i WHERE i.message_id = ist.message_id)
        WHEN ist.failure_reason = c_reason_awaiting_stream_head THEN ist.error
        WHEN ist.error IS NULL OR ist.failure_reason IN (c_reason_lease_expired, c_reason_awaiting_predecessor)
        THEN 'Waiting for the stream head since ' || p_now::text || ': an earlier event of stream '
             || ist.stream_id::text || ' is not yet stored and is not held by this instance, so this event is held back,'
             || ' unstored and undispatched, until it is. The wait is not charged an attempt.'
        ELSE ist.error
      END
  WHERE ist.instance_id = p_instance_id
    -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
    AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
    -- 1144 (#2958): the claim's pass, the rows its own lease names; the drain's, every row of its streams this instance
    -- holds under a live lease, whichever claim or renewal set it.
    AND CASE WHEN p_stream_ids IS NULL THEN ist.lease_expiry = p_lease_expiry ELSE ist.lease_expiry > p_now END
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );

  IF v_count = 0 THEN
    RETURN 0;
  END IF;

  -- Auto-create perspective_events for the newly-stored events.
  -- Phase H step 6 slice 2: populate partition_number for symmetric load balancing.
  -- Slice 26.14: route the lease through wh_active_streams (live owner wins; fall back to
  -- commit instance when no live owner). Mirror of the outbox-side change in
  -- _emit_event_store_chain.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    ma.target_name,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- Slice 26.14: when caller is actively leasing (p_lease_expiry IS NOT NULL),
    -- route through wh_active_streams to the stream's pinned owner. When caller passed
    -- NULL p_lease_expiry / NULL p_instance_id (strategy-flush path, "leave unleased so
    -- claim_orphaned picks it up"), preserve that contract; otherwise we'd land in
    -- instance_id-set-but-lease-NULL purgatory that claim_orphaned's filter excludes.
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
  INNER JOIN __SCHEMA__.wh_message_associations ma
    ON es.event_type = ma.normalized_message_type
    AND ma.association_type = c_source_perspective
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = ma.target_name
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- 100: reconcile self-declares the rewind. Any of THIS invocation's fresh work items that
  -- slots BELOW its cursor's last-applied event is a straggler by construction: its fresh local
  -- commit_sequence sits above the cursor and hides it from the runtime inversion detector forever.
  -- Flag the cursor RewindRequired with the earliest straggler as trigger (min-merge with any
  -- existing trigger); the worker's existing rewind routing replays the stream through the
  -- corrected order.
  -- 574 (#2551): "below the cursor" is the replay's order, never the id. A stored event is appended after everything
  -- the cursor applied, and a replay moves it only within its own origin's slots (#2257), so it is a straggler exactly
  -- when its origin had already delivered a later event the cursor applied: the origin's latest event at or below the
  -- cursor's version comes after it in the origin's order (origin sequence). 901 (#2788): when either carries none, the
  -- replay's rule for an unpositioned event (#2379), applied to every event of the origin at or below the cursor: one
  -- of them comes after it. A local event, or another origin's, keeps its place and is never one. The earliest straggler, and the earlier of it and an existing trigger, are by stream version; the worker judges
  -- the replay floor from the trigger in the replay's order (ReplayFloor).
  UPDATE __SCHEMA__.wh_perspective_cursors pc
  SET status = pc.status | 32,  -- RewindRequired flag (1 << 5)
      rewind_trigger_event_id = CASE
        WHEN pc.rewind_trigger_event_id IS NULL THEN s.straggler_event_id
        WHEN s.straggler_version < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.rewind_trigger_event_id),
               9223372036854775807)
          THEN s.straggler_event_id
        ELSE pc.rewind_trigger_event_id
      END,
      -- 1352 (#3028 I3): a late event changes the history the rewind replays, at the earliest straggler by version. A
      -- change point left by a flag since cleared means nothing, and is replaced.
      history_changed_at = CASE
        WHEN (pc.status & 32) = 0 OR pc.history_changed_at IS NULL THEN s.straggler_event_id
        WHEN s.straggler_version < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.history_changed_at),
               9223372036854775807)
          THEN s.straggler_event_id
        ELSE pc.history_changed_at
      END,
      rewind_flagged_at = p_now,
      rewind_first_flagged_at = COALESCE(pc.rewind_first_flagged_at, p_now)
  FROM (
    SELECT pe.stream_id, pe.perspective_name,
           (array_agg(pe.event_id ORDER BY se.version))[1] AS straggler_event_id,
           MIN(se.version) AS straggler_version
    FROM __SCHEMA__.wh_perspective_events pe
    JOIN __SCHEMA__.wh_perspective_cursors c
      ON c.stream_id = pe.stream_id AND c.perspective_name = pe.perspective_name
    JOIN __SCHEMA__.wh_event_store se ON se.event_id = pe.event_id
    -- The cursor's position: the stream version of its last applied event (a bound on the stream, never a judgment of
    -- which copy of a superseding key is newer, which _wh_supersedes alone decides).
    -- 903 (#2788): read only for a cursor whose origin marks are not complete (901's walk); one with complete marks
    -- decides from its own row.
    LEFT JOIN LATERAL (
      SELECT ce.version AS through_version FROM __SCHEMA__.wh_event_store ce
      WHERE ce.event_id = c.last_event_id AND NOT COALESCE(c.marks_complete, FALSE)
    ) AS cursor_at ON TRUE
    LEFT JOIN LATERAL (
      -- The origin's latest event at or below the cursor's version: one backward probe of idx_event_store_stream.
      SELECT a.event_id, a.origin_commit_sequence, a.origin_stream_version
      FROM __SCHEMA__.wh_event_store a
      WHERE a.stream_id = se.stream_id
        AND a.origin_service_id = se.origin_service_id
        AND a.version <= cursor_at.through_version
      ORDER BY a.version DESC
      LIMIT 1
    ) AS applied ON TRUE
    -- 903 (#2788): the newcomer's origin's marks, from the cursor row: its fixed columns, or its entry in the map.
    CROSS JOIN LATERAL (
      SELECT CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_position
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'p')::BIGINT END AS pos,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'i')::UUID END AS id,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_unpositioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'u')::UUID END AS uid,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS pid,
             -- 913 (#2800): the highest applied origin version, and the highest applied positioned id without a version,
             -- kept in the map for every origin.
             (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'w')::BIGINT AS ver,
             -- No version mark yet: every applied positioned event of the origin has no version, so the positioned mark is it.
             CASE WHEN (c.mark_other_origins -> (se.origin_service_id::TEXT)) ? 'w'
                  THEN (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'r')::UUID
                  WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS rid
    ) AS mk
    WHERE pe.event_id = ANY(v_stored_event_ids)
      AND pe.processed_at IS NULL
      AND c.last_event_id IS NOT NULL
      AND se.origin_service_id IS NOT NULL
      AND CASE
               -- 903 (#2788): complete marks decide by the replay's rule from the cursor row. A positioned newcomer is a
               -- straggler when an applied position is after its own, or when an applied unpositioned event's id sorts
               -- above both its own and every applied positioned id (the replay then places that event after it); an
               -- unpositioned one, when any applied id of its origin sorts above its own.
               -- 913 (#2800): a newcomer with an origin version is placed by it among the origin's versioned events and by
               -- its id among the positioned ones without a version: a straggler when an applied position or an applied
               -- origin version is after its own, or an applied positioned id without a version is above its id (that
               -- event, or one placed before it, then follows it). A newcomer without one keeps 903's rule, and is also
               -- judged late once any versioned event of its origin was applied, which the id cannot place.
               -- 1053 (#2945): a newcomer with a position and a version is also a straggler when an applied event of its
               -- origin carries neither and sorts above it: the replay places that event by id, after it. The marks keep
               -- only the highest applied unpositioned id, versioned or not, so the walk confirms one without a version,
               -- and runs only when that mark is above the newcomer's id.
               -- 1201 (#2994): under stream order rule 2 two versioned events are ordered by their versions alone. When
               -- every applied event of the newcomer's origin carries a version (a version mark, no applied positioned
               -- event without one, no applied unpositioned event), a versioned newcomer is a straggler exactly when an
               -- applied version is after its own, whatever the commit sequences say. Otherwise the test below stands: it
               -- is rule 2's too wherever an applied event has no version (it declares when the sequence or the version
               -- places an applied event after the newcomer), and an applied event with neither a position nor a version
               -- that sorts above a versioned newcomer is confirmed by the walk whether or not the newcomer is stamped.
               WHEN COALESCE(c.marks_complete, FALSE) THEN
                 CASE WHEN se.origin_stream_version IS NOT NULL AND v_version_first
                           AND mk.ver IS NOT NULL AND mk.rid IS NULL AND mk.uid IS NULL
                      THEN mk.ver > se.origin_stream_version
                      WHEN se.origin_stream_version IS NOT NULL
                      THEN COALESCE(mk.pos > se.origin_commit_sequence, FALSE) OR COALESCE(mk.ver > se.origin_stream_version, FALSE)
                        OR COALESCE(mk.rid > se.event_id, FALSE)
                        OR ((se.origin_commit_sequence IS NOT NULL OR v_version_first) AND COALESCE(mk.uid > se.event_id, FALSE) AND EXISTS (
                              SELECT 1
                              FROM __SCHEMA__.wh_event_store o
                              WHERE o.stream_id = se.stream_id
                                AND o.origin_service_id = se.origin_service_id
                                AND o.origin_commit_sequence IS NULL
                                AND o.origin_stream_version IS NULL
                                AND o.event_id > se.event_id
                                AND o.version <= (SELECT ce.version FROM __SCHEMA__.wh_event_store ce WHERE ce.event_id = c.last_event_id)))
                      WHEN se.origin_commit_sequence IS NOT NULL
                      THEN mk.pos > se.origin_commit_sequence
                        OR (mk.uid > se.event_id AND (mk.uid > mk.pid OR mk.pid IS NULL OR mk.ver IS NOT NULL))
                      ELSE mk.id > se.event_id OR mk.ver IS NOT NULL
                 END
               WHEN applied.event_id IS NULL THEN FALSE
               -- 913 (#2800): both versioned, by the origin's own order of them, the last applied event's.
               WHEN se.origin_stream_version IS NOT NULL AND applied.origin_stream_version IS NOT NULL
               THEN se.origin_stream_version < applied.origin_stream_version
                 OR COALESCE(se.origin_commit_sequence < applied.origin_commit_sequence, FALSE)
               WHEN se.origin_commit_sequence IS NOT NULL AND applied.origin_commit_sequence IS NOT NULL
               THEN se.origin_commit_sequence < applied.origin_commit_sequence
               -- 901 (#2788): when either side has no position, the replay merges the unpositioned events among all of
               -- the origin's events by id (#2379), so the late event is compared with every event of its origin at or
               -- below the cursor, never with the last one alone: it is a straggler when any of them comes after it in
               -- the replay (a later position, both positioned; else a higher id). The walk stops at the first.
               ELSE EXISTS (
                 SELECT 1
                 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = se.stream_id
                   AND o.origin_service_id = se.origin_service_id
                   AND o.version <= cursor_at.through_version
                   AND CASE -- 1201 (#2994): rule 2 orders two versioned events by their versions before anything else.
                            WHEN v_version_first AND se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                            THEN o.origin_stream_version > se.origin_stream_version
                            WHEN se.origin_commit_sequence IS NOT NULL AND o.origin_commit_sequence IS NOT NULL
                            THEN o.origin_commit_sequence > se.origin_commit_sequence
                            -- 913 (#2800): by the origin versions when both carry one; a versioned event of the origin
                            -- is after a newcomer that carries none.
                            WHEN se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                            THEN o.origin_stream_version > se.origin_stream_version
                            WHEN o.origin_stream_version IS NOT NULL THEN se.origin_stream_version IS NULL
                            ELSE o.event_id > se.event_id
                       END
               )
          END
    GROUP BY pe.stream_id, pe.perspective_name
  ) s
  WHERE pc.stream_id = s.stream_id AND pc.perspective_name = s.perspective_name;

  -- 367: only when an event this pass stored is collective; v_any_collective is read from the stored rows themselves.
  IF v_any_collective THEN
    -- Migration 061: collective-event routing (inbox path). See _emit_event_store_chain above.
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id,
      partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
    )
    SELECT DISTINCT
      gen_random_uuid(),
      es.stream_id,
      c_collective_sink,
      es.event_id,
      __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
      1,                  -- Stored flag
      0,
      p_now,
      -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
      -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
      CASE WHEN p_lease_expiry IS NULL THEN NULL
           WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
           ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
      CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
      COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
      es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
      -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
      CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
    LEFT JOIN LATERAL (
      SELECT ast.assigned_instance_id
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = es.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = ast.assigned_instance_id
        )
        -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
    ) owner ON TRUE
    WHERE es.event_id = ANY(v_stored_event_ids)
      AND (es.flags & c_flag_collective) = c_flag_collective
      -- 391 (#2145): only a type a handler on this service applies, once every service registered here gates.
      AND __SCHEMA__._wh_collective_row_wanted(es.event_type)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
        WHERE pe_check.stream_id = es.stream_id
          AND pe_check.perspective_name = c_collective_sink
          AND pe_check.event_id = es.event_id
      )
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;
  END IF;

  -- Slice 26.4: wake the commit-order stamper. See _emit_event_store_chain above for
  -- the rationale and dedup semantics. Inbox backfill is generally a smaller fan-in
  -- than outbox-emit, but the NOTIFY is just as cheap and keeps the stamper hot path
  -- responsive whether events arrive locally or via transport.
  PERFORM __SCHEMA__._queue_doorbell('wh_committed', '');

  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

-- store_perspective_events: 1143's, plus the change point of a local event queued behind its cursor.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveWorkStreamVersionSqlTests.cs:ALocalEventQueuedBehindItsCursor_RecordsWhereTheHistoryChanged_ReplacingOneAClearedFlagLeftAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.store_perspective_events(
  p_events JSONB,
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000
) RETURNS TABLE(
  event_work_id UUID,
  stream_id UUID,
  perspective_name VARCHAR(200),
  was_newly_created BOOLEAN
) AS $$
DECLARE
  v_event RECORD;
  v_was_new BOOLEAN;
  v_work_id UUID;
  v_lease_instance UUID;
  -- 922 (#2800): the event's version in its stream, read once and both queued with the work and judged for lateness.
  v_version BIGINT;
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  v_claimed INTEGER;
  -- The doorbell, as store_outbox_messages rings it: streams probed once per call before this call inserts for them,
  -- the probed-empty ones, and those this call gave new work.
  v_probed_streams UUID[] := ARRAY[]::UUID[];
  v_empty_streams UUID[] := ARRAY[]::UUID[];
  v_notify_streams UUID[] := ARRAY[]::UUID[];
BEGIN
  IF jsonb_array_length(p_events) = 0 THEN RETURN; END IF;

  FOR v_event IN
    SELECT
      (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID AS ev_stream_id,
      (elem->>'PerspectiveName')::VARCHAR(200) AS ev_perspective_name,
      (elem->>'EventId')::UUID AS ev_event_id,
      -- 241: the work id to store the row under; a new one when absent. Recovery keeps the dead letter's, so a row
      -- dead-lettered again is recognized as the same work.
      (elem->>'EventWorkId')::UUID AS ev_work_id,
      -- The chain schedules work with its source row's priority; zero (undeclared) and an absent field read as standard.
      COALESCE(NULLIF((elem->>'Priority')::INTEGER, 0), 150) AS ev_priority,
      -- 241 (#1722): set only by dead-letter recovery, naming the dead-letter row the work re-enters from.
      (elem->>'RecoveredFromDeadLetterId')::UUID AS ev_recovered_from
    FROM jsonb_array_elements(p_events) AS elem
    ORDER BY (elem->>__ENVELOPE_FIELD_STREAM_ID__)::UUID, (elem->>'EventId')::UUID
  LOOP
    -- 241 (#1722): a recovery claims its dead letter first (Recovering), in this transaction, so two recoveries of one
    -- row cannot both re-enter it, and a dead letter whose work is still queued is left alone.
    IF v_event.ev_recovered_from IS NOT NULL THEN
      UPDATE __SCHEMA__.wh_dead_letters dl
      SET recovery_status = 1,                  -- Recovering, until the event is applied
          recovery_attempts = dl.recovery_attempts + 1,
          last_recovery_at = p_now
      WHERE dl.dead_letter_id = v_event.ev_recovered_from
        AND dl.source_id = v_event.ev_work_id
        AND dl.recovery_status NOT IN (1, 2, 3, 4)  -- not already Recovering, HoldForReview, Recovered, PermanentlyFailed
        AND dl.recovered_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_perspective_events queued
          WHERE queued.stream_id = v_event.ev_stream_id
            AND queued.perspective_name = v_event.ev_perspective_name
            AND queued.event_id = v_event.ev_event_id);
      GET DIAGNOSTICS v_claimed = ROW_COUNT;
      IF v_claimed = 0 THEN
        CONTINUE;  -- claimed by another recovery, already settled, or the work is still queued
      END IF;
    END IF;

    -- Emptiness probe, once per stream per call, before this call's first insert for it (the loop is stream-ordered).
    -- 140: a locked pending row is being completed, so it reads as empty and rings. 161: ordered by the index key so
    -- the probe never scans a stream whose work is all done.
    IF NOT (v_event.ev_stream_id = ANY(v_probed_streams)) THEN
      v_probed_streams := array_append(v_probed_streams, v_event.ev_stream_id);
      -- 922 (#2800): ordered by the stream alone, which every index led by the stream serves; any pending row answers.
      PERFORM 1 FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.stream_id = v_event.ev_stream_id
          AND pe.processed_at IS NULL
        ORDER BY pe.stream_id
        LIMIT 1
        FOR SHARE OF pe SKIP LOCKED;
      IF NOT FOUND THEN
        v_empty_streams := array_append(v_empty_streams, v_event.ev_stream_id);
      END IF;
    END IF;

    -- The chain's lease routing (Slice 26.14): a leasing caller leases to the stream's live pinned owner, falling back
    -- to itself; a caller passing no lease expiry leaves the row for the claim.
    v_lease_instance := NULL;
    -- 567 (#2555): in map mode the row is leased to the caller only when it owns the stream's partition; otherwise it is
    -- left unleased for the partition's owner to claim. Never to a stored owner.
    IF p_lease_expiry IS NOT NULL AND v_map THEN
      IF __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(v_event.ev_stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN
        v_lease_instance := p_instance_id;
      END IF;
    ELSIF p_lease_expiry IS NOT NULL THEN
      SELECT ast.assigned_instance_id INTO v_lease_instance
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = v_event.ev_stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = ast.assigned_instance_id);
      v_lease_instance := COALESCE(v_lease_instance, p_instance_id);
    END IF;

    v_work_id := COALESCE(v_event.ev_work_id, gen_random_uuid());
    -- 922 (#2800): one primary-key probe, the one the lateness test below made; NULL for an event the store does not hold,
    -- which the claim places before the stream's versioned work, as it places an older instance's.
    v_version := (SELECT se.version FROM __SCHEMA__.wh_event_store se WHERE se.event_id = v_event.ev_event_id);
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id,
      partition_number, status, attempts, created_at, instance_id, lease_expiry, priority,
      recovered_from_dead_letter_id, stream_version, intake_owner
    ) VALUES (
      v_work_id,
      v_event.ev_stream_id,
      v_event.ev_perspective_name,
      v_event.ev_event_id,
      __SCHEMA__.compute_partition(v_event.ev_stream_id, p_partition_count),
      1,                  -- Stored flag
      0,                  -- Initial attempts
      p_now,
      v_lease_instance,
      CASE WHEN v_map AND v_lease_instance IS NULL THEN NULL ELSE p_lease_expiry END,
      v_event.ev_priority,
      v_event.ev_recovered_from,  -- 241: NULL for every arrival but a recovery
      v_version,
      -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
      CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po
                            WHERE po.partition_number = __SCHEMA__.compute_partition(v_event.ev_stream_id, p_partition_count) % 10000) END
    )
    -- Constraint-less, so a work id that is already taken is a conflict as well as the (stream, perspective, event) key.
    ON CONFLICT DO NOTHING;
    GET DIAGNOSTICS v_was_new = ROW_COUNT;

    IF NOT v_was_new THEN
      -- 241: a recovery that lost the race to a concurrent store of the same work hands its dead letter back, so the
      -- dead letter is never left Recovering behind a row that does not name it.
      IF v_event.ev_recovered_from IS NOT NULL THEN
        UPDATE __SCHEMA__.wh_dead_letters dl
        SET recovery_status = 0
        WHERE dl.dead_letter_id = v_event.ev_recovered_from AND dl.recovery_status = 1;
        CONTINUE;
      END IF;
      -- The work is already queued: answer with its id.
      SELECT pe.event_work_id INTO v_work_id
      FROM __SCHEMA__.wh_perspective_events pe
      WHERE pe.stream_id = v_event.ev_stream_id
        AND pe.perspective_name = v_event.ev_perspective_name
        AND pe.event_id = v_event.ev_event_id;
    ELSE
      -- A late event (behind its cursor's last applied event) is applied by replaying the stream in order: the cursor
      -- is flagged RewindRequired with the earliest such event as its trigger, exactly as the chain flags it (100).
      -- 578 (#2551): "behind" and "earliest" are stream order, never the id: the event's stream version against the
      -- version of the cursor's last applied event, and against the version of an existing trigger. An event the store
      -- holds no version for has no place a replay could put it, and is not flagged. Two primary-key probes.
      UPDATE __SCHEMA__.wh_perspective_cursors pc
      SET status = pc.status | 32,  -- RewindRequired flag (1 << 5)
          rewind_trigger_event_id = CASE
            WHEN pc.rewind_trigger_event_id IS NULL THEN v_event.ev_event_id
            WHEN v_version < COALESCE(
                   (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.rewind_trigger_event_id),
                   9223372036854775807)
              THEN v_event.ev_event_id
            ELSE pc.rewind_trigger_event_id
          END,
          -- 1352 (#3028 I3): a late event changes the history the rewind replays, at the earliest late event by version.
          history_changed_at = CASE
            WHEN (pc.status & 32) = 0 OR pc.history_changed_at IS NULL THEN v_event.ev_event_id
            WHEN v_version < COALESCE(
                   (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.history_changed_at),
                   9223372036854775807)
              THEN v_event.ev_event_id
            ELSE pc.history_changed_at
          END,
          rewind_flagged_at = p_now,
          rewind_first_flagged_at = COALESCE(pc.rewind_first_flagged_at, p_now)
      WHERE pc.stream_id = v_event.ev_stream_id
        AND pc.perspective_name = v_event.ev_perspective_name
        AND pc.last_event_id IS NOT NULL
        AND v_version < (SELECT ce.version FROM __SCHEMA__.wh_event_store ce WHERE ce.event_id = pc.last_event_id);

      IF v_event.ev_stream_id = ANY(v_empty_streams)
         AND NOT (v_event.ev_stream_id = ANY(v_notify_streams)) THEN
        v_notify_streams := array_append(v_notify_streams, v_event.ev_stream_id);
      END IF;
    END IF;

    RETURN QUERY SELECT v_work_id, v_event.ev_stream_id, v_event.ev_perspective_name, v_was_new;
  END LOOP;

  IF cardinality(v_notify_streams) > 0 THEN
    PERFORM __SCHEMA__.notify_instance_owners(__CATEGORY_PERSPECTIVE__, v_notify_streams);
  END IF;
END;
$$ LANGUAGE plpgsql;

-- wh_resequence_stream_by_rule: 1203's, plus the change point at the lowest slot the re-sequence moved.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:AReSequence_RecordsTheLowestSlotItMoved_AsWhereTheHistoryChangedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_resequence_stream_by_rule(
  p_stream_id UUID,
  p_event_ids UUID[],
  p_from_versions INTEGER[],
  p_to_versions INTEGER[],
  p_now TIMESTAMPTZ,
  -- 1203 (#2994): the stream order rule the caller planned by.
  p_rule INTEGER
) RETURNS TABLE(outcome TEXT, perspectives_rewound INTEGER, snapshots_removed INTEGER) AS $$
DECLARE
  v_count INTEGER := COALESCE(array_length(p_event_ids, 1), 0);
  v_matched INTEGER;
  v_snapshots INTEGER;
  v_rewound INTEGER;
  v_trigger UUID;
  v_trigger_version BIGINT;
  -- 1352 (#3028 I3): the event the re-sequence put at the lowest of the moved slots: where the history changed.
  v_changed UUID;
BEGIN
  IF v_count = 0
     OR COALESCE(array_length(p_from_versions, 1), 0) <> v_count
     OR COALESCE(array_length(p_to_versions, 1), 0) <> v_count
     OR (SELECT count(DISTINCT e) FROM unnest(p_event_ids) AS e) <> v_count
     OR (SELECT array_agg(v ORDER BY v ASC) FROM unnest(p_from_versions) AS v)
        IS DISTINCT FROM (SELECT array_agg(v ORDER BY v ASC) FROM unnest(p_to_versions) AS v) THEN
    RAISE EXCEPTION 'wh_resequence_stream: the plan for stream % is not a permutation of the versions its events hold', p_stream_id
      USING ERRCODE = '22023';
  END IF;

  -- The emit chains' lock (re-entrant when the caller already took it), so no append numbers the stream meanwhile.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || p_stream_id::text));

  -- 1203 (#2994): a plan made by another rule than the one in force is not applied. An instance of an earlier release
  -- plans by rule 1 (wh_resequence_stream below); once rule 2 is in force its plan would store the stream back in the
  -- order rule 2 repaired, and the two would rewind each other's streams for good. Read under the stream's lock, so the
  -- rule cannot change between the check and the renumber for this stream.
  IF p_rule IS DISTINCT FROM __SCHEMA__.wh_stream_order_rule() THEN
    RETURN QUERY SELECT 'rule_changed'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- Every named event must still be where the plan read it; the rows are locked for the renumber.
  SELECT count(*) INTO v_matched
  FROM (
    SELECT es.event_id
    FROM __SCHEMA__.wh_event_store es
    JOIN unnest(p_event_ids, p_from_versions) AS p(event_id, from_version)
      ON p.event_id = es.event_id AND es.version = p.from_version
    WHERE es.stream_id = p_stream_id
    FOR UPDATE OF es
  ) AS held;
  IF v_matched <> v_count THEN
    RETURN QUERY SELECT 'changed'::TEXT, 0, 0;
    RETURN;
  END IF;

  -- Through negatives below zero (a stream may start at version 0), so no intermediate row meets another's version.
  UPDATE __SCHEMA__.wh_event_store es
  SET version = -(es.version + 1)
  WHERE es.stream_id = p_stream_id AND es.event_id = ANY(p_event_ids);

  UPDATE __SCHEMA__.wh_event_store es
  SET version = p.to_version
  FROM unnest(p_event_ids, p_to_versions) AS p(event_id, to_version)
  WHERE es.stream_id = p_stream_id AND es.event_id = p.event_id;

  -- 922 (#2800): the queued work of each moved event follows it, or the claim orders the stream by the old versions.
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET stream_version = p.to_version
  FROM unnest(p_event_ids, p_to_versions) AS p(event_id, to_version)
  WHERE pe.stream_id = p_stream_id AND pe.event_id = p.event_id;

  -- Every snapshot of the stream holds a fold in the old order.
  DELETE FROM __SCHEMA__.wh_perspective_snapshots sn WHERE sn.stream_id = p_stream_id;
  GET DIAGNOSTICS v_snapshots = ROW_COUNT;

  -- The rewind replays from the stream's first event: no snapshot sits below it.
  SELECT es.event_id, es.version INTO v_trigger, v_trigger_version
  FROM __SCHEMA__.wh_event_store es
  WHERE es.stream_id = p_stream_id
  ORDER BY es.version ASC
  LIMIT 1;

  SELECT p.event_id INTO v_changed
  FROM unnest(p_event_ids, p_from_versions, p_to_versions) AS p(event_id, from_version, to_version)
  WHERE p.from_version <> p.to_version
  ORDER BY p.to_version ASC
  LIMIT 1;

  WITH flagged AS (
    UPDATE __SCHEMA__.wh_perspective_cursors c
    SET status = c.status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = v_trigger,
        -- 1352 (#3028 I3): the history changed at the lowest moved slot, or earlier where a flag still set says so.
        history_changed_at = CASE
          WHEN (c.status & 32) = 0 OR c.history_changed_at IS NULL THEN v_changed
          WHEN (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = v_changed) < COALESCE(
                 (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = c.history_changed_at),
                 9223372036854775807)
            THEN v_changed
          ELSE c.history_changed_at
        END,
        rewind_flagged_at = p_now,
        rewind_first_flagged_at = COALESCE(c.rewind_first_flagged_at, p_now),
        replayed_through_commit_sequence = NULL
    WHERE c.stream_id = p_stream_id
      AND c.perspective_name <> '__collective__'
    RETURNING c.perspective_name
  ),
  queued AS (
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority,
      stream_version)
    SELECT gen_random_uuid(), p_stream_id, f.perspective_name, v_trigger,
      __SCHEMA__.compute_partition(p_stream_id, 10000), 1, 0, p_now, __PRIORITY_BACKGROUND__, v_trigger_version
    FROM flagged f
    -- A processed row of the trigger (debug mode keeps it) is made pending again; a pending one is left as it is.
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO UPDATE
      SET processed_at = NULL, status = EXCLUDED.status, attempts = 0, error = NULL, failure_reason = NULL,
          instance_id = NULL, lease_expiry = NULL, claimed_at = NULL, scheduled_for = NULL,
          stream_version = EXCLUDED.stream_version
      WHERE __SCHEMA__.wh_perspective_events.processed_at IS NOT NULL
    RETURNING 1
  )
  SELECT count(*) INTO v_rewound FROM flagged;

  RETURN QUERY SELECT 'resequenced'::TEXT, v_rewound, v_snapshots;
END;
$$ LANGUAGE plpgsql;

SELECT __SCHEMA__.drop_all_overloads('complete_perspective_cursor_work');
-- complete_perspective_cursor_work: 1052's, plus the change point of a straggler the completion finds.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReceivedStreamResequenceSqlTests.cs:AStragglerFoundAtCompletion_RecordsWhereTheHistoryChangedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.complete_perspective_cursor_work(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_last_event_id UUID,
  p_processed_event_ids JSONB,
  p_status SMALLINT,
  p_error_message TEXT DEFAULT NULL,
  p_replayed_through_commit_sequence BIGINT DEFAULT NULL,
  p_generation BIGINT DEFAULT NULL
) RETURNS VOID AS $$
DECLARE
  v_found BOOLEAN;
  v_is_catching_up BOOLEAN;
  v_event_ids UUID[];
  v_cursor_version BIGINT;
  v_reported_version BIGINT;
  v_position_event_id UUID;
  v_position_version BIGINT;
  v_replayed_through BIGINT;
  v_trigger UUID;
  v_trigger_version BIGINT;
  v_trigger_sequence BIGINT;
  v_keep_flag BOOLEAN := FALSE;
  v_straggler_event_id UUID;
  v_straggler_version BIGINT;
  v_generation BIGINT;
  -- 1052 (#2933): the origin of the cursor's event, of the reported one, and of the position the run leaves; and the
  -- marks the write leaves on the cursor.
  v_cursor_origin UUID;
  v_reported_origin UUID;
  v_reported_sequence BIGINT;
  v_position_origin UUID;
  v_mark_origin UUID;
  v_mark_position BIGINT;
  v_mark_id UUID;
  v_mark_unpositioned_id UUID;
  v_mark_positioned_id UUID;
  v_mark_other_origins JSONB;
  v_marks_complete BOOLEAN;
BEGIN
  -- Parse JSONB array of event IDs to UUID[] for use in queries
  IF p_processed_event_ids IS NOT NULL
     AND jsonb_typeof(p_processed_event_ids) = 'array'
     AND jsonb_array_length(p_processed_event_ids) > 0 THEN
    SELECT array_agg(e::UUID) INTO v_event_ids
    FROM jsonb_array_elements_text(p_processed_event_ids) AS e;
  ELSE
    v_event_ids := '{}'::UUID[];
  END IF;

  -- The cursor as it stands, locked: CatchingUp, its position's version, its frontier and the trigger it is flagged for.
  SELECT TRUE, (c.status & 8) = 8, ce.version, c.replayed_through_commit_sequence,
         CASE WHEN (c.status & 32) = 32 THEN c.rewind_trigger_event_id END, COALESCE(c.generation, 0), ce.origin_service_id
  INTO v_found, v_is_catching_up, v_cursor_version, v_replayed_through, v_trigger, v_generation, v_cursor_origin
  FROM __SCHEMA__.wh_perspective_cursors c
  LEFT JOIN __SCHEMA__.wh_event_store ce ON ce.event_id = c.last_event_id
  WHERE c.stream_id = p_stream_id
    AND c.perspective_name = p_perspective_name
  FOR UPDATE OF c;

  -- 902 (#2788): a run that read an older generation applied the stream before a writer asked for a rewind. Its events
  -- are marked processed (the rewind replays them from the store), and the cursor is left as it is, flag included.
  IF v_found AND p_generation IS NOT NULL AND v_generation <> p_generation THEN
    UPDATE __SCHEMA__.wh_perspective_events pe
    SET processed_at = NOW()
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name
      AND processed_at IS NULL
      AND event_id = ANY(v_event_ids);
    RETURN;
  END IF;

  IF v_found THEN
    -- One order (#2366): the cursor moves only to an event later in the stream by version, never back. A cursor whose
    -- event the store no longer holds is behind any event it does; a reported event the store does not hold cannot be
    -- placed, so it moves only a cursor that cannot be placed either (the report is then all there is to go by).
    SELECT e.version, e.origin_service_id, e.commit_sequence INTO v_reported_version, v_reported_origin, v_reported_sequence
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id;
    IF (v_reported_version IS NOT NULL AND (v_cursor_version IS NULL OR v_reported_version > v_cursor_version))
       OR (v_reported_version IS NULL AND v_cursor_version IS NULL) THEN
      v_position_event_id := p_last_event_id;
      v_position_version := v_reported_version;
      v_position_origin := v_reported_origin;
    ELSE
      v_position_version := v_cursor_version;
      v_position_origin := v_cursor_origin;
    END IF;
    v_replayed_through := GREATEST(v_replayed_through, p_replayed_through_commit_sequence);

    -- The flag stays until the cursor is at or past its trigger, or a completed replay read the trigger.
    IF v_trigger IS NOT NULL THEN
      SELECT e.version, e.commit_sequence INTO v_trigger_version, v_trigger_sequence
      FROM __SCHEMA__.wh_event_store e WHERE e.event_id = v_trigger;
      v_keep_flag := v_trigger_version IS NOT NULL
        AND (v_position_version IS NULL OR v_trigger_version > v_position_version)
        AND NOT (v_trigger_sequence IS NOT NULL AND v_trigger_sequence <= COALESCE(v_replayed_through, -1));
    END IF;

    UPDATE __SCHEMA__.wh_perspective_cursors
    SET last_event_id = COALESCE(v_position_event_id, last_event_id),
        -- 1052 (#2933): the event the cursor moves to, as read above; kept when it does not move.
        at_event_id = CASE WHEN v_position_event_id IS NOT NULL THEN v_position_event_id ELSE at_event_id END,
        at_origin = CASE WHEN v_position_event_id IS NOT NULL THEN v_reported_origin ELSE at_origin END,
        at_commit_sequence = CASE WHEN v_position_event_id IS NOT NULL THEN v_reported_sequence ELSE at_commit_sequence END,
        status = p_status | CASE WHEN v_keep_flag THEN 32 ELSE 0 END,
        processed_at = NOW(),
        error = p_error_message,
        replayed_through_commit_sequence = v_replayed_through,
        rewind_trigger_event_id = CASE WHEN v_keep_flag THEN rewind_trigger_event_id END,
        rewind_flagged_at = CASE WHEN v_keep_flag THEN rewind_flagged_at END,
        rewind_first_flagged_at = CASE WHEN v_keep_flag THEN rewind_first_flagged_at END,
        -- 903 (#2788): the origin marks of what this run applied, merged; a rewind's recomputed from what it replayed.
        (mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins) = (
          SELECT m.origin, m.pos, m.id, m.uid, m.pid, m.other
          FROM __SCHEMA__._wh_merged_origin_marks(
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_origin END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_position END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_unpositioned_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_positioned_id END,
            CASE WHEN p_replayed_through_commit_sequence IS NULL THEN mark_other_origins END,
            __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                           p_replayed_through_commit_sequence)) m),
        marks_complete = CASE WHEN p_replayed_through_commit_sequence IS NOT NULL THEN TRUE ELSE marks_complete END
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name
    -- 1052 (#2933): the marks the cursor now holds, which the straggler test below reads.
    RETURNING mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete
    INTO v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id, v_mark_other_origins,
         v_marks_complete;
  ELSE
    -- A pair with no cursor gets one at the reported event, as update_perspective_cursors creates a missing one (#2366).
    -- Before, this path only updated, so a new stream completed here never had a cursor. A reported event the store
    -- does not hold cannot be placed, so it creates none.
    SELECT e.version, e.origin_service_id, e.commit_sequence INTO v_position_version, v_position_origin, v_reported_sequence
    FROM __SCHEMA__.wh_event_store e WHERE e.event_id = p_last_event_id AND e.stream_id = p_stream_id;
    IF v_position_version IS NOT NULL THEN
      -- 903 (#2788): the pair's first run made the cursor, so its marks are complete.
      INSERT INTO __SCHEMA__.wh_perspective_cursors
        (stream_id, perspective_name, last_event_id, status, processed_at, error, replayed_through_commit_sequence,
         mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins, marks_complete,
         at_event_id, at_origin, at_commit_sequence)
      SELECT p_stream_id, p_perspective_name, p_last_event_id, p_status & ~(32::SMALLINT), NOW(), p_error_message,
             p_replayed_through_commit_sequence, m.origin, m.pos, m.id, m.uid, m.pid, m.other, TRUE,
             p_last_event_id, v_position_origin, v_reported_sequence
      FROM __SCHEMA__._wh_merged_origin_marks(NULL, NULL, NULL, NULL, NULL, NULL,
             __SCHEMA__._wh_origin_marks_of(p_stream_id, p_perspective_name, v_event_ids || p_last_event_id,
                                            p_replayed_through_commit_sequence)) m
      ON CONFLICT (stream_id, perspective_name) DO NOTHING
      -- 1052 (#2933): the marks the new cursor holds.
      RETURNING mark_origin, mark_position, mark_id, mark_unpositioned_id, mark_positioned_id, mark_other_origins,
                marks_complete
      INTO v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id, v_mark_other_origins,
           v_marks_complete;
      v_found := FOUND;
      v_is_catching_up := FALSE;
      v_replayed_through := p_replayed_through_commit_sequence;
    END IF;
  END IF;

  -- CRITICAL: Mark ONLY actually-processed perspective events
  -- Uses explicit event ID array instead of range-based marking (event_id <= cursor)
  -- to prevent concurrent late-arriving events from being incorrectly marked as processed.
  UPDATE __SCHEMA__.wh_perspective_events pe
  SET processed_at = NOW()
  WHERE stream_id = p_stream_id
    AND perspective_name = p_perspective_name
    AND processed_at IS NULL
    AND event_id = ANY(v_event_ids);

  IF NOT COALESCE(v_found, FALSE) THEN
    RETURN;
  END IF;

  -- A straggler is an unprocessed row below the cursor in the stream's order (by version), which the run never saw.
  -- A row for an event a completed replay read through is covered, never a straggler: it is a copy queued again.
  -- 1052 (#2933): nor is a row that follows the cursor in the stream's order although it was stored below it: the
  -- cursor's event is of the row's origin, and the row follows every applied event of that origin (the replay deals it
  -- into a place after them). A row below a local event, or another origin's, keeps its place before it.
  SELECT pe.event_id, e.version INTO v_straggler_event_id, v_straggler_version
  FROM __SCHEMA__.wh_perspective_events pe
  JOIN __SCHEMA__.wh_event_store e ON e.event_id = pe.event_id
  WHERE pe.stream_id = p_stream_id
    AND pe.perspective_name = p_perspective_name
    AND pe.processed_at IS NULL
    AND e.version < v_position_version
    AND NOT (e.commit_sequence IS NOT NULL AND e.commit_sequence <= COALESCE(v_replayed_through, -1))
    AND NOT (COALESCE(v_marks_complete, FALSE)
             AND e.origin_service_id = v_position_origin
             AND __SCHEMA__._wh_follows_origin_marks(e.origin_service_id, e.origin_commit_sequence, e.origin_stream_version,
                   e.event_id, v_mark_origin, v_mark_position, v_mark_id, v_mark_unpositioned_id, v_mark_positioned_id,
                   v_mark_other_origins))
  ORDER BY e.version, pe.event_id
  LIMIT 1;

  IF v_straggler_event_id IS NOT NULL THEN
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status | 32,  -- RewindRequired flag (1 << 5)
        rewind_trigger_event_id = CASE
          WHEN NOT v_keep_flag OR v_straggler_version < v_trigger_version THEN v_straggler_event_id
          ELSE rewind_trigger_event_id
        END,
        -- 1352 (#3028 I3): a straggler found at completion is a late event: the history changed there.
        history_changed_at = CASE
          WHEN NOT v_keep_flag OR history_changed_at IS NULL THEN v_straggler_event_id
          WHEN v_straggler_version < COALESCE(
                 (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = history_changed_at),
                 9223372036854775807)
            THEN v_straggler_event_id
          ELSE history_changed_at
        END,
        rewind_flagged_at = NOW(),
        rewind_first_flagged_at = COALESCE(rewind_first_flagged_at, NOW())
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  END IF;

  -- If we were catching up and successfully completed, clear the CatchingUp flag
  IF v_is_catching_up AND (p_status & 2) = 2 THEN  -- Completed flag
    UPDATE __SCHEMA__.wh_perspective_cursors
    SET status = status & ~8  -- Clear CatchingUp flag (bitwise AND NOT)
    WHERE stream_id = p_stream_id
      AND perspective_name = p_perspective_name;
  END IF;
END;
$$ LANGUAGE plpgsql;

-- =============================================================================================================
-- Phase 3 (#3028 I3): a rebuild folds the recorded decisions and decides none again, so its cursor write never clears a
-- rewind flag that says where the history changed: the rewind still runs after it and decides. Rewinds stay the one path
-- that decides again. A flag with no change point is cleared as before. Each function is its latest definition, whole.
-- =============================================================================================================

-- wh_complete_rebuilt_cursor: 273's, keeping a flag with a change point.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRebuildSqlTests.cs:Completer_KeepsARewindFlagThatSaysWhereTheHistoryChanged_AndClearsAnyOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_rebuilt_cursor(
  p_stream_id UUID,
  p_perspective_name TEXT,
  p_last_event_id UUID,
  p_status SMALLINT
) RETURNS BOOLEAN AS $$
BEGIN
  IF EXISTS (
    SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id = p_stream_id AND l.state = 'Archived'
  ) THEN
    INSERT INTO __SCHEMA__.wh_event_archive_cursors AS p (stream_id, perspective_name, cursor_row)
    VALUES (
      p_stream_id,
      p_perspective_name,
      to_jsonb(jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, jsonb_build_object(
        'stream_id', p_stream_id,
        'perspective_name', p_perspective_name,
        'last_event_id', p_last_event_id,
        'status', p_status,
        'processed_at', NOW()))))
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
      cursor_row = p.cursor_row || jsonb_build_object(
        'last_event_id', p_last_event_id,
        'status', p_status,
        'processed_at', NOW(),
        'error', NULL,
        'rewind_trigger_event_id', NULL,
        'rewind_flagged_at', NULL,
        'rewind_first_flagged_at', NULL);
    RETURN TRUE;
  END IF;

  -- 1352 (#3028 I3): a rewind flag that says where the history changed is kept, for the rewind to decide after the rebuild.
  INSERT INTO __SCHEMA__.wh_perspective_cursors AS c
    (stream_id, perspective_name, last_event_id, status, processed_at)
  VALUES (p_stream_id, p_perspective_name, p_last_event_id, p_status, NOW())
  ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
    last_event_id = EXCLUDED.last_event_id,
    status = EXCLUDED.status | CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN 32 ELSE 0 END,
    processed_at = EXCLUDED.processed_at,
    error = NULL,
    rewind_trigger_event_id = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_trigger_event_id END,
    rewind_flagged_at = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_flagged_at END,
    rewind_first_flagged_at = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_first_flagged_at END;
  RETURN FALSE;
END;
$$ LANGUAGE plpgsql;

-- wh_complete_rebuilt_cursors: 556's, keeping a flag with a change point.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamRebuildSqlTests.cs:Completer_KeepsARewindFlagThatSaysWhereTheHistoryChanged_AndClearsAnyOtherAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingConvergenceTests.cs:ARebuild_BeforeTheRewindAHistoryChangeAsksFor_LeavesThatRewindToDecideAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingConvergenceTests.cs:AHistoryChangeFlaggedWhileARebuildRuns_IsDecidedByTheRewindAfterItAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_rebuilt_cursors(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_last_event_ids UUID[],
  p_statuses SMALLINT[]
) RETURNS INTEGER AS $$
DECLARE
  v_parked INTEGER;
BEGIN
  WITH given AS (
    -- One entry per pair: its last, as the one-cursor function called in order would have left it.
    SELECT DISTINCT ON (g.stream_id, g.perspective_name)
      g.stream_id, g.perspective_name, g.last_event_id, g.status,
      EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l
        WHERE l.stream_id = g.stream_id AND l.state = 'Archived'
      ) AS archived
    FROM unnest(p_stream_ids, p_perspective_names, p_last_event_ids, p_statuses) WITH ORDINALITY
      AS g(stream_id, perspective_name, last_event_id, status, ord)
    ORDER BY g.stream_id, g.perspective_name, g.ord DESC
  ),
  parked AS (
    INSERT INTO __SCHEMA__.wh_event_archive_cursors AS p (stream_id, perspective_name, cursor_row)
    SELECT
      g.stream_id,
      g.perspective_name,
      to_jsonb(jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, jsonb_build_object(
        'stream_id', g.stream_id,
        'perspective_name', g.perspective_name,
        'last_event_id', g.last_event_id,
        'status', g.status,
        'processed_at', NOW())))
    FROM given g
    WHERE g.archived
    ORDER BY g.stream_id, g.perspective_name
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
      cursor_row = p.cursor_row || jsonb_build_object(
        'last_event_id', EXCLUDED.cursor_row -> 'last_event_id',
        'status', EXCLUDED.cursor_row -> 'status',
        'processed_at', EXCLUDED.cursor_row -> 'processed_at',
        'error', NULL,
        'rewind_trigger_event_id', NULL,
        'rewind_flagged_at', NULL,
        'rewind_first_flagged_at', NULL)
    RETURNING 1
  ),
  live AS (
    -- 1352 (#3028 I3): a rewind flag that says where the history changed is kept, for the rewind to decide after the rebuild.
    INSERT INTO __SCHEMA__.wh_perspective_cursors AS c
      (stream_id, perspective_name, last_event_id, status, processed_at)
    SELECT g.stream_id, g.perspective_name, g.last_event_id, g.status, NOW()
    FROM given g
    WHERE NOT g.archived
    ORDER BY g.stream_id, g.perspective_name
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
      last_event_id = EXCLUDED.last_event_id,
      status = EXCLUDED.status | CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN 32 ELSE 0 END,
      processed_at = EXCLUDED.processed_at,
      error = NULL,
      rewind_trigger_event_id = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_trigger_event_id END,
      rewind_flagged_at = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_flagged_at END,
      rewind_first_flagged_at = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_first_flagged_at END
    RETURNING 1
  )
  -- A data-modifying WITH runs to completion whether or not the query reads it, so the live upsert needs no reader.
  SELECT count(*) INTO v_parked FROM parked;
  RETURN v_parked;
END;
$$ LANGUAGE plpgsql;

-- wh_complete_held_rebuilt_cursors: 906's, keeping a flag with a change point.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs:Completing_KeepsARewindFlagThatSaysWhereTheHistoryChanged_AndClearsAnyOtherAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_held_rebuilt_cursors(
  p_stream_ids UUID[],
  p_perspective_names TEXT[],
  p_last_event_ids UUID[],
  p_statuses SMALLINT[],
  p_generations BIGINT[],
  p_holder UUID
) RETURNS TABLE(out_stream_id UUID, out_perspective_name TEXT)
LANGUAGE plpgsql
VOLATILE
AS $$
BEGIN
  RETURN QUERY
  WITH given AS (
    -- One entry per pair: its last, as 556 takes it.
    SELECT DISTINCT ON (g.stream_id, g.perspective_name)
      g.stream_id, g.perspective_name, g.last_event_id, g.status, g.generation,
      EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_stream_lifecycle l
        WHERE l.stream_id = g.stream_id AND l.state = 'Archived'
      ) AS archived
    FROM unnest(p_stream_ids, p_perspective_names, p_last_event_ids, p_statuses, p_generations) WITH ORDINALITY
      AS g(stream_id, perspective_name, last_event_id, status, generation, ord)
    ORDER BY g.stream_id, g.perspective_name, g.ord DESC
  ),
  parked AS (
    -- A stream archived whole holds nothing; its cursor is parked as 556 parks it.
    INSERT INTO __SCHEMA__.wh_event_archive_cursors AS p (stream_id, perspective_name, cursor_row)
    SELECT
      g.stream_id,
      g.perspective_name,
      to_jsonb(jsonb_populate_record(NULL::__SCHEMA__.wh_perspective_cursors, jsonb_build_object(
        'stream_id', g.stream_id,
        'perspective_name', g.perspective_name,
        'last_event_id', g.last_event_id,
        'status', g.status,
        'processed_at', NOW())))
    FROM given g
    WHERE g.archived
    ORDER BY g.stream_id, g.perspective_name
    ON CONFLICT (stream_id, perspective_name) DO UPDATE SET
      cursor_row = p.cursor_row || jsonb_build_object(
        'last_event_id', EXCLUDED.cursor_row -> 'last_event_id',
        'status', EXCLUDED.cursor_row -> 'status',
        'processed_at', EXCLUDED.cursor_row -> 'processed_at',
        'error', NULL,
        'rewind_trigger_event_id', NULL,
        'rewind_flagged_at', NULL,
        'rewind_first_flagged_at', NULL)
    RETURNING 1
  ),
  written AS (
    -- 1352 (#3028 I3): a rewind flag that says where the history changed is kept, for the rewind to decide after the rebuild.
    UPDATE __SCHEMA__.wh_perspective_cursors c SET
      last_event_id = g.last_event_id,
      status = g.status | CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN 32 ELSE 0 END,
      processed_at = NOW(),
      error = NULL,
      rewind_trigger_event_id = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_trigger_event_id END,
      rewind_flagged_at = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_flagged_at END,
      rewind_first_flagged_at = CASE WHEN (c.status & 32) <> 0 AND c.history_changed_at IS NOT NULL THEN c.rewind_first_flagged_at END,
      stream_lock_instance_id = NULL,
      stream_lock_expiry = NULL,
      stream_lock_reason = NULL
    FROM given g
    WHERE NOT g.archived
      AND c.stream_id = g.stream_id AND c.perspective_name = g.perspective_name
      AND c.stream_lock_reason = 'rebuild' AND c.stream_lock_instance_id = p_holder
      AND c.stream_lock_expiry > clock_timestamp()
      AND COALESCE(c.generation, 0) = g.generation
    RETURNING c.stream_id, c.perspective_name
  )
  -- A data-modifying WITH runs to completion whether or not the query reads it, so the parked insert needs no reader.
  SELECT g.stream_id, g.perspective_name
  FROM given g
  WHERE NOT g.archived
    AND NOT EXISTS (SELECT 1 FROM written w WHERE w.stream_id = g.stream_id AND w.perspective_name = g.perspective_name);
END;
$$;

-- =============================================================================================================
-- Phase 3 (#3028 I3): a removal that moves a cursor back records where the history changed. _wh_hand_on_cursors: 538's,
-- whole, flagging the rewind from the event a cursor moved back to (a retired type's purge; the superseding reaper when
-- the reaped older copy sat above the newer one) in the statement that moves it. The rewind's write lowers the row's
-- recorded position to its frontier at or above that point (PerspectiveRowVersionCommands.HistoryChangeGuard).
-- =============================================================================================================
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RetiredEventTypePurgeSqlTests.cs:Retire_ACursorOnARetiredEvent_StepsBackToTheEventBeforeIt_AndTheStreamIsPurgedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.cs:Reap_ACursorOnAnOlderCopyStoredAboveTheNewest_MovesBackToTheNewest_AndTheOlderIsReapedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.cs:Reap_ACursorOnTheOlderCopy_WhoseNewerCopyItsPerspectiveApplied_MovesOnToIt_AndTheOlderIsReapedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingConvergenceTests.cs:H07_RewriteRemovesTheAnchor_ReDecidesAtTheCommitOrderCutOfTheAnchorAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_hand_on_cursors(p_leaving UUID[], p_streams UUID[], p_newest_copy BOOLEAN)
RETURNS INTEGER AS $$
DECLARE
  v_rows INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_leaving), 0) = 0 THEN
    RETURN 0;
  END IF;
  -- 1352 (#3028 I3): a cursor moved back (to an event below the one it rested on) has its history moved back below the
  -- row's recorded position: the rewind is flagged from there, and the history changed there. Moving on to a newer copy
  -- that already holds the history records nothing.
  UPDATE __SCHEMA__.wh_perspective_cursors c
  SET last_event_id = h.target_event_id,
      status = CASE WHEN h.moved_back THEN c.status | 32 ELSE c.status END,  -- RewindRequired flag (1 << 5)
      rewind_trigger_event_id = CASE WHEN h.moved_back THEN h.target_event_id ELSE c.rewind_trigger_event_id END,
      history_changed_at = CASE WHEN h.moved_back THEN h.target_event_id ELSE c.history_changed_at END,
      rewind_flagged_at = CASE WHEN h.moved_back THEN NOW() ELSE c.rewind_flagged_at END,
      rewind_first_flagged_at = CASE WHEN h.moved_back THEN COALESCE(c.rewind_first_flagged_at, NOW())
                                     ELSE c.rewind_first_flagged_at END
  FROM (
    SELECT cc.stream_id, cc.perspective_name, t.event_id AS target_event_id, t.version < o.version AS moved_back
    FROM __SCHEMA__.wh_perspective_cursors cc
    JOIN __SCHEMA__.wh_event_store o ON o.event_id = cc.last_event_id
    -- The key's newest copy, for the superseding reaper only.
    LEFT JOIN LATERAL (
      SELECT n.event_id, n.event_type, n.version
      FROM __SCHEMA__.wh_event_store n
      WHERE n.stream_id = o.stream_id
        AND COALESCE(n.supersede_group, n.event_type) = COALESCE(o.supersede_group, o.event_type)
        AND n.supersede_key = o.supersede_key
        AND __SCHEMA__._wh_supersedes(n.origin_service_id, n.origin_commit_sequence, n.version,
                                  o.origin_service_id, o.origin_commit_sequence, o.version)
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store m
          WHERE m.stream_id = n.stream_id
            AND COALESCE(m.supersede_group, m.event_type) = COALESCE(n.supersede_group, n.event_type)
            AND m.supersede_key = n.supersede_key
            AND __SCHEMA__._wh_supersedes(m.origin_service_id, m.origin_commit_sequence, m.version,
                                      n.origin_service_id, n.origin_commit_sequence, n.version))
      LIMIT 1
    ) n ON p_newest_copy
    -- How far the perspective has applied: the later of the two copies, or the leaving event itself.
    CROSS JOIN LATERAL (
      SELECT CASE WHEN p_newest_copy THEN GREATEST(o.version, n.version) ELSE o.version END AS bound
    ) b
    -- The stream's last event at or before the bound that stays (the newest copy may be queued, and stays).
    CROSS JOIN LATERAL (
      SELECT e.event_id, e.version
      FROM __SCHEMA__.wh_event_store e
      WHERE e.stream_id = o.stream_id
        AND e.version <= b.bound
        AND ((p_newest_copy AND e.event_id = n.event_id) OR e.event_id <> ALL(p_leaving))
      ORDER BY e.version DESC
      LIMIT 1
    ) t
    WHERE cc.stream_id = ANY(p_streams)
      AND cc.last_event_id = ANY(p_leaving)
      AND (cc.status & 32) = 0
      AND (NOT p_newest_copy OR (
        o.supersede_key IS NOT NULL
        AND n.event_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_message_associations ma
          WHERE ma.normalized_message_type = n.event_type
            AND ma.association_type = __CATEGORY_PERSPECTIVE__
            AND ma.target_name = cc.perspective_name)))
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe
        JOIN __SCHEMA__.wh_event_store pv ON pv.event_id = pe.event_id
        WHERE pe.stream_id = cc.stream_id
          AND pe.perspective_name = cc.perspective_name
          AND pe.processed_at IS NULL
          AND pv.version <= b.bound
          -- A removal of a whole type takes the leaving events' own work with them.
          AND (p_newest_copy OR pe.event_id <> ALL(p_leaving)))
  ) h
  WHERE c.stream_id = h.stream_id
    AND c.perspective_name = h.perspective_name;
  GET DIAGNOSTICS v_rows = ROW_COUNT;
  RETURN v_rows;
END;
$$ LANGUAGE plpgsql;
