// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>What a set of stored event bodies measures: their text, their stored size and their rows' footprint.</summary>
/// <param name="Text">The average body's text length (what the JSON is).</param>
/// <param name="Stored">The average body's stored size (<c>pg_column_size</c>, after the column's compression).</param>
/// <param name="Footprint">What the measured rows' live versions store, every column compressed as the table holds it.</param>
internal readonly record struct EventBodyMeasure(double Text, double Stored, long Footprint);

/// <summary>
/// Measures the event bodies a test wrote, and only those (#2806).
/// </summary>
/// <remarks>
/// The footprint was once the size of the whole relation after a <c>VACUUM FULL</c>, which followed whatever else the
/// table held: rows another writer appended between two measurements, and the dead versions of the test's own rows,
/// which a rewrite keeps while any snapshot on the server is older than them. A pass that rewrites every body therefore
/// measured larger after it whenever something else held the horizon. The sum of the live rows' stored sizes is what
/// those rows cost, on every run.
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/EventBodyFootprintTests.cs</tests>
internal static class EventBodyFootprint {
  /// <summary>Measures the bodies of <paramref name="eventIds"/>.</summary>
  public static async Task<EventBodyMeasure> MeasureAsync(
      NpgsqlConnection connection, IReadOnlyCollection<Guid> eventIds, CancellationToken cancellationToken) {
    await using var command = connection.CreateCommand();
    // A whole-row value inlines a toasted column as it is stored (compressed), so each row counts what it holds.
    command.CommandText = """
      SELECT avg(octet_length(b.event_data::text))::float8, avg(pg_column_size(b.event_data))::float8,
             sum(pg_column_size(b.*))::int8
      FROM wh_event_body b WHERE b.event_id = ANY(@ids)
      """;
    command.Parameters.AddWithValue("ids", eventIds.ToArray());
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    await reader.ReadAsync(cancellationToken);
    return new EventBodyMeasure(reader.GetDouble(0), reader.GetDouble(1), reader.GetInt64(2));
  }
}
