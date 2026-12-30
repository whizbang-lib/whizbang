// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The direct Service Bus consumer ends a refusal the way the inbox dispatch path does (#2653): a command refused at
/// PreInbox completes, is never failed, and reaches none of its PostInbox receptors, inline or detached. Its stages are
/// handed one typed envelope, which is what lets a later stage see the refusal. The detached stage is awaited through
/// the worker's own drain of its detached work.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/ServiceBusConsumerWorker.cs</code-under-test>
[Category("Workers")]
public class ServiceBusConsumerWorkerCommandRefusalTests {
  private sealed record HoldTable(string Table) : ICommand;

  [Test]
  public async Task Stages_PreInboxReceptorRefuses_CompletesAndNoPostInboxReceptorRunsAsync() {
    await using var harness = new Harness();
    harness.Registry.Add(LifecycleStage.PreInboxInline, "validator", new CommandRefusedException("full", "No tables left"));
    harness.Registry.Add(LifecycleStage.PostInboxInline, "handler", toThrow: null);
    harness.Registry.Add(LifecycleStage.PostInboxDetached, "detached-handler", toThrow: null);

    await harness.RunAsync();

    await Assert.That(harness.Registry.Ran).IsEquivalentTo(["validator"])
      .Because("a command refused at PreInbox must not reach a PostInbox receptor on any path");
    await Assert.That(harness.Strategy.Completions).IsEquivalentTo([harness.Work.MessageId]);
    await Assert.That(harness.Strategy.Failures).IsEmpty();
  }

  [Test]
  public async Task Stages_NoRefusal_EveryStageRunsOnTheOneParsedEnvelopeAsync() {
    await using var harness = new Harness();
    harness.Registry.Add(LifecycleStage.PreInboxInline, "validator", toThrow: null);
    harness.Registry.Add(LifecycleStage.PostInboxInline, "handler", toThrow: null);

    await harness.RunAsync();

    await Assert.That(harness.Registry.Ran).IsEquivalentTo(["validator", "handler"]);
    await Assert.That(harness.Deserializer.Calls).IsEqualTo(1)
      .Because("PreInbox and PostInbox share one typed envelope, so the payload is parsed once");
  }

  [Test]
  public async Task Stages_NoReceptorInvoker_StillCompletesAsync() {
    await using var harness = new Harness();

    await harness.RunAsync(withInvoker: false);

    await Assert.That(harness.Strategy.Completions).IsEquivalentTo([harness.Work.MessageId]);
    await Assert.That(harness.Deserializer.Calls).IsEqualTo(0);
  }

  /// <summary>
  /// #2661: a detached stage runs on past the message's handling, so the token the handling was given is not its own.
  /// A handling token canceled after the stage started no longer ends the stage.
  /// </summary>
  [Test]
  public async Task Stages_AHandlingTokenCanceledAfterTheDetachedStageStarted_LeavesTheStageRunningAsync(CancellationToken cancellationToken) {
    await using var harness = new Harness();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handed = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Registry.AddHeld(LifecycleStage.PreInboxDetached, "detached", async token => {
      started.TrySetResult();
      await release.Task.ConfigureAwait(false);
      handed.TrySetResult(token);
    });
    using var handling = new CancellationTokenSource();

    await harness.RunStagesAsync(handling.Token);
    await started.Task.WaitAsync(cancellationToken);
    await handling.CancelAsync();
    release.SetResult();
    await harness.DrainAsync();

    await Assert.That((await handed.Task.WaitAsync(cancellationToken)).IsCancellationRequested).IsFalse()
      .Because("the handling is over by the time the detached stage goes on; its token is not the stage's");
  }

