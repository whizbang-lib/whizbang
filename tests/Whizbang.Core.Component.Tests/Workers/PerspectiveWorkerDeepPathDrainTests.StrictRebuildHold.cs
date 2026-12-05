// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2788, strict order under a rebuild: while a rebuild holds a strict pair's cursor (<see cref="IPerspectiveRebuildHolds"/>)
/// the drain leaves the pair: nothing is applied, nothing completed and nothing failed, and the cursor is read again on the
/// next lap rather than kept from this one. A strict write the fence stopped because a rebuild took the cursor meanwhile
/// is left the same way, not redone over the rebuild. A flagged rewind of a held cursor waits too.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
public partial class PerspectiveWorkerDeepPathDrainTests {
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AStrictPairARebuildHolds_IsLeft_AndItsCursorIsReadAgainOnTheNextLapAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 3) with { HeldByRebuild = true };
    coordinator.EnqueueStreamEvents([_raw(streamId, first, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 3 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(first, new DrainDeepEvent("first"))]);
    eventStore.EnqueueDeserialized([_envelope(second, new DrainDeepEvent("second"))]);
    var runner = new DrainRunner();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: opts => {
      opts.DrainLoopMaxIterations = 1;
      opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder;
    });
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => held.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await held.Task.WaitAsync(cancellationToken);
    var (runsWhileHeld, completionsWhileHeld, failuresWhileHeld) =
      (runner.RunWithEventsCallCount, coordinator.Completions.Count, harness.FailureCapture.Items.Count);
    // The rebuild wrote its cursor and released the hold.
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 3);
    coordinator.EnqueueStreamEvents([_raw(streamId, second, Guid.CreateVersion7(), commitSequence: 160) with { CursorGeneration = 3 }]);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runsWhileHeld).IsEqualTo(0).Because("nothing is applied over a rebuild in progress");
    await Assert.That(completionsWhileHeld).IsEqualTo(0).Because("the cursor is the rebuild's to write");
    await Assert.That(failuresWhileHeld).IsEqualTo(0).Because("a held stream is waited on, not failed toward the dead-letter bound");
    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsEqualTo(2).Because("a held cursor is not kept for the next lap");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1);
    await Assert.That(coordinator.Completions.Single().Generation).IsEqualTo(3L);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AStrictWriteStoppedBecauseARebuildTookTheCursor_IsLeft_NotRedoneOverTheRebuildAsync(
      CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 4);
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 4 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("e"))]);
    var runner = new DrainRunner {
      CursorMovedOnFirstRuns = 1,
      // While the worker applied the stream, a rebuild took the cursor: generation 5, held.
      BeforeCursorMoved = () =>
        coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 5) with { HeldByRebuild = true },
    };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: opts => {
      opts.DrainLoopMaxIterations = 1;
      opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder;
    });
    var cycle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycle.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await cycle.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1).Because("the refused apply is not run again over the rebuild");
    await Assert.That(runner.RewindCalls).IsEmpty();
    await Assert.That(coordinator.Completions).IsEmpty();
    await Assert.That(coordinator.Failures).IsEmpty();
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFlaggedRewindOfACursorARebuildHolds_Waits_NeitherRewoundNorFailedAsync(CancellationToken cancellationToken) {
    var (streamId, trigger, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [_flaggedCursor(streamId, trigger) with { HeldByRebuild = true, Generation = 2 }],
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, trigger, work) with { EventType = UNREAD_EVENT_TYPE }]);
    var runner = new DrainRunner();
    var (worker, harness, _) = _createWorker(coordinator, new DrainEventStore(), _registry(runner),
      configure: opts => opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder);
    var cycle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycle.TrySetResult();

    await _drainOnceAsync(worker, harness, streamId, cycle.Task, cancellationToken);

    await Assert.That(runner.RewindCalls).IsEmpty().Because("the rebuild is rewriting the stream; the rewind waits for it");
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    await Assert.That(harness.CompletionCapture.EventWorkIds).DoesNotContain(work);
  }
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFlaggedRewindTheFenceStopped_LeavesItsRows_NotFailedAsync(CancellationToken cancellationToken) {
    var (streamId, trigger, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamId, trigger) with { Generation = 2 }] };
    coordinator.EnqueueStreamEvents([_raw(streamId, trigger, work) with { EventType = UNREAD_EVENT_TYPE }]);
    var runner = new DrainRunner { RewindCursorMoves = true };
    var (worker, harness, _) = _createWorker(coordinator, new DrainEventStore(), _registry(runner),
      configure: opts => opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder);
    var cycle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycle.TrySetResult();

    await _drainOnceAsync(worker, harness, streamId, cycle.Task, cancellationToken);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    await Assert.That(harness.FailureCapture.Items).IsEmpty()
      .Because("the cursor moved on, so the next lease reads it again; nothing failed toward the dead-letter bound");
    await Assert.That(harness.CompletionCapture.EventWorkIds).DoesNotContain(work);
  }
  /// <summary>
  /// A redo whose cursor is gone when read again applies the stream live from no position; a redo that outlives its lease
  /// takes the lease-expiry failure, as any apply does.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ARedoOfAStreamWhoseCursorIsGone_RunsLive_AndALeaseItOutlivesFailsItAsync(CancellationToken cancellationToken) {
    var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 4);
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 4 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("e"))]);
    var runner = new DrainRunner {
      CursorMovedOnFirstRuns = 1,
      BlockUntilCanceled = true,
      // The stream was purged while the worker applied it: the redo reads no cursor.
      BeforeCursorMoved = () => coordinator.CursorOverrides.Remove((PERSPECTIVE, streamId)),
    };
    using var meterFactory = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterFactory));
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner),
      configure: opts => {
        opts.DrainLoopMaxIterations = 1;
        opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder;
      },
      timeProvider: fakeTime,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 4 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 5 }),
      metrics: metrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await runner.Started.WaitAsync(cancellationToken);
    fakeTime.Advance(TimeSpan.FromSeconds(10));
    await coordinator.FirstFailure.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(runner.RewindCalls).IsEmpty().Because("a cursor that is gone asks for no rewind; the redo runs live");
    await Assert.That(runner.ObservedCursors.Single()).IsNull().Because("the redo starts from no position");
    await Assert.That(runner.ObservedFences.Last()).IsEqualTo(new PerspectiveCursorFence(streamId, PERSPECTIVE, 0));
    await Assert.That(meters.GetByName(GENERATION_MISMATCHES).Sum(m => m.Value)).IsEqualTo(1d);
    coordinator.Failures.TryPeek(out var failure);
    await Assert.That(failure?.Error ?? string.Empty).Contains("Lease deadline exceeded");
  }
}
