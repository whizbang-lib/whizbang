// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3421 against the real store: a row that arrives behind one whose attempt failed is not dispatched before that one's
/// retry, first because the drain passes it over while the failure waits to be stored, then because the store's fetch holds
/// it back until the retry is claimed (#3346). It goes out with the retry, in order, and waiting costs it no attempt.
/// </summary>
/// <remarks>
/// The drain, the held rows, the claim, the fetch and the failure's write are the real ones; the test takes the place of the
/// dispatch, so a row is dispatched exactly when the drain queues it. A row the failed one's own drain had queued already is
/// not held back: <see cref="StorageChanges.StorageChangeHandlingTests"/> shows that one.
/// </remarks>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1800_TheInboxDrainDispatchesAStreamOnlyAsAPrefix.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class InboxRowsBehindAFailedOneTests : EFCoreTestBase {
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ARowBehindAFailedOne_IsDispatchedAfterItsRetry_AndIsNotChargedForTheWaitAsync(bool isEvent, CancellationToken cancellationToken) {
    var instance = new Instance();
    var stream = (Guid)TrackedGuid.New();
    var rows = new InboxChannelWriter();
    await using var conn = await HolderReleaseFixture.OpenAsync(ConnectionString);
    await HolderReleaseFixture.HeartbeatAsync(conn, instance.InstanceId);
    await using var provider = new ServiceCollection()
      .AddScoped(_ => CreateDbContext())
      .AddScoped<IWorkCoordinator>(static sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()))
      .BuildServiceProvider();
    var streams = new DrainChannel();
    using var drain = new InboxDrainWorker(provider.GetRequiredService<IServiceScopeFactory>(), instance, streams, rows,
      Options.Create(new InboxDrainWorkerOptions { Enabled = true }), JsonContextRegistry.CreateCombinedOptions(), NullLogger<InboxDrainWorker>.Instance);
    await drain.StartAsync(cancellationToken);

    // The first row is dispatched and fails; the second arrives, and is leased, before the failure is stored.
    var first = await _insertAsync(conn, stream, isEvent, arrival: 0);
    _ = await _claimAsync(conn, instance.InstanceId);
    var firstRun = await _drainAsync(streams, rows, stream, cancellationToken);
    _ = rows.TryBeginDispatch(first);
    _ = rows.HoldUntilFailureLands(first);
    var second = await _insertAsync(conn, stream, isEvent, arrival: 1);
    _ = await _claimAsync(conn, instance.InstanceId);
    var leasedBehind = await _stateAsync(conn, second);
    var whileTheFailureIsPending = await _drainAsync(streams, rows, stream, cancellationToken);

    await using (var scope = provider.CreateAsyncScope()) {
      await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>().ReportFailuresAsync(WorkCategory.Inbox,
        [new MessageFailure { MessageId = first, CompletedStatus = MessageProcessingStatus.Stored, Error = "boom" }], cancellationToken);
    }
    rows.ReleaseLandedFailure(first);
    var failed = await _stateAsync(conn, first);
    var offeredDuringTheBackoff = await _claimAsync(conn, instance.InstanceId);
    var duringTheBackoff = await _drainAsync(streams, rows, stream, cancellationToken);

    await HolderReleaseFixture.ExecAsync(conn, "UPDATE wh_inbox_state SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @m", ("m", first));
    var offeredWithTheRetry = await _claimAsync(conn, instance.InstanceId);
    var withTheRetry = await _drainAsync(streams, rows, stream, cancellationToken);
    await drain.StopAsync(CancellationToken.None);

    await Assert.That(firstRun).IsEquivalentTo([(first, 1)], CollectionOrdering.Matching);
    await Assert.That(leasedBehind).IsEqualTo((true, 1, false)).Because("precondition: the claim leased the second row, so only the drain can pass it over");
    await Assert.That(whileTheFailureIsPending).IsEmpty();
    await Assert.That(failed).IsEqualTo((false, 1, true)).Because("precondition: the failure released the first row and set its backoff");
    await Assert.That(offeredDuringTheBackoff).IsEmpty();
    await Assert.That(duringTheBackoff).IsEmpty().Because("the store returns nothing that stands behind a row waiting for its retry");
    await Assert.That(offeredWithTheRetry).IsEquivalentTo([stream]).Because("a stream passed over is offered again");
    await Assert.That(withTheRetry).IsEquivalentTo([(first, 2), (second, 1)], CollectionOrdering.Matching)
      .Because("the retry goes first, and the row that waited is still on its first attempt");
  }

  /// <summary>Offers the stream to the drain, as a claim does, and returns what it queued: each row and its attempt.</summary>
  private static async Task<List<(Guid, int)>> _drainAsync(DrainChannel streams, InboxChannelWriter rows, Guid stream, CancellationToken ct) {
    await streams.WriteAsync(stream, ct);
    _ = await streams.Drained.ReadAsync(ct);
    var queued = new List<(Guid, int)>();
    while (rows.Reader.TryRead(out var work)) {
      queued.Add((work.MessageId, work.Attempts));
    }
    return queued;
  }

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, Guid stream, bool isEvent, int arrival) {
    var id = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    var data = JsonSerializer.Serialize(envelope, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));
    // An event is stored already, so the store pass leaves it alone.
    await HolderReleaseFixture.ExecAsync(conn, """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'handler', 'System.Text.Json.JsonElement, System.Text.Json', @data::jsonb, '{}',
                NOW() - INTERVAL '1 minute' + @arrival * INTERVAL '1 second', @stream, @event, 150)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, chain_emitted_at)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, 0, CASE WHEN is_event THEN NOW() END FROM m
      """, ("id", id), ("data", data), (nameof(arrival), arrival), (nameof(stream), stream), ("event", isEvent));
    return id;
  }

  /// <summary>Whether the row is leased, the attempts charged to it, and whether it waits for a retry.</summary>
  private static async Task<(bool Leased, int Attempts, bool WaitsForRetry)> _stateAsync(NpgsqlConnection conn, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(lease_expiry > NOW(), FALSE), attempts, COALESCE(scheduled_for > NOW(), FALSE) FROM wh_inbox_state WHERE message_id = @m
      """;
    cmd.Parameters.AddWithValue("m", messageId);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetBoolean(0), reader.GetInt32(1), reader.GetBoolean(2));
  }

  /// <summary>The claim a drain-storing instance runs; the streams it offers the drain.</summary>
  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT DISTINCT work_stream_id FROM claim_work(
        p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_drain_stores => TRUE)
      WHERE work_stream_id IS NOT NULL
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    var offered = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      offered.Add(reader.GetGuid(0));
    }
    return offered;
  }

  /// <summary>The drain's streams, and a signal each time one is drained.</summary>
  private sealed class DrainChannel : IInboxDrainChannel {
    private readonly Channel<Guid> _streams = Channel.CreateUnbounded<Guid>();
    private readonly Channel<Guid> _drained = Channel.CreateUnbounded<Guid>();
    public ChannelReader<Guid> Reader => _streams.Reader;
    public ChannelReader<Guid> Drained => _drained.Reader;
    public ValueTask WriteAsync(Guid streamId, CancellationToken cancellationToken = default) => _streams.Writer.WriteAsync(streamId, cancellationToken);
    public bool TryWrite(Guid streamId) => _streams.Writer.TryWrite(streamId);
    public void MarkDrained(Guid streamId) => _drained.Writer.TryWrite(streamId);
  }

  private sealed class Instance : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }
}
