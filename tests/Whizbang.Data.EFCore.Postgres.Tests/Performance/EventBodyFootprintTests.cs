// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// #2806: a measurement of the event bodies a test wrote is a measurement of those rows, whatever else the table holds.
/// A size of the whole relation followed whatever else was there: rows another writer appended, and the dead versions
/// of the test's own rows that a vacuum could not remove while a snapshot elsewhere held the horizon back.
/// </summary>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/EventBodyFootprint.cs</code-under-test>
[Category("Shard5")]
[Category("Integration")]
public class EventBodyFootprintTests : EFCoreTestBase {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task RowsAnotherWriterAppends_BetweenTwoMeasurements_DoNotChangeTheMeasureAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    var own = await _appendAsync(conn, 40, cancellationToken);
    var first = await EventBodyFootprint.MeasureAsync(conn, own, cancellationToken);

    await using (var other = new NpgsqlConnection(ConnectionString)) {
      await other.OpenAsync(cancellationToken);
      _ = await _appendAsync(other, 200, cancellationToken);
    }
    var second = await EventBodyFootprint.MeasureAsync(conn, own, cancellationToken);

    await Assert.That(second).IsEqualTo(first).Because("another writer's rows are not this test's rows");
  }

  [Test]
  public async Task DeadVersionsAHeldSnapshotKeeps_DoNotChangeTheMeasureAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    var own = await _appendAsync(conn, 40, cancellationToken);
    var first = await EventBodyFootprint.MeasureAsync(conn, own, cancellationToken);

    // Another session's open snapshot, as a loaded server has: no vacuum may remove a version left dead after it.
    await using var elsewhere = new NpgsqlConnection(ConnectionString);
    await HeldHorizon.HoldAsync(elsewhere, cancellationToken);
    await using (var rewrite = conn.CreateCommand()) {
      // A rewrite of every row to what it already holds, as a pass that converts bodies leaves the old versions dead.
      rewrite.CommandText = "UPDATE wh_event_body SET event_data = event_data WHERE event_id = ANY(@ids)";
      rewrite.Parameters.AddWithValue("ids", own.ToArray());
      _ = await rewrite.ExecuteNonQueryAsync(cancellationToken);
    }
    var second = await EventBodyFootprint.MeasureAsync(conn, own, cancellationToken);

    await Assert.That(second).IsEqualTo(first).Because("the rows hold what they held; a version nobody can read is not theirs");
  }

  // Appends events whose bodies stay inline (under the toast threshold), so every version is in the table's own pages.
  private static async Task<List<Guid>> _appendAsync(NpgsqlConnection conn, int count, CancellationToken cancellationToken) {
    var ids = new List<Guid>(count);
    for (var i = 0; i < count; i++) {
      var id = (Guid)TrackedGuid.New();
      var stream = (Guid)TrackedGuid.New();
      await using var command = conn.CreateCommand();
      command.CommandText = """
        SELECT wh_append_event(@id, @sid, @sid, 'Footprint.Event', 'Footprint.Event, Footprint', @body::jsonb, '{}'::jsonb, NULL, @at, 0)
        """;
      command.Parameters.AddWithValue("id", id);
      command.Parameters.AddWithValue("sid", stream);
      command.Parameters.AddWithValue("body", $"{{\"Text\":\"{new string((char)('a' + (i % 26)), 1200)}\"}}");
      command.Parameters.AddWithValue("at", _t0);
      _ = await command.ExecuteNonQueryAsync(cancellationToken);
      ids.Add(id);
    }
    return ids;
  }
}
