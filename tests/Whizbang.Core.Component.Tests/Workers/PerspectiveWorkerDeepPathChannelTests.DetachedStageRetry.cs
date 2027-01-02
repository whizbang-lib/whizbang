// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// What the perspective worker's retry of a stream does with the detached PrePerspective stage it fires (#3427,
/// item 3), with the real receptor invoker and stage tracker. A detached stage never causes a retry by itself: its
/// failure is logged and the batch checkpoints. When the stream is processed again because its apply failed, the
/// stage is invoked again for the same event, and the stage tracker decides what that does: a stage that threw gave
/// its claim back (#3364), so its receptor runs again; a stage that succeeded has fired, so it is not run a second
/// time in the same process.
/// </summary>
/// <remarks>
/// Verification only: no behavior is changed for these stages. Each step waits on the worker's own signal (the failure
/// or completion it reports) and on the detached work it started.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
public partial class PerspectiveWorkerDeepPathChannelTests {

  [Test]
  [Timeout(30000)]
  public async Task Worker_RetryAfterAFailedApply_RunsADetachedPrePerspectiveReceptorThatThrewAgainAsync(CancellationToken cancellationToken) {
    var detachedRuns = await _retryAStreamWhoseFirstApplyFailsAsync(detachedThrowsOnFirstRun: true, cancellationToken);

    await Assert.That(detachedRuns).IsEqualTo(2)
      .Because("the detached stage that threw gave its claim back, so the worker's retry of the stream runs its receptor again");
  }

  [Test]
  [Timeout(30000)]
  public async Task Worker_RetryAfterAFailedApply_DoesNotRunADetachedPrePerspectiveReceptorThatSucceededAgainAsync(CancellationToken cancellationToken) {
    var detachedRuns = await _retryAStreamWhoseFirstApplyFailsAsync(detachedThrowsOnFirstRun: false, cancellationToken);

    await Assert.That(detachedRuns).IsEqualTo(1)
      .Because("the detached stage succeeded on the first attempt, so it has fired for this event and the retry skips it");
  }

  /// <summary>
  /// Processes one stream twice: the first apply throws, the second succeeds. Returns how many times the receptor at
  /// PrePerspectiveDetached ran for the stream's one event.
  /// </summary>
  private static async Task<int> _retryAStreamWhoseFirstApplyFailsAsync(bool detachedThrowsOnFirstRun, CancellationToken cancellationToken) {
    void handler(object? s, UnobservedTaskExceptionEventArgs e) {
      if (e.Exception.InnerException is InvalidOperationException { Message: "the first apply fails" }) {
        e.SetObserved();
      }
    }
    TaskScheduler.UnobservedTaskException += handler;
    try {
      var streamId = Guid.CreateVersion7();
      var eventId = Guid.CreateVersion7();
      const string perspectiveName = "Deep.DetachedStageRetry";
      var detachedRuns = 0;
      var receptors = new DetachedStageRegistry(new ReceptorInfo(typeof(DeepChannelEvent), "detached-pre-perspective", (_, _, _, _, _) =>
        Interlocked.Increment(ref detachedRuns) == 1 && detachedThrowsOnFirstRun
          ? throw new InvalidOperationException("the detached receptor fails once")
          : ValueTask.FromResult<object?>(null)));
      var coordinator = new RecordingWorkCoordinator();
      var eventStore = new SequencedEventStore();
      // The same event is read on both attempts: a retry re-reads the stream from the cursor that did not move.
      eventStore.EnqueueResponse([_envelope(eventId, new DeepChannelEvent("retried"))]);
      var (worker, harness, provider) = _buildBranchWorker(
        coordinator,
        new SingleRunnerRegistry(perspectiveName, new FailsOnceRunner(), [typeof(DeepChannelEvent)]),
        new BranchSetup {
          EventStore = eventStore,
          Services = services => {
            // One tracker for the process, as a host registers it, and the real invoker in each scope.
            services.AddSingleton(new LifecycleStageTracker());
            services.AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(receptors, sp));
          },
        });
      await using var _ = provider;

      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      await harness.EnqueueWorkAsync(_branchWork(streamId, perspectiveName), cts.Token);
      await coordinator.FirstFailure.WaitAsync(cancellationToken);
      await worker.DrainDetachedAsync();

      await harness.EnqueueWorkAsync(_branchWork(streamId, perspectiveName), cts.Token);
      await coordinator.FirstCompletion.WaitAsync(cancellationToken);
      await worker.DrainDetachedAsync();
      await cts.CancelAsync();
      try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

      return Volatile.Read(ref detachedRuns);
    } finally {
      TaskScheduler.UnobservedTaskException -= handler;
    }
  }

  /// <summary>A runner whose first run throws and whose later runs complete.</summary>
  private sealed class FailsOnceRunner : IPerspectiveRunner {
    private int _runs;

    public Type PerspectiveType => typeof(FailsOnceRunner);

    public Task<PerspectiveCursorCompletion> RunAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Interlocked.Increment(ref _runs) == 1
        ? throw new InvalidOperationException("the first apply fails")
        : Task.FromResult(new PerspectiveCursorCompletion {
          StreamId = streamId,
          PerspectiveName = perspectiveName,
          LastEventId = Guid.CreateVersion7(),
          Status = PerspectiveProcessingStatus.Completed,
          PerspectiveType = typeof(FailsOnceRunner),
        });

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) =>
      RunAsync(streamId, perspectiveName, null, cancellationToken);

    public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
  }

  /// <summary>A registry with one receptor, at PrePerspectiveDetached.</summary>
  private sealed class DetachedStageRegistry(ReceptorInfo receptor) : IReceptorRegistry {
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(DeepChannelEvent) && stage == LifecycleStage.PrePerspectiveDetached ? [receptor] : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage =>
      throw new NotSupportedException();
  }
}
