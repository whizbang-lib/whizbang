// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Dispatcher.LateElsewhere;
using Whizbang.Core.Tests.Dispatcher.LateHome;
using Whizbang.Core.ValueObjects;

#pragma warning disable RCS1163 // Unused parameter: fake receptor delegates match the interface signatures.

namespace Whizbang.Core.Tests.Dispatcher.LateHome {
  /// <summary>A command this service owns and handles locally.</summary>
  public record StartImport(string Batch);

  /// <summary>An event a receptor's long-running work publishes.</summary>
  public record ImportRowStored([property: StreamId] Guid RowId) : IEvent;
}

namespace Whizbang.Core.Tests.Dispatcher.LateElsewhere {
  /// <summary>A command another service owns, so a send of it goes to the outbox.</summary>
  public record NotifyImporter(string Batch);
}

namespace Whizbang.Core.Tests.Dispatcher {
  /// <summary>
  /// #2944, end to end: a receptor that starts work and returns (a <c>Task.Run</c>, a timer) leaves that work holding the
  /// receptor's execution context, held-writes collector included. Every write the work makes after the receptor's held
  /// writes were released is stored: through the outbox, or into a unit of work still open around the receptor. Each
  /// such write is counted, and the first from each released handling is logged, naming who held it.
  /// </summary>
  /// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
  /// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
  /// <docs>fundamentals/receptors/command-refusal#work-that-outlives-the-receptor</docs>
  [Category("Dispatcher")]
  public class DispatcherWriteAfterReleaseTests {
    private static readonly string[] _ownedDomains = ["Whizbang.Core.Tests.Dispatcher.LateHome"];
    private const string WRITES_AFTER_RELEASE = "whizbang.dispatcher.writes_after_release";

    [Test]
    public async Task SendAsync_HandlerStartsWorkThatSendsAfterItReturned_TheSendIsStoredAsync(CancellationToken cancellationToken) {
      var harness = new Harness();
      harness.Handler = _ => {
        harness.StartLateWork(d => d.SendAsync(new NotifyImporter("b1")));
        return ValueTask.FromResult<object?>(null);
      };

      await harness.Dispatcher.SendAsync(new StartImport("b1"));
      await harness.RunLateWorkAsync(cancellationToken);

      await Assert.That(harness.Strategy.Queued.Select(m => m.MessageType)).IsEquivalentTo([_wireName(typeof(NotifyImporter))])
        .Because("a send from work the handler started is stored, not dropped into the handler's released collector");
    }

    [Test]
    public async Task PublishAsync_FromAReceptorsLongWorkThroughTheReceptorInvoker_TheEventIsStoredAsync(CancellationToken cancellationToken) {
      var harness = new Harness();
      var receptor = new ReceptorInfo(typeof(StartImport), "import-trigger", (_, _, _, _, _) => {
        harness.StartLateWork(d => d.PublishAsync(new ImportRowStored(Guid.CreateVersion7())));
        return ValueTask.FromResult<object?>(null);
      });
      var invoker = new Whizbang.Core.Messaging.ReceptorInvoker(new OneStageRegistry(LifecycleStage.PostInboxDetached, receptor), harness.Services);

      await invoker.InvokeAsync(_envelope(new StartImport("b1")), LifecycleStage.PostInboxDetached, cancellationToken: cancellationToken);
      await harness.RunLateWorkAsync(cancellationToken);

      await Assert.That(harness.Strategy.Queued.Select(m => m.MessageType)).Contains(_wireName(typeof(ImportRowStored)))
        .Because("the event the receptor's work published after it returned is stored");
    }

    [Test]
    public async Task SendManyAsync_FromWorkStartedByAHandler_EveryCopyIsStoredAsync(CancellationToken cancellationToken) {
      var harness = new Harness();
      harness.Handler = _ => {
        harness.StartLateWork(async d => await d.SendManyAsync<NotifyImporter>([new NotifyImporter("a"), new NotifyImporter("b")]));
        return ValueTask.FromResult<object?>(null);
      };

      await harness.Dispatcher.SendAsync(new StartImport("b1"));
      await harness.RunLateWorkAsync(cancellationToken);

      await Assert.That(harness.Strategy.Queued).Count().IsEqualTo(2);
    }

