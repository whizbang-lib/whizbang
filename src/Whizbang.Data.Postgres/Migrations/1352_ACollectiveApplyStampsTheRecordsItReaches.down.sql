

-- Phase 3: the removal hand-on goes back to 538.

CREATE OR REPLACE FUNCTION __SCHEMA__._wh_hand_on_cursors(p_leaving UUID[], p_streams UUID[], p_newest_copy BOOLEAN)
RETURNS INTEGER AS $$
DECLARE
  v_rows INTEGER := 0;
BEGIN
  IF COALESCE(cardinality(p_leaving), 0) = 0 THEN
    RETURN 0;
  END IF;
  UPDATE __SCHEMA__.wh_perspective_cursors c
  SET last_event_id = h.target_event_id
  FROM (
    SELECT cc.stream_id, cc.perspective_name, t.event_id AS target_event_id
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
      SELECT e.event_id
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
