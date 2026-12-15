// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3104: the Dapper coordinator's claim passes its request's outbox head overfetch to claim_work
/// (p_outbox_head_overfetch). The claim's outbox acquisition runs in the store whichever driver calls it, so a host's
/// <c>Whizbang:Workers:Claim:OutboxHeadOverfetch</c> must reach it on this driver too, not the store's default.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperClaimOutboxHeadOverfetchTests : PostgresTestBase {
  [Test]
  public async Task ACoordinatorsClaim_PassesItsOutboxHeadOverfetchAsync() {
    // Stream A's two rows arrive first, then stream B's. A peer's claim, still open, holds A. With an overfetch of 1 the
    // claim's only candidate is A, whose token the peer holds, so it leases nothing; the store's default (3) would read B.
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var (instance, peer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { Guid.CreateVersion7(), Guid.CreateVersion7() }) {
      await conn.ExecuteAsync("""
        INSERT INTO wh_outbox
          (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
        SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, 0
        FROM generate_series(1, 2)
        """, new { stream });
    }
    await using var peerConn = new NpgsqlConnection(ConnectionString);
    await peerConn.OpenAsync();
    await using var peerClaim = await peerConn.BeginTransactionAsync();
    _ = await peerConn.ExecuteScalarAsync<long>("""
      SELECT count(*) FROM claim_orphaned_outbox(
        @peer, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 10, 3, 1)
      """, new { peer }, peerClaim);
    var coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

    // One stream, as the EF Core twin asks: with the overfetch reaching the store the claim takes nothing, so this
    // coordinator (which refuses an outbox row it would return) returns an empty batch.
    _ = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "OverfetchSvc", "host", 1, MaxStreams: 1,
      MaxOutboxAcquireRows: 10, OutboxRunLength: 3) {
      OutboxHeadOverfetch = 1,
    });
    var leased = await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_outbox WHERE instance_id = @instance", new { instance });
    await peerClaim.RollbackAsync();

    await Assert.That(leased).IsEqualTo(0L)
      .Because("with one candidate per head the claim reads only the stream the peer holds; the default of 3 would lease B");
  }
}