    [Test]
    public async Task SendAsync_LateWriteWhileAUnitAroundTheHandlerIsStillOpen_JoinsThatUnitAsync(CancellationToken cancellationToken) {
      var harness = new Harness();
      harness.Handler = _ => {
        harness.StartLateWork(d => d.SendAsync(new NotifyImporter("b1")));
        return ValueTask.FromResult<object?>(null);
      };
      using var unit = DispatchOutboxCollector.BeginCollecting();

      await harness.Dispatcher.SendAsync(new StartImport("b1"));
      await harness.RunLateWorkAsync(cancellationToken);

      await Assert.That(unit.Collector.Collected.Select(m => m.MessageType)).IsEquivalentTo([_wireName(typeof(NotifyImporter))])
        .Because("the unit of work around the handler is still open, so it commits the write");
      await Assert.That(harness.Strategy.Queued).IsEmpty();
      await Assert.That(harness.Logged()).Count().IsEqualTo(1);
      await Assert.That(harness.Logged()[0].Message).Contains("open unit of work");
    }

    [Test]
    public async Task SendAsync_LateWrites_AreCountedEachTime_AndLoggedOncePerReleasedHandlingAtDebugAsync(CancellationToken cancellationToken) {
      var harness = new Harness();
      harness.Handler = _ => {
        harness.StartLateWork(async d => {
          await d.SendAsync(new NotifyImporter("1"));
          await d.SendAsync(new NotifyImporter("2"));
        });
        return ValueTask.FromResult<object?>(null);
      };

      await harness.Dispatcher.SendAsync(new StartImport("b1"));
      await harness.RunLateWorkAsync(cancellationToken);

      var logged = harness.Logged();
      await Assert.That(logged).Count().IsEqualTo(1).Because("one line per released handling, however many writes follow");
      await Assert.That(logged[0].Level).IsEqualTo(LogLevel.Debug);
      await Assert.That(logged[0].Message).Contains(nameof(NotifyImporter)).And.Contains("outbox");
      await Assert.That(harness.LateWrites()[0].Value).IsEqualTo(2L).Because("the counter is passive: it reports the running total");
    }

    [Test]
    public async Task ReceptorInvoker_LateWriteLog_NamesTheReceptorAndTheMessageItHandledAsync(CancellationToken cancellationToken) {
      var harness = new Harness();
      var receptor = new ReceptorInfo(typeof(StartImport), "import-trigger", (_, _, _, _, _) => {
        harness.StartLateWork(d => d.SendAsync(new NotifyImporter("b1")));
        return ValueTask.FromResult<object?>(null);
      });
      var invoker = new Whizbang.Core.Messaging.ReceptorInvoker(new OneStageRegistry(LifecycleStage.PostInboxDetached, receptor), harness.Services);

      await invoker.InvokeAsync(_envelope(new StartImport("b1")), LifecycleStage.PostInboxDetached, cancellationToken: cancellationToken);
      await harness.RunLateWorkAsync(cancellationToken);

      var logged = harness.Logged();
      await Assert.That(logged).Count().IsEqualTo(1);
      await Assert.That(logged[0].Message).Contains("import-trigger").And.Contains(nameof(StartImport));
      await Assert.That(harness.LateWrites()[0].Tags["holder"]?.ToString()).Contains("import-trigger");
    }

    [Test]
    public async Task SendAsync_LateWriteOnAHostWithoutDispatcherMetrics_IsStillStoredAsync(CancellationToken cancellationToken) {
      var harness = new Harness(withMetrics: false);
      harness.Handler = _ => {
        harness.StartLateWork(d => d.SendAsync(new NotifyImporter("b1")));
        return ValueTask.FromResult<object?>(null);
      };

      await harness.Dispatcher.SendAsync(new StartImport("b1"));
      await harness.RunLateWorkAsync(cancellationToken);

      await Assert.That(harness.Strategy.Queued).Count().IsEqualTo(1);
    }

    [Test]
    public async Task DetachedStages_StartedInsideAnOpenUnit_RunWithNoCollectorAsync(CancellationToken cancellationToken) {
      // The detached stages a send starts outlive it, so they are never part of the unit of work around the send.
      var stageRan = new TaskCompletionSource<DispatchOutboxCollector?>(TaskCreationOptions.RunContinuationsAsynchronously);
      var harness = new Harness(detachedStage: new RecordingInvoker(stageRan));
      using var unit = DispatchOutboxCollector.BeginCollecting();

      await harness.Dispatcher.SendAsync(new StartImport("b1"));

      await Assert.That(await stageRan.Task.WaitAsync(cancellationToken)).IsNull()
        .Because("a detached stage starts with the held-writes collector cleared");
    }