  [Test]
  public async Task Stages_ADetachedStageTheHostsStopEnds_IsLoggedAsync() {
    var logger = new FakeLogger<ServiceBusConsumerWorker>();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();
    await using var harness = new Harness(logger, new Whizbang.Core.Tests.Lifecycle.StoppingHostLifetime(stopping.Token));
    harness.Registry.AddHeld(LifecycleStage.PreInboxDetached, "detached", token => {
      token.ThrowIfCancellationRequested();
      return Task.CompletedTask;
    });

    await harness.RunStagesAsync(CancellationToken.None);
    await harness.DrainAsync();

    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Level == LogLevel.Information
        && r.Message.Contains(nameof(LifecycleStage.PreInboxDetached), StringComparison.Ordinal)
        && r.Message.Contains("host is stopping", StringComparison.Ordinal))).IsTrue()
      .Because("a detached stage the host's stop ended did not finish, and that is recorded rather than swallowed");
  }

  /// <summary>#2683: a detached stage in flight when the host stops runs out the grace period, then is canceled and logged.</summary>
  [Test]
  [Timeout(30000)]
  public async Task Stages_ADetachedStageInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new Whizbang.Core.Tests.Lifecycle.DetachedStageGraceEnvironment();
    var logger = new FakeLogger<ServiceBusConsumerWorker>(environment.Logs);
    await using var harness = new Harness(logger, configure: s => environment.AddTo(s));
    var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Registry.AddHeld(LifecycleStage.PreInboxDetached, "detached", async token => {
      started.TrySetResult(token);
      await Whizbang.Core.Tests.Lifecycle.CancellationSignal.WhenCanceledAsync(token).ConfigureAwait(false);
    });

    await harness.RunStagesAsync(CancellationToken.None);
    await environment.StopAndRunOutTheGraceAsync(await started.Task.WaitAsync(cancellationToken));
    await harness.DrainAsync();

    await Assert.That(environment.LoggedStopped(nameof(LifecycleStage.PreInboxDetached), harness.Work.MessageId)).IsTrue();
  }

  // ========================================
  // Helpers
  // ========================================

  private sealed class Harness : IAsyncDisposable {
    private readonly ServiceProvider _provider;
    private readonly ServiceBusConsumerWorker _worker;

    public Harness(ILogger<ServiceBusConsumerWorker>? logger = null, IHostApplicationLifetime? host = null,
        Action<IServiceCollection>? configure = null) {
      var services = new ServiceCollection();
      configure?.Invoke(services);
      services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(Registry, sp));
      if (host is not null) {
        services.TryAddWhizbangDefaults();
        services.AddSingleton(host);
        // No grace period: the stop cancels the detached stage at once (#2683 covers the grace itself)
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
          .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DetachedStages:ShutdownGracePeriod"] = "00:00:00" })
          .Build());
      }
      _provider = services.BuildServiceProvider();
      _worker = new ServiceBusConsumerWorker(
        transport: new InertTransport(),
        scopeFactory: _provider.GetRequiredService<IServiceScopeFactory>(),
        logger: logger ?? NullLogger<ServiceBusConsumerWorker>.Instance,
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
        lifecycleMessageDeserializer: Deserializer,
        envelopeSerializer: new EnvelopeSerializer(),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        routingOptions: Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Routing.RoutingOptions()),
        options: new ServiceBusConsumerOptions { Subscriptions = [new TopicSubscription("refusal-topic", "refusal-sub")] });
      var messageId = (Guid)TrackedGuid.New();
      Work = new InboxWork {
        MessageId = messageId,
        Envelope = new MessageEnvelope<JsonElement> {
          MessageId = MessageId.From(messageId),
          Payload = JsonElement.Parse("""{"Table":"t-1"}"""),
          Hops = [],
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
        },
        MessageType = "Tests.HoldTable, Tests",
        StreamId = Guid.CreateVersion7(),
        Status = MessageProcessingStatus.None,
        Attempts = 1,
      };
    }

    public StageRegistry Registry { get; } = new();
    public CountingDeserializer Deserializer { get; } = new(new HoldTable("t-1"));
    public RecordingStrategy Strategy { get; } = new();
    public InboxWork Work { get; }

    public async ValueTask DisposeAsync() {
      _worker.Dispose();
      await _provider.DisposeAsync();
    }

    public async Task RunStagesAsync(CancellationToken handlingToken) {
      await using var scope = _provider.CreateAsyncScope();
      await _worker.RunInboxStagesAsync([Work], scope.ServiceProvider.GetRequiredService<IReceptorInvoker>(), Strategy,
        scope.ServiceProvider, handlingToken);
    }

    public ValueTask DrainAsync() => _worker.DrainDetachedAsync();

    public async Task RunAsync(bool withInvoker = true) {
      await using var scope = _provider.CreateAsyncScope();
      var invoker = withInvoker ? scope.ServiceProvider.GetRequiredService<IReceptorInvoker>() : null;
      await _worker.RunInboxStagesAsync([Work], invoker, Strategy, scope.ServiceProvider, CancellationToken.None);
      await _worker.DrainDetachedAsync();
    }
  }

  private sealed class StageRegistry : IReceptorRegistry {
    private readonly Dictionary<LifecycleStage, List<ReceptorInfo>> _byStage = [];
    private readonly List<string> _ran = [];

    public IReadOnlyList<string> Ran { get { lock (_ran) { return [.. _ran]; } } }

    public void Add(LifecycleStage stage, string id, Exception? toThrow) {
      var receptor = new ReceptorInfo(typeof(HoldTable), id, (_, _, _, _, _) => {
        lock (_ran) {
          _ran.Add(id);
        }
        return toThrow is null ? ValueTask.FromResult<object?>(null) : ValueTask.FromException<object?>(toThrow);
      });
      lock (_byStage) {
        if (!_byStage.TryGetValue(stage, out var list)) {
          list = [];
          _byStage[stage] = list;
        }
        list.Add(receptor);
      }
    }

    public void AddHeld(LifecycleStage stage, string id, Func<CancellationToken, Task> hold) {
      var receptor = new ReceptorInfo(typeof(HoldTable), id, async (_, _, _, _, token) => {
        await hold(token).ConfigureAwait(false);
        return null;
      });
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
        return messageType == typeof(HoldTable) && _byStage.TryGetValue(stage, out var list) ? [.. list] : [];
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

  private sealed class CountingDeserializer(object message) : ILifecycleMessageDeserializer {
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => _count();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => _count();
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => _count();
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => _count();

    private object _count() {
      Interlocked.Increment(ref _calls);
      return message;
    }
  }

  private sealed class RecordingStrategy : IWorkCoordinatorStrategy {
    private readonly List<Guid> _completions = [];
    private readonly List<Guid> _failures = [];
    public IReadOnlyList<Guid> Completions { get { lock (_completions) { return [.. _completions]; } } }
    public IReadOnlyList<Guid> Failures { get { lock (_completions) { return [.. _failures]; } } }

    public void QueueOutboxMessage(OutboxMessage message) { }
    public void QueueInboxMessage(InboxMessage message) { }
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) {
      lock (_completions) {
        _completions.Add(messageId);
      }
    }
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) {
      lock (_completions) {
        _failures.Add(messageId);
      }
    }
    public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
    public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
      Task.FromResult(new WorkBatch { InboxWork = [], OutboxWork = [], PerspectiveWork = [] });
  }

  private sealed class InertTransport : ITransport {
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination,
        string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope,
        TransportDestination destination, CancellationToken cancellationToken = default)
        where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();
  }
}
