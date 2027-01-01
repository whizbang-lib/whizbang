// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A command a receptor refuses on inbox delivery completes and is never retried or dead-lettered (#2653), at every
/// inbox stage. The default receptor runs at PostInboxDetached, after the row's completion is queued: a refusal there
/// used to race that completion with a failure, so whether the command was retried depended on which flush won. Each
/// test waits on the signal of the exact transition it asserts: the dispatch returning for the inline stage, and the
/// worker's detached work draining for the detached stage.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
[Category("Workers")]
public class InboxDispatchWorkerCommandRefusalTests {
  private sealed record ReserveStock(string Sku) : ICommand;

  [Test]
  public async Task Dispatch_DefaultDetachedReceptorRefuses_RowCompletesAndIsNeverFailedAsync() {
    // Locks owner decision 1 (#2653) on the default receptor's stage, where the completion and the failure raced.
    // The detached receptor is held until the dispatch has returned and its lease is gone, the order a busy host sees,
    // so the test fixes the interleaving that once let the stage end on the lease's cancellation without running.
    var harness = new Harness(LifecycleStage.PostInboxDetached, new CommandRefusedException("out-of-stock", "None left"), gate: true);
    using var stopping = new CancellationTokenSource();

    await harness.Worker.ProcessOneInnerAsync(harness.Work, stopping.Token);
    harness.ReleaseGate();
    await harness.Worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(harness.TokenCanceledInReceptor).IsFalse()
      .Because("a detached stage runs on the host's stopping token, never on the dispatch's lease, which ends with it");

    await Assert.That(harness.Failures.All).IsEmpty()
      .Because("a refused command must not be retried, so nothing may reach the failure channel");
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
    await Assert.That(harness.Commits.All[0].InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored)
      .Because("the row completes through its normal completion");
    var refused = await Assert.That(harness.Cascader.Sent.Single()).IsTypeOf<CommandRefused>();
    await Assert.That(refused!.CommandId).IsEqualTo(harness.Work.MessageId);
  }

  [Test]
  public async Task Dispatch_PreInboxReceptorRefuses_RefusalRidesTheCompletionAndThePostInboxHandlerNeverRunsAsync() {
    var harness = new Harness(LifecycleStage.PreInboxInline, new CommandRefusedException("invalid", "Bad sku"));
    harness.AlsoRegister(LifecycleStage.PostInboxInline);

    using var stopping = new CancellationTokenSource();
    await harness.Worker.ProcessOneInnerAsync(harness.Work, stopping.Token);
    await harness.Worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(harness.Failures.All).IsEmpty();
    var commit = harness.Commits.All.Single();
    await Assert.That(commit.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored);
    await Assert.That(commit.NewOutboxMessages).IsNotNull()
      .Because("the refusal event is written with the row's completion, not by a write of its own");
    await Assert.That(commit.NewOutboxMessages).Count().IsEqualTo(1);
    await Assert.That(harness.Cascader.SentDirect).IsEmpty();
    await Assert.That(harness.Ran).DoesNotContain(LifecycleStage.PostInboxInline)
      .Because("a command refused at PreInbox must not reach its handler");
  }

  [Test]
  public async Task Dispatch_PreInboxReceptorSucceeds_TheCompletionCarriesNoOutboxMessagesAsync() {
    var harness = new Harness(LifecycleStage.PreInboxInline, toThrow: null);

    using var stopping = new CancellationTokenSource();
    await harness.Worker.ProcessOneInnerAsync(harness.Work, stopping.Token);

    await Assert.That(harness.Commits.All.Single().NewOutboxMessages).IsNull()
      .Because("the completion of a handled row is unchanged");
  }

  [Test]
  [Arguments(LifecycleStage.PreInboxInline)]
  [Arguments(LifecycleStage.PostInboxInline)]
  [Arguments(LifecycleStage.PreInboxDetached)]
  [Arguments(LifecycleStage.PostInboxDetached)]
  public async Task Stage_AnInvokerThatLetsARefusalOut_IsStillNeverFailedAsync(LifecycleStage stage) {
    // The worker classifies with the same classifier, so an invoker that does not end a refusal itself cannot make the
    // worker retry a refused command.
    var failures = new RecordingFailureChannel();
    var invoker = new RefusingInvoker(stage, new InvalidOperationException("wrapped", new CommandRefusedException("c", "r")));
    var sp = new ServiceCollection().AddSingleton<IReceptorInvoker>(invoker).BuildServiceProvider();
    var worker = _worker(sp, failures, new RecordingCommitChannel());
    var (work, envelope) = _work();
    var isPre = stage is LifecycleStage.PreInboxInline or LifecycleStage.PreInboxDetached;

    await worker.InvokeInboxLifecycleStageAsync(
      work, envelope, invoker,
      isPre ? LifecycleStage.PreInboxDetached : LifecycleStage.PostInboxDetached,
      isPre ? LifecycleStage.PreInboxInline : LifecycleStage.PostInboxInline,
      isPre ? "PreInbox" : "PostInbox", CancellationToken.None);
    await worker.DetachedWork.DrainAsync(CancellationToken.None);

    await Assert.That(failures.All).IsEmpty();
    await Assert.That(invoker.Threw).IsTrue().Because("the refusal must actually have been raised at this stage");
  }

  // ========================================
  // Helpers
  // ========================================