    [Test]
    public async Task PublishAsync_FromAReceptorsLongWorkOnAStreamTheReceptorRead_ExpectsNoVersionFromThatReadAsync(CancellationToken cancellationToken) {
      // The receptor read the stream at version 4 and returned; its work's later event is not the handling's first event
      // on the stream, so it must not carry that read to the append, where a stream moved since would refuse it.
      var harness = new Harness();
      var rowId = Guid.CreateVersion7();
      var receptor = new ReceptorInfo(typeof(StartImport), "import-trigger", (_, _, _, _, _) => {
        StreamVersionExpectation.Expect(rowId, 4);
        harness.StartLateWork(d => d.PublishAsync(new ImportRowStored(rowId)));
        return ValueTask.FromResult<object?>(null);
      });
      var invoker = new Whizbang.Core.Messaging.ReceptorInvoker(new OneStageRegistry(LifecycleStage.PostInboxDetached, receptor), harness.Services);

      await invoker.InvokeAsync(_envelope(new StartImport("b1")), LifecycleStage.PostInboxDetached, cancellationToken: cancellationToken);
      await harness.RunLateWorkAsync(cancellationToken);

      var stored = harness.Strategy.Queued.Single(m => m.MessageType == _wireName(typeof(ImportRowStored)));
      await Assert.That(stored.StreamId).IsEqualTo(rowId).Because("the event is on the stream the receptor read, or this proves nothing");
      await Assert.That(stored.ExpectedStreamVersion).IsNull();
    }

    [Test]
    public async Task DetachedStages_StartedInsideAHandlingsReads_RunWithoutThemAsync(CancellationToken cancellationToken) {
      var stageRan = new TaskCompletionSource<StreamReads?>(TaskCreationOptions.RunContinuationsAsynchronously);
      var harness = new Harness(detachedStage: new ReadsRecordingInvoker(stageRan));
      using var reads = StreamReads.Begin();

      await harness.Dispatcher.SendAsync(new StartImport("b1"));

      await Assert.That(await stageRan.Task.WaitAsync(cancellationToken)).IsNull()
        .Because("a detached stage never joins the reads of the handling that started it");
    }

    // ========================================
    // Helpers
    // ========================================

    private static string _wireName(Type type) => type.AssemblyQualifiedName ?? type.Name;

    private static MessageEnvelope<StartImport> _envelope(StartImport message) => new() {
      MessageId = MessageId.New(),
      Payload = message,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    private sealed class Harness {
      private readonly TaskCompletionSource _handlerReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
      private Task _lateWork = Task.CompletedTask;

      public Harness(bool withMetrics = true, IReceptorInvoker? detachedStage = null) {
        var services = new ServiceCollection();
        var routing = new RoutingOptions();
        routing.OwnDomains(_ownedDomains);
        services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(routing));
        services.AddSingleton<IEnvelopeSerializer>(new StubEnvelopeSerializer());
        services.AddSingleton<IWorkCoordinatorStrategy>(Strategy);
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace)).AddFakeLogging();
        services.AddMetrics();
        if (withMetrics) {
          services.AddSingleton(sp => new WhizbangMetrics(sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
          services.AddSingleton<DispatcherMetrics>();
        }
        IReceptorRegistry? registry = null;
        if (detachedStage is not null) {
          services.AddScoped(_ => detachedStage);
          registry = new OneStageRegistry(LifecycleStage.LocalImmediateDetached,
            new ReceptorInfo(typeof(StartImport), "detached", (_, _, _, _, _) => ValueTask.FromResult<object?>(null)));
        }
        Services = services.BuildServiceProvider();
        WritesAfterRelease = new MetricCollector<long>(Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(),
          DispatcherMetrics.METER_NAME, WRITES_AFTER_RELEASE);
        Dispatcher = new LateDispatcher(Services, registry, msg => Handler(msg));
      }

      public ServiceProvider Services { get; }
      public LateDispatcher Dispatcher { get; }
      public RecordingStrategy Strategy { get; } = new();
      public MetricCollector<long> WritesAfterRelease { get; }
      public Func<object, ValueTask<object?>> Handler { get; set; } = _ => ValueTask.FromResult<object?>(null);

      /// <summary>Starts work that outlives the handler, the way a consumer does: <c>_ = Task.Run(...)</c>.</summary>
      public void StartLateWork(Func<IDispatcher, Task> work) =>
        _lateWork = Task.Run(async () => {
          await _handlerReturned.Task;
          await work(Dispatcher);
        }, CancellationToken.None);

      /// <summary>Lets the late work run, now that the handler returned, and waits for it to finish.</summary>
      public async Task RunLateWorkAsync(CancellationToken cancellationToken) {
        _handlerReturned.SetResult();
        await _lateWork.WaitAsync(cancellationToken);
      }

      /// <summary>The counter's observed totals per holder; it is passive, so it is observed on demand.</summary>
      public IReadOnlyList<CollectedMeasurement<long>> LateWrites() {
        WritesAfterRelease.RecordObservableInstruments();
        return [.. WritesAfterRelease.GetMeasurementSnapshot().Where(m => m.Tags.ContainsKey("holder"))];
      }

      public IReadOnlyList<FakeLogRecord> Logged() =>
        [.. Services.GetFakeLogCollector().GetSnapshot().Where(r => r.Message.Contains("after", StringComparison.Ordinal)
          && r.Message.Contains("released", StringComparison.Ordinal))];
    }

