// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Through the Dapper coordinator's fetch, as through the EF Core one: a claim narrowed to one stream offers the outbox drain
/// one it can send, not an urgent one that waits for a failed row's retry (#3365).
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-re-offer-hands-on-only-what-the-drain-can-fetch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1972_TheOutboxReOfferPassesOverAStreamThatWaits.sql</code-under-test>
public class DapperOutboxWaitingStreamTests : PostgresTestBase {
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");

  [Test]
  public async Task AWaitingUrgentStream_DoesNotKeepOtherWorkFromTheDrainAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync("SELECT record_heartbeat(@a, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, 'pooled')", new { a = _a });
    IWorkCoordinator coordinator = new DapperWorkCoordinator(ConnectionString, JsonContextRegistry.CreateCombinedOptions());
    var waiting = (Guid)TrackedGuid.New();
    var head = await _rowAsync(conn, waiting, priority: 50);
    _ = await _rowAsync(conn, waiting, priority: 50);
    var other = await _rowAsync(conn, (Guid)TrackedGuid.New(), priority: 250);
    await conn.ExecuteAsync("UPDATE wh_outbox SET instance_id = NULL, lease_expiry = NULL, status = 32768, attempts = 1, "
      + "scheduled_for = NOW() + INTERVAL '1 hour' WHERE message_id = @head", new { head });

    var sent = new List<Guid>();
    for (var poll = 0; poll < 5; poll++) {
      // In SQL: this coordinator's own claim takes perspective streams only.
      var offered = await conn.QueryAsync<Guid>("""
        SELECT work_stream_id FROM claim_work(
          p_instance_id => @a, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
          p_max_streams => 1, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 1)
        WHERE source = 'outbox'
        """, new { a = _a });
      sent.AddRange((await coordinator.FetchOutboxBatchAsync([.. offered], _a, 100)).Select(r => r.MessageId));
    }

    await Assert.That(sent.Distinct()).IsEquivalentTo([other])
      .Because("the waiting stream's row stays behind the failed one, and takes no place from the stream that can be sent");
  }

  private static async Task<Guid> _rowAsync(NpgsqlConnection conn, Guid stream, int priority) {
    var id = (Guid)TrackedGuid.New();
    await conn.ExecuteAsync("""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
                             partition_number, priority, instance_id, lease_expiry)
      VALUES (@id, 'topic', 'T, T', '{}', '{}', 0, 0, clock_timestamp(), @stream, 0, @priority, @a, NOW() + INTERVAL '5 minutes')
      """, new { id, stream, priority, a = _a });
    return id;
  }
}