  private sealed class Harness {
    private readonly StageRegistry _registry = new();

    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Harness(LifecycleStage stage, Exception? toThrow, bool gate = false) {
      if (!gate) {
        _gate.SetResult();
      }
      _registry.Add(stage, new ReceptorInfo(typeof(ReserveStock), "reserve", async (_, _, _, _, ct) => {
        await _gate.Task;
        TokenCanceledInReceptor = ct.IsCancellationRequested;
        lock (Ran) {
          Ran.Add(stage);
        }
        return toThrow is null ? null : throw toThrow;
      }));
      var services = new ServiceCollection();
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(_registry, sp, Cascader));
      var sp = services.BuildServiceProvider();
      Worker = _worker(sp, Failures, Commits, new FixedDeserializer(new ReserveStock("sku-1")));
      (Work, _) = _work();
    }

    public InboxDispatchWorker Worker { get; }
    public InboxWork Work { get; }
    public RecordingFailureChannel Failures { get; } = new();
    public RecordingCommitChannel Commits { get; } = new();
    public CollectingCascader Cascader { get; } = new();
    public List<LifecycleStage> Ran { get; } = [];
    public bool TokenCanceledInReceptor { get; private set; }

    /// <summary>Lets a held receptor run.</summary>
    public void ReleaseGate() => _gate.SetResult();

    public void AlsoRegister(LifecycleStage stage) =>
      _registry.Add(stage, new ReceptorInfo(typeof(ReserveStock), "after-" + stage, (_, _, _, _, _) => {
        lock (Ran) {
          Ran.Add(stage);
        }
        return ValueTask.FromResult<object?>(null);
      }));
  }

  private static InboxDispatchWorker _worker(ServiceProvider sp, IFailureChannel failures, IInboxHandlerCommitChannel commits,
      ILifecycleMessageDeserializer? deserializer = null) =>
    new(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new FakeServiceInstanceProvider(),
      inboxChannelWriter: new NullInboxChannelWriter(),
      handlerCommitChannel: commits,
      failureChannel: failures,
      options: Options.Create(new InboxDispatchWorkerOptions { Enabled = true }),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: deserializer ?? new JsonLifecycleMessageDeserializer(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance,
        new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()));

  private static (InboxWork Work, MessageEnvelope<JsonElement> Envelope) _work() {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("""{"Sku":"sku-1"}"""),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      Hops = [],
    };
    return (new InboxWork {
      MessageId = messageId,
      Envelope = envelope,
      MessageType = "Tests.ReserveStock, Tests",
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
    }, envelope);
  }

  /// <summary>Writes each cascaded message where the dispatcher would: into an open unit of work, or straight out.</summary>
  private sealed class CollectingCascader : IEventCascader {
    private readonly List<object> _sent = [];
    private readonly List<object> _sentDirect = [];

    public IReadOnlyList<object> Sent { get { lock (_sent) { return [.. _sent]; } } }
    public IReadOnlyList<object> SentDirect { get { lock (_sent) { return [.. _sentDirect]; } } }

    public Task CascadeFromResultAsync(object result, IMessageEnvelope? sourceEnvelope, DispatchModes? receptorDefault = null, CancellationToken cancellationToken = default) {
      lock (_sent) {
        _sent.Add(result);
        if (DispatchOutboxCollector.Current is { } collector) {
          collector.Add(_outbox());
        } else {
          _sentDirect.Add(result);
        }
      }
      return Task.CompletedTask;
    }

    private static OutboxMessage _outbox() => new() {
      MessageId = (Guid)TrackedGuid.New(),
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.New(),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Whizbang.Core.CommandRefused, Whizbang.Core]], Whizbang.Core",
      MessageType = "Whizbang.Core.CommandRefused, Whizbang.Core",
    };
  }

  private sealed class FixedDeserializer(object message) : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => message;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => message;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => message;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => message;
  }

  private sealed class RefusingInvoker(LifecycleStage refuseAt, Exception toThrow) : IReceptorInvoker {
    private volatile bool _threw;
    public bool Threw => _threw;

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage != refuseAt) {
        return ValueTask.CompletedTask;
      }
      _threw = true;
      return ValueTask.FromException(toThrow);
    }
  }

  private sealed class StageRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    public void Add(LifecycleStage stage, ReceptorInfo receptor) {
      lock (_byStage) {
        if (!_byStage.TryGetValue(stage, out var list)) {
          list = [];
          _byStage[stage] = list;
        }
        list.Add(receptor);
      }
    }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) {
      lock (_byStage) {
        return messageType == typeof(ReserveStock) && _byStage.TryGetValue(stage, out var list) ? [.. list] : [];
      }
    }

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }

  private sealed class RecordingFailureChannel : IFailureChannel {
    private readonly List<MessageFailure> _all = [];
    public IReadOnlyList<MessageFailure> All { get { lock (_all) { return [.. _all]; } } }

    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      lock (_all) {
        _all.Add(failure);
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class RecordingCommitChannel : IInboxHandlerCommitChannel {
    private readonly List<HandlerCommitRequest> _all = [];
    public IReadOnlyList<HandlerCommitRequest> All { get { lock (_all) { return [.. _all]; } } }

    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      lock (_all) {
        _all.Add(request);
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class NullInboxChannelWriter : IInboxChannelWriter {
    private readonly System.Threading.Channels.Channel<InboxWork> _channel = System.Threading.Channels.Channel.CreateUnbounded<InboxWork>();
    public System.Threading.Channels.ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class FakeServiceInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "test-svc";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }
}
