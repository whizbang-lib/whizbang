-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 935_AWindowedMarkFromOneWindowIsAskedAgain.sql
-- Date: 2026-12-05
-- Description: Per-stream windowed ledger rows an earlier release marked unhealable are asked again, once, and a named
--              missing event recorded for one comparison is cleared from every windowed row (#2861).
--
--              Before 933 a row's window was the last comparison's, so an answer that covered only that window could
--              mark a bucket whose gap lay in an earlier window, and a single comparison's named missing event could mark
--              it too. Which answer marked a row is not recorded, so every per-stream row with a window that is marked
--              unhealable takes a fresh ladder (attempts, last repair, the mark, a pending or recorded answer, a walk):
--              the paced drain asks for its window again, and an answer that covers all of it and brings nothing marks
--              it again, correctly. A row with no window, a type lane and an exhausted row are left as they are (no
--              window was replaced on them, and 881's back-off asks an exhausted row again). And since no existing row
--              carries a window digest (933), a named missing event on any per-stream windowed row may be one
--              comparison's of several; it is cleared, so the drain asks for the window, and the next comparison that
--              stamps the row's whole window records the event again.
--
--              wh_integrity_rearm_windowed_marks (new), run once below. The correction is a migration step, not a
--              maintenance step: maintenance is idle-gated, and a service whose seal is stuck behind these rows may
--              never be idle. It runs once per database (a wh_settings marker, README rule 6), after 933 and 934 have
--              replaced the functions in place, so no release marks a row by the old rule after it ran: an older release
--              still running reaches the corrected functions through the calls it already makes. Bounded by the ledger,
--              which is capped (090): one pass, touching only the rows it changes.
--
-- Reversal: reversible (the down file drops the function; re-armed rows stay re-armed, and the marker is kept so a
--           later upgrade does not run the correction again)
-- Dependencies: 028 (wh_settings), 090 (wh_integrity_ledger), 097 (window_from, window_until), 249 (unhealable_at), 320
--               (answered_at, answer_pending_until), 338 (missing_event_id), 793 (walk_after, walk_request_id), 933
--               (window_lo)
-- Objects: wh_integrity_rearm_windowed_marks; wh_settings row integrity_rearm_windowed_marks_version
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_integrity_rearm_windowed_marks');

-- Once per database: re-arms every per-stream ledger row with a window that is marked unhealable, and clears the named
-- missing event of every per-stream row with a window and no window digest. Returns the rows re-armed; 0 once the
-- marker is set, and then changes nothing.
-- <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerWindowUnionSqlTests.Rearm.cs:Correction_ReArmsWindowedRowsMarkedUnhealable_AndClearsWindowedNamedEvents_OnceAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_rearm_windowed_marks()
RETURNS INTEGER AS $$
DECLARE
  v_rearmed INTEGER;
BEGIN
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('integrity_rearm_windowed_marks_version', '1', 'integer',
          'Gates the one-time re-arm of windowed ledger rows marked unhealable on one window''s evidence (#2861, migration 935).',
          NOW(), 'migration:935_AWindowedMarkFromOneWindowIsAskedAgain')
  ON CONFLICT (setting_key) DO NOTHING;
  IF NOT FOUND THEN
    RETURN 0;
  END IF;

  WITH target AS (
    SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id, l.unhealable_at IS NOT NULL AS marked
    FROM __SCHEMA__.wh_integrity_ledger l
    WHERE l.stream_id <> __EMPTY_UUID__::uuid
      AND l.window_from IS NOT NULL AND l.window_until IS NOT NULL
      AND l.window_lo IS NULL
      AND (l.unhealable_at IS NOT NULL OR l.missing_event_id IS NOT NULL)
    FOR UPDATE OF l
  ),
  changed AS (
    UPDATE __SCHEMA__.wh_integrity_ledger l
    SET unhealable_at        = NULL,
        repair_attempts      = CASE WHEN t.marked THEN 0 ELSE l.repair_attempts END,
        last_repair_at       = CASE WHEN t.marked THEN NULL ELSE l.last_repair_at END,
        answer_pending_until = CASE WHEN t.marked THEN NULL ELSE l.answer_pending_until END,
        answered_at          = CASE WHEN t.marked THEN NULL ELSE l.answered_at END,
        walk_after           = CASE WHEN t.marked THEN NULL ELSE l.walk_after END,
        walk_request_id      = CASE WHEN t.marked THEN NULL ELSE l.walk_request_id END,
        missing_event_id     = NULL,
        last_touched         = NOW()
    FROM target t
    WHERE l.origin_service_id = t.origin_service_id AND l.tenant_scope = t.tenant_scope
      AND l.event_type = t.event_type AND l.stream_id = t.stream_id
    RETURNING t.marked
  )
  SELECT COUNT(*) FILTER (WHERE c.marked)::INTEGER INTO v_rearmed FROM changed c;
  RETURN v_rearmed;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_rearm_windowed_marks() IS
'935 (#2861): once per database (the integrity_rearm_windowed_marks_version setting), gives every per-stream ledger row with a window that is marked unhealable a fresh ladder, since its mark may rest on an answer for one window of several, and clears the named missing event of every per-stream windowed row without a window digest. Returns the rows re-armed; 0 once the marker is set.';

SELECT __SCHEMA__.wh_integrity_rearm_windowed_marks();
