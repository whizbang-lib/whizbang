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
/// A receptor with no <c>[FireAt]</c> handles a received message before its inbox row is completed (#3427). Such a
/// receptor is registered at the two default stages, <see cref="LifecycleStage.LocalImmediateInline"/> and
/// <see cref="LifecycleStage.PostInboxDetached"/>; on the inbox path it once ran at the detached stage, after the row's
/// completion was queued, so a failure was logged and the message never tried again. It now runs with the inline
/// PostInbox stage: a failure is reported and nothing completes the row, so it is offered again after its backoff and
/// dead-lettered at its attempt cap, exactly as a <see cref="LifecycleStage.PostInboxInline"/> receptor's failure is.
/// </summary>
/// <remarks>
/// <para>
/// The design choices locked here: the receptor runs once per successful delivery (never at both the inline position
/// and the detached stage); the receptors at PostInboxInline run first, then the default ones, all before the row's
/// completion is queued (and so before the event is stored and any perspective applies it);
/// <see cref="LifecycleStage.ImmediateDetached"/> still fires once, after the handler succeeded; a receptor attributed
/// <c>[FireAt(PostInboxDetached)]</c>, which is registered at that stage only, stays detached and at-most-once.
/// </para>
/// <para>
/// The worker, the receptor invoker and the stage tracker are the real ones and share one registry, as a host's do; the
/// commit and failure channels record. Every assertion follows an awaited dispatch and the worker's detached work.
/// </para>
/// <para>
/// The terminal stages (<see cref="LifecycleStage.PostAllPerspectivesInline"/>,
/// <see cref="LifecycleStage.PostLifecycleInline"/>) are locked as at-most-once here as well: they fire after the
/// completion is queued, and a failure there is recorded and not retried.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DefaultReceptorRegistration.cs</code-under-test>
/// <docs>messaging/inbox-pattern</docs>
[Category("Workers")]
public class InboxDispatchWorkerDefaultReceptorRetryTests {
  private sealed record ReserveStock(string Sku) : ICommand;

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ADefaultReceptorThatThrows_IsReportedFailed_AndItsRowIsNotCompletedAsync(bool compiledLookupKnowsTheType) {
    // The compiled stage lookup lists a generated default receptor's type at both PostInbox stages; a registration made
    // at runtime is known to the registry alone. Either way the receptor decides the row's completion.
    var harness = new Harness(compiledLookupKnowsTheType);
    harness.RegisterDefault("handler", _ => throw new InvalidOperationException("the handler failed"));

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(harness.Commits.All).IsEmpty()
      .Because("a row whose default receptor failed is not completed, so it is offered again after its backoff");
    var failure = harness.Failures.All.Single();
    await Assert.That(failure.MessageId).IsEqualTo(harness.MessageId);
    await Assert.That(failure.Error).Contains("Lifecycle stage PostInbox failed")
      .Because("the failure is the inline stage's, the one that decides the completion, not the detached stage's");
    await Assert.That(failure.Error).Contains("the handler failed");
  }

