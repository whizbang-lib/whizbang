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
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper coordinator rings what the one release function queued (#2958), as the EF Core one does: after its safety
/// sweep, its handover acknowledgement and its deregistration, the instance that may now claim the released work hears
/// one 'orphan' wake. Instances A and B sort in that order; the map [A, B] hands B the odd partitions.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperHolderReleaseTests : PostgresTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int MOVED = 1;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");
  private static readonly Guid _c = new("00000000-0000-0000-0000-00000000000c");

  [Test]
  public async Task ReleaseLapsedLeases_ThroughTheCoordinator_ReleasesTheStray_AndTheOwnerHearsItAsync() {
    await using var conn = await _openAsync();
    await _splitAsync(conn);
    await _heartbeatAsync(conn, _c);
    var inbox = await _holdInboxAsync(conn, _c, leaseAge: TimeSpan.FromMinutes(20));

    var (released, heard) = await _listenAsync(_b, () => ((IWorkCoordinator)_build()).ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10)));

    await Assert.That(released).IsEqualTo(1);
    await Assert.That(await conn.ExecuteScalarAsync<Guid?>("SELECT instance_id FROM wh_inbox_state WHERE message_id = @inbox", new { inbox }))
      .IsNull();
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
  }

  [Test]
  public async Task AcknowledgeHandover_ThroughTheCoordinator_TheNewOwnerHearsItAsync() {
    await using var conn = await _openAsync();
    var role = await _mapModeAsync(conn);
    await _publishAsync(conn, role, [_a, _b]);
    var epoch = await conn.ExecuteScalarAsync<long>("SELECT epoch FROM wh_partition_ownership WHERE partition_number = @p", new { p = MOVED });

    var (flipped, heard) = await _listenAsync(_b, () => _build().AcknowledgeHandoverAsync(_a, [new PartitionHandover(MOVED, epoch, _b)]));

    await Assert.That(flipped).IsEquivalentTo([MOVED]);
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
  }

  /// <summary>#3004: the flip rewrites one bounded batch; the coordinator goes on until every row names its new owner.</summary>
  [Test]
  public async Task AcknowledgeHandover_ThroughTheCoordinator_FinishesTheRewriteOfALargeFlipAsync() {
    await using var conn = await _openAsync();
    var role = await _mapModeAsync(conn);
    for (var i = 0; i < 5; i++) {
      _ = await _pendingInboxAsync(conn, MOVED, intakeOwner: _a);
    }
    await _batchAsync(conn, 2);
    await _publishAsync(conn, role, [_a, _b]);
    var epoch = await conn.ExecuteScalarAsync<long>("SELECT epoch FROM wh_partition_ownership WHERE partition_number = @p", new { p = MOVED });

    _ = await _build().AcknowledgeHandoverAsync(_a, [new PartitionHandover(MOVED, epoch, _b)]);

    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_inbox_state WHERE intake_owner = @b", new { b = _b })).IsEqualTo(5L);
  }

  [Test]
  public async Task Recompute_ThroughTheCoordinator_RenumbersEveryTableInBatchesAsync() {
    await using var conn = await _openAsync();
    for (var i = 0; i < 5; i++) {
      _ = await _pendingInboxAsync(conn, partition: -1, intakeOwner: null);
    }
    await conn.ExecuteAsync("INSERT INTO wh_active_streams (stream_id, partition_number, last_activity_at) SELECT stream_id, -1, NOW() FROM wh_inbox_state LIMIT 3");
    await _batchAsync(conn, 2);

    var result = await ((IWorkCoordinator)_build()).RecomputePartitionNumbersAsync(10000);

    await Assert.That(result.InboxRowsRecomputed).IsEqualTo(5);
    await Assert.That(result.ActiveStreamsRowsRecomputed).IsEqualTo(3);
    await Assert.That(result.OutboxRowsRecomputed).IsEqualTo(0);
    await Assert.That(await conn.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_inbox_state WHERE partition_number <> compute_partition(stream_id, 10000)")).IsEqualTo(0L);
  }

  private static Task<int> _batchAsync(NpgsqlConnection conn, int rows) => conn.ExecuteAsync("""
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('bulk_writer_batch_rows', @v, 'integer', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
    """, new { v = rows.ToString(System.Globalization.CultureInfo.InvariantCulture) });

  /// <summary>One pending, unowned inbox command on a stream of its own.</summary>
  private static async Task<Guid> _pendingInboxAsync(NpgsqlConnection conn, int partition, Guid? intakeOwner) {
    var id = (Guid)TrackedGuid.New();
    await conn.ExecuteAsync("""
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
      VALUES (@id, 'TestHandler', 'TestCommand', '{}', '{}', NOW(), @stream);
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, intake_owner)
      VALUES (@id, @stream, NOW(), 150, FALSE, 1, 0, @partition, @intakeOwner);
      """, new { id, stream = (Guid)TrackedGuid.New(), partition, intakeOwner });
    return id;
  }

  [Test]
  public async Task Deregister_ThroughTheCoordinator_TheOwnerOfWhatItReleasedHearsItAsync() {
    await using var conn = await _openAsync();
    await _splitAsync(conn);
    await _heartbeatAsync(conn, _c);
    var inbox = await _holdInboxAsync(conn, _c, leaseAge: TimeSpan.FromMinutes(-5));

    var (_, heard) = await _listenAsync(_b, async () => {
      await _build().DeregisterInstanceAsync(_c);
      return 0;
    });

    await Assert.That(await conn.ExecuteScalarAsync<Guid?>("SELECT instance_id FROM wh_inbox_state WHERE message_id = @inbox", new { inbox }))
      .IsNull();
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
  }

  private DapperWorkCoordinator _build() =>
    new(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private async Task<(T Result, List<string> Heard)> _listenAsync<T>(Guid instance, Func<Task<T>> call) {
    await using var listener = await _openAsync();
    var heard = new List<string>();
    var channel = $"wh_work_i_{instance}";
    listener.Notification += (_, e) => {
      if (e.Channel == channel) {
        heard.Add(e.Payload);
      }
    };
    await listener.ExecuteAsync($"LISTEN \"{channel}\"");
    var result = await call();
    await listener.ExecuteAsync("SELECT 1");
    return (result, heard);
  }

  // Alive however long the test takes: only a live owner is told of released work, and a heartbeat of now ages on a busy host.
  private static async Task _heartbeatAsync(NpgsqlConnection conn, Guid instance) =>
    await conn.ExecuteAsync("""
      SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled');
      UPDATE wh_service_instances SET last_heartbeat_at = NOW() + INTERVAL '1 hour' WHERE instance_id = @inst;
      """, new { inst = instance, metadata = SUPPORTS_MAP });

  private static async Task<long> _mapModeAsync(NpgsqlConnection conn) {
    await _heartbeatAsync(conn, _a);
    await _heartbeatAsync(conn, _b);
    var epoch = await conn.ExecuteScalarAsync<long>(
      "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'",
      new { role = PartitionAssignerOptions.ROLE, a = _a });
    await _publishAsync(conn, epoch, [_a]);
    var answer = await conn.ExecuteScalarAsync<string>("SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)",
      new { role = PartitionAssignerOptions.ROLE, a = _a, epoch });
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
    return epoch;
  }

  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) =>
    await conn.ExecuteAsync("SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')",
      new { role = PartitionAssignerOptions.ROLE, a = _a, epoch, members });

  /// <summary>Map mode with the odd partitions flipped to B.</summary>
  private static async Task _splitAsync(NpgsqlConnection conn) {
    var role = await _mapModeAsync(conn);
    await _publishAsync(conn, role, [_a, _b]);
    await conn.ExecuteAsync("""
      SELECT count(*) FROM wh_acknowledge_handover(@a,
        (SELECT array_agg(h.partition_number) FROM wh_partitions_handing_over(@a) h),
        (SELECT array_agg(h.epoch) FROM wh_partitions_handing_over(@a) h))
      """, new { a = _a });
  }

  /// <summary>One pending inbox command held by <paramref name="holder"/> in B's partition, its lease over that long ago.</summary>
  private static async Task<Guid> _holdInboxAsync(NpgsqlConnection conn, Guid holder, TimeSpan leaseAge) {
    var id = (Guid)TrackedGuid.New();
    await conn.ExecuteAsync("""
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
      VALUES (@id, 'TestHandler', 'TestCommand', '{}', '{}', NOW() - INTERVAL '1 minute', @stream);
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id,
         lease_expiry, error, failure_reason)
      VALUES (@id, @stream, NOW() - INTERVAL '1 minute', 150, FALSE, 1, 1, @p, @holder, NOW() - @age, NULL, 99);
      """, new { id, stream = (Guid)TrackedGuid.New(), p = MOVED, holder, age = leaseAge });
    return id;
  }
}
