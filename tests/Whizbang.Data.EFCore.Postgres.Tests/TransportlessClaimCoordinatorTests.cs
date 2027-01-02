// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The EF Core coordinator tells the store whether its instance has a transport (#3426): its claim passes
/// <see cref="ClaimWorkRequest.HasTransport"/> to claim_work (p_has_transport), and the drain's fetch and continuation
/// pass the fact they are called with. An instance with none leases only the outbox rows it can deliver, the ones with
/// no destination, and is not held behind a row that needs a transport.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#an-instance-with-no-transport</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ClaimWorkCall.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1840_AnInstanceWithNoTransportClaimsOnlyWhatItCanDeliver.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class TransportlessClaimCoordinatorTests : EFCoreTestBase {
  [Test]
  public async Task ACoordinatorsClaim_SaysWhetherTheInstanceHasATransport_AndOneWithNoneLeasesOnlyWhatItCanDeliverAsync() {
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    var transportless = Guid.CreateVersion7();
    var transported = Guid.CreateVersion7();
    var sentStream = Guid.CreateVersion7();
    var localStream = Guid.CreateVersion7();
    var sent = await _insertAsync(conn, sentStream, "test-topic");
    var local = await _insertAsync(conn, localStream, null);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());

    var withNone = await coordinator.ClaimWorkAsync(_request(transportless) with { HasTransport = false });
    var sentAfterTheFirstClaim = await _stateAsync(conn, sent);
    var withOne = await coordinator.ClaimWorkAsync(_request(transported));

    await Assert.That(withNone.OutboxStreamIds).IsEquivalentTo([localStream])
      .Because("the claim of an instance with no transport leases only the row with no destination");
    await Assert.That(sentAfterTheFirstClaim).IsEqualTo(((Guid?)null, 0))
      .Because("the row that needs a transport is left unleased and uncharged");
    await Assert.That(await _stateAsync(conn, local)).IsEqualTo(((Guid?)transportless, 1));
    await Assert.That(withOne.OutboxStreamIds).IsEquivalentTo([sentStream])
      .Because("a request that says nothing claims as an instance with a transport: it takes the row that was left");
    await Assert.That(await _stateAsync(conn, sent)).IsEqualTo(((Guid?)transported, 1));
  }

  [Test]
  public async Task TheDrainsFetchAndContinuation_ForAnInstanceWithNoTransport_PassTheRowsThatNeedOneAsync() {
    await using var ctx = CreateDbContext();
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    var stream = Guid.CreateVersion7();
    var sentFirst = await _insertAsync(conn, stream, "test-topic");
    var local2 = await _insertAsync(conn, stream, null);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    // The claim leases the stream's deliverable row; two more rows are emitted after it, for the continuation to walk.
    _ = await coordinator.ClaimWorkAsync(_request(instance) with { HasTransport = false });
    var sentBetween = await _insertAsync(conn, stream, "test-topic");
    var local4 = await _insertAsync(conn, stream, null);

    var heldBack = await coordinator.FetchOutboxBatchAsync([stream], instance, 100, maxBytes: null);
    var fetched = await coordinator.FetchOutboxBatchAsync([stream], instance, 100, maxBytes: null, hasTransport: false);
    var continued = await coordinator.ContinueOutboxStreamsAsync(
      [new OutboxStreamCursor(stream, local2) { LastPublishedPosition = fetched[0].StreamPosition }], instance, runLength: 10, maxBytes: null,
      hasTransport: false);

    await Assert.That(heldBack).IsEmpty()
      .Because("a fetch that is not told the instance has no transport gates the stream on its first row, as before");
    await Assert.That(fetched.Select(r => r.MessageId)).IsEquivalentTo([local2])
      .Because("told so, the fetch returns the leased row past the row that needs a transport");
    await Assert.That(continued.Select(r => r.MessageId)).IsEquivalentTo([local4])
      .Because("and the continuation skips the next such row and leases the row behind it");
    await Assert.That(await _stateAsync(conn, sentFirst)).IsEqualTo(((Guid?)null, 0));
    await Assert.That(await _stateAsync(conn, sentBetween)).IsEqualTo(((Guid?)null, 0));
    await Assert.That(await coordinator.ContinueOutboxStreamsAsync([], instance, runLength: 10, maxBytes: null, hasTransport: false)).IsEmpty();
    await Assert.That(await coordinator.FetchOutboxBatchAsync([], instance, 100, maxBytes: null, hasTransport: false)).IsEmpty();
  }

  private static ClaimWorkRequest _request(Guid instance) =>
    new(instance, "transportless-svc", "host", 1, MaxStreams: 10, MaxOutboxAcquireRows: 10, OutboxRunLength: 3);

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid stream, string? destination) {
    var id = Guid.CreateVersion7();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      VALUES (@id, @destination, 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, 0)
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(destination), NpgsqlTypes.NpgsqlDbType.Varchar) { Value = (object?)destination ?? DBNull.Value });
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task<(Guid? Holder, int Attempts)> _stateAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT instance_id, attempts FROM wh_outbox WHERE message_id = @id";
    cmd.Parameters.AddWithValue(nameof(id), id);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (await reader.IsDBNullAsync(0) ? null : reader.GetGuid(0), reader.GetInt32(1));
  }
}
