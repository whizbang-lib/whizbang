// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The EF Core coordinator's inbox store reports how many stored messages became work the receiving instance could claim
/// now (#2958): new rows, not settled on receive and not duplicates, and with ownership by map only those in a partition
/// the instance owns. The transport consumer wakes its claim loop only when that is above zero.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#what-wakes-the-claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class InboxStoreWorkForInstanceSqlTests : EFCoreTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int PARTITIONS = 2;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");

  [Test]
  public async Task NewMessages_AreWorkForTheInstanceAsync() {
    await using var ctx = CreateDbContext();

    var report = await _build(ctx).StoreInboxMessagesForInstanceAsync(
      [_message(), _message()], PARTITIONS, _a, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(2);
    await Assert.That(report.Observations).IsEmpty();
  }

  [Test]
  public async Task AMessageSettledOnReceive_IsNoWorkAsync() {
    await using var ctx = CreateDbContext();

    var report = await _build(ctx).StoreInboxMessagesForInstanceAsync(
      [_message(discardedOnReceive: "no local consumer")], PARTITIONS, _a, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(0)
      .Because("a row settled on receive is processed as it arrives; no claim takes it (242)");
  }

  [Test]
  public async Task ARedelivery_IsNoWork_AndItsObservationIsReadWhenAskedAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _build(ctx);
    var repeated = _message();
    _ = await coordinator.StoreInboxMessagesForInstanceAsync([repeated], PARTITIONS, _a, readObservations: true);

    var report = await coordinator.StoreInboxMessagesForInstanceAsync([repeated, _message()], PARTITIONS, _a, readObservations: true);

    await Assert.That(report.WorkForInstance).IsEqualTo(1).Because("the duplicate is not new work; the fresh message is");
    await Assert.That(report.Observations.Select(o => o.MessageId)).IsEquivalentTo([repeated.MessageId])
      .Because("the observations are the same the store with observations reads");
  }

  [Test]
  public async Task AnEmptyDelivery_IsNoWork_WithoutAStoreAsync() {
    await using var ctx = CreateDbContext();

    var report = await _build(ctx).StoreInboxMessagesForInstanceAsync([], PARTITIONS, _a, readObservations: true);

    await Assert.That(report.WorkForInstance).IsEqualTo(0);
    await Assert.That(report.Observations).IsEmpty();
  }

  [Test]
  public async Task InsideTheCallersTransaction_TheWorkIsCounted_AndCommittedWithItAsync() {
    await using var ctx = CreateDbContext();
    var message = _message();
    await using (var tx = await ctx.Database.BeginTransactionAsync()) {
      var report = await _build(ctx).StoreInboxMessagesForInstanceAsync([message], PARTITIONS, _a, readObservations: false);
      await Assert.That(report.WorkForInstance).IsEqualTo(1);
      await tx.CommitAsync();
    }

    await using var conn = await _openAsync();
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_inbox_state WHERE message_id = @m", ("m", message.MessageId)))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task InMapMode_OnlyRowsInAPartitionTheInstanceOwns_AreItsWorkAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    var mine = await _streamInPartitionAsync(conn, 0);
    var peers = await _streamInPartitionAsync(conn, 1);
    await using var ctx = CreateDbContext();

    var report = await _build(ctx).StoreInboxMessagesForInstanceAsync(
      [_message(mine), _message(peers), _message(peers)], PARTITIONS, _a, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(1)
      .Because("with ownership by map only the partition's owner claims its rows (wh_i_own); B's rows wake B through the store's ring");
  }

  [Test]
  public async Task InMapMode_AMessageWithoutAStream_IsWorkForAnyInstanceAsync() {
    await using var conn = await _openAsync();
    await _twoOwnerMapAsync(conn);
    await using var ctx = CreateDbContext();

    var report = await _build(ctx).StoreInboxMessagesForInstanceAsync(
      [_message(Guid.Empty)], PARTITIONS, _b, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(1).Because("work without a partition is anyone's (wh_i_own answers 0)");
  }

  // --- helpers ------------------------------------------------------------------------------------

  // Through the interface, as the transport consumer calls it.
  private static IWorkCoordinator _build(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());

  private static InboxMessage _message(Guid? stream = null, string? discardedOnReceive = null) {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"p\":1}"), []);
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "WakeHandler",
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
      MessageType = "Test.X, Test",
      StreamId = stream == Guid.Empty ? null : stream ?? (Guid)TrackedGuid.New(),
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
      DiscardedOnReceive = discardedOnReceive,
    };
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>A stream the store places in <paramref name="partition"/> of <see cref="PARTITIONS"/>.</summary>
  private static async Task<Guid> _streamInPartitionAsync(NpgsqlConnection conn, int partition) {
    while (true) {
      var stream = (Guid)TrackedGuid.New();
      if (await _scalarAsync<int>(conn, "SELECT compute_partition(@s, @n)", ("s", stream), ("n", PARTITIONS)) == partition) {
        return stream;
      }
    }
  }

  /// <summary>A owns the even partitions and B the odd ones, with ownership by map on.</summary>
  private static async Task _twoOwnerMapAsync(NpgsqlConnection conn) {
    foreach (var instance in (Guid[])[_a, _b]) {
      await _execAsync(conn, "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
        ("inst", instance), ("metadata", SUPPORTS_MAP));
    }
    var epoch = Convert.ToInt64(await _scalarAsync<object>(conn,
      "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'",
      ("role", PartitionAssignerOptions.ROLE), ("a", _a)), CultureInfo.InvariantCulture);
    await _publishAsync(conn, epoch, [_a]);
    var answer = await _scalarAsync<string>(conn, "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)",
      ("role", PartitionAssignerOptions.ROLE), ("a", _a), ("epoch", epoch));
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
    await _publishAsync(conn, epoch, [_a, _b]);
  }

  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')";
      cmd.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
      cmd.Parameters.AddWithValue("a", _a);
      cmd.Parameters.AddWithValue(nameof(epoch), epoch);
      cmd.Parameters.Add(new NpgsqlParameter(nameof(members), NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = members });
      await cmd.ExecuteNonQueryAsync();
    }
    await _execAsync(conn, """
      UPDATE wh_partition_ownership
      SET owner_instance_id = next_owner_instance_id, epoch = epoch + 1, state = 'active',
          next_owner_instance_id = NULL, handover_deadline = NULL
      WHERE state = 'handing_over'
      """);
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
