// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper coordinator's inbox store reports how many stored messages became work the receiving instance could claim
/// now (#2958), as the EF Core coordinator's does: new rows, not settled on receive and not duplicates, and with
/// ownership by map only those in a partition the instance owns.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#what-wakes-the-claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperInboxStoreWorkForInstanceTests : PostgresTestBase {
  private const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";
  private const int PARTITIONS = 2;
  private static readonly Guid _a = new("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid _b = new("00000000-0000-0000-0000-00000000000b");

  [Test]
  public async Task NewMessages_AreWorkForTheInstanceAsync() {
    var report = await _build().StoreInboxMessagesForInstanceAsync([_message(), _message()], PARTITIONS, _a, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(2);
    await Assert.That(report.Observations).IsEmpty();
  }

  [Test]
  public async Task AMessageSettledOnReceive_IsNoWorkAsync() {
    var report = await _build().StoreInboxMessagesForInstanceAsync(
      [_message(discardedOnReceive: "no local consumer")], PARTITIONS, _a, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(0)
      .Because("a row settled on receive is processed as it arrives; no claim takes it (242)");
  }

  [Test]
  public async Task ARedelivery_IsNoWork_AndItsObservationIsReadWhenAskedAsync() {
    var coordinator = _build();
    var repeated = _message();
    _ = await coordinator.StoreInboxMessagesForInstanceAsync([repeated], PARTITIONS, _a, readObservations: true);

    var report = await coordinator.StoreInboxMessagesForInstanceAsync([repeated, _message()], PARTITIONS, _a, readObservations: true);

    await Assert.That(report.WorkForInstance).IsEqualTo(1).Because("the duplicate is not new work; the fresh message is");
    await Assert.That(report.Observations.Select(o => o.MessageId)).IsEquivalentTo([repeated.MessageId]);
  }

  [Test]
  public async Task AnEmptyDelivery_IsNoWork_WithoutAStoreAsync() {
    var report = await _build().StoreInboxMessagesForInstanceAsync([], PARTITIONS, _a, readObservations: true);

    await Assert.That(report.WorkForInstance).IsEqualTo(0);
    await Assert.That(report.Observations).IsEmpty();
  }

  [Test]
  public async Task InMapMode_OnlyRowsInAPartitionTheInstanceOwns_AreItsWorkAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _twoOwnerMapAsync(conn);
    var mine = await _streamInPartitionAsync(conn, 0);
    var peers = await _streamInPartitionAsync(conn, 1);

    var report = await _build().StoreInboxMessagesForInstanceAsync(
      [_message(mine), _message(peers), _message(peers)], PARTITIONS, _a, readObservations: false);

    await Assert.That(report.WorkForInstance).IsEqualTo(1)
      .Because("with ownership by map only the partition's owner claims its rows (wh_i_own)");
  }

  // Through the interface, as the transport consumer calls it: the store is reached through the interface member.
#pragma warning disable CA1859 // Use concrete types when possible for improved performance
  private IWorkCoordinator _build() =>
    new DapperWorkCoordinator(ConnectionString, new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default },
      NullLogger<DapperWorkCoordinator>.Instance);
#pragma warning restore CA1859

  private static InboxMessage _message(Guid? stream = null, string? discardedOnReceive = null) {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement>(MessageId.From(messageId), JsonElement.Parse("{\"p\":1}"), []);
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "WakeHandler",
      Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.X, Test]], Whizbang.Core",
      MessageType = "Test.X, Test",
      StreamId = stream ?? (Guid)TrackedGuid.New(),
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
      DiscardedOnReceive = discardedOnReceive,
    };
  }

  private static async Task<Guid> _streamInPartitionAsync(NpgsqlConnection conn, int partition) {
    while (true) {
      var stream = (Guid)TrackedGuid.New();
      if (await conn.ExecuteScalarAsync<int>("SELECT compute_partition(@stream, @n)", new { stream, n = PARTITIONS }) == partition) {
        return stream;
      }
    }
  }

  /// <summary>A owns the even partitions and B the odd ones, with ownership by map on.</summary>
  private static async Task _twoOwnerMapAsync(NpgsqlConnection conn) {
    foreach (var instance in new[] { _a, _b }) {
      await conn.ExecuteAsync("SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
        new { inst = instance, metadata = SUPPORTS_MAP });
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
    await _publishAsync(conn, epoch, [_a, _b]);
  }

  private static async Task _publishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await conn.ExecuteAsync("SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')",
      new { role = PartitionAssignerOptions.ROLE, a = _a, epoch, members });
    await conn.ExecuteAsync("""
      UPDATE wh_partition_ownership
      SET owner_instance_id = next_owner_instance_id, epoch = epoch + 1, state = 'active',
          next_owner_instance_id = NULL, handover_deadline = NULL
      WHERE state = 'handing_over'
      """);
  }
}
