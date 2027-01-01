// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.Postgres.Schema;

/// <summary>
/// What the other running instances of a schema still declare, so a drop waits until none of them does.
/// </summary>
/// <remarks>
/// <para>
/// Under a rolling update the instances on the previous release keep running, and keep querying, until the new
/// ones are ready. Dropping an index the previous release still declares would take it out from under them. So
/// each instance records, at every start, every object it declares (#2608: a report of its own, apart from the
/// reconcile, which runs once per schema per build), and an object is dropped only once no live instance (one the
/// database's one liveness rule calls live, #2027) declares it.
/// </para>
/// <para>
/// An instance that is alive and has recorded nothing is on a release that predates the ledger, and what it
/// relies on is unknown, so nothing is dropped while it runs. The records of instances that are no longer
/// alive are removed.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/managed-schema-objects#settings</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/ManagedSchemaReconcilerTests.cs</tests>
internal static class ManagedSchemaFleet {
  /// <summary>
  /// Records what this instance declares (when it is known), and returns the objects, as <c>table:name</c>,
  /// other live instances declare; null when a live instance has recorded nothing, so the fleet is unknown.
  /// </summary>
  internal static async Task<IReadOnlySet<string>?> ReportAndReadAsync(
      NpgsqlConnection connection, string schema, Guid? self, ManagedSchemaObjectSet declared,
      CancellationToken cancellationToken) {
    var quoted = PgIdentifier.Quote(schema);
    var declarations = $"{quoted}.wh_managed_object_declarations";
    var instances = $"{quoted}.wh_service_instances";
    // #2027: the one liveness rule, read as a set; the reader keeps no window of its own.
    var live = $"(SELECT l.instance_id FROM {quoted}.wh_live_instance_ids() l)";

    if (self is { } instanceId) {
      await ReportAsync(connection, schema, instanceId, declared, cancellationToken);
    }

    if (await _scalarAsync(connection, "SELECT to_regclass(@t) IS NOT NULL", ("t", instances), cancellationToken) is not true) {
      return new HashSet<string>(StringComparer.Ordinal);
    }

    await using (var forget = new WhizbangNpgsqlCommand(
      $"DELETE FROM {declarations} d WHERE NOT EXISTS (SELECT 1 FROM {instances} i "
      + $"WHERE i.instance_id = d.instance_id AND i.instance_id IN {live})", connection)) {
      await forget.ExecuteNonQueryAsync(cancellationToken);
    }

    await using var read = new WhizbangNpgsqlCommand(
      $"SELECT d.objects FROM {instances} i LEFT JOIN {declarations} d ON d.instance_id = i.instance_id "
      + $"WHERE i.instance_id IN {live} AND i.instance_id IS DISTINCT FROM @self", connection);
    read.Parameters.Add(new NpgsqlParameter(nameof(self), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)self ?? DBNull.Value });

    var fleet = new HashSet<string>(StringComparer.Ordinal);
    await using var reader = await read.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      if (reader.IsDBNull(0)) {
        return null;
      }
      fleet.UnionWith(reader.GetFieldValue<string[]>(0));
    }
    return fleet;
  }

  /// <summary>
  /// Records what <paramref name="self"/> declares, as <c>table:name</c>, replacing its earlier record (#2608): the one
  /// write the drop gate needs from each live instance, made by every start whether or not it reconciles.
  /// </summary>
  internal static async Task ReportAsync(
      NpgsqlConnection connection, string schema, Guid self, ManagedSchemaObjectSet declared,
      CancellationToken cancellationToken) {
    await using var report = new WhizbangNpgsqlCommand(
      $"INSERT INTO {PgIdentifier.Quote(schema)}.wh_managed_object_declarations (instance_id, objects, reported_at) "
      + "VALUES (@id, @objects, now()) "
      + "ON CONFLICT (instance_id) DO UPDATE SET objects = EXCLUDED.objects, reported_at = EXCLUDED.reported_at",
      connection);
    report.Parameters.AddWithValue("id", self);
    report.Parameters.AddWithValue("objects", declared.Objects.Select(o => $"{o.Table}:{o.Name}").Distinct().ToArray());
    await report.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task<object?> _scalarAsync(
      NpgsqlConnection connection, string sql, (string Name, object Value) parameter, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(sql, connection);
    command.Parameters.AddWithValue(parameter.Name, parameter.Value);
    return await command.ExecuteScalarAsync(cancellationToken);
  }
}
