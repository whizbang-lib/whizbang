// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The EF Core coordinator's claim passes its request's outbox head overfetch (#2845) to claim_work
/// (p_outbox_head_overfetch), so the outbox acquisition reads that many candidate heads per head and a claimer that finds
/// a stream taken by a concurrent claim moves on to the next.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1340_OutboxClaimsAndContinuationsLockInOnePass.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class OutboxHeadOverfetchClaimSqlTests : EFCoreTestBase {
  [Test]
  public async Task ACoordinatorsClaim_PassesItsOutboxHeadOverfetchAsync() {
    // Stream A's two rows arrive first, then stream B's. A peer's claim, still open, holds A. The coordinator's claim asks
    // for one stream: with an overfetch of 1 its only candidate is A, whose token the peer holds, so it takes nothing; with
    // 3 it reads B too and takes it.
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    var peer = Guid.CreateVersion7();
    var a = Guid.CreateVersion7();
    var b = Guid.CreateVersion7();
    await _seedAsync(conn, a, 2);
    await _seedAsync(conn, b, 2);

    await using var peerConn = new NpgsqlConnection(ConnectionString);
    await peerConn.OpenAsync();
    await using var peerClaim = await peerConn.BeginTransactionAsync();
    await using (var cmd = peerConn.CreateCommand()) {
      cmd.Transaction = peerClaim;
      cmd.CommandText = @"SELECT count(*) FROM claim_orphaned_outbox(
        @peer, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 10, 3, 1)";
      cmd.Parameters.AddWithValue(nameof(peer), peer);
      await cmd.ExecuteScalarAsync();
    }

    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    _ = await coordinator.ClaimWorkAsync(_request(instance) with { OutboxHeadOverfetch = 1 });
    var withoutOverfetch = await _leasedAsync(conn, instance);
    _ = await coordinator.ClaimWorkAsync(_request(instance) with { OutboxHeadOverfetch = 3 });
    var withOverfetch = await _leasedStreamsAsync(conn, instance);
    await peerClaim.RollbackAsync();

    await Assert.That(withoutOverfetch).IsEqualTo(0L)
      .Because("with one candidate per head the claim reads only the stream the peer holds");
    await Assert.That(withOverfetch).IsEquivalentTo([b])
      .Because("the request's overfetch reaches the store, which reads the next stream and takes it");
  }

  private static ClaimWorkRequest _request(Guid instance) =>
    new(instance, "overfetch-svc", "host", 1, MaxStreams: 1, MaxOutboxAcquireRows: 10, OutboxRunLength: 3);

  private static async Task _seedAsync(NpgsqlConnection conn, Guid stream, int rows) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, 0
      FROM generate_series(1, @rows)
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue(nameof(rows), rows);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _leasedAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM wh_outbox WHERE instance_id = @instance";
    cmd.Parameters.AddWithValue(nameof(instance), instance);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<List<Guid>> _leasedStreamsAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT DISTINCT stream_id FROM wh_outbox WHERE instance_id = @instance";
    cmd.Parameters.AddWithValue(nameof(instance), instance);
    var streams = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      streams.Add(reader.GetGuid(0));
    }
    return streams;
  }
}
