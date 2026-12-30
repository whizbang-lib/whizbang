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
/// An inbox row is completed after its inline receptors have run, and only when none of them failed (#3364). The
/// completion was once queued whatever the PreInbox stage did and before the PostInbox stages ran, so a receptor that
/// threw at either inline stage was reported failed while its row was on its way to being deleted, and the message was
/// never tried again. Now the failure is reported and nothing completes the row: it is offered again after its backoff
/// and dead-lettered at its attempt cap, as any other failed inbox row is. The retry runs the receptor again (the stage
/// tracker releases a stage that threw) and the stages that already succeeded are not fired a second time. A detached
/// stage never decides the row's completion, and a successful row is completed exactly once. A composite's inline
/// receptors, which run before its fan-out, are retried the same way.
/// </summary>
/// <remarks>
/// The worker, the receptor invoker and the stage tracker are the real ones; the commit and failure channels record.
/// Every assertion follows an awaited dispatch, and a detached stage is awaited through the worker's detached work.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>messaging/inbox-pattern</docs>
[Category("Workers")]
public class InboxDispatchWorkerPostInboxRetryTests {
  private sealed record ReserveStock(string Sku) : ICommand;

  private sealed record ImportedRow(string Id) : IEvent;

  private sealed class ImportedBatch : Whizbang.Core.Minting.ICompositeEvent {
    public IEnumerable<IMessage> InnerEvents => [new ImportedRow("row-1")];
  }

  [Test]
  public async Task APostInboxInlineReceptorThatThrows_IsReportedFailed_AndItsRowIsNotCompletedAsync() {
    var harness = new Harness();
    harness.Register(LifecycleStage.PostInboxInline, _ => throw new InvalidOperationException("the handler failed"));

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(harness.Commits.All).IsEmpty()
      .Because("a row whose inline PostInbox receptor failed is not completed, so it is offered again after its backoff");
    var failure = harness.Failures.All.Single();
    await Assert.That(failure.MessageId).IsEqualTo(harness.MessageId);
    await Assert.That(failure.Error).Contains("PostInbox");
    await Assert.That(failure.Error).Contains("the handler failed");
  }