    private sealed class LateDispatcher(IServiceProvider sp, IReceptorRegistry? registry, Func<object, ValueTask<object?>> handler)
      : Core.Dispatcher(sp, new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
        envelopeSerializer: new StubEnvelopeSerializer(), streamIdExtractor: new RowStreamIds(), receptorRegistry: registry) {
      protected override ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) => null;

      protected override VoidReceptorInvoker? GetVoidReceptorInvoker(object message, Type messageType) =>
        messageType == typeof(StartImport) ? async msg => await handler(msg) : null;

      protected override Func<object, ValueTask<object?>>? GetReceptorInvokerAny(object message, Type messageType) => null;

      protected override ReceptorPublisher<TEvent> GetReceptorPublisher<TEvent>(TEvent eventData, Type eventType) =>
        _ => Task.CompletedTask;

      protected override Func<object, IMessageEnvelope?, CancellationToken, Task>? GetUntypedReceptorPublisher(Type eventType) => null;

      protected override SyncReceptorInvoker<TResult>? GetSyncReceptorInvoker<TResult>(object message, Type messageType) => null;

      protected override VoidSyncReceptorInvoker? GetVoidSyncReceptorInvoker(object message, Type messageType) => null;

      protected override DispatchModes? GetReceptorDefaultRouting(Type messageType) => null;
    }

    private sealed class OneStageRegistry(LifecycleStage registeredAt, ReceptorInfo receptor) : IReceptorRegistry {
      public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
        messageType == typeof(StartImport) && stage == registeredAt ? [receptor] : [];

      public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
      public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
      public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
      public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
        throw new NotSupportedException();
    }

    /// <summary>The scoped invoker a detached stage resolves: records the collector the stage runs under.</summary>
    private sealed class RecordingInvoker(TaskCompletionSource<DispatchOutboxCollector?> ran) : IReceptorInvoker {
      public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
        ran.TrySetResult(DispatchOutboxCollector.Current);
        return ValueTask.CompletedTask;
      }
    }

    /// <summary>The scoped invoker a detached stage resolves: records the reads the stage runs under.</summary>
    private sealed class ReadsRecordingInvoker(TaskCompletionSource<StreamReads?> ran) : IReceptorInvoker {
      public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
        ran.TrySetResult(StreamReads.Current);
        return ValueTask.CompletedTask;
      }
    }

    /// <summary>Names an imported row's stream, as the generated extractor does from its [StreamId].</summary>
    private sealed class RowStreamIds : IStreamIdExtractor {
      public Guid? ExtractStreamId(object message, Type messageType) => message is ImportRowStored row ? row.RowId : null;
    }

    private sealed class StubEnvelopeSerializer : IEnvelopeSerializer {
      public SerializedEnvelope SerializeEnvelope<TMessage>(IMessageEnvelope<TMessage> envelope) {
        var jsonEnvelope = new MessageEnvelope<JsonElement> {
          MessageId = envelope.MessageId,
          Payload = JsonSerializer.SerializeToElement(new { }),
          Hops = envelope.Hops?.ToList() ?? [],
          DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
        };
        var messageType = envelope.Payload!.GetType().AssemblyQualifiedName ?? typeof(TMessage).Name;
        return new SerializedEnvelope(jsonEnvelope, $"Envelope[[{messageType}]]", messageType);
      }

      public object DeserializeMessage(MessageEnvelope<JsonElement> jsonEnvelope, string messageTypeName) => new();
    }

    private sealed class RecordingStrategy : IWorkCoordinatorStrategy {
      private readonly List<OutboxMessage> _queued = [];
      public IReadOnlyList<OutboxMessage> Queued { get { lock (_queued) { return [.. _queued]; } } }
      public void QueueOutboxMessage(OutboxMessage message) {
        lock (_queued) {
          _queued.Add(message);
        }
      }
      public void QueueInboxMessage(InboxMessage message) { }
      public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
      public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) { }
      public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
      public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) { }
      public Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) => Task.CompletedTask;
      public Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) =>
        Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    }
  }
}
