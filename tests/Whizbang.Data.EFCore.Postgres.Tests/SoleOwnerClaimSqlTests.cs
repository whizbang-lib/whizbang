// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// An instance that owns every partition does not read the ownership table to learn which ones (#2958, C4). In map mode
/// each acquisition read the partitions its claimer owns (<c>wh_partitions_i_own</c>, 566) into a set and tested every
/// window row against it: 10,000 rows on a service with one instance, up to three times a claim, though the answer was
/// "all of them". The fact that the claimer owns every partition is read from the same table in three index probes, and
/// a partition handing over is still claimed by nobody.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
[NotInParallel("claim-plan-cache")] // reads the server's table counters, which other cases' claims would add to
public class SoleOwnerClaimSqlTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  /// <summary>Ownership rows a claim of all three queues may read: the map's validity, the sole-owner fact, never the table.</summary>
  private const long OWNERSHIP_READ_BUDGET = 100;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");

  [Test]
  public async Task ASoleOwnersAcquisitions_ReadNoOwnershipTable_AndTakeTheirWorkAsync() {
    await using var conn = await _openAsync();
    await _soleOwnerAsync(conn);
    await _unownedWorkAsync(conn, partition: 17);
    var before = await _ownershipRowsReadAsync(conn);

    await _claimAsync(conn, _a);

    var read = await _ownershipRowsReadAsync(conn) - before;
    await Assert.That(await _heldByAsync(conn, _a)).IsEqualTo(3L).Because("precondition: all three acquisitions ran and took their row");
    await Assert.That(read).IsLessThanOrEqualTo(OWNERSHIP_READ_BUDGET)
      .Because($"a claim by the instance that owns every partition read {read} ownership rows; each acquisition read all "
        + "10,000 to test its window against a set that is every partition");
  }

  [Test]
  public async Task ASoleOwner_WithAPartitionHandingOver_DoesNotClaimIt_AndClaimsTheRestAsync() {
    await using var conn = await _openAsync();
    await _soleOwnerAsync(conn);
    await _execAsync(conn, $"""
      UPDATE wh_partition_ownership SET state = 'handing_over', next_owner_instance_id = '{_b}',
        handover_deadline = NOW() + INTERVAL '1 minute'
      WHERE partition_number = 17
      """);
    await _unownedWorkAsync(conn, partition: 17);
    await _unownedWorkAsync(conn, partition: 18);

    await _claimAsync(conn, _a);

    await Assert.That(await _heldOnAsync(conn, _a, 17)).IsEqualTo(0L).Because("a partition handing over is claimed by nobody (571)");
    await Assert.That(await _heldOnAsync(conn, _a, 18)).IsEqualTo(3L);
  }

  [Test]
  public async Task AnInstanceThatOwnsAllButOnePartition_DoesNotClaimTheOtherAsync() {
    await using var conn = await _openAsync();
    await _soleOwnerAsync(conn);
    await _execAsync(conn, $"UPDATE wh_partition_ownership SET owner_instance_id = '{_b}', epoch = epoch + 1 WHERE partition_number = 17");
    await _unownedWorkAsync(conn, partition: 17);
    await _unownedWorkAsync(conn, partition: 18);

    await _claimAsync(conn, _a);

    await Assert.That(await _heldOnAsync(conn, _a, 17)).IsEqualTo(0L).Because("partition 17 is B's");
    await Assert.That(await _heldOnAsync(conn, _a, 18)).IsEqualTo(3L);
  }

  [Test]
  public async Task ASoleOwner_ClaimsNoPerspectiveEventWithoutAPartition_AsBeforeAsync() {
    // Map mode never claimed a perspective event with no partition (its test reads NULL, 566); owning everything keeps that.
    await using var conn = await _openAsync();
    await _soleOwnerAsync(conn);
    await _execAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), NULL, 0, 0, NOW())
      """);

    await _claimAsync(conn, _a);

    await Assert.That(await _heldByAsync(conn, _a)).IsEqualTo(0L);
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>Map mode with A as the map's one member: A owns all 10,000 partitions, every one active.</summary>
  private static async Task _soleOwnerAsync(NpgsqlConnection conn) {
    await _execAsync(conn, $"SELECT record_heartbeat('{_a}', 'test', 'test-host', 1, '{SUPPORTS_MAP}'::jsonb, NULL, NULL, NULL, 'pooled')");
    await _execAsync(conn, $"SELECT record_heartbeat('{_b}', 'test', 'test-host', 1, '{SUPPORTS_MAP}'::jsonb, NULL, NULL, NULL, 'pooled')");
    long epoch;
    await using (var vote = conn.CreateCommand()) {
      vote.CommandText = "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'";
      vote.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      vote.Parameters.AddWithValue("a", _a);
      epoch = Convert.ToInt64(await vote.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
    await using (var publish = conn.CreateCommand()) {
      publish.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, ARRAY[@a]::uuid[], INTERVAL '1 hour')";
      publish.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      publish.Parameters.AddWithValue("a", _a);
      publish.Parameters.AddWithValue("epoch", epoch);
      await publish.ExecuteNonQueryAsync();
    }
    await using var open = conn.CreateCommand();
    open.CommandText = "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)";
    open.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
    open.Parameters.AddWithValue("a", _a);
    open.Parameters.AddWithValue("epoch", epoch);
    var answer = (string?)await open.ExecuteScalarAsync();
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
  }

  /// <summary>One unowned, due row in each queue on the partition.</summary>
  private static Task _unownedWorkAsync(NpgsqlConnection conn, int partition) =>
    _execAsync(conn, $"""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number)
      VALUES (gen_random_uuid(), 'topic', 'TestEvent', '{"{}"}', '{"{}"}', 0, 0, NOW() - INTERVAL '1 minute', gen_random_uuid(), {partition});
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (gen_random_uuid(), 'TestHandler', 'TestCommand', '{"{}"}', '{"{}"}', NOW() - INTERVAL '1 minute', gen_random_uuid(), FALSE, 150)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
      SELECT m.message_id, m.stream_id, m.received_at, 150, FALSE, 0, 0, {partition} FROM m;
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES (gen_random_uuid(), gen_random_uuid(), 'TestPerspective', gen_random_uuid(), {partition}, 0, 0, NOW() - INTERVAL '1 minute');
      """);

  private static Task _claimAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, $"""
      SELECT count(*) FROM claim_work(
        p_instance_id => '{instance}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
      """);

  /// <summary>Rows of wh_partition_ownership read so far (sequential and index), with this session's counters flushed.</summary>
  private async Task<long> _ownershipRowsReadAsync(NpgsqlConnection conn) {
    await _execAsync(conn, "SELECT pg_stat_force_next_flush()");
    await using var observer = await _openAsync();
    await using var cmd = observer.CreateCommand();
    cmd.CommandText = """
      SELECT coalesce(seq_tup_read, 0) + coalesce(idx_tup_fetch, 0) FROM pg_stat_user_tables WHERE relname = 'wh_partition_ownership'
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _heldByAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      SELECT (SELECT count(*) FROM wh_outbox WHERE instance_id = '{instance}')
           + (SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{instance}')
           + (SELECT count(*) FROM wh_perspective_events WHERE instance_id = '{instance}')
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _heldOnAsync(NpgsqlConnection conn, Guid instance, int partition) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      SELECT (SELECT count(*) FROM wh_outbox WHERE instance_id = '{instance}' AND partition_number = {partition})
           + (SELECT count(*) FROM wh_inbox_state WHERE instance_id = '{instance}' AND partition_number = {partition})
           + (SELECT count(*) FROM wh_perspective_events WHERE instance_id = '{instance}' AND partition_number = {partition})
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
  }
}
