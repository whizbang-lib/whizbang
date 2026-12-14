-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Reverses 1352_ACollectiveApplyStampsTheRecordsItReaches.sql: drops the stamps, the model keys, the stamp sequence, the
-- recorded options and fingerprints, the snapshots' stamp mark and the stamping gate, and restores the snapshot fence.
-- Every apply is legacy afterwards, and a replay folds it by the rule before stamping.

-- The snapshot fence as 279 left it (copied whole), before the helper it no longer calls goes.
SELECT __SCHEMA__.drop_all_overloads('wh_collective_snapshot_fence');
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_collective_snapshot_fence(
  p_tenant TEXT,
  p_event_types TEXT[],
  p_after BIGINT
) RETURNS TABLE(
  out_complete_through BIGINT,
  out_in_flight BOOLEAN
) AS $$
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
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant)
    OR EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.commit_sequence IS NULL
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant)
    OR EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_collective_apply_progress p
      INNER JOIN __SCHEMA__.wh_event_store es
        ON es.event_id = p.event_id
      WHERE p.abandoned
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant)
    OR (p_after IS NOT NULL AND EXISTS (
      SELECT 1
      FROM __SCHEMA__.wh_event_store es
      WHERE es.commit_sequence IS NOT NULL
        AND es.commit_sequence > p_after
        AND es.event_type = ANY(p_event_types)
        AND (es.scope ->> 't') IS NOT DISTINCT FROM p_tenant));
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_collective_snapshot_fence(TEXT, TEXT[], BIGINT) IS
  'The collective snapshot fence (#1963): the store''s highest commit sequence, and whether a collective of the tenant and '
  'types is in flight (its __collective__ work row unprocessed, its event unstamped, or, when p_after is given, stamped '
  'past it). Read before a snapshot''s row read and after its write; the snapshot records the mark only when neither '
  'read finds one in flight. One statement, so both answers come from one view. 279: a collective with an abandoned apply '
  'record (dead-lettered before it completed) is in flight until its dead letter is recovered or purged.';
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_stamps_when_applied');
SELECT __SCHEMA__.drop_all_overloads('wh_open_collective_stamping_gate');
SELECT __SCHEMA__.drop_all_overloads('_wh_record_collective_stamping');
SELECT __SCHEMA__.drop_all_overloads('wh_collective_model_key');
SELECT __SCHEMA__.drop_all_overloads('_wh_collective_stamping_in_force');

DROP TABLE IF EXISTS __SCHEMA__.wh_collective_stamps;
DROP TABLE IF EXISTS __SCHEMA__.wh_collective_models;
DROP SEQUENCE IF EXISTS __SCHEMA__.wh_collective_stamp_seq;

DROP INDEX IF EXISTS __SCHEMA__.ix_collective_apply_progress_model_tenant;
DROP INDEX IF EXISTS __SCHEMA__.ux_collective_apply_progress_apply_id;

ALTER TABLE __SCHEMA__.wh_collective_apply_progress
  DROP COLUMN IF EXISTS stamped_through_id,
  DROP COLUMN IF EXISTS stamped,
  DROP COLUMN IF EXISTS stamps,
  DROP COLUMN IF EXISTS setters_fp,
  DROP COLUMN IF EXISTS predicate_fp,
  DROP COLUMN IF EXISTS options_fp,
  DROP COLUMN IF EXISTS options,
  DROP COLUMN IF EXISTS coverage,
  DROP COLUMN IF EXISTS tenant,
  DROP COLUMN IF EXISTS model_key,
  DROP COLUMN IF EXISTS apply_id;

ALTER TABLE __SCHEMA__.wh_perspective_snapshots DROP COLUMN IF EXISTS stamp_mark;

DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'collective_stamping';
