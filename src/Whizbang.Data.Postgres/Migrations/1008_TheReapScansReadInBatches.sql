-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1008_TheReapScansReadInBatches.sql
-- Date: 2026-12-07
-- Description: Where each ephemeral reap scan stopped (#2916). The two candidate scans (the bodies about to be reaped,
--              and the pairs owed a snapshot first) were bounded only by the scan floor (597), and the floor's full
--              rescan every day sent it back to the beginning, so a scan then read every ephemeral pointer and grouped
--              them in temporary files. Each scan now reads a keyset batch of at most ephemeral_reap_scan_batch_size
--              pointers (default 10000) in the order of idx_event_store_ephemeral_reap, from its cursor here; the cursor
--              moves to the last pointer read, and goes back to the start once a batch reads less than its size.
--
--              Cost: one row per scan, written once per scan call; maintenance only, never the hot path. No index is
--              added: the batch is a range on the key idx_event_store_ephemeral_reap already has, (created_at, event_id).
--
-- Reversal: reversible (the down file drops the table; the scans read from the floor alone again)
-- Dependencies: 163 (idx_event_store_ephemeral_reap), 597 (wh_ephemeral_reap_scan_floor)
-- Objects: wh_ephemeral_reap_scan_cursors

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_ephemeral_reap_scan_cursors (
  scan TEXT PRIMARY KEY,
  created_at TIMESTAMPTZ,
  event_id UUID,
  updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

COMMENT ON TABLE __SCHEMA__.wh_ephemeral_reap_scan_cursors IS
'1008 (#2916): the last ephemeral pointer each reap scan read (destruction, snapshot), by (created_at, event_id); null '
'once a lap has reached the end, so the next call starts from the scan floor again.';
