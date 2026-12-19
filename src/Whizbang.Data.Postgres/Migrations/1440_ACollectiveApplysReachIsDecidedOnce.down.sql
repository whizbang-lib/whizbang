-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1440_ACollectiveApplysReachIsDecidedOnce.sql (#3156): 1353's _wh_collective_depart comes back, with
-- the rule written inline again, and wh_collective_apply_passed goes. An earlier release's catch-up never names it.
-- Objects: _wh_collective_depart, wh_collective_apply_passed
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── _wh_collective_depart: last word 1353, copied whole ──
-- <docs>fundamentals/messaging/collective-events#absences</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageSoftDeleteTests.cs</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveStampsSqlTests.cs:ADeparture_IsMarkedAtTheHotMaximum_SoAnApplyAboveItIsCaughtUp_ThoughTheSequenceRanAheadAsync</tests>
-- The departure's mark (left_mark) is the highest commit sequence the hot rows hold, and must stay so: never the
-- commit-order stamper's sequence (_wh_commit_order_mark, which a return reads). The two marks must err in opposite
-- directions. A departure mark too LOW is safe: the catch-up covers a wider range, and the no-stamp check leaves out what
-- already reached the record. One too HIGH is not: the sequence runs ahead of commits in flight, so an apply committing just
-- after the departure with a lower sequence would sit below the mark and never be caught up. A return mark must err HIGH.
-- p_deferred (H43): collectives a replay's decisions deferred for the deleted record. They join the absence's unfinished,
-- on the open absence when there is one, so the undelete catches them up; with none deferred an open absence is kept as
-- it is.
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_collective_depart(
  p_model TEXT, p_row UUID, p_life UUID, p_kind SMALLINT, p_tenant TEXT, p_left_event UUID, p_left_commit_sequence BIGINT,
  p_types TEXT[], p_deferred UUID[] DEFAULT '{}'
) RETURNS BIGINT AS $$
DECLARE
  v_key INTEGER;
  v_mark BIGINT;
  v_id BIGINT;
BEGIN
  -- A model with no collective handler has nothing to catch up. NULL types (a departure through no fold, an archive):
  -- any collective in flight counts, and the return reads only the applies of the record's own model.
  IF p_types IS NOT NULL AND cardinality(p_types) = 0 THEN
    RETURN NULL;
  END IF;
  -- The model's key when an apply has registered it; never registered here. The first apply of a model registers its
  -- key in the batch statement that locks its records, so a departure registering it, behind a record it holds, would
  -- deadlock with that batch. With no key yet, no apply of the model is visible: only queued collectives are unfinished.
  SELECT m.model_key INTO v_key FROM __SCHEMA__.wh_collective_models m WHERE m.model_name = p_model;
  -- Option C: every collective committed at or below P is decided by now or listed as unfinished below. P is the hot
  -- maximum, deliberately low (see above): never _wh_commit_order_mark.
  SELECT COALESCE(max(e.commit_sequence), 0) INTO v_mark FROM __SCHEMA__.wh_event_store e;
  INSERT INTO __SCHEMA__.wh_collective_absences
    (model_name, row_id, life_id, kind, tenant, left_mark, unfinished, left_event_id, left_commit_sequence)
  SELECT p_model, p_row, p_life, p_kind, p_tenant, v_mark,
    ARRAY(SELECT DISTINCT u FROM unnest(COALESCE(p_deferred, '{}') || COALESCE((
      -- Bounded by the work in flight, never a scan of the event store: a collective still queued for its apply, or
      -- one whose apply of this model has not passed the record.
      SELECT array_agg(e.event_id ORDER BY e.event_id)
      FROM (
        SELECT pe.event_id FROM __SCHEMA__.wh_perspective_events pe
        WHERE pe.perspective_name = '__collective__' AND pe.processed_at IS NULL
        UNION
        SELECT p.event_id FROM __SCHEMA__.wh_collective_apply_progress p
        WHERE p.model_key = v_key AND NOT p.completed AND (p.through_id IS NULL OR p.through_id < p_row)
      ) c
      JOIN __SCHEMA__.wh_event_store e ON e.event_id = c.event_id
      WHERE (p_types IS NULL OR e.event_type = ANY(p_types))
        AND ((e.scope ->> 't') IS NULL OR (e.scope ->> 't') IS NOT DISTINCT FROM p_tenant)
        AND (e.commit_sequence IS NULL OR e.commit_sequence <= v_mark)
        -- Not one that already reached the record: no stamp of its apply on it.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p
          JOIN __SCHEMA__.wh_collective_stamps s ON s.apply_id = p.apply_id AND s.model_key = v_key AND s.row_id = p_row
          WHERE p.event_id = e.event_id)
        -- Nor one whose apply of this model completed or moved past the record.
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_collective_apply_progress p
          WHERE p.event_id = e.event_id AND p.model_key = v_key AND (p.completed OR p.through_id >= p_row))), '{}')) AS d(u)
      ORDER BY u),
    p_left_event, p_left_commit_sequence
  ON CONFLICT (model_name, row_id) WHERE returned_mark IS NULL DO UPDATE
    SET unfinished = ARRAY(SELECT DISTINCT u FROM unnest(__SCHEMA__.wh_collective_absences.unfinished || p_deferred) AS d(u) ORDER BY u)
    WHERE cardinality(p_deferred) > 0
  RETURNING absence_id INTO v_id;
  RETURN v_id;
END;
$$ LANGUAGE plpgsql;

DROP FUNCTION IF EXISTS __SCHEMA__.wh_collective_apply_passed(BOOLEAN, UUID, UUID);
