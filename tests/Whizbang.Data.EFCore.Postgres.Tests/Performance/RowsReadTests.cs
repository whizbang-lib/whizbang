// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// A measurement that is rolled back reads the same rows however often it is repeated (#3240).
/// </summary>
/// <remarks>
/// A rolled-back update that is not a HOT update leaves a dead entry in every index of the table. A plain
/// <c>VACUUM</c> skips the indexes when few pages hold dead rows, as after one statement on a table of any size, so the
/// next measurement of the same statement read those entries too, and two readings of one statement differed by the
/// order they were taken in. <see cref="RowsRead.MeasureAsync"/> cleans the indexes itself before a measurement it rolls
/// back, so no cost test can leave that out.
/// </remarks>
/// <code-under-test>tests/Whizbang.Data.EFCore.Postgres.Tests/Performance/RowsRead.cs</code-under-test>
[Category("Shard5")]
[Category("Integration")]
public class RowsReadTests : EFCoreTestBase {
  [Test]
  public async Task ARolledBackStatement_ReadsTheSameRowsEveryTimeAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await _executeAsync(conn, """
      CREATE TABLE rows_read_probe (id int PRIMARY KEY, stream int NOT NULL, lease int NOT NULL, filler text NOT NULL)
        WITH (autovacuum_enabled = false);
      CREATE INDEX idx_rows_read_probe_stream ON rows_read_probe (stream, lease);
      INSERT INTO rows_read_probe SELECT n, n / 10, 0, repeat('x', 100) FROM generate_series(0, 19999) n;
      """, cancellationToken);
    await _executeAsync(conn, "VACUUM (ANALYZE) rows_read_probe", cancellationToken);

    var readings = new List<string>();
    for (var i = 0; i < 6; i++) {
      // The vacuum a caller would write, which leaves the dead index entries where they are.
      await _executeAsync(conn, "VACUUM rows_read_probe", cancellationToken);
      var read = await RowsRead.MeasureAsync(conn,
        () => _executeAsync(conn, "UPDATE rows_read_probe SET lease = lease + 1 WHERE stream = 7", cancellationToken),
        commit: false, cancellationToken);
      readings.Add(read.ToString());
    }

    await Assert.That(readings[0]).Contains("idx_rows_read_probe_stream", StringComparison.Ordinal)
      .Because("positive control: the measured statement reads the index its own rolled-back update leaves entries in");
    await Assert.That(readings.Distinct().ToList()).HasSingleItem()
      .Because($"the same statement on the same rows reads the same rows: {string.Join(" | ", readings)}");
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(sql, conn);
    _ = await command.ExecuteNonQueryAsync(cancellationToken);
  }
}
