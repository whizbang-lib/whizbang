// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The keyset batch the ephemeral reap's two candidate scans read (#2916): at most
/// <c>wh_settings.ephemeral_reap_scan_batch_size</c> pointers (default 10000) at or above the scan floor, in the order of
/// <c>idx_event_store_ephemeral_reap</c>, after the scan's own cursor in <c>wh_ephemeral_reap_scan_cursors</c>.
/// </summary>
/// <remarks>
/// <para>
/// The scans were bounded by the floor alone, and the floor's full rescan every day sent it back to the beginning, so a
/// scan then read every ephemeral pointer and grouped them in temporary files. A batch caps what one call reads; the
/// cursor moves to the last pointer the batch read, and a batch that read fewer than its size has reached the end, so
/// the cursor goes back to the start and the next call begins a new lap. The LIMIT is on the pointers read, before the
/// body and the scan's own tests: a LIMIT on the rows those tests pass would read on until enough passed.
/// </para>
/// <para>
/// Safe to read in part: the reap deletes only the bodies a cycle read for its hooks (#1999), and a pair owed a snapshot
/// that one batch splits is snapshotted through the part it read and again when the next lap reaches the rest.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/ephemeral-events#the-reap-scans-read-in-batches</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EphemeralReapScanBatchSqlTests.cs</tests>
internal static class EphemeralReapScanBatchSql {
  /// <summary>The cursor of the scan for the bodies about to be reaped.</summary>
  internal const string DESTRUCTION = "destruction";

  /// <summary>The cursor of the scan for the pairs owed a snapshot.</summary>
  internal const string SNAPSHOT = "snapshot";

  /// <summary>
  /// The CTEs <c>batch_size</c>, <c>cursor_at</c>, <c>batch</c> (the pointers read, aliased for the scan as
  /// <c>wh_event_store</c> rows) and <c>moved</c> (the cursor written), to open a scan's <c>WITH</c>. The scan's own
  /// statement reads <c>batch</c> in place of the event store.
  /// </summary>
  /// <param name="prefix">The schema prefix, built by <see cref="PgIdentifier"/>.</param>
  /// <param name="scan">The scan's cursor: <see cref="DESTRUCTION"/> or <see cref="SNAPSHOT"/>.</param>
  internal static string With(string prefix, string scan) =>
    "WITH batch_size AS (" +
    "  SELECT GREATEST(COALESCE((SELECT CASE WHEN btrim(s.setting_value) ~ '^[0-9]{1,9}$' THEN btrim(s.setting_value)::INTEGER END " +
    $"   FROM {prefix}wh_settings s WHERE s.setting_key = 'ephemeral_reap_scan_batch_size'), 10000), 1) AS n), " +
    "cursor_at AS (" +
    "  SELECT COALESCE(c.created_at, '-infinity'::TIMESTAMPTZ) AS created_at, " +
    "         COALESCE(c.event_id, '00000000-0000-0000-0000-000000000000'::UUID) AS event_id " +
    $"  FROM (SELECT 1) one LEFT JOIN {prefix}wh_ephemeral_reap_scan_cursors c ON c.scan = '{scan}'), " +
    "batch AS MATERIALIZED (" +
    "  SELECT es.event_id, es.stream_id, es.event_type, es.created_at, es.version " +
    $"  FROM {prefix}wh_event_store es, cursor_at k " +
    "  WHERE (es.flags & 8) = 8 " +
    $"    AND {EphemeralReapScanFloorSql.AtOrAboveFloor(prefix)} " +
    "    AND (es.created_at, es.event_id) > (k.created_at, k.event_id) " +
    "  ORDER BY es.created_at, es.event_id " +
    "  LIMIT (SELECT n FROM batch_size)), " +
    "moved AS (" +
    $"  INSERT INTO {prefix}wh_ephemeral_reap_scan_cursors (scan, created_at, event_id, updated_at) " +
    $"  SELECT '{scan}', " +
    "         CASE WHEN (SELECT count(*) FROM batch) < (SELECT n FROM batch_size) THEN NULL ELSE l.created_at END, " +
    "         CASE WHEN (SELECT count(*) FROM batch) < (SELECT n FROM batch_size) THEN NULL ELSE l.event_id END, NOW() " +
    "  FROM (SELECT 1) one LEFT JOIN LATERAL (" +
    "    SELECT b.created_at, b.event_id FROM batch b ORDER BY b.created_at DESC, b.event_id DESC LIMIT 1) l ON TRUE " +
    "  ON CONFLICT (scan) DO UPDATE SET created_at = EXCLUDED.created_at, event_id = EXCLUDED.event_id, updated_at = EXCLUDED.updated_at) ";
}
