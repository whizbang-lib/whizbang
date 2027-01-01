// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Execution;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Shutdown;

/// <summary>
/// #3336: a perspective apply starts the PrePerspectiveDetached stage in the background and waits for it at its end. An
/// apply that failed or was canceled first left the stage running with nothing waiting for it, so a stopping host
/// disposed the service provider the stage still resolved from. Each test runs a real worker over a real runner, holds
/// the stage open while the apply ends, and stops the host.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-at-host-stop</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class EndedApplyDetachedStageHostStopTests {
  private const string PERSPECTIVE = "Shutdown.EndedApply";

  /// <summary>A drained stream and claimed work, each applied by the set-based batch and by the per-stream path.</summary>
  public static IEnumerable<Func<(bool Drain, PerspectiveWriteMode Mode)>> Paths() {
    yield return () => (true, PerspectiveWriteMode.SetBased);
    yield return () => (true, PerspectiveWriteMode.PerStream);
    yield return () => (false, PerspectiveWriteMode.SetBased);
    yield return () => (false, PerspectiveWriteMode.PerStream);
  }

  [Test]
  [MethodDataSource(nameof(Paths))]
  [Timeout(60000)]
  public async Task AnApplyThatFails_LeavesItsDetachedStage_ToTheHostsStopAsync(
      bool drain, PerspectiveWriteMode mode, CancellationToken cancellationToken) {
    var probe = new ApplyProbe { Failure = new InvalidOperationException("the apply failed") };
    using var host = _host(probe, mode);
    await host.StartAsync(cancellationToken);
    await probe.EnqueueAsync(drain, cancellationToken);
    await probe.Held.Entered.Task.WaitAsync(cancellationToken);
    var reported = await probe.Coordinator.Failed.Task.WaitAsync(cancellationToken);

    var waited = await HostShutdown.StopWaitsForAsync(host, host.Services.GetRequiredService<DetachedLifecycleWork>(), probe.Held);

    await Assert.That(reported.Error).IsEqualTo("the apply failed")
      .Because("the apply's own failure is what the worker reports, whatever the stage does");
    await Assert.That(waited).IsTrue()
      .Because("the host disposes its container once the stop returns, and the stage the failed apply started still needs it");
    await Assert.That(await probe.Held.Finished.Task).IsTrue()
      .Because("the stage finishes against a live service provider");
  }

  [Test]
  [MethodDataSource(nameof(Paths))]
  [Timeout(60000)]
  public async Task AnApplyTheStopCancels_LeavesItsDetachedStage_ToTheHostsStopAsync(
      bool drain, PerspectiveWriteMode mode, CancellationToken cancellationToken) {
    var probe = new ApplyProbe();   // no failure: the apply waits until its token is canceled
    using var host = _host(probe, mode);
    await host.StartAsync(cancellationToken);
    await probe.EnqueueAsync(drain, cancellationToken);
    await probe.Held.Entered.Task.WaitAsync(cancellationToken);
    await probe.Applying.Task.WaitAsync(cancellationToken);

    var waited = await HostShutdown.StopWaitsForAsync(host, host.Services.GetRequiredService<DetachedLifecycleWork>(), probe.Held);

    await Assert.That(probe.ApplyCanceled.Task.IsCompleted).IsTrue()
      .Because("the host's stop cancels the apply in progress");
    await Assert.That(waited).IsTrue()
      .Because("the stage the canceled apply started outlives it and still resolves from the container");
    await Assert.That(await probe.Held.Finished.Task).IsTrue();
  }

  // ─────────────────────────────────────────────────────────────────────────

  private static IHost _host(ApplyProbe probe, PerspectiveWriteMode mode) {
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    var instance = new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build());
    builder.Services.TryAddWhizbangDefaults();
    builder.Services.AddLogging();
    builder.Services.AddSingleton<ProviderLiveness>();
    builder.Services.AddSingleton<IServiceInstanceProvider>(instance);
    builder.Services.AddSingleton<IWorkCoordinator>(probe.Coordinator);
    builder.Services.AddSingleton<IEventStore>(probe.Events);
    builder.Services.AddSingleton<IEventTypeProvider>(new Registry());
    builder.Services.AddSingleton<IPerspectiveRunnerRegistry>(new Registry());
    builder.Services.AddSingleton<IReceptorRegistry>(new PreStagesRegistry());
    builder.Services.AddSingleton<HeldApplyPerspective>();
    builder.Services.AddSingleton(probe);
    builder.Services.AddScoped<IReceptorInvoker>(sp => new ProbeInvoker(probe, sp));
    builder.Services.AddSingleton<IHostedService>(sp => _worker(sp, probe, mode));
    return builder.Build();
  }

  private static PerspectiveWorker _worker(IServiceProvider services, ApplyProbe probe, PerspectiveWriteMode mode) {
    var options = new PerspectiveWorkerOptions { DrainLoopMaxIterations = 1, WriteMode = mode };
    return new PerspectiveWorker(
      instanceProvider: services.GetRequiredService<IServiceInstanceProvider>(),
      scopeFactory: services.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(options),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: services.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(new PerspectiveRewindOptions()),
      perspectiveChannelWriter: probe.Channels.ChannelWriter,
      perspectiveCompletionChannel: probe.Channels.CompletionCapture,
      failureChannel: probe.Channels.FailureCapture,
      leaseRenewalChannel: probe.Channels.LeaseRenewalCapture,
      perspectiveDrainChannel: probe.Channels.DrainChannel,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor(options));
  }

  private sealed record HeldApplyEvent(Guid StreamId) : IEvent;

  private sealed record HeldApplyModel(Guid Id);

  private sealed class HeldApplyPerspective;

  /// <summary>One apply, held where the test wants it: its detached stage open, then the apply failing or waiting.</summary>
  private sealed class ApplyProbe {
    private readonly Guid _streamId = TrackedGuid.New();

    public ApplyProbe() {
      var envelope = new MessageEnvelope<IEvent> {
        MessageId = MessageId.New(),
        Payload = new HeldApplyEvent(_streamId),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      };
      Events = new OneEventStore(envelope);
      Coordinator = new OneStreamCoordinator(new StreamEventData {
        StreamId = _streamId,
        EventId = envelope.MessageId.Value,
        EventType = TypeNameFormatter.Format(typeof(HeldApplyEvent)),
        EventData = "{}",
        Metadata = null,
        Scope = null,
        EventWorkId = TrackedGuid.New(),
      });
    }

    public Whizbang.Core.Tests.Workers.PerspectiveWorkerTestHarness Channels { get; } = new();
    public OneEventStore Events { get; }
    public OneStreamCoordinator Coordinator { get; }
    public HeldWork Held { get; } = new();

    /// <summary>What the apply's row write throws; null when it waits for its token instead.</summary>
    public Exception? Failure { get; init; }

    /// <summary>Completes once the apply waits for its token, its detached stage open.</summary>
    public TaskCompletionSource Applying { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the waiting apply was canceled.</summary>
    public TaskCompletionSource ApplyCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task EnqueueAsync(bool drain, CancellationToken cancellationToken) {
      if (drain) {
        await Channels.EnqueueDrainStreamAsync(_streamId, cancellationToken);
        return;
      }
      await Channels.EnqueueWorkAsync(new PerspectiveWork {
        WorkId = TrackedGuid.New(),
        StreamId = _streamId,
        PerspectiveName = PERSPECTIVE,
        LastProcessedEventId = null,
        PartitionNumber = 1,
      }, cancellationToken);
    }
  }

  /// <summary>
  /// Holds the runner's own PrePerspectiveDetached stage whatever its token says, and keeps the apply, which its inline
  /// stage is part of, from going on before the detached one is open. The worker's stages for the same event name no
  /// perspective type and pass through: the worker already tracks them.
  /// </summary>
  private sealed class ProbeInvoker(ApplyProbe probe, IServiceProvider scope) : IReceptorInvoker {
    public async ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
        CancellationToken cancellationToken = default) {
      if (context?.PerspectiveType != typeof(HeldApplyPerspective)) {
        return;
      }
      if (stage == LifecycleStage.PrePerspectiveDetached) {
        await probe.Held.HoldAsync(scope);
      } else if (stage == LifecycleStage.PrePerspectiveInline) {
        await probe.Held.Entered.Task;
        if (probe.Failure is not null) {
          return;   // the row write that follows throws it
        }
        probe.Applying.TrySetResult();
        try {
          await new TaskCompletionSource().Task.WaitAsync(cancellationToken);   // ends only when its token does
        } finally {
          probe.ApplyCanceled.TrySetResult();
        }
      }
    }
  }

  private sealed class HeldApplyRunner(IServiceProvider services, ApplyProbe probe)
      : PerspectiveRunnerBase<HeldApplyPerspective, HeldApplyModel>(
        new RunnerTraits { EventTypes = [typeof(HeldApplyEvent)], ArchivedStreamRowsName = PERSPECTIVE },
        new RunnerDependencies(services, NullLogger.Instance, probe.Events, new FailingRows(probe), services.GetRequiredService<IServiceScopeFactory>())) {
    protected override HeldApplyModel CreateEmptyModel(Guid streamId) => new(streamId);

    protected override (HeldApplyModel?, ModelAction) ApplyEventCore(HeldApplyPerspective perspective, HeldApplyModel? currentModel, IEvent @event) =>
      (currentModel, ModelAction.None);
  }

  private sealed class Registry : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) =>
      new HeldApplyRunner(serviceProvider, serviceProvider.GetRequiredService<ApplyProbe>());

    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new PerspectiveRegistrationInfo(PERSPECTIVE, $"global::{PERSPECTIVE}", "global::Shutdown.EndedApplyModel",
        [TypeNameFormatter.Format(typeof(HeldApplyEvent))])];

    public IReadOnlyList<Type> GetEventTypes() => [typeof(HeldApplyEvent)];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  /// <summary>Lists a receptor at both pre-perspective stages, so the runner fires them; the invoker decides what runs.</summary>
  private sealed class PreStagesRegistry : IReceptorRegistry {
    private static readonly ReceptorInfo[] _one =
      [new ReceptorInfo(typeof(HeldApplyEvent), "held-apply", (_, _, _, _, _) => ValueTask.FromResult<object?>(null))];

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      stage is LifecycleStage.PrePerspectiveDetached or LifecycleStage.PrePerspectiveInline ? _one : [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>Hands the drain its one row and signals the failure the worker reports.</summary>
  private sealed class OneStreamCoordinator(StreamEventData row) : IWorkCoordinator {
    public TaskCompletionSource<PerspectiveCursorFailure> Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<List<StreamEventData>> GetStreamEventsAsync(Guid instanceId, Guid[] streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<List<StreamEventData>>([row]);
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) {
      Failed.TrySetResult(failure);
      return Task.CompletedTask;
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  /// <summary>A store of one event, read by the claimed path and deserialized for the drain.</summary>
  private sealed class OneEventStore(MessageEnvelope<IEvent> envelope) : IEventStore {
    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [envelope];
    public IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      new[] { envelope }.ToAsyncEnumerable();
    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      Task.FromResult<List<MessageEnvelope<IEvent>>>([envelope]);

    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, CancellationToken cancellationToken = default) =>
      AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();
    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) =>
      AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(-1L);
  }

  /// <summary>A perspective store with no rows, whose every write fails with the probe's failure.</summary>
  private sealed class FailingRows(ApplyProbe probe) : IPerspectiveStore<HeldApplyModel> {
    public Task<HeldApplyModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult<HeldApplyModel?>(null);
    public Task UpsertAsync(Guid streamId, HeldApplyModel model, CancellationToken cancellationToken = default) => throw probe.Failure!;
    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, HeldApplyModel model, IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope = null, CancellationToken cancellationToken = default) => throw probe.Failure!;
    public Task<HeldApplyModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull => Task.FromResult<HeldApplyModel?>(null);
    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, HeldApplyModel model, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull => throw probe.Failure!;
    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) => throw probe.Failure!;
    public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
      where TPartitionKey : notnull => throw probe.Failure!;
  }
}
