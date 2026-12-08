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
/// The Dapper coordinator's claim says whether its caller's drain stores what it fetches (#2958, D5), so claim_work runs
/// its store pass only for a caller whose drain does not (p_drain_stores).
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-claim-runs-only-what-can-find-work</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperClaimDrainStoresTests : PostgresTestBase {
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ACoordinatorsClaim_SaysWhetherItsDrainStores_AndTheClaimStoresOnlyWhenItDoesNotAsync(bool drainStores) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    var message = Guid.CreateVersion7();
    await conn.ExecuteAsync("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@instance, 'DrainSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb);
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@message, 'TestHandler', 'Test.Domain.ThingHappened, Test', '{"p": {}}', '{}', NOW() - INTERVAL '2 minutes',
                gen_random_uuid(), TRUE, 150)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry)
      SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 1, 1, 3, @instance, NOW() + INTERVAL '5 minutes' FROM m;
      """, new { instance, message });
    var coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

    // MaxStreams 0: the claim re-offers nothing, and the store pass is not bounded by the stream window. This coordinator
    // claims perspective streams only and refuses an inbox row it would return, so the claim must return none.
    _ = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "DrainSvc", "host", 1, MaxStreams: 0) { DrainStores = drainStores });

    var stored = await conn.ExecuteScalarAsync<bool>(
      "SELECT chain_emitted_at IS NOT NULL FROM wh_inbox_state WHERE message_id = @message", new { message });
    await Assert.That(stored).IsEqualTo(!drainStores)
      .Because(drainStores
        ? "the caller's drain stores what it fetches, so the claim leaves the event to it"
        : "a caller whose drain does not store keeps the claim's own pass");
  }
}