  [Test]
  public async Task APostInboxInlineReceptorThatThrowsOnce_RunsAgainOnTheRetry_AndTheRowIsCompletedOnceAsync() {
    var harness = new Harness();
    var runs = 0;
    harness.Register(LifecycleStage.PostInboxInline, _ => {
      if (++runs == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });

    await harness.DispatchAsync(attempt: 1);
    await harness.DispatchAsync(attempt: 2);

    await Assert.That(runs).IsEqualTo(2).Because("the retry runs the receptor that failed");
    await Assert.That(harness.Failures.All).Count().IsEqualTo(1).Because("only the first attempt failed");
    var commit = harness.Commits.All.Single();
    await Assert.That(commit.InboxCompletion.MessageId).IsEqualTo(harness.MessageId);
    await Assert.That(commit.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored)
      .Because("the retry that succeeded completes the row through its normal completion, once");
  }

  [Test]
  public async Task APreInboxInlineReceptorThatThrows_IsReportedFailed_TheHandlerDoesNotRun_AndTheRowIsNotCompletedAsync() {
    var harness = new Harness();
    var handlerRuns = 0;
    harness.Register(LifecycleStage.PreInboxInline, _ => throw new InvalidOperationException("validation failed"));
    harness.Register(LifecycleStage.PostInboxInline, _ => handlerRuns++);

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(harness.Commits.All).IsEmpty()
      .Because("a row whose inline PreInbox receptor failed is not completed, so it is offered again after its backoff");
    await Assert.That(handlerRuns).IsEqualTo(0)
      .Because("the handler does not run on an attempt whose earlier inline stage failed");
    var failure = harness.Failures.All.Single();
    await Assert.That(failure.Error).Contains("PreInbox");
    await Assert.That(failure.Error).Contains("validation failed");
  }

  [Test]
  public async Task APreInboxInlineReceptorThatThrowsOnce_RunsAgainOnTheRetry_ThenTheHandlerRuns_AndTheRowIsCompletedOnceAsync() {
    var harness = new Harness();
    var fired = new List<string>();
    var preRuns = 0;
    harness.Register(LifecycleStage.PreInboxInline, _ => {
      fired.Add("PreInbox");
      if (++preRuns == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });
    harness.Register(LifecycleStage.PostInboxInline, _ => fired.Add("PostInbox"));

    await harness.DispatchAsync(attempt: 1);
    await harness.DispatchAsync(attempt: 2);

    await Assert.That(string.Join(",", fired)).IsEqualTo("PreInbox,PreInbox,PostInbox");
    await Assert.That(harness.Failures.All).Count().IsEqualTo(1);
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ACompositesInlineReceptorThatThrowsOnce_FailsTheRowWithoutCompletingIt_AndRunsAgainOnTheRetryAsync() {
    // The composite's inline receptors run before its fan-out; their exception is the dispatch's, which the worker
    // routes to the failure channel. The retry found the stage already claimed and fanned out without the receptor.
    var harness = new Harness(new ImportedBatch());
    var runs = 0;
    harness.Register(LifecycleStage.PostInboxInline, _ => {
      if (++runs == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });

    await harness.DispatchQueuedAsync(attempt: 1);
    await Assert.That(harness.Commits.All).IsEmpty().Because("the failed attempt completes nothing");
    await Assert.That(harness.Failures.All).Count().IsEqualTo(1);

    await harness.DispatchQueuedAsync(attempt: 2);
    await Assert.That(runs).IsEqualTo(2).Because("the retry runs the composite's receptor again");
    await Assert.That(harness.Failures.All.Count(f => f.Error!.Contains("the first attempt fails"))).IsEqualTo(1)
      .Because("the receptor failed once; the fan-out that follows it is not what this test is about");
  }

  [Test]
  public async Task TheRowsCompletion_IsQueuedAfterItsInlinePostInboxReceptorsHaveRunAsync() {
    // The design choice locked here: completion waits for the inline handlers, so their outcome can decide it.
    var harness = new Harness();
    int? commitsSeenByTheReceptor = null;
    harness.Register(LifecycleStage.PostInboxInline, h => commitsSeenByTheReceptor = h.Commits.All.Count);

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(commitsSeenByTheReceptor).IsEqualTo(0)
      .Because("the row's completion is not queued until its inline PostInbox receptors have returned");
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
    await Assert.That(harness.Failures.All).IsEmpty();
  }

  [Test]
  public async Task WhenTheInlinePostInboxReceptorFails_TheStagesAfterIt_FireOnTheRetry_AndTheStagesBeforeIt_FireOnceAsync() {
    var harness = new Harness();
    var fired = new List<string>();
    var postInboxRuns = 0;
    harness.Register(LifecycleStage.PreInboxInline, _ => fired.Add("PreInbox"));
    harness.Register(LifecycleStage.PostInboxInline, _ => {
      fired.Add("PostInbox");
      if (++postInboxRuns == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });
    harness.Register(LifecycleStage.PostAllPerspectivesInline, _ => fired.Add("PostAllPerspectives"));
    harness.Register(LifecycleStage.PostLifecycleInline, _ => fired.Add("PostLifecycle"));

    await harness.DispatchAsync(attempt: 1);
    await Assert.That(string.Join(",", fired)).IsEqualTo("PreInbox,PostInbox")
      .Because("a message whose handler failed has not reached the end of its lifecycle");

    await harness.DispatchAsync(attempt: 2);
    await Assert.That(string.Join(",", fired)).IsEqualTo("PreInbox,PostInbox,PostInbox,PostAllPerspectives,PostLifecycle")
      .Because("the retry runs the failed stage and what follows it; the stage that succeeded is not fired twice");
  }

  [Test]
  public async Task APostInboxDetachedReceptorThatThrows_IsReportedFailed_AndTheRowIsStillCompletedAsync() {
    // Unchanged by #3364: a detached stage is fire-and-forget and never decides the row's completion.
    var harness = new Harness();
    harness.Register(LifecycleStage.PostInboxDetached, _ => throw new InvalidOperationException("the detached handler failed"));

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
    await Assert.That(harness.Failures.All.Single().Error).Contains("PostInboxDetached");
  }

  [Test]
  public async Task APostInboxInlineReceptorThatRefuses_CompletesTheRow_AndIsNeverFailedAsync() {
    // #2653 is unchanged: a refusal is the message's outcome, not a failure to retry.
    var harness = new Harness();
    harness.Register(LifecycleStage.PostInboxInline, _ => throw new CommandRefusedException("out-of-stock", "None left"));

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(harness.Failures.All).IsEmpty();
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AStateOnlyDelivery_IsCompleted_WithoutRunningAStageAsync() {
    var harness = new Harness();
    var runs = 0;
    harness.Register(LifecycleStage.PostInboxInline, _ => runs++);

    await harness.DispatchAsync(attempt: 1, stateOnly: true);

    await Assert.That(runs).IsEqualTo(0);
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
    await Assert.That(harness.Failures.All).IsEmpty();
  }

  // ========================================
  // Helpers
  // ========================================

  private sealed class Harness {
    private readonly StageRegistry _registry;
    public InboxDispatchWorker Worker { get; }

    public Harness(object? message = null) {
      message ??= new ReserveStock("sku-1");
      _registry = new StageRegistry(message.GetType());
      var services = new ServiceCollection();
      // One tracker for the process, as a host registers it: what a retry in the same process is deduplicated against.
      services.AddSingleton(new LifecycleStageTracker());
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(_registry, sp));
      var sp = services.BuildServiceProvider();
      Worker = new InboxDispatchWorker(
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new FakeServiceInstanceProvider(),
        inboxChannelWriter: new NullInboxChannelWriter(),
        handlerCommitChannel: Commits,
        failureChannel: Failures,
        options: Options.Create(new InboxDispatchWorkerOptions { Enabled = true }),
        coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
        logger: NullLogger<InboxDispatchWorker>.Instance,
        integrityOptions: Options.Create(new StreamIntegrityOptions()),
        lifecycleMessageDeserializer: new FixedDeserializer(message),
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
    }

    public Guid MessageId { get; } = (Guid)TrackedGuid.New();
    public RecordingFailureChannel Failures { get; } = new();
    public RecordingCommitChannel Commits { get; } = new();

    public void Register(LifecycleStage stage, Action<Harness> body) =>
      _registry.Add(stage, new ReceptorInfo(_registry.MessageType, "at-" + stage, (_, _, _, _, _) => {
        body(this);
        return ValueTask.FromResult<object?>(null);
      }));

    /// <summary>
    /// Dispatches the row as one claim of it would: a row read again for a retry is a new envelope with the same id.
    /// Returns once the dispatch and every detached stage it started have ended.
    /// </summary>
    public async Task DispatchAsync(int attempt, bool stateOnly = false) {
      await Worker.ProcessOneInnerAsync(_work(attempt, stateOnly), CancellationToken.None);
      await Worker.DetachedWork.DrainAsync(CancellationToken.None);
    }

    /// <summary>Dispatches the row as the worker's queue consumer does, which routes a dispatch that throws to the failure channel.</summary>
    public async Task DispatchQueuedAsync(int attempt) {
      await Worker.DispatchQueuedAsync(_work(attempt, stateOnly: false), CancellationToken.None);
      await Worker.DetachedWork.DrainAsync(CancellationToken.None);
    }

    private InboxWork _work(int attempt, bool stateOnly) {
      var envelope = new MessageEnvelope<JsonElement> {
        MessageId = Whizbang.Core.ValueObjects.MessageId.From(MessageId),
        Payload = JsonElement.Parse("""{"Sku":"sku-1"}"""),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        Hops = [],
        StateOnly = stateOnly,
      };
      return new InboxWork {
        MessageId = MessageId,
        Envelope = envelope,
        MessageType = "Tests.ReserveStock, Tests",
        Attempts = attempt,
        Status = MessageProcessingStatus.Stored,
      };
    }
  }

  private sealed class FixedDeserializer(object message) : ILifecycleMessageDeserializer {
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => message;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => message;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => message;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => message;
  }

  private sealed class StageRegistry(Type messageType) : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];

    public Type MessageType => messageType;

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
        return messageType == MessageType && _byStage.TryGetValue(stage, out var list) ? [.. list] : [];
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
