// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// On the Dapper engine's schema, the claim, the coordinator's continuation and its backlog count treat a message scheduled
/// for later as the EF Core engine does (#2786): a row not yet due is skipped by its stream's publish order, so it holds
/// back nothing emitted after it, and it is not pending work until it comes due.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#scheduled-messages</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperScheduledRowStreamOrderTests : PostgresTestBase {

  private DapperWorkCoordinator _build() => new(
    ConnectionString,
    Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
    NullLogger<DapperWorkCoordinator>.Instance);

  [Test]
  public async Task ClaimWork_DueRowsBehindARowNotYetDue_AreClaimedInTheirOrderAsync() {
    // The Dapper coordinator claims perspective streams only; the outbox claim is the shared claim_work, run here on the
    // Dapper engine's own schema.
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    var rows = await _seedAsync(conn, stream, later: 1, count: 4);

    var claimed = (await conn.QueryAsync<Guid>(@"
      SELECT work_stream_id FROM claim_work(
        p_instance_id => @instance, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 10, p_partition_count => 10000, p_lease_seconds => 300,
        p_max_outbox_rows => 100, p_outbox_run_length => 10)
      WHERE source = 'outbox'", new { instance })).ToList();

    await Assert.That(claimed).IsEquivalentTo([stream]);
    await Assert.That(await _heldAsync(conn, instance)).IsEquivalentTo([rows[0], rows[2], rows[3]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the row scheduled for later is skipped; the due rows after it are claimed in emission order");
  }

  [Test]
  public async Task ContinueOutboxStreamsAsync_WalksPastARowNotYetDueAsync() {
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    var rows = await _seedAsync(conn, stream, later: 1, count: 4);
    await conn.ExecuteAsync(@"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES (@inst, 'test', 'test-host', 1, NOW(), NOW());
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES (@stream, 0, @inst, NOW(), NOW() + INTERVAL '5 minutes');
      UPDATE wh_outbox SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @first;",
      new { inst = instance, stream, first = rows[0] });
    var published = await conn.ExecuteScalarAsync<long>("SELECT emission_position FROM wh_outbox WHERE message_id = @id", new { id = rows[0] });

    var continued = await _build().ContinueOutboxStreamsAsync(
      [new OutboxStreamCursor(stream, rows[0]) { LastPublishedPosition = published }], instance, runLength: 10, maxBytes: null);

    await Assert.That(continued.Select(r => r.MessageId)).IsEquivalentTo([rows[2], rows[3]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the continuation skips the row scheduled for later, as the claim does");
  }

  [Test]
  public async Task CountServiceBacklogAsync_AnOutboxRowNotYetDue_IsNotPendingWorkAsync() {
    await using var conn = await _openAsync();
    var rows = await _seedAsync(conn, Guid.CreateVersion7(), later: 0, count: 1);
    var coordinator = _build();

    var later = await coordinator.CountServiceBacklogAsync();
    await conn.ExecuteAsync("UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @id", new { id = rows[0] });
    var due = await coordinator.CountServiceBacklogAsync();

    await Assert.That(later!.PendingOutboxRows).IsEqualTo(0)
      .Because("a row scheduled for later is not work until it comes due");
    await Assert.That(due!.PendingOutboxRows).IsEqualTo(1);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  // One stream's rows in emission order; the row at index `later` is scheduled an hour ahead and never attempted.
  private static async Task<Guid[]> _seedAsync(NpgsqlConnection conn, Guid stream, int later, int count) {
    var ids = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).ToArray();
    await conn.ExecuteAsync(@"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number,
         scheduled_for)
      SELECT m.id, 'test-topic', 'TestEvent', '{}', '{}', 1, 0,
             NOW() - INTERVAL '1 hour' + (m.ord * INTERVAL '1 millisecond'), @stream, 0,
             CASE WHEN m.ord = @later + 1 THEN NOW() + INTERVAL '1 hour' END
      FROM unnest(@ids) WITH ORDINALITY AS m(id, ord)
      ORDER BY m.ord",
      new { ids, stream, later });
    return ids;
  }

  private static async Task<List<Guid>> _heldAsync(NpgsqlConnection conn, Guid instance) =>
    [.. await conn.QueryAsync<Guid>(
      "SELECT message_id FROM wh_outbox WHERE instance_id = @instance AND processed_at IS NULL AND lease_expiry > NOW() ORDER BY emission_position",
      new { instance })];
}
