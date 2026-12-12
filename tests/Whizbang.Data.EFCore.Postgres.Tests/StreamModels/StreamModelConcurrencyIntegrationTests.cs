// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>
/// Optimistic concurrency end to end against real PostgreSQL (#2659): a receptor reads its stream through IStreamModel and
/// returns its event, with nothing about versions in its code. Two handlings that read the same version race to append;
/// the first to commit wins. A local caller of the loser gets <see cref="StreamVersionConflictException"/>; an inbox
/// delivery of the loser fails its attempt, and its redelivery reads the stream again and appends.
/// </summary>
/// <remarks>
/// The race is made deterministic with gates: each handling signals once it has read, and waits until the test releases it,
/// so the order of the reads and the commits is the test's, never the scheduler's.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamReads.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
[Category("Integration")]
[Category("Shard5")]
public class StreamModelConcurrencyIntegrationTests : EFCoreTestBase {
  [Test]
  public async Task TwoLocalSendsThatReadTheSameVersion_TheFirstToCommitWins_AndTheOtherCallerGetsTheConflictAsync() {
    using var caller = StreamModelHost.AsTenant("tenant-a");
    var gates = new RowGates();
    await using var provider = StreamModelHost.Compose(CreateDbContext, services => services.AddSingleton(gates));
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });

    var first = Task.Run(async () => await dispatcher.SendAsync(new GatedAddRow { ListId = listId, Row = "b" }));
    await gates.ReadOf("b").WaitAsync(OutboxDrainHarness.SignalTimeout);
    var second = Task.Run(async () => await dispatcher.SendAsync(new GatedAddRow { ListId = listId, Row = "c" }));
    await gates.ReadOf("c").WaitAsync(OutboxDrainHarness.SignalTimeout);
    gates.Release("b");
    await first;
    gates.Release("c");
    var conflict = await Assert.ThrowsAsync<StreamVersionConflictException>(async () => await second);

    await Assert.That(conflict!.StreamId).IsEqualTo(listId);
    await Assert.That(conflict.ExpectedVersion).IsEqualTo(1L).Because("both read the stream after its first event");
    await Assert.That(conflict.ActualVersion).IsEqualTo(2L).Because("the first to commit moved it");
    await Assert.That(await _rowsAsync(listId)).IsEquivalentTo(["a", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("exactly one of the two appends at the same observed version is stored");

    // The caller retries: the new handling reads the stream again, sees b, and appends after it.
    await dispatcher.SendAsync(new GatedAddRow { ListId = listId, Row = "c" });

    await Assert.That(await _rowsAsync(listId)).IsEquivalentTo(["a", "b", "c"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AnAppendThatReadNothing_IsNotChecked_AndAppendsAsBeforeAsync() {
    using var caller = StreamModelHost.AsTenant("tenant-a");
    await using var provider = StreamModelHost.Compose(CreateDbContext);
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });

    // Published outside any handling: no read, no version, stored as before.
    await dispatcher.PublishAsync(new RowAdded { ListId = listId, Row = "b" });

    await Assert.That(await _rowsAsync(listId)).IsEquivalentTo(["a", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AnInboxDeliveryThatLostTheRace_FailsItsAttempt_AndItsRedeliveryReadsAgainAndAppendsAsync() {
    var gates = new RowGates();
    var runs = new GatedRunObserver();
    // The delivery carries no caller's scope, which is not what is under test, so the stream model reads across scopes
    await using var provider = StreamModelHost.Compose(CreateDbContext, services => services
      .AddSingleton(gates)
      .AddSingleton<IReceptorFiringObserver>(runs)
      .Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }))
      .Configure<Whizbang.Core.Configuration.WhizbangCoreOptions>(o => o.DefaultQueryScope = Whizbang.Core.Lenses.QueryScope.Global));
    var dispatcher = provider.GetRequiredService<IDispatcher>();
    var listId = TrackedGuid.New().Value;
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "a" });
    var inbox = new QueuedInbox();
    var failures = new SignalingFailureChannel();
    var work = _inboxWork(new GatedAddRow { ListId = listId, Row = "b" });
    await using var worker = _worker(provider, inbox, failures);

    await worker.StartAsync();
    await inbox.WriteAsync(work);
    await gates.ReadOf("b").WaitAsync(OutboxDrainHarness.SignalTimeout);
    // Another writer appends to the stream while the delivery holds its read
    await dispatcher.SendAsync(new AddRow { ListId = listId, Row = "x" });
    gates.Release("b");
    var failure = await failures.First.WaitAsync(OutboxDrainHarness.SignalTimeout);

    await Assert.That(failure.MessageId).IsEqualTo(work.MessageId);
    await Assert.That(failure.Reason).IsEqualTo(MessageFailureReason.StreamVersionConflict)
      .Because("the attempt failed on the conflict, so the row is retried, not completed or dead-lettered as poison");
    await Assert.That(failure.Error).Contains("expected version 1");
    await Assert.That(await _rowsAsync(listId)).IsEquivalentTo(["a", "x"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

    // The redelivery: the inbox hands the row out again, the handling folds the stream again (now with x) and appends.
    await inbox.WriteAsync(work with { Attempts = 2 });
    await runs.Succeeded.WaitAsync(OutboxDrainHarness.SignalTimeout);

    await Assert.That(runs.Runs[0]).IsTypeOf<StreamVersionConflictException>();
    await Assert.That(await _rowsAsync(listId)).IsEquivalentTo(["a", "x", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  /// <summary>The rows the stream's stored events add, in stream order.</summary>
  private async Task<List<string>> _rowsAsync(Guid listId) {
    await using var dbContext = CreateDbContext();
    var connection = (Npgsql.NpgsqlConnection)dbContext.Database.GetDbConnection();
    await connection.OpenAsync();
    await using var command = new Npgsql.NpgsqlCommand(
      "SELECT COALESCE(b.event_data->>'Row', b.event_data->>'row') FROM wh_event_store e "
      + "JOIN wh_event_body b ON b.event_id = e.event_id WHERE e.stream_id = @stream ORDER BY e.version", connection);
    command.Parameters.AddWithValue("stream", listId);
    var rows = new List<string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetString(0));
    }
    return rows;
  }

  private static InboxWork _inboxWork(GatedAddRow command) {
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var messageId = MessageId.New();
    var payload = JsonSerializer.SerializeToElement(command, jsonOptions.GetTypeInfo(typeof(GatedAddRow)));
    return new InboxWork {
      MessageId = messageId.Value,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = messageId,
        Payload = payload,
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
      },
      MessageType = TypeNameFormatter.AssemblyQualifiedName(typeof(GatedAddRow)),
      StreamId = command.ListId,
      PartitionNumber = 0,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };
  }

  private static StartedWorker _worker(IServiceProvider receiver, QueuedInbox inbox, IFailureChannel failures) =>
    new(new InboxDispatchWorker(
      scopeFactory: receiver.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: receiver.GetRequiredService<IServiceInstanceProvider>(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: new DiscardingCommitChannel(),
      failureChannel: failures,
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: receiver.GetRequiredService<ILifecycleMessageDeserializer>(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 30, MaxRenewalsPerWork = 6 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 60 }),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance,
        new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      leaseRegistry: new LeaseRegistry()));

  /// <summary>Starts and stops the worker around a test.</summary>
  private sealed class StartedWorker(InboxDispatchWorker worker) : IAsyncDisposable {
    private readonly CancellationTokenSource _stopping = new();

    public Task StartAsync() => worker.StartAsync(_stopping.Token);

    public async ValueTask DisposeAsync() {
      await _stopping.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
      _stopping.Dispose();
    }
  }

  private sealed class QueuedInbox : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class DiscardingCommitChannel : IInboxHandlerCommitChannel {
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  /// <summary>Signals the first failure the worker routes.</summary>
  private sealed class SignalingFailureChannel : IFailureChannel {
    private readonly TaskCompletionSource<MessageFailure> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentBag<MessageFailure> All { get; } = [];
    public Task<MessageFailure> First => _first.Task;

    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add(failure);
      _first.TrySetResult(failure);
      return ValueTask.CompletedTask;
    }
  }
}
