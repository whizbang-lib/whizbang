// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

// #2893: the SQL of the position read-back (#2701, #2727, #2863) across every configured location (#2870). Its walk, its
// probe and its remaining gauge select the same objects, those a read finds: homed in a configured location, or held in
// one as a copy. Each takes the configured location ids as $1 (bigint[]).
public sealed partial class PostgresObjectArchiveStore {
  // The cursor before every key, where a pass starts.
  private static readonly IndexCursor _walkStart = new(Guid.Empty, long.MinValue);

  // One batch of the walk: $2 objects after the cursor ($3, $4), in key order, that still owe their positions or their
  // carried events.
  internal string ReadBackBatchSql =>
    "SELECT m.stream_id, m.first_version, m.last_version, m.event_count, m.relative_path, m.byte_length, m.sha256, " +
    "m.positions_indexed, m.carried_indexed, m.location_id, " +
    $"ARRAY(SELECT c.location_id FROM {_prefix}wh_archive_object_copies c WHERE c.stream_id = m.stream_id " +
    "AND c.first_version = m.first_version AND c.verified_at IS NOT NULL) " +
    $"FROM {_prefix}wh_archive_manifest m WHERE (m.location_id = ANY($1) OR {_heldAsCopy("m")}) " +
    "AND (NOT m.positions_indexed OR NOT m.carried_indexed) AND (m.stream_id, m.first_version) > ($3, $4) " +
    "ORDER BY m.stream_id, m.first_version LIMIT $2";

  // Whether an object still owes its positions.
  internal string AwaitingPositionsSql =>
    $"SELECT EXISTS (SELECT 1 FROM {_prefix}wh_archive_manifest m WHERE (m.location_id = ANY($1) OR {_heldAsCopy("m")}) " +
    "AND NOT m.positions_indexed)";

  // How many objects still owe their positions or their carried events.
  internal string ToReadBackSql =>
    $"SELECT count(*) FROM {_prefix}wh_archive_manifest m WHERE (m.location_id = ANY($1) OR {_heldAsCopy("m")}) " +
    "AND (NOT m.positions_indexed OR NOT m.carried_indexed)";

  // A configured location holds a copy of the manifest row aliased alias (970): the read's _heldIn rule, in SQL.
  private string _heldAsCopy(string alias) =>
    $"EXISTS (SELECT 1 FROM {_prefix}wh_archive_object_copies held WHERE held.stream_id = {alias}.stream_id " +
    $"AND held.first_version = {alias}.first_version AND held.location_id = ANY($1))";
}
