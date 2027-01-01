// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

// #2893: the SQL of the position read-back (#2701, #2727, #2863) across every configured location (#2870). Its walk, its
// probe and its remaining gauge select the same objects, those a read finds: homed in a configured location, or held in
// one as a copy. Each takes the configured location ids as $1 (bigint[]).
//
// Each reads through the objects still to read, never through every object the archive lists: a service catching up on a
// large backlog runs the walk every maintenance cycle and the probe on every position answer. Each location's objects are
// read through its own range of an index that holds only the objects still owing something (908's
// idx_archive_manifest_unindexed for the walk and the gauge, 993's idx_archive_manifest_positions_owed for the probe).
// The objects held only as a copy are those homed in a location no longer configured: they are read the same way from
// each other location (wh_archive_locations is a handful of rows), and kept when a configured location holds a copy. A
// manifest row with no location has no copy (970 records copies of a located object only), so it is never one of them.
public sealed partial class PostgresObjectArchiveStore {
  // The cursor before every key, where a pass starts.
  private static readonly IndexCursor _walkStart = new(Guid.Empty, long.MinValue);

  // What an object still owes: its positions (800), its carried events (908), or its lines to a group whose removed rows
  // are rebuilt from the archive (1320, #3074). 1320's index has exactly this predicate.
  private const string OWES_ANY = "(NOT m.positions_indexed OR NOT m.carried_indexed OR m.removed_rebuild_owed)";

  // The manifest columns the walk reads, carried out of each branch so the batch is never joined back to the manifest.
  private const string WALK_COLUMNS = "m.stream_id, m.first_version, m.last_version, m.event_count, m.relative_path, " +
    "m.byte_length, m.sha256, m.positions_indexed, m.carried_indexed, m.location_id, m.removed_rebuild_owed";

  // One batch of the walk: $2 objects after the cursor ($3, $4), in key order. The objects homed in a configured location
  // come from an ordered range per location, each stopping at the batch size. An object held only as a copy can join the
  // batch only at or before the last key the configured homes fill it to (past every key when they do not fill it), so
  // those are read no further: over a pass, each is read about once, however many batches the pass takes.
  internal string ReadBackBatchSql =>
    "WITH home AS MATERIALIZED (" +
    "  SELECT x.* FROM unnest($1::bigint[]) AS place(location_id) CROSS JOIN LATERAL (" +
    $"    SELECT {WALK_COLUMNS} FROM {_prefix}wh_archive_manifest m " +
    $"    WHERE m.location_id = place.location_id AND {OWES_ANY} AND (m.stream_id, m.first_version) > ($3, $4) " +
    "    ORDER BY m.stream_id, m.first_version LIMIT $2) AS x " +
    "  ORDER BY x.stream_id, x.first_version LIMIT $2), " +
    "reach AS MATERIALIZED (" +
    "  SELECT COALESCE(e.stream_id, 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid) AS stream_id, " +
    "         COALESCE(e.first_version, 9223372036854775807) AS first_version " +
    "  FROM (SELECT 1) AS one LEFT JOIN (" +
    "    SELECT h.stream_id, h.first_version FROM home h ORDER BY h.stream_id, h.first_version OFFSET $2 - 1 LIMIT 1) AS e ON true), " +
    "copied AS (" +
    $"  SELECT x.* FROM {_prefix}wh_archive_locations l CROSS JOIN LATERAL (" +
    $"    SELECT {WALK_COLUMNS} FROM {_prefix}wh_archive_manifest m " +
    $"    WHERE m.location_id = l.location_id AND {OWES_ANY} AND (m.stream_id, m.first_version) > ($3, $4) " +
    "      AND (m.stream_id, m.first_version) <= ((SELECT r.stream_id FROM reach r), (SELECT r.first_version FROM reach r)) " +
    $"      AND {_heldAsCopy("m")} " +
    "    ORDER BY m.stream_id, m.first_version LIMIT $2) AS x " +
    "  WHERE l.location_id <> ALL($1)) " +
    "SELECT m.*, " +
    $"ARRAY(SELECT c.location_id FROM {_prefix}wh_archive_object_copies c WHERE c.stream_id = m.stream_id " +
    "AND c.first_version = m.first_version AND c.verified_at IS NOT NULL) " +
    "FROM (SELECT * FROM home UNION ALL SELECT * FROM copied) AS m " +
    "ORDER BY m.stream_id, m.first_version LIMIT $2";

  // Whether an object still owes its positions: one entry of 993's index per configured location while any is left. The
  // objects held only as a copy are asked about only when no configured location homes one.
  internal string AwaitingPositionsSql =>
    "SELECT CASE WHEN EXISTS (SELECT 1 FROM unnest($1::bigint[]) AS place(location_id) WHERE EXISTS (" +
    $"    SELECT 1 FROM {_prefix}wh_archive_manifest m WHERE m.location_id = place.location_id AND NOT m.positions_indexed)) " +
    "  THEN true " +
    $"  ELSE EXISTS (SELECT 1 FROM {_prefix}wh_archive_locations l WHERE l.location_id <> ALL($1) AND EXISTS (" +
    $"    SELECT 1 FROM {_prefix}wh_archive_manifest m WHERE m.location_id = l.location_id AND NOT m.positions_indexed " +
    $"      AND {_heldAsCopy("m")})) END";

  // How many objects still owe their positions or their carried events: the configured homes' count from 908's index,
  // plus, per other location, those a configured location holds as a copy.
  internal string ToReadBackSql =>
    $"SELECT ((SELECT count(*) FROM {_prefix}wh_archive_manifest m WHERE m.location_id = ANY($1) AND {OWES_ANY}) " +
    $"  + (SELECT COALESCE(sum(x.objects), 0) FROM {_prefix}wh_archive_locations l CROSS JOIN LATERAL (" +
    $"      SELECT count(*) AS objects FROM {_prefix}wh_archive_manifest m " +
    $"      WHERE m.location_id = l.location_id AND {OWES_ANY} AND {_heldAsCopy("m")}) AS x " +
    "    WHERE l.location_id <> ALL($1)))::bigint";

  // A configured location holds a copy of the manifest row aliased alias (970): the read's _heldIn rule, in SQL. One
  // primary-key probe per candidate row: OFFSET 0 keeps it a per-row check, where the planner would otherwise hash every
  // copy the configured locations hold (millions, all the archive's objects) to test a few thousand candidates.
  private string _heldAsCopy(string alias) =>
    $"EXISTS (SELECT 1 FROM {_prefix}wh_archive_object_copies held WHERE held.stream_id = {alias}.stream_id " +
    $"AND held.first_version = {alias}.first_version AND held.location_id = ANY($1) OFFSET 0)";
}
