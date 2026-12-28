// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3350: a rewind reads its stream to the end, so it also applies an event stored while it ran. That event's own row is
/// covered when it is drained, with nothing left to apply, and its PostPerspectiveInline stage still fires, once.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-rewind-covers-what-it-replayed</docs>
public partial class PerspectiveWorkerDeepPathDrainTests {
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AnEventStoredWhileARewindRan_StillFiresPostPerspectiveInline_OnceAsync(CancellationToken cancellationToken) {
    // The rewind reads the stream to its end, so it applies an event stored after the batch was fetched. That event's own
    // row is drained afterwards and found covered: nothing is left to apply, but no drain has fired its stage yet.
    var streamId = Guid.CreateVersion7();
    var (lateEvent, storedDuringRewind) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = Guid.CreateVersion7(),
      LastCommitSequence = 100,
      Status = PerspectiveProcessingStatus.None
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, lateEvent, Guid.CreateVersion7(), commitSequence: 50)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(lateEvent, new DrainDeepEvent("late"))]);
    // Delivered twice, under two work rows: the stage fires for the first only.
    for (var delivery = 0; delivery < 2; delivery++) {
      coordinator.EnqueueStreamEvents([_raw(streamId, storedDuringRewind, Guid.CreateVersion7(), commitSequence: 150)]);
      eventStore.EnqueueDeserialized([_envelope(storedDuringRewind, new DrainDeepEvent("stored during the rewind"))]);
    }
    var runner = new DrainRunner { Frontier = (storedDuringRewind, 150), ReplayedThrough = 150 };
    var invoker = new StageRecordingInvoker();
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopRefetchMinBatch = 1, receptorInvoker: invoker);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    // The fourth fetch follows the third lap: every lap's decision is made.
    await coordinator.WaitForStreamEventsCallsAsync(4, cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0).Because("the rewind already applied it");
    await Assert.That(invoker.EventsAt(LifecycleStage.PostPerspectiveInline).Count(id => id == lateEvent)).IsEqualTo(1);
    await Assert.That(invoker.EventsAt(LifecycleStage.PostPerspectiveInline).Count(id => id == storedDuringRewind)).IsEqualTo(1)
      .Because("the perspective applied the event, so its receptors are told, once, whichever path applied it");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AReceptorThatThrowsForAnEventStoredWhileARewindRan_FailsItsRowForRetry_AndTheRetryFiresTheStageAsync(
      CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (lateEvent, storedDuringRewind) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var (lateWork, lateAgain, failedWork, retriedWork) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = Guid.CreateVersion7(),
      LastCommitSequence = 100,
      Status = PerspectiveProcessingStatus.None
    };
    var eventStore = new DrainEventStore();
    coordinator.EnqueueStreamEvents([_raw(streamId, lateEvent, lateWork, commitSequence: 50)]);
    eventStore.EnqueueDeserialized([_envelope(lateEvent, new DrainDeepEvent("late"))]);
    // The same lap brings back an event already handled: its row completes whatever happens to the other's.
    coordinator.EnqueueStreamEvents([
      _raw(streamId, lateEvent, lateAgain, commitSequence: 50),
      _raw(streamId, storedDuringRewind, failedWork, commitSequence: 150),
    ]);
    eventStore.EnqueueDeserialized([
      _envelope(lateEvent, new DrainDeepEvent("late")), _envelope(storedDuringRewind, new DrainDeepEvent("stored during the rewind"))]);
    coordinator.EnqueueStreamEvents([_raw(streamId, storedDuringRewind, retriedWork, commitSequence: 150)]);
    eventStore.EnqueueDeserialized([_envelope(storedDuringRewind, new DrainDeepEvent("stored during the rewind"))]);
    var runner = new DrainRunner { Frontier = (storedDuringRewind, 150), ReplayedThrough = 150 };
    var invoker = new StageRecordingInvoker { ThrowOnceFor = storedDuringRewind };
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopRefetchMinBatch = 1, receptorInvoker: invoker);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, lateWork, lateAgain, retriedWork);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    var (category, failure) = harness.FailureCapture.Items.Single();
    await Assert.That(category).IsEqualTo(WorkCategory.PerspectiveEvent);
    await Assert.That(failure.MessageId).IsEqualTo(failedWork).Because("the row is retried, so the stage is not lost to one failure");
    await Assert.That(harness.CompletionCapture.EventWorkIds).DoesNotContain(failedWork);
    await Assert.That(invoker.EventsAt(LifecycleStage.PostPerspectiveInline).Count(id => id == storedDuringRewind)).IsEqualTo(1)
      .Because("the retry fires it");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AnEventStoredWhileAFlaggedRewindWithNothingToApplyRan_StillFiresPostPerspectiveInlineAsync(
      CancellationToken cancellationToken) {
    var (streamId, trigger, storedDuringRewind) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (triggerWork, storedWork) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [_flaggedCursor(streamId, trigger) with { LastCommitSequence = 100 }],
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, trigger, triggerWork) with { EventType = UNREAD_EVENT_TYPE }]);
    var eventStore = new DrainEventStore();
    var runner = new DrainRunner { Frontier = (storedDuringRewind, 150), ReplayedThrough = 150 };
    var invoker = new StageRecordingInvoker();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), receptorInvoker: invoker);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, triggerWork);
    eventStore.EnqueueDeserialized([_envelope(storedDuringRewind, new DrainDeepEvent("stored during the rewind"))]);
    coordinator.EnqueueStreamEvents([_raw(streamId, storedDuringRewind, storedWork, commitSequence: 150)]);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, storedWork);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
    await Assert.That(invoker.EventsAt(LifecycleStage.PostPerspectiveInline)).IsEquivalentTo([storedDuringRewind]);
  }

  /// <summary>Records which events each lifecycle stage was invoked for, optionally failing the first call for one of them.</summary>
  private sealed class StageRecordingInvoker : IReceptorInvoker {
    private readonly ConcurrentQueue<(LifecycleStage Stage, Guid EventId)> _calls = new();
    private int _thrown;

    /// <summary>The event whose first PostPerspectiveInline call throws, and is not recorded.</summary>
    public Guid? ThrowOnceFor { get; init; }

    public IReadOnlyList<Guid> EventsAt(LifecycleStage stage) => [.. _calls.Where(c => c.Stage == stage).Select(c => c.EventId)];

    public ValueTask InvokeAsync(
        IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage == LifecycleStage.PostPerspectiveInline && envelope.MessageId.Value == ThrowOnceFor && Interlocked.Exchange(ref _thrown, 1) == 0) {
        throw new InvalidOperationException("post-perspective receptor failed");
      }
      _calls.Enqueue((stage, envelope.MessageId.Value));
      return ValueTask.CompletedTask;
    }
  }
}
