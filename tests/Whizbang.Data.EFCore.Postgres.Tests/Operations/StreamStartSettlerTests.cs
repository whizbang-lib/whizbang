// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Operations;

/// <summary>
/// #3044: the operator's side of a stream start (<c>whizbang streams unsettled-starts</c> and <c>settle-start</c>) against a
/// real database: the open starts are listed, and a decision is recorded through <c>wh_settle_stream_start</c>, the one
/// function the upgrade's classification and the origin's answers record theirs through.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamStartSettler.cs</code-under-test>
/// <docs>operations/infrastructure/settling-stream-starts</docs>
[Category("Integration")]
[Category("Shard4")]
public class StreamStartSettlerTests : EFCoreTestBase {
  [Test]
  [Arguments(null)]
  [Arguments("public")]
  public async Task Settle_RecordsTheOperatorsFloor_AndTheListNoLongerNamesTheStreamAsync(string? schema) {
    var (origin, open, decided) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using (var seed = new NpgsqlCommand("""
      INSERT INTO wh_stream_starts (stream_id, origin_service_id, lowest_version, marked_at, asked_at, unsettled_reason, reported_at)
      VALUES ($1, $3, 3, NOW() - interval '1 day', NOW(), 'origin_lacks_it_too', NOW()), ($2, NULL, NULL, NOW(), NULL, NULL, NULL)
      """, conn)) {
      seed.Parameters.AddWithValue(decided);
      seed.Parameters.AddWithValue(open);
      seed.Parameters.AddWithValue(origin);
      await seed.ExecuteNonQueryAsync();
    }

    var before = await PostgresStreamStartSettler.ListUnsettledAsync(conn, schema, 10);
    var outcome = await PostgresStreamStartSettler.SettleAsync(conn, schema, decided, 2, "both sides cut it before 460 (operator)");
    var after = await PostgresStreamStartSettler.ListUnsettledAsync(conn, schema, 10);

    await Assert.That(before.Select(s => (s.StreamId, s.OriginServiceId, s.LowestVersion, s.UnsettledReason, s.AskedAt is null, s.ReportedAt is null)))
      .IsEquivalentTo([(decided, (Guid?)origin, (long?)3L, (string?)"origin_lacks_it_too", false, false), (open, null, null, null, true, true)])
      .Because("a start an operator opened by hand names no origin and no lowest version");
    await Assert.That(outcome).IsEqualTo("settled");
    await Assert.That(after.Select(s => s.StreamId)).IsEquivalentTo([open]);
    await using var read = new NpgsqlCommand("SELECT settled_by || ':' || settled_through || ':' || settled_reason FROM wh_stream_starts WHERE stream_id = $1", conn);
    read.Parameters.AddWithValue(decided);
    await Assert.That((string?)await read.ExecuteScalarAsync()).IsEqualTo("operator:2:both sides cut it before 460 (operator)");
  }

  [Test]
  public async Task Settle_ANegativeFloorOrNoReason_IsRefusedBeforeTheDatabaseAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);

    await Assert.That(async () => await PostgresStreamStartSettler.SettleAsync(conn, null, Guid.NewGuid(), -1, "why"))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(async () => await PostgresStreamStartSettler.SettleAsync(conn, null, Guid.NewGuid(), 0, " "))
      .Throws<ArgumentException>();
  }
}
