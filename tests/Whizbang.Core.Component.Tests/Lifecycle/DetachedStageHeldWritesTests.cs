// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2944: a detached lifecycle stage outlives the step that starts it, so it is never part of that step's unit of work.
/// It flows the caller's context on purpose (the security context, the admission mark), but starts with the held-writes
/// collector cleared: its writes are held and released by its own handling, never into a unit that may already be over.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Lifecycle/LifecycleTrackingState.cs</code-under-test>
/// <docs>fundamentals/receptors/command-refusal#work-that-outlives-the-receptor</docs>
public class DetachedStageHeldWritesTests {
  private sealed record HeldEvent(Guid Id) : IEvent;

  [Test]
  public async Task Tracking_ADetachedStageStartedInsideAnOpenUnit_RunsWithNoCollectorAsync(CancellationToken cancellationToken) {
    var ran = new TaskCompletionSource<DispatchOutboxCollector?>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var provider = _provider(new RecordingInvoker(ran));
    var coordinator = new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance);
    Guid eventId = TrackedGuid.New();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.LocalDispatch, eventId, _envelope(eventId),
      LifecycleStage.PostLifecycleDetached, MessageSource.Local);
    using var unit = DispatchOutboxCollector.BeginCollecting();

    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, provider, CancellationToken.None);

    await Assert.That(await ran.Task.WaitAsync(cancellationToken)).IsNull()
      .Because("the detached stage is not part of the unit of work open around the step that started it");
  }

  [Test]
  public async Task Tracking_ADetachedStageStartedInsideAHandlingsReads_RunsWithoutThemAsync(CancellationToken cancellationToken) {
    var ran = new TaskCompletionSource<StreamReads?>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var provider = _provider(new ReadsRecordingInvoker(ran));
    var coordinator = new LifecycleCoordinator(NullLogger<LifecycleCoordinator>.Instance);
    Guid eventId = TrackedGuid.New();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.LocalDispatch, eventId, _envelope(eventId),
      LifecycleStage.PostLifecycleDetached, MessageSource.Local);
    using var reads = StreamReads.Begin();

    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, provider, CancellationToken.None);

    await Assert.That(await ran.Task.WaitAsync(cancellationToken)).IsNull()
      .Because("the detached stage never joins the reads of the handling that started it");
  }

  private static MessageEnvelope<HeldEvent> _envelope(Guid id) => new() {
    MessageId = MessageId.From(id),
    Payload = new HeldEvent(id),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
  };

  private static ServiceProvider _provider(IReceptorInvoker invoker) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddScoped(_ => invoker);
    services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    return services.BuildServiceProvider();
  }

  /// <summary>The scoped invoker the detached stage resolves: records the reads the stage runs under.</summary>
  private sealed class ReadsRecordingInvoker(TaskCompletionSource<StreamReads?> ran) : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      ran.TrySetResult(StreamReads.Current);
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>The scoped invoker the detached stage resolves: records the collector the stage runs under.</summary>
  private sealed class RecordingInvoker(TaskCompletionSource<DispatchOutboxCollector?> ran) : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      ran.TrySetResult(DispatchOutboxCollector.Current);
      return ValueTask.CompletedTask;
    }
  }
}
