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
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper coordinator's safety sweep re-stamps a row stored while its partition changed owner, however long after the
/// flip it runs and whether or not the flip is still recorded (#3440). Twin on the EF Core driver:
/// <c>IntakeRestampSqlTests</c>. This driver does not build the split intake indexes itself, so without them the
/// bounded check alone finds a row whose flip is forgotten.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1960_AFlipStaysOpenUntilASweepHasReStampedIt.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/CoalesceSql.cs</code-under-test>
[Category("Integration")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the table, its key column and the store function vary, each one of this class's constants. Every value is a bound parameter.")]
public class DapperIntakeRestampTests : PostgresTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const string OUTBOX = "wh_outbox";
  private const string INBOX = "wh_inbox_state";
  private const string PERSPECTIVE_WORK = "wh_perspective_events";
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");
  private static readonly Guid _gone = new("00000000-0000-0000-0000-0000000000ff");

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE_WORK)]
  public async Task AStoreThatCommitsAfterAFlip_IsReStampedAndClaimed_HoweverLateTheFirstSweepRunsAsync(string table) {
    await using var conn = await _openAsync();
    await _buildIntakeIndexesAsync(conn);
    var role = await _mapModeAsync(conn);
    await _publishAsync(conn, role, [_a, _b]);
    await using var storer = await _openAsync();
    await using var store = await storer.BeginTransactionAsync();
    var raced = await _storeAsync(storer, table, store);
    await _handOverAsync(conn);
    await store.CommitAsync();
    await conn.ExecuteAsync("""
      UPDATE wh_partition_flips SET flipped_at = flipped_at - INTERVAL '3 hours';
      UPDATE wh_outbox SET created_at = created_at - INTERVAL '3 hours';
      UPDATE wh_inbox_state SET received_at = received_at - INTERVAL '3 hours';
      UPDATE wh_perspective_events SET created_at = created_at - INTERVAL '3 hours';
      """);
    var before = await _ownerAsync(conn, table, raced);
    await _claimAsync(conn, _b);
    var takenBefore = await _holderAsync(conn, table, raced);

    _ = await _coordinator().ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10));

    await Assert.That(before).IsEqualTo(_a);
    await Assert.That(takenBefore).IsNull().Because("the partition's owner does not read a row that names another");
    await Assert.That(await _ownerAsync(conn, table, raced)).IsEqualTo(_b);
    await _claimAsync(conn, _b);
    await Assert.That(await _holderAsync(conn, table, raced)).IsEqualTo(_b);
  }

  [Test]
  [Arguments(OUTBOX)]
  [Arguments(INBOX)]
  [Arguments(PERSPECTIVE_WORK)]
  public async Task ARowWhoseFormerOwnerHasNoFlipRecord_IsRecoveredAsync(string table) {
    await using var conn = await _openAsync();
    var role = await _mapModeAsync(conn);
    await _publishAsync(conn, role, [_a, _b]);
    await _handOverAsync(conn);
    var stranded = await _storeAsync(conn, table, null);
    await conn.ExecuteAsync($"UPDATE {table} SET intake_owner = @_gone WHERE {_key(table)} = @stranded; DELETE FROM wh_partition_flips", new { _gone, stranded });

    _ = await _coordinator().ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10));

    await Assert.That(await _ownerAsync(conn, table, stranded)).IsEqualTo(_b);
  }

  [Test]
  public async Task ReleaseMatured_OfASingleWhosePartitionMovedWhileItWasParked_LeavesItToThePartitionsOwnerAsync() {
    await using var conn = await _openAsync();
    await _buildIntakeIndexesAsync(conn);
    var role = await _mapModeAsync(conn);
    var single = await _storeAsync(conn, OUTBOX, null);
    await conn.ExecuteAsync("UPDATE wh_outbox SET coalesce_group = 'group-moved', scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @single", new { single });
    await _publishAsync(conn, role, [_a, _b]);
    await _handOverAsync(conn);

    var whileParked = await _ownerAsync(conn, OUTBOX, single);

    var released = await _coordinator().ReleaseMaturedCoalesceAsync("group-moved");
    var afterwards = await _ownerAsync(conn, OUTBOX, single);
    await _claimAsync(conn, _b);

    await Assert.That(whileParked).IsEqualTo(_a).Because("the flip passes over a parked single");
    await Assert.That(released).IsEqualTo(1);
    await Assert.That(afterwards).IsNull().Because("every claimer reads a row that names no owner");
    await Assert.That(await _holderAsync(conn, OUTBOX, single)).IsEqualTo(_b);
  }

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance", Justification = "Deliberate: the interface is what the maintenance worker calls through, so an unimplemented member reaches its default here as it does there.")]
  private IWorkCoordinator _coordinator() =>
    new DapperWorkCoordinator(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static string _key(string table) => table == PERSPECTIVE_WORK ? "event_work_id" : "message_id";

  private static Task<Guid?> _ownerAsync(NpgsqlConnection conn, string table, Guid id) =>
    conn.ExecuteScalarAsync<Guid?>($"SELECT intake_owner FROM {table} WHERE {_key(table)} = @id", new { id });

  private static Task<Guid?> _holderAsync(NpgsqlConnection conn, string table, Guid id) =>
    conn.ExecuteScalarAsync<Guid?>($"SELECT instance_id FROM {table} WHERE {_key(table)} = @id", new { id });

  /// <summary>The split intake indexes: a claim reads the outbox, inbox events and perspective work by intake owner once they are built.</summary>
  private static async Task _buildIntakeIndexesAsync(NpgsqlConnection conn) {
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is OUTBOX or INBOX or PERSPECTIVE_WORK)) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
  }

  /// <summary>Stores one row through the table's store function on a stream in an odd partition (B's under [A, B]).</summary>
  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, string table, NpgsqlTransaction? transaction) {
    Guid stream;
    do {
      stream = TrackedGuid.New();
    } while (await conn.ExecuteScalarAsync<int>("SELECT compute_partition(@stream, 10000)", new { stream }, transaction) % 2 == 0);
    var id = (Guid)TrackedGuid.New();
    var (function, json) = table switch {
      OUTBOX => ("store_outbox_messages(@json::jsonb, NULL, NULL, NOW(), 10000)", $$"""
        [{"MessageId":"{{id}}","Destination":"test-topic","MessageType":"TestMessage","EnvelopeType":"MessageEnvelope",
          "Envelope":{"p":{"n":1} },"Metadata":{},"Scope":null,"StreamId":"{{stream}}","IsEvent":false}]
        """),
      INBOX => ("store_inbox_messages(@json::jsonb, NULL, NULL, NOW(), 10000)", $$"""
        [{"MessageId":"{{id}}","HandlerName":"TestHandler","MessageType":"TestMessage",
          "Envelope":{},"Metadata":{},"Scope":null,"StreamId":"{{stream}}","IsEvent":false}]
        """),
      _ => ("store_perspective_events(@json::jsonb, NULL, NULL, NOW(), 10000)",
        $$"""[{"StreamId":"{{stream}}","PerspectiveName":"Test.Perspective","EventId":"{{id}}"}]"""),
    };
    await conn.ExecuteAsync($"SELECT count(*) FROM {function}", new { json }, transaction);
    return table == PERSPECTIVE_WORK
      ? await conn.ExecuteScalarAsync<Guid>("SELECT event_work_id FROM wh_perspective_events WHERE event_id = @id", new { id }, transaction)
      : id;
  }

  private static Task<int> _claimAsync(NpgsqlConnection conn, Guid instance) => conn.ExecuteAsync("""
    SELECT count(*) FROM claim_work(
      p_instance_id => @instance, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
      p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
    """, new { instance });

  private static async Task<long> _mapModeAsync(NpgsqlConnection conn) {
    foreach (var instance in new[] { _a, _b }) {
      await conn.ExecuteAsync("SELECT record_heartbeat(@instance, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
        new { instance, metadata = SUPPORTS_MAP });
    }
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

  private static Task<int> _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) =>
    conn.ExecuteAsync("SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')",
      new { role = PartitionAssignerOptions.ROLE, a = _a, epoch, members });

  private static Task<int> _handOverAsync(NpgsqlConnection conn) => conn.ExecuteAsync("""
    SELECT count(*) FROM wh_acknowledge_handover(@a,
      (SELECT array_agg(h.partition_number) FROM wh_partitions_handing_over(@a) h),
      (SELECT array_agg(h.epoch) FROM wh_partitions_handing_over(@a) h))
    """, new { a = _a });
}
