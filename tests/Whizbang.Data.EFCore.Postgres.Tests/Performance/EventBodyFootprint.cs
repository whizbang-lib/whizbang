// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>What a set of stored event bodies measures: their text, their stored size and their rows' footprint.</summary>
/// <param name="Text">The average body's text length (what the JSON is).</param>
/// <param name="Stored">The average body's stored size (<c>pg_column_size</c>, after the column's compression).</param>
/// <param name="Footprint">What the measured rows take in the table.</param>
internal readonly record struct EventBodyMeasure(double Text, double Stored, long Footprint);

/// <summary>
/// Measures the event bodies a test wrote, and only those (#2806).
/// </summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/EventBodyFootprintTests.cs</tests>
internal static class EventBodyFootprint {
  /// <summary>Measures the bodies of <paramref name="eventIds"/>.</summary>
  public static async Task<EventBodyMeasure> MeasureAsync(
      NpgsqlConnection connection, IReadOnlyCollection<Guid> eventIds, CancellationToken cancellationToken) {
    await using (var vacuum = connection.CreateCommand()) {
      vacuum.CommandText = "VACUUM FULL wh_event_body";
      _ = await vacuum.ExecuteNonQueryAsync(cancellationToken);
    }
    await using var command = connection.CreateCommand();
    command.CommandText = """
      SELECT avg(octet_length(b.event_data::text))::float8, avg(pg_column_size(b.event_data))::float8,
             pg_total_relation_size('wh_event_body')
      FROM wh_event_body b WHERE b.event_id = ANY(@ids)
      """;
    command.Parameters.AddWithValue("ids", eventIds.ToArray());
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    await reader.ReadAsync(cancellationToken);
    return new EventBodyMeasure(reader.GetDouble(0), reader.GetDouble(1), reader.GetInt64(2));
  }
}
