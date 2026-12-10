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
/// The Dapper coordinator's claim passes its request's minimum work share (#3007) to claim_work (p_minimum_share), so the
/// inbox acquisition's bound is shared between fresh and re-taken rows as the host configured.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#fresh-and-re-taken-work</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperClaimMinimumWorkShareTests : PostgresTestBase {
  [Test]
  public async Task ACoordinatorsClaim_PassesItsMinimumWorkShareAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    // Forty rows this instance claimed once whose lease lapsed, and forty interactive commands never claimed.
    await conn.ExecuteAsync("""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5('held' || g)::uuid, 'Projection', 'Held.Event', '{}', '{}', NOW() - INTERVAL '1 hour' + g * INTERVAL '1 ms',
               md5('held-stream' || g)::uuid, TRUE, 150
        FROM generate_series(1, 40) g
        RETURNING message_id, stream_id, received_at)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 0, 1, compute_partition(m.stream_id, 10000),
             @instance, NOW() - INTERVAL '1 second'
      FROM m;
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5('cmd' || g)::uuid, 'Handler', 'Fresh.Command', '{}', '{}', NOW() + g * INTERVAL '1 ms',
               md5('cmd-stream' || g)::uuid, FALSE, 50
        FROM generate_series(1, 40) g
        RETURNING message_id, stream_id, received_at)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, m.stream_id, m.received_at, 50, FALSE, 0, 0, compute_partition(m.stream_id, 10000) FROM m;
      """, new { instance });
    var coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

    // MaxStreams 0: the claim re-offers nothing (this coordinator refuses an inbox row it would return); the acquisition
    // still leases up to MaxAcquireRows.
    _ = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "ShareSvc", "host", 1, MaxStreams: 0, MaxAcquireRows: 20) {
      DrainStores = true,
      MinimumWorkShare = 0.5,
    });

    var retaken = await conn.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_inbox_state WHERE instance_id = @instance AND lease_expiry > NOW() AND attempts >= 2", new { instance });
    var fresh = await conn.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_inbox_state WHERE instance_id = @instance AND lease_expiry > NOW() AND attempts = 1", new { instance });
    await Assert.That((retaken, fresh)).IsEqualTo((10L, 10L))
      .Because("the request's half share reaches the store; the default quarter would have left re-taken work five rows");
  }
}