  [Test]
  public async Task ADefaultReceptorThatThrowsOnce_RunsAgainOnTheRetry_AndTheRowIsCompletedOnceAsync() {
    var harness = new Harness();
    var runs = 0;
    harness.RegisterDefault("handler", _ => {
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
    await Assert.That(commit.InboxCompletion.Status).IsEqualTo((int)MessageProcessingStatus.EventStored);
  }

  [Test]
  public async Task ADefaultReceptor_RunsOncePerSuccessfulDelivery_BeforeTheRowsCompletionIsQueuedAsync() {
    var harness = new Harness();
    var runs = 0;
    int? commitsSeenByTheReceptor = null;
    harness.RegisterDefault("handler", h => {
      runs++;
      commitsSeenByTheReceptor = h.Commits.All.Count;
    });

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(runs).IsEqualTo(1)
      .Because("the receptor runs at its inline position only, never again at the detached stage it is registered at");
    await Assert.That(commitsSeenByTheReceptor).IsEqualTo(0)
      .Because("the completion, which stores the event and wakes its perspectives, is queued after the handler returned");
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
    await Assert.That(harness.Failures.All).IsEmpty();
  }

  [Test]
  public async Task ThePostInboxInlineReceptorsRunFirst_ThenTheDefaultOnes_ThenTheTerminalStagesAsync() {
    var harness = new Harness();
    var fired = new List<string>();
    harness.RegisterDefault("default-1", _ => fired.Add("default-1"));
    harness.Register(LifecycleStage.PreInboxInline, "pre", _ => fired.Add("PreInbox"));
    harness.Register(LifecycleStage.PostInboxInline, "inline", _ => fired.Add("PostInboxInline"));
    harness.RegisterDefault("default-2", _ => fired.Add("default-2"));
    harness.Register(LifecycleStage.PostAllPerspectivesInline, "all", _ => fired.Add("PostAllPerspectives"));
    harness.Register(LifecycleStage.PostLifecycleInline, "end", _ => fired.Add("PostLifecycle"));

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(string.Join(",", fired))
      .IsEqualTo("PreInbox,PostInboxInline,default-1,default-2,PostAllPerspectives,PostLifecycle");
  }

  [Test]
  public async Task WhenADefaultReceptorFails_TheInlineReceptorsBeforeIt_RunAgainOnTheRetry_AsOneStageAsync() {
    // The default receptors run as part of the inline PostInbox stage: one claim, one failure, one retry of the stage.
    var harness = new Harness();
    var fired = new List<string>();
    var runs = 0;
    harness.Register(LifecycleStage.PostInboxInline, "inline", _ => fired.Add("PostInboxInline"));
    harness.RegisterDefault("handler", _ => {
      fired.Add("default");
      if (++runs == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });
    harness.Register(LifecycleStage.PostLifecycleInline, "end", _ => fired.Add("PostLifecycle"));

    await harness.DispatchAsync(attempt: 1);
    await Assert.That(string.Join(",", fired)).IsEqualTo("PostInboxInline,default")
      .Because("a message whose handler failed has not reached the end of its lifecycle");

    await harness.DispatchAsync(attempt: 2);
    await Assert.That(string.Join(",", fired)).IsEqualTo("PostInboxInline,default,PostInboxInline,default,PostLifecycle");
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AReceptorAttributedPostInboxDetached_StaysDetached_ItsFailureIsReported_AndTheRowIsStillCompletedAsync() {
    // [FireAt(PostInboxDetached)] registers the receptor at that stage only: it is not the default registration, so it
    // keeps the detached, at-most-once behavior. A default receptor beside it is unaffected by its failure.
    var harness = new Harness();
    var defaultRuns = 0;
    var detachedRuns = 0;
    harness.RegisterDefault("handler", _ => defaultRuns++);
    harness.Register(LifecycleStage.PostInboxDetached, "explicit-detached", _ => {
      detachedRuns++;
      throw new InvalidOperationException("the detached receptor failed");
    });

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(detachedRuns).IsEqualTo(1);
    await Assert.That(defaultRuns).IsEqualTo(1);
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1)
      .Because("a detached stage never decides the row's completion");
    await Assert.That(harness.Failures.All.Single().Error).Contains("PostInboxDetached");
  }

  [Test]
  public async Task AReceptorRegisteredAtOneDefaultStageOnly_IsNotTheDefaultRegistrationAsync() {
    // At LocalImmediateInline only (a local handler) it is not run for a received message; at PostInboxDetached only it
    // is the detached receptor of the test above.
    var harness = new Harness();
    var localOnlyRuns = 0;
    harness.Register(LifecycleStage.LocalImmediateInline, "local-only", _ => localOnlyRuns++);

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(localOnlyRuns).IsEqualTo(0);
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
    await Assert.That(harness.Failures.All).IsEmpty();
  }

  [Test]
  public async Task ImmediateDetached_FiresOnce_AfterTheDefaultHandlerSucceeded_AndNotOnTheAttemptThatFailedAsync() {
    var harness = new Harness();
    var fired = new List<string>();
    var runs = 0;
    harness.RegisterDefault("handler", _ => {
      lock (fired) {
        fired.Add("handler");
      }
      if (++runs == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });
    harness.Register(LifecycleStage.ImmediateDetached, "after", _ => {
      lock (fired) {
        fired.Add("ImmediateDetached");
      }
    });

    await harness.DispatchAsync(attempt: 1);
    await Assert.That(string.Join(",", fired)).IsEqualTo("handler")
      .Because("ImmediateDetached starts after the handler, and the handler failed");

    await harness.DispatchAsync(attempt: 2);
    await Assert.That(string.Join(",", fired)).IsEqualTo("handler,handler,ImmediateDetached");
  }

  [Test]
  public async Task ImmediateDetached_WaitsForTheDefaultHandler_WhenADetachedReceptorRunsBesideItAsync() {
    // With a receptor attributed to the detached stage the detached task runs, and it once chained ImmediateDetached;
    // the default handler now runs inline beside it, so ImmediateDetached is started after the handler instead.
    var harness = new Harness();
    var fired = new List<string>();
    var runs = 0;
    harness.RegisterDefault("handler", _ => {
      if (++runs == 1) {
        throw new InvalidOperationException("the first attempt fails");
      }
    });
    harness.Register(LifecycleStage.PostInboxDetached, "explicit-detached", _ => { });
    harness.Register(LifecycleStage.ImmediateDetached, "after", _ => {
      lock (fired) {
        fired.Add("ImmediateDetached");
      }
    });

    await harness.DispatchAsync(attempt: 1);
    await Assert.That(fired).IsEmpty().Because("the handler failed, so nothing fires after it");

    await harness.DispatchAsync(attempt: 2);
    await Assert.That(string.Join(",", fired)).IsEqualTo("ImmediateDetached");
  }

  [Test]
  public async Task ADefaultReceptorThatRefuses_CompletesTheRow_AndIsNeverFailedAsync() {
    // #2653 is unchanged: a refusal is the message's outcome, not a failure to retry.
    var harness = new Harness();
    harness.RegisterDefault("handler", _ => throw new CommandRefusedException("out-of-stock", "None left"));

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(harness.Failures.All).IsEmpty();
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AStateOnlyDelivery_IsCompleted_WithoutRunningADefaultReceptorAsync() {
    var harness = new Harness();
    var runs = 0;
    harness.RegisterDefault("handler", _ => runs++);

    await harness.DispatchAsync(attempt: 1, stateOnly: true);

    await Assert.That(runs).IsEqualTo(0);
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1);
  }

  // ========================================
  // The terminal stages stay at-most-once (#3427, decision 2)
  // ========================================

  [Test]
  [Arguments(LifecycleStage.PostAllPerspectivesInline, "PostAllPerspectives")]
  [Arguments(LifecycleStage.PostLifecycleInline, "PostLifecycle")]
  public async Task ATerminalStageReceptorThatThrows_IsReported_ButTheRowIsAlreadyCompleted_SoTheMessageIsNotRetriedAsync(
      LifecycleStage stage, string stageName) {
    // The documented choice: PostAllPerspectives and PostLifecycle fire after the message was handled and its row's
    // completion queued, so a failure there is recorded and nothing runs the message again. Moving the completion after
    // these stages, or withdrawing it on their failure, would make them at-least-once; this test fails if either happens.
    var harness = new Harness();
    var fired = new List<string>();
    int? commitsSeenByTheTerminalReceptor = null;
    harness.RegisterDefault("handler", _ => fired.Add("handler"));
    harness.Register(stage, "terminal", h => {
      fired.Add(stageName);
      commitsSeenByTheTerminalReceptor = h.Commits.All.Count;
      throw new InvalidOperationException("the terminal receptor failed");
    });

    await harness.DispatchAsync(attempt: 1);

    await Assert.That(commitsSeenByTheTerminalReceptor).IsEqualTo(1)
      .Because("the row's completion is queued before a terminal stage fires, so the stage's outcome cannot decide it");
    await Assert.That(harness.Commits.All).Count().IsEqualTo(1)
      .Because("the completed row is never offered again: a failed terminal stage is not retried");
    await Assert.That(string.Join(",", fired)).IsEqualTo("handler," + stageName);
    var failure = harness.Failures.All.Single();
    await Assert.That(failure.Error).Contains($"Lifecycle stage {stageName} failed").And.Contains("the terminal receptor failed")
      .Because("the failure is recorded, which is all that happens to it");
  }

  // ========================================
  // Helpers
  // ========================================

  private sealed class Harness {
    private readonly StageRegistry _registry = new(typeof(ReserveStock));
    public InboxDispatchWorker Worker { get; }

    public Harness(bool compiledLookupKnowsTheType = true) {
      var services = new ServiceCollection();
      // One tracker for the process, as a host registers it: what a retry in the same process is deduplicated against.
      services.AddSingleton(new LifecycleStageTracker());
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(_registry, sp));
      var sp = services.BuildServiceProvider();
      IReceptorRegistryQuery compiled = compiledLookupKnowsTheType ? new PermissiveReceptorRegistryQuery() : new NoCompiledReceptors();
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
        lifecycleMessageDeserializer: new FixedDeserializer(new ReserveStock("sku-1")),
        leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
        leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
        receptorRegistry: compiled,
        discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance,
          new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance),
          Options.Create(new RetiredEventTypesOptions()), NullMessageTypeCatalog.Instance),
        // The registry the invoker reads, as in a host: one singleton answers both.
        runtimeReceptorRegistry: _registry,
        deadLetterStore: NullDeadLetterStore.Instance,
        generationProvider: new DefaultGenerationProvider(),
        claimOptions: Options.Create(new ClaimWorkerOptions()));
    }

    public Guid MessageId { get; } = (Guid)TrackedGuid.New();
    public RecordingFailureChannel Failures { get; } = new();
    public RecordingCommitChannel Commits { get; } = new();

    public void Register(LifecycleStage stage, string id, Action<Harness> body) => _registry.Add(stage, _receptor(id, body));

    /// <summary>Registers a receptor as the generator registers one with no [FireAt]: one id at both default stages.</summary>
    public void RegisterDefault(string id, Action<Harness> body) {
      var receptor = _receptor(id, body);
      _registry.Add(LifecycleStage.LocalImmediateInline, receptor);
      _registry.Add(LifecycleStage.PostInboxDetached, receptor);
    }

    private ReceptorInfo _receptor(string id, Action<Harness> body) =>
      new(_registry.MessageType, id, (_, _, _, _, _) => {
        body(this);
        return ValueTask.FromResult<object?>(null);
      });

    /// <summary>
    /// Dispatches the row as one claim of it would: a row read again for a retry is a new envelope with the same id.
    /// Returns once the dispatch and every detached stage it started have ended.
    /// </summary>
    public async Task DispatchAsync(int attempt, bool stateOnly = false) {
      var envelope = new MessageEnvelope<JsonElement> {
        MessageId = Whizbang.Core.ValueObjects.MessageId.From(MessageId),
        Payload = JsonElement.Parse("""{"Sku":"sku-1"}"""),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        Hops = [],
        StateOnly = stateOnly,
      };
      await Worker.ProcessOneInnerAsync(new InboxWork {
        MessageId = MessageId,
        Envelope = envelope,
        MessageType = "Tests.ReserveStock, Tests",
        Attempts = attempt,
        Status = MessageProcessingStatus.Stored,
      }, CancellationToken.None);
      await Worker.DetachedWork.DrainAsync(CancellationToken.None);
    }
  }

  /// <summary>A compiled stage lookup that knows no receptor, as for a type only runtime registrations handle.</summary>
  private sealed class NoCompiledReceptors : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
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
