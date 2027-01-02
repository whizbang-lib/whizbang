// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A composite is expanded and committed as one step (#737). The dispatcher used to hand the expansion to
/// the batched commit channel and return; until that commit landed the composite row stayed leased and
/// unprocessed, the claim loop re-offered it on every poll, and the dispatcher expanded it again with
/// fresh child ids. Measured: fifteen copies of every inner event. Now the dispatcher commits the composite
/// through the coordinator before it returns, so a composite is never in the "expanded but not committed"
/// state the claim loop can see, and its children never sit in memory between dispatch and commit (#740).
/// The composite meter (#738) counts what happened.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#transactional-expansion</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public partial class InboxDispatchWorkerCompositeCommitTests {

  private sealed class FakeInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "test-svc";
    public string HostName => "test-host";
    public int ProcessId => 42;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private sealed class FakeInboxChannelWriter : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _removed = new();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) => _signal(messageId).TrySetResult();
    /// <summary>Completes when the worker releases <paramref name="messageId"/>; a signal the body emits, never a poll.</summary>
    public Task Released(Guid messageId) => _signal(messageId).Task;
    private TaskCompletionSource _signal(Guid messageId) =>
      _removed.GetOrAdd(messageId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class FakeHandlerCommitChannel : IInboxHandlerCommitChannel {
    public ConcurrentBag<HandlerCommitRequest> All { get; } = [];
    public TaskCompletionSource<HandlerCommitRequest> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      All.Add(request);
      First.TrySetResult(request);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class FakeFailureChannel : IFailureChannel {
    public ConcurrentBag<(WorkCategory Category, MessageFailure Failure)> All { get; } = [];
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add((category, failure));
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>Records every composite commit; can hold the first one open or refuse it.</summary>
  private sealed class RecordingCoordinator : IWorkCoordinator {
    private readonly ConcurrentDictionary<int, TaskCompletionSource<HandlerCommitRequest>> _commits = new();
    public Exception? FailWith { get; set; }
    private int _calls;
    private int _committed;

    public Task CommitHandlerResultAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _calls);
      if (FailWith is not null && call == 1) {
        throw FailWith;
      }
      var ordinal = Interlocked.Increment(ref _committed);
      _signal(ordinal).TrySetResult(request);
      return Task.CompletedTask;
    }

    /// <summary>Completes with the <paramref name="ordinal"/>th successful commit (1-based); a signal the body emits, never a poll.</summary>
    public Task<HandlerCommitRequest> Commit(int ordinal) => _signal(ordinal).Task;
    public int CommittedCount => Volatile.Read(ref _committed);
    public ConcurrentQueue<(LearnedMessageName Name, int CommittedBefore)> Kept { get; } = new();
    public Task KeepLearnedMessageNamesAsync(IReadOnlyCollection<LearnedMessageName> names, CancellationToken cancellationToken = default) {
      foreach (var name in names) {
        Kept.Enqueue((name, CommittedCount));
      }
      return Task.CompletedTask;
    }
    private TaskCompletionSource<HandlerCommitRequest> _signal(int ordinal) =>
      _commits.GetOrAdd(ordinal, static _ => new TaskCompletionSource<HandlerCommitRequest>(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>Completes with the first redelivery reconciliation the worker asks for; a signal the body emits.</summary>
    public TaskCompletionSource<(Guid Origin, IReadOnlyList<Guid> EventIds)> Reconciled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? ReconciledOriginName { get; private set; }
    public int ReconcileCalls => Volatile.Read(ref _reconciles);
    private int _reconciles;

    public Task<IReadOnlyList<RedeliveredBucketPresence>?> AdoptRedeliveredOriginAsync(
        Guid originServiceId, string? originServiceName, IReadOnlyList<Guid> eventIds, IReadOnlyList<long?> commitSequences,
        CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _reconciles);
      ReconciledOriginName = originServiceName;
      Reconciled.TrySetResult((originServiceId, eventIds));
      return Task.FromResult<IReadOnlyList<RedeliveredBucketPresence>?>([]);
    }

    /// <summary>#3246: this store's own service id; empty (unknown) unless a test sets it.</summary>
    public Guid LocalServiceId { get; set; }
    public int LocalServiceIdAsks => Volatile.Read(ref _localServiceIdAsks);
    private int _localServiceIdAsks;
    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _localServiceIdAsks);
      return Task.FromResult(LocalServiceId);
    }

    /// <summary>The domain claims this store holds (#2116); empty unless a test sets them.</summary>
    public IReadOnlyList<IntegrityDomainClaim> Claims { get; set; } = [];
    public Exception? ClaimsFailWith { get; set; }
    public Task<IReadOnlyList<IntegrityDomainClaim>> GetIntegrityDomainClaimsAsync(CancellationToken cancellationToken = default) =>
      ClaimsFailWith is { } failure ? Task.FromException<IReadOnlyList<IntegrityDomainClaim>>(failure) : Task.FromResult(Claims);

    /// <summary>#2867: the known origin each held event's first hop names; empty unless a test sets it.</summary>
    public IReadOnlyDictionary<Guid, Guid> FirstHops { get; set; } = new Dictionary<Guid, Guid>();
    public ConcurrentQueue<IReadOnlyList<Guid>> FirstHopsAsked { get; } = new();
    public Task<IReadOnlyDictionary<Guid, Guid>> GetFirstHopOriginsAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken = default) {
      FirstHopsAsked.Enqueue(eventIds);
      return Task.FromResult(FirstHops);
    }

    /// <summary>#2273: the handled ledger this store answers with; null keeps the interface default (no ledger).</summary>
    public HandledLedgerAnswer? Ledger { get; set; }
    public Exception? LedgerFailWith { get; set; }
    public ConcurrentQueue<IReadOnlyList<Guid>> LedgerAsked { get; } = new();
    public Task<HandledLedgerAnswer> LookupHandledEventsAsync(IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken = default) {
      LedgerAsked.Enqueue(eventIds);
      if (LedgerFailWith is { } failure) {
        return Task.FromException<HandledLedgerAnswer>(failure);
      }
      return Task.FromResult(Ledger ?? HandledLedgerAnswer.NoLedger);
    }

    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private sealed class FakeCompositeDeserializer(ICompositeEvent composite) : ILifecycleMessageDeserializer {
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => composite;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => composite;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => composite;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => composite;
  }

  private sealed class FakeEnvelopeSerializer : IEnvelopeSerializer {
    public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
      var aqn = envelope.Payload!.GetType().AssemblyQualifiedName!;
      var jsonEnv = new MessageEnvelope<JsonElement> {
        DispatchContext = envelope.DispatchContext,
        MessageId = envelope.MessageId,
        Payload = JsonElement.Parse("{}"),
        Hops = envelope.Hops?.ToList() ?? [],
      };
      return new SerializedEnvelope(jsonEnv, $"Whizbang.Core.Observability.MessageEnvelope`1[[{aqn}]], Whizbang.Core", aqn);
    }
    public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => throw new NotSupportedException();
  }

  /// <summary>Discards one type at the receive and inbox gates (the consumer never subscribed to it); keeps the composite itself.</summary>
  private sealed class DiscardOneTypePolicy(string discardedTypeFragment) : IMessageDiscardPolicy {
    public MessageDiscardDecision EvaluateReceive(string payloadClrType, string topic, string subscription) => EvaluateInbox(payloadClrType);
    public MessageDiscardDecision EvaluateInbox(string payloadClrType) =>
      payloadClrType.Contains(discardedTypeFragment, StringComparison.Ordinal)
        ? new(true, MessageDiscardReason.RegistryChanged, "no consumer registered")
        : new(false, MessageDiscardReason.None);
    public MessageDiscardDecision EvaluateOutbox(string payloadClrType) => new(false, MessageDiscardReason.None);
    public void RecordDiscard(MessageDiscardGate gate, MessageDiscardDecision decision, string payloadClrType, IReadOnlyDictionary<string, object?>? additionalTags = null) { }
  }

  private sealed record RowAdded(string Id) : IEvent;
  private sealed record RowRemoved(string Id) : IEvent;
  private sealed class Composite(params IMessage[] inner) : ICompositeEvent {
    public IEnumerable<IMessage> InnerEvents => inner;
  }

  private static InboxWork _compositeWork(params MessageHop[] hops) {
    var msgId = (Guid)TrackedGuid.New();
    return new InboxWork {
      MessageId = msgId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(msgId),
        Payload = JsonElement.Parse("{}"),
        Hops = [.. hops],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox }
      },
      MessageType = "System.Text.Json.JsonElement, System.Text.Json",
      StreamId = (Guid)TrackedGuid.New(),
      PartitionNumber = 1,
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };
  }

  private sealed record Harness(
    InboxDispatchWorker Worker, FakeInboxChannelWriter Inbox, FakeHandlerCommitChannel CommitChannel,
    FakeFailureChannel Failures, RecordingCoordinator Coordinator, CompositeMetrics Metrics, TestMeterFactory MeterFactory) : IDisposable {
    public void Dispose() => MeterFactory.Dispose();
  }

  private static Harness _harness(ICompositeEvent composite, IMessageDiscardPolicy? discardPolicy = null, Exception? commitFailure = null, bool withCoordinator = true,
      StreamIntegrityOptions? integrityOptions = null, Microsoft.Extensions.Logging.ILogger<InboxDispatchWorker>? logger = null,
      RoutingOptions? routing = null, bool integrityMetrics = true, TimeProvider? timeProvider = null, IReceptorInvoker? receptorInvoker = null,
      bool compositeMetrics = true) {
    var coordinator = new RecordingCoordinator { FailWith = commitFailure };
    var factory = new TestMeterFactory();
    var services = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new FakeEnvelopeSerializer());
    if (integrityMetrics) {
      services.AddSingleton(new StreamIntegrityMetrics(new WhizbangMetrics(factory)));
    }
    if (routing is not null) {
      services.AddSingleton(Options.Create(routing));
    }
    if (withCoordinator) {
      services.AddScoped<IWorkCoordinator>(_ => coordinator);
    }
    if (receptorInvoker is not null) {
      services.AddScoped(_ => receptorInvoker);
    }
    var sp = services.BuildServiceProvider();
    var metrics = new CompositeMetrics(new WhizbangMetrics(factory));
    var inbox = new FakeInboxChannelWriter();
    var commitChannel = new FakeHandlerCommitChannel();
    var failures = new FakeFailureChannel();
    var worker = new InboxDispatchWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeInstanceProvider(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: commitChannel,
      failureChannel: failures,
      options: Options.Create(new InboxDispatchWorkerOptions { PartitionCount = 7 }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: logger ?? NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(integrityOptions ?? new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: new FakeCompositeDeserializer(composite),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: discardPolicy ?? new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      timeProvider: timeProvider,
      compositeMetrics: compositeMetrics ? metrics : null);
    return new Harness(worker, inbox, commitChannel, failures, coordinator, metrics, factory);
  }

  [Test]
  public async Task Composite_IsExpandedAndCommittedInOneStep_ThroughTheCoordinator_NeverTheCommitChannelAsync() {
    using var h = _harness(new Composite(new RowAdded("a"), new RowAdded("b"), new RowRemoved("c")));
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var work = _compositeWork();
    await h.Inbox.WriteAsync(work, cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(commit.InboxCompletion.MessageId).IsEqualTo(work.MessageId);
    await Assert.That(commit.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored)
      .Because("the same commit marks the composite done (deleted) and stores its children");
    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(3);
    await Assert.That(h.CommitChannel.All).IsEmpty()
      .Because("a composite's expansion never waits in the batched channel; that queue is where a re-offer found it still pending (#737, #740)");

    // The row is released only after the commit landed, so a re-offer arriving mid-commit is filtered.
    await h.Inbox.Released(work.MessageId).WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(h.Coordinator.CommittedCount).IsEqualTo(1).Because("once committed the composite row is gone and its in-flight entry goes with it; the release follows the commit");
    await Assert.That(h.Failures.All).IsEmpty();

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>#3375: a repair brings an event under the name its origin gave it since. It is kept before the event is stored.</summary>
  [Test]
  [Timeout(30_000)]
  public async Task ARedeliveredEventItsOriginRenamed_IsStored_AndItsNameIsKeptFirstAsync(CancellationToken cancellationToken) {
    MessageContracts.Registered.RegisterKey(typeof(RowAdded), "rows/added");
    var name = $"Shop.Rows.Renamed{Guid.CreateVersion7():N}, Shop.Contracts";
    using var h = _harness(new RedeliveryComposite {
      StreamId = Guid.CreateVersion7(),
      InnerPayloads = [JsonElement.Parse("{}")],
      InnerTypeNames = [name],
      InnerEventIds = [Guid.CreateVersion7()],
      InnerContracts = [new MessageContractStamp { Key = "rows/added", Version = 1 }],
    }, integrityOptions: _autoRepair);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(cancellationToken);

    await Assert.That(commit.NewInboxMessages!.Single().MessageType).IsEqualTo(name);
    await Assert.That(h.Coordinator.Kept).IsEquivalentTo([(new LearnedMessageName(name, "rows/added", TypeNameFormatter.Format(typeof(RowAdded))), 0)]);
    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Composite_PreFanoutReceptorStartsWorkThatOutlivesIt_TheWorkSeesNoCollectorAfterTheCommitAsync(CancellationToken cancellationToken) {
    // #2944: the pre-fanout receptor's writes commit with the expansion; work it started that outlives the hook is not
    // part of that commit, so once the hook released its collector a write from that work goes through the outbox.
    var inBody = _outboxMessage();
    var invoker = new PreFanoutWorkInvoker(inBody);
    using var h = _harness(new Composite(new RowAdded("a")), receptorInvoker: invoker);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(cancellationToken);
    invoker.HookReturned.SetResult();
    var seenAfterTheHook = await invoker.SeenByTheWork.Task.WaitAsync(cancellationToken);

    await Assert.That(commit.NewOutboxMessages!.Select(m => m.MessageId)).IsEquivalentTo([inBody.MessageId]);
    await Assert.That(seenAfterTheHook).IsNull()
      .Because("the hook's collector was released with its commit and is never a write target again");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>A pre-fanout receptor that writes once and starts work that reads the collector after the hook returned.</summary>
  private sealed class PreFanoutWorkInvoker(OutboxMessage inBody) : IReceptorInvoker {
    public TaskCompletionSource HookReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<DispatchOutboxCollector?> SeenByTheWork { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage == LifecycleStage.PreInboxInline && Interlocked.Exchange(ref _started, 1) == 0) {
        DispatchOutboxCollector.Current!.Add(inBody);
        _ = Task.Run(async () => {
          await HookReturned.Task;
          SeenByTheWork.SetResult(DispatchOutboxCollector.Current);
        }, CancellationToken.None);
      }
      return ValueTask.CompletedTask;
    }
  }

  private static OutboxMessage _outboxMessage() {
    var id = (Guid)TrackedGuid.New();
    return new OutboxMessage {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(id), Hops = [] },
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
      MessageType = "TestApp.E, TestApp",
    };
  }

  [Test]
  public async Task Composite_WithNoCoordinatorInTheScope_FallsBackToTheCommitChannelAsync() {
    // A host that dispatches without a coordinator in scope (nothing the framework registers, but a
    // possible test or custom host) keeps the batched path rather than losing the composite; the
    // warning names what that costs (#737). The in-flight entry is kept, as the batched path always did,
    // so a re-offer while the commit waits is filtered rather than re-expanded.
    using var h = _harness(new Composite(new RowAdded("a")), withCoordinator: false);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var work = _compositeWork();
    await h.Inbox.WriteAsync(work, cts.Token);
    var queued = await h.CommitChannel.First.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(queued.NewInboxMessages!.Count).IsEqualTo(1)
      .Because("with no coordinator to commit through, the expansion still has to land somewhere durable; the channel is the fallback, never a drop");
    await Assert.That(h.CommitChannel.All.Count).IsEqualTo(1);
    await Assert.That(h.Coordinator.CommittedCount).IsEqualTo(0);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Composite_ChildrenCarryDeterministicIds_AcrossTwoDispatchesOfTheSameRowAsync() {
    using var h = _harness(new Composite(new RowAdded("a"), new RowAdded("b")));
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var work = _compositeWork();
    await h.Inbox.WriteAsync(work, cts.Token);
    await h.Inbox.WriteAsync(work, cts.Token);
    var first = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    var second = await h.Coordinator.Commit(2).WaitAsync(TimeSpan.FromSeconds(5));

    var ids = new[] { first, second }.Select(c => c.NewInboxMessages!.Select(m => m.MessageId).Order().ToList()).ToList();
    await Assert.That(ids[1].Count).IsEqualTo(2).Because("this fake coordinator never deletes the row, so the second dispatch expands too; the ids are what protect the store");
    await Assert.That(ids[0]).IsEquivalentTo(ids[1])
      .Because("a repeated expansion yields the rows the first one yielded, so the inbox primary key absorbs it");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Composite_WhoseCommitFails_ReleasesTheRowForRetry_AndCountsTheFailureAsync() {
    using var h = _harness(new Composite(new RowAdded("a")), commitFailure: new InvalidOperationException("store unavailable"));
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var failing = _compositeWork();
    await h.Inbox.WriteAsync(failing, cts.Token);
    await h.Inbox.Released(failing.MessageId).WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(h.Coordinator.CommittedCount).IsEqualTo(0)
      .Because("a failed commit leaves the row leased and unprocessed for the claim loop to re-offer; the in-flight entry must not block that retry");

    // The worker survives the failure: the next composite commits normally.
    var next = _compositeWork();
    await h.Inbox.WriteAsync(next, cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    await Assert.That(commit.InboxCompletion.MessageId).IsEqualTo(next.MessageId);

    var meter = h.MeterFactory.CreatedMeters.Single(m => m.Name == CompositeMetrics.METER_NAME);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.commit_failures")).IsEqualTo(1);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.expansions")).IsEqualTo(2)
      .Because("both dispatches expanded; only one committed");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// A composite whose commit fails is failed through the failure channel (#1983), so the failure is recorded against
  /// the row, its retry is backed off, the next claim counts the attempt, and the row is dead-lettered once its attempts
  /// pass <see cref="InboxDispatchWorkerOptions.MaxInboxAttempts"/>. Before, nothing was recorded: the row stayed
  /// leased, was re-offered on the next poll with no backoff and no attempt counted, and was expanded and failed
  /// again, logging an Error each time.
  /// </summary>
  [Test]
  public async Task Composite_WhoseCommitFails_IsFailedForBackoffAndTheAttemptBound_AndLoggedAtWarningAsync() {
    var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<InboxDispatchWorker>();
    using var h = _harness(new Composite(new RowAdded("a")), commitFailure: new InvalidOperationException("store unavailable"),
      logger: logger);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var failing = _compositeWork();
    await h.Inbox.WriteAsync(failing, cts.Token);
    // The release is the last thing the failed commit does, after the failure is recorded.
    await h.Inbox.Released(failing.MessageId).WaitAsync(TimeSpan.FromSeconds(5));

    var (category, failure) = h.Failures.All.Single();
    await Assert.That(category).IsEqualTo(WorkCategory.Inbox);
    await Assert.That(failure.MessageId).IsEqualTo(failing.MessageId)
      .Because("the failure is recorded against the composite row, which backs it off and lets the claim count the attempt");
    await Assert.That(failure.Error).Contains("store unavailable", StringComparison.Ordinal);
    var attempt = logger.Collector.GetSnapshot().Single(r => r.Id.Id == COMPOSITE_COMMIT_FAILED_EVENT_ID);
    await Assert.That(attempt.Level).IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Warning)
      .Because("the row is retried and dead-lettered at the attempt bound, where the dead-letter record is the Error");
    await Assert.That(attempt.Exception?.Message).IsEqualTo("store unavailable");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  private const int COMPOSITE_COMMIT_FAILED_EVENT_ID = 73;

  [Test]
  public async Task Composite_Meters_CountReceivedExpansionsChildrenAndUnsubscribedDropsAsync() {
    using var h = _harness(
      new Composite(new RowAdded("a"), new RowRemoved("b"), new RowAdded("c")),
      discardPolicy: new DiscardOneTypePolicy(nameof(RowRemoved)));
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2)
      .Because("the child nobody subscribes to is dropped at expansion instead of being stored, leased, fetched and discarded (#736)");
    var meter = h.MeterFactory.CreatedMeters.Single(m => m.Name == CompositeMetrics.METER_NAME);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.received")).IsEqualTo(1);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.expansions")).IsEqualTo(1);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.children_created")).IsEqualTo(2);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.children_unsubscribed")).IsEqualTo(1);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  private static readonly StreamIntegrityOptions _autoRepair = new() { RepairMode = IntegrityRepairMode.AutoRepairCapped };

  private static RedeliveryComposite _redelivery(Guid origin, params Guid[] eventIds) {
    var stream = (Guid)TrackedGuid.New();
    return new RedeliveryComposite {
      StreamId = stream,
      OriginServiceId = origin,
      InnerEventIds = [.. eventIds],
      InnerTypeNames = [.. eventIds.Select(_ => "Contracts.OrderPlaced, Contracts")],
      InnerPayloads = [.. eventIds.Select(_ => JsonElement.Parse("{}"))],
      InnerStreamIds = [.. eventIds.Select(_ => stream)],
      InnerCommitSequences = [.. eventIds.Select((_, i) => (long?)(i + 1))],
    };
  }

  // #2273: a fixed "now" and ids minted at fixed instants before it, so no decision reads the wall clock.
  private static readonly DateTimeOffset _repairNow = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
  private static Guid _eventFrom(TimeSpan ago) => Guid.CreateVersion7(_repairNow - ago);

  private static long _repaired(TestMeterFactory factory, string reason) =>
    ProbeMeterReader.ReadSeries(factory.CreatedMeters.Single(m => m.Name == StreamIntegrityMetrics.METER_NAME),
        "whizbang.stream_integrity.repaired_events")
      .Where(series => Equals(series.Tags.GetValueOrDefault("reason"), reason))
      .Sum(series => series.Value);

  /// <summary>
  /// #2273 end to end through the dispatch worker: one bundle carrying an event older than the lookback, one the ledger
  /// shows handled, and one the ledger covers and does not hold. Only the last is marked to run its opted-in receptors;
  /// the other two are stored state only, and each decision is counted by reason.
  /// </summary>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  [Test]
  public async Task Redelivery_ChildrenRunReceptorsOnlyWhenTheLedgerProvesTheyWereNeverHandledAsync() {
    var old = _eventFrom(TimeSpan.FromDays(30));
    var handled = _eventFrom(TimeSpan.FromDays(1));
    var neverHandled = _eventFrom(TimeSpan.FromHours(2));
    using var h = _harness(_redelivery((Guid)TrackedGuid.New(), old, handled, neverHandled), integrityOptions: _autoRepair,
      timeProvider: new FakeTimeProvider(_repairNow));
    h.Coordinator.Ledger = new HandledLedgerAnswer(_repairNow - TimeSpan.FromDays(60), new HashSet<Guid> { handled });
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    var children = commit.NewInboxMessages!.ToDictionary(c => c.MessageId);
    await Assert.That(children[old].Envelope.StateOnly).IsTrue();
    await Assert.That(children[handled].Envelope.StateOnly).IsTrue();
    await Assert.That(children[neverHandled].Envelope.Repaired).IsTrue();
    await Assert.That(children[neverHandled].Envelope.StateOnly).IsFalse();
    await Assert.That(h.Coordinator.LedgerAsked.Single()).IsEquivalentTo([handled, neverHandled])
      .Because("the ledger is asked once, for the events the lookback admits");
    await Assert.That(_repaired(h.MeterFactory, "outside_lookback")).IsEqualTo(1L);
    await Assert.That(_repaired(h.MeterFactory, "already_handled")).IsEqualTo(1L);
    await Assert.That(_repaired(h.MeterFactory, "never_handled")).IsEqualTo(1L);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_WhenTheLedgerCannotBeRead_EveryChildIsStateOnlyAsync() {
    var recent = _eventFrom(TimeSpan.FromHours(2));
    using var h = _harness(_redelivery((Guid)TrackedGuid.New(), recent), integrityOptions: _autoRepair,
      timeProvider: new FakeTimeProvider(_repairNow));
    h.Coordinator.LedgerFailWith = new InvalidOperationException("ledger offline");
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    var child = commit.NewInboxMessages!.Single();
    await Assert.That(child.Envelope.StateOnly).IsTrue()
      .Because("without the ledger nothing is proven never handled, and the bundle still lands");
    await Assert.That(child.Envelope.Repaired).IsFalse();
    await Assert.That(_repaired(h.MeterFactory, "ledger_unavailable")).IsEqualTo(1L);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_WithoutACoordinatorOrTheMeter_IsStillStateOnlyAsync() {
    using var h = _harness(_redelivery((Guid)TrackedGuid.New(), _eventFrom(TimeSpan.FromHours(2))), withCoordinator: false, integrityOptions: _autoRepair,
      integrityMetrics: false, timeProvider: new FakeTimeProvider(_repairNow));
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var request = await h.CommitChannel.First.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(request.NewInboxMessages!.Single().Envelope.StateOnly).IsTrue()
      .Because("no coordinator means no ledger, so the child cannot be proven never handled");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task OrdinaryComposite_ChildrenAreNotGatedAsync() {
    using var h = _harness(new Composite(new RowAdded("a")), timeProvider: new FakeTimeProvider(_repairNow));
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    var child = commit.NewInboxMessages!.Single();
    await Assert.That(child.Envelope.StateOnly).IsFalse()
      .Because("a composite of new events is not a repair: its children run every receptor as before");
    await Assert.That(child.Envelope.Repaired).IsFalse();
    await Assert.That(h.Coordinator.LedgerAsked).IsEmpty();

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_OnceCommitted_IsReconciledWithTheEventsTheStoreAlreadyHoldsAsync() {
    // #1790: a redelivered event the store already holds is skipped as a duplicate, so without this step history
    // stored before origins were recorded never takes the origin identity the bundle carries.
    var origin = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(origin, first, second), integrityOptions: _autoRepair);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    var (reconciledOrigin, reconciledIds) = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(reconciledOrigin).IsEqualTo(origin);
    await Assert.That(reconciledIds).IsEquivalentTo([first, second]);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// #2116: a redelivery bundle names the service that answered it as every child's origin. A service that answered
  /// with events it had only received (before #2032 limited answers to what the answering service wrote, or from a
  /// bundle queued since) shipped another service's events as its own, and every consumer stored them under the wrong
  /// origin: the owner's lane counted short, the answerer's long, and repair could never heal the bucket because the
  /// owner's own redelivery is skipped as a duplicate. A child of a type this consumer knows another service owns is
  /// stored under that owner, with no origin sequence (only the owner knows it; its next redelivery fills it), and it is
  /// not reconciled under the answering service.
  /// </summary>
  [Test]
  public async Task Redelivery_AChildOfATypeAnotherServiceOwns_IsStoredUnderTheOwner_NotTheAnsweringServiceAsync() {
    var answering = (Guid)TrackedGuid.New();
    var owner = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(answering, eventId), integrityOptions: _autoRepair);
    h.Coordinator.Claims = [new IntegrityDomainClaim { Domain = "contracts", OwnerServiceId = owner, OwnerServiceName = "orders-service" }];
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var work = _compositeWork();
    await h.Inbox.WriteAsync(work, cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    await h.Inbox.Released(work.MessageId).WaitAsync(TimeSpan.FromSeconds(5));

    var child = commit.NewInboxMessages!.Single();
    await Assert.That(child.MessageId).IsEqualTo(eventId);
    await Assert.That(child.SourceServiceId).IsEqualTo(owner)
      .Because("the claims name another service as the owner of the child's type, so the answering service did not write it");
    await Assert.That(child.SourceCommitSequence).IsEqualTo(0L)
      .Because("the sequence the bundle carries is the answering service's, a position in the wrong lane; zero stores no origin sequence");
    await Assert.That(child.Envelope.SourceServiceId).IsEqualTo(owner)
      .Because("the stored envelope names the same origin as the row");
    await Assert.That(h.Coordinator.ReconcileCalls).IsEqualTo(0)
      .Because("a held copy of the owner's event must not adopt the answering service as its origin");
    var integrityMeter = h.MeterFactory.CreatedMeters.Single(m => m.Name == StreamIntegrityMetrics.METER_NAME);
    await Assert.That(ProbeMeterReader.ReadTotal(integrityMeter, "whizbang.stream_integrity.redelivered_children_reattributed")).IsEqualTo(1)
      .Because("each corrected child is counted");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// #2867: a child this consumer already holds, whose stored first hop names the bundle's own origin (a known origin),
  /// was written by that origin: the namespace's owner does not take it, it keeps the carried sequence, and its held copy
  /// is reconciled under the bundle's origin, so the position the writer carries reaches it.
  /// </summary>
  [Test]
  public async Task Redelivery_AHeldChildWhoseFirstHopNamesTheBundlesOrigin_KeepsIt_AndIsReconciledAsync() {
    var writer = (Guid)TrackedGuid.New();
    var owner = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(writer, eventId), integrityOptions: _autoRepair);
    h.Coordinator.Claims = [new IntegrityDomainClaim { Domain = "contracts", OwnerServiceId = owner, OwnerServiceName = "orders-service" }];
    h.Coordinator.FirstHops = new Dictionary<Guid, Guid> { [eventId] = writer };
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    var (reconciledOrigin, reconciledIds) = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var child = commit.NewInboxMessages!.Single();
    await Assert.That(child.SourceServiceId).IsEqualTo(writer)
      .Because("its first hop names the writer, a known origin, so the namespace's owner is only the fallback");
    await Assert.That(reconciledOrigin).IsEqualTo(writer);
    await Assert.That(reconciledIds).IsEquivalentTo([eventId]);
    await Assert.That(h.Coordinator.FirstHopsAsked.Single()).IsEquivalentTo([eventId])
      .Because("the bundle's children are looked up once");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// #2867: a bundle its writer answered about its own events (every answer since #2032 says so) names the child's writer
  /// as surely as a first hop does. Its children keep the bundle's origin and carried sequence whatever service owns their
  /// namespace, are stored marked AnsweredByWriter, so the correction counts their first hop, and are reconciled.
  /// </summary>
  [Test]
  public async Task Redelivery_AWritersOwnAnswer_KeepsItsOriginForEveryChild_MarkedAsync() {
    var writer = (Guid)TrackedGuid.New();
    var owner = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    var bundle = _redelivery(writer, eventId);
    using var h = _harness(new RedeliveryComposite {
      StreamId = bundle.StreamId,
      OriginServiceId = writer,
      InnerEventIds = bundle.InnerEventIds,
      InnerTypeNames = bundle.InnerTypeNames,
      InnerPayloads = bundle.InnerPayloads,
      InnerStreamIds = bundle.InnerStreamIds,
      InnerCommitSequences = bundle.InnerCommitSequences,
      AnsweredByWriter = true,
    }, integrityOptions: _autoRepair);
    h.Coordinator.Claims = [new IntegrityDomainClaim { Domain = "contracts", OwnerServiceId = owner, OwnerServiceName = "orders-service" }];
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    var (reconciledOrigin, _) = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var child = commit.NewInboxMessages!.Single();
    await Assert.That(child.SourceServiceId).IsEqualTo(writer)
      .Because("the answering origin wrote the child, so the namespace's owner is not asked");
    await Assert.That(child.SourceCommitSequence).IsEqualTo(1L).Because("the carried sequence is the writer's own position");
    await Assert.That((child.Flags & EventFlags.AnsweredByWriter) != 0).IsTrue()
      .Because("the stored row keeps the writer's claim, which the correction then counts");
    await Assert.That(reconciledOrigin).IsEqualTo(writer);
    await Assert.That(h.Coordinator.FirstHopsAsked).IsEmpty().Because("a writer's answer needs no other evidence");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_WithoutTheIntegrityMeter_StillStoresTheChildUnderTheOwnerAsync() {
    var answering = (Guid)TrackedGuid.New();
    var owner = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(answering, (Guid)TrackedGuid.New()), integrityOptions: _autoRepair, integrityMetrics: false);
    h.Coordinator.Claims = [new IntegrityDomainClaim { Domain = "contracts", OwnerServiceId = owner, OwnerServiceName = "orders-service" }];
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(commit.NewInboxMessages!.Single().SourceServiceId).IsEqualTo(owner)
      .Because("the meter is optional; the correction is not");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_AChildOfATypeThisServiceOwns_KeepsTheBundlesOriginAsync() {
    // A parent claim another service announced does not move this service's own namespace: that record is not the
    // receive path's to change.
    var answering = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(answering, eventId), integrityOptions: _autoRepair, routing: new RoutingOptions().OwnDomains("Contracts"));
    h.Coordinator.Claims = [new IntegrityDomainClaim { Domain = "contracts", OwnerServiceId = (Guid)TrackedGuid.New(), OwnerServiceName = "orders-service" }];
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    var (reconciledOrigin, _) = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(commit.NewInboxMessages!.Single().SourceServiceId).IsEqualTo(answering);
    await Assert.That(reconciledOrigin).IsEqualTo(answering);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_WhenTheOwnershipMapCannotBeRead_KeepsTheBundlesOrigin_AndIsReconciledAsync() {
    // Best-effort: a store that cannot answer the claims read must not lose the bundle. Every child keeps the origin
    // the bundle names, as before, and a wrong one is left for the misattributed-origin correction.
    var answering = (Guid)TrackedGuid.New();
    var eventId = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(answering, eventId), integrityOptions: _autoRepair);
    h.Coordinator.ClaimsFailWith = new InvalidOperationException("claims unavailable");
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    var (reconciledOrigin, reconciledIds) = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(commit.NewInboxMessages!.Single().SourceServiceId).IsEqualTo(answering);
    await Assert.That(commit.NewInboxMessages!.Single().SourceCommitSequence).IsEqualTo(1L);
    await Assert.That(reconciledOrigin).IsEqualTo(answering);
    await Assert.That(reconciledIds).IsEquivalentTo([eventId]);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_IsReconciledUnderTheServiceNameOfTheBundlesFirstHopAsync() {
    // #1844: the store adopts only events whose first hop names the bundle's origin, so the origin's name (the
    // service of the bundle's own publish hop) reaches the reconciliation.
    var origin = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(origin, (Guid)TrackedGuid.New()), integrityOptions: _autoRepair);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);
    var publishHop = new MessageHop {
      ServiceInstance = new ServiceInstanceInfo { ServiceName = "orders-service", InstanceId = (Guid)TrackedGuid.New(), HostName = "host", ProcessId = 1 },
      Timestamp = new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero),
    };

    await h.Inbox.WriteAsync(_compositeWork(publishHop), cts.Token);
    await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    _ = await h.Coordinator.Reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(h.Coordinator.ReconciledOriginName).IsEqualTo("orders-service");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task Redelivery_WhoseCommitFails_IsNotReconciledAsync() {
    // The bundle is re-offered and re-expanded; reconciling a bundle that never landed would report presence for a
    // commit that did not happen.
    var origin = (Guid)TrackedGuid.New();
    using var h = _harness(_redelivery(origin, (Guid)TrackedGuid.New()), commitFailure: new InvalidOperationException("store unavailable"),
      integrityOptions: _autoRepair);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var failing = _compositeWork();
    await h.Inbox.WriteAsync(failing, cts.Token);
    await h.Inbox.Released(failing.MessageId).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(h.Coordinator.ReconcileCalls).IsEqualTo(0);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task OrdinaryComposite_IsNeverReconciledAsync() {
    using var h = _harness(new Composite(new RowAdded("a")), integrityOptions: _autoRepair);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    var work = _compositeWork();
    await h.Inbox.WriteAsync(work, cts.Token);
    await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));
    await h.Inbox.Released(work.MessageId).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(h.Coordinator.ReconcileCalls).IsEqualTo(0)
      .Because("only a redelivery carries previously stored events and the origin they came from");

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }

  /// <summary>Consumes the named types only; every other type has no local consumer.</summary>
  private sealed class ConsumesTypesRegistry(params string[] consumedTypeFragments) : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => HasAnyConsumer(messageType);
    public bool HasInboxHandler(string messageType) => HasAnyConsumer(messageType);
    public bool HasAnyConsumer(string messageType) =>
      consumedTypeFragments.Any(fragment => messageType.Contains(fragment, StringComparison.Ordinal));
  }

  [Test]
  public async Task Composite_ChildInAnAbsorbedNamespace_WithNoLocalConsumer_IsKeptAtExpansionAsync() {
    // #1776: an absorbed namespace is persisted locally whether or not anything here consumes it yet. A child dropped
    // at expansion is never stored, so it never reaches the event store and a perspective added later cannot rebuild
    // from it. Kept, it is stored like any arrival and skipped only at dispatch.
    var routing = new RoutingOptions().AbsorbNamespaces(typeof(RowRemoved).Namespace!);
    var policy = new MessageDiscardPolicy(
      // The composite row itself is typed JsonElement in this harness; consuming it keeps the row past the dispatch gate.
      new ConsumesTypesRegistry(nameof(RowAdded), nameof(JsonElement)), NullLogger<MessageDiscardPolicy>.Instance,
      new System.Diagnostics.Metrics.Meter("Whizbang.Tests.InboxDispatchWorkerCompositeCommitTests.Absorb"), Options.Create(routing),
      new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance);
    using var h = _harness(new Composite(new RowAdded("a"), new RowRemoved("b")), discardPolicy: policy);
    using var cts = new CancellationTokenSource();
    await h.Worker.StartAsync(cts.Token);

    await h.Inbox.WriteAsync(_compositeWork(), cts.Token);
    var commit = await h.Coordinator.Commit(1).WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(commit.NewInboxMessages!.Select(m => m.MessageType)).Contains(t => t.Contains(nameof(RowRemoved), StringComparison.Ordinal))
      .Because("an absorbed child with no local consumer is stored so the event-store write captures it");
    await Assert.That(commit.NewInboxMessages!.Count).IsEqualTo(2);
    var meter = h.MeterFactory.CreatedMeters.Single(m => m.Name == CompositeMetrics.METER_NAME);
    await Assert.That(ProbeMeterReader.ReadTotal(meter, "whizbang.composites.children_unsubscribed")).IsEqualTo(0);

    await cts.CancelAsync();
    await h.Worker.StopAsync(CancellationToken.None);
  }
}
