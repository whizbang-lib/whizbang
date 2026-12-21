// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3256: a repair rewind, one a writer flagged on a stream with no new event for the perspective (the received-stream
/// re-sequence's, a fill's, a carried flag's), runs under a budget and yields to live work: while the budget is taken, the
/// next one is left for a later claim instead of holding a consumer loop for the length of its replay. A rewind that live
/// work waits on (a flagged stream that also holds an event past the cursor) runs at once, at the live work's priority.
/// </summary>
public partial class PerspectiveWorkerDeepPathDrainTests {
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ASweepOfRepairRewinds_TakesOneConsumerAtATime_AndLiveWorkOnAnotherStreamStillCompletesAsync(
      CancellationToken cancellationToken) {
    var (streamA, triggerA, workA) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (streamB, triggerB, workB) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (streamL, eventL, workL) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamA, triggerA), _flaggedCursor(streamB, triggerB)] };
    // Each trigger sits below the cursor (commit sequence 100): an idle stream, nothing new to apply, only the repair.
    coordinator.EnqueueStreamEvents([_raw(streamA, triggerA, workA, commitSequence: 50)]);
    coordinator.EnqueueStreamEvents([_raw(streamB, triggerB, workB, commitSequence: 50)]);
    coordinator.EnqueueStreamEvents([_raw(streamL, eventL, workL, commitSequence: 200)]);
    coordinator.EnqueueStreamEvents([_raw(streamB, triggerB, workB, commitSequence: 50)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(triggerA, new DrainDeepEvent("a"))]);
    eventStore.EnqueueDeserialized([_envelope(triggerB, new DrainDeepEvent("b"))]);
    eventStore.EnqueueDeserialized([_envelope(eventL, new DrainDeepEvent("live"))]);
    eventStore.EnqueueDeserialized([_envelope(triggerB, new DrainDeepEvent("b"))]);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var runner = new DrainRunner { BlockRewindsOf = [triggerA, triggerB], RewindGate = gate.Task };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: o => o.MaxConcurrentDrainConsumers = 2);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      // One consumer takes A, whose replay runs long.
      await harness.EnqueueDrainStreamAsync(streamA, cts.Token);
      await runner.RewindStartedFor(triggerA).WaitAsync(cancellationToken);

      // The other consumer takes B: either it starts B's replay too (and both consumers are held) or it leaves B and ends
      // its batch.
      var batchEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      worker.OnBatchCycleComplete += () => batchEnded.TrySetResult();
      await harness.EnqueueDrainStreamAsync(streamB, cts.Token);
      await Task.WhenAny(runner.RewindStartedFor(triggerB), batchEnded.Task).WaitAsync(cancellationToken);
      await Assert.That(runner.RewindCalls.Select(c => c.TriggerEventId)).IsEquivalentTo([triggerA])
        .Because("a second repair rewind waits while one runs, so a sweep never holds every consumer loop");
      await Assert.That(harness.FailureCapture.Items).IsEmpty().Because("a repair left for later is not a failure");
      await Assert.That(harness.CompletionCapture.EventWorkIds).DoesNotContain(workB)
        .Because("its row is left pending, for a later claim to offer again");

      // Live work on another stream is applied while A's replay still runs.
      await harness.EnqueueDrainStreamAsync(streamL, cts.Token);
      await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, workL).WaitAsync(cancellationToken);
      await Assert.That(gate.Task.IsCompleted).IsFalse();

      // Once A's replay ends, B's repair is taken when its stream is offered again.
      gate.SetResult();
      await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, workA).WaitAsync(cancellationToken);
      await harness.EnqueueDrainStreamAsync(streamB, cts.Token);
      await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, workB).WaitAsync(cancellationToken);
      await Assert.That(runner.RewindCalls.Select(c => c.TriggerEventId)).IsEquivalentTo([triggerA, triggerB]);
    } finally {
      gate.TrySetResult();
      await cts.CancelAsync();
      await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFlaggedStreamWithALiveEvent_RewindsAtOnce_EvenWhileARepairRewindHoldsTheBudgetAsync(
      CancellationToken cancellationToken) {
    var (streamA, triggerA, workA) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (streamC, triggerC, triggerWorkC) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (liveC, liveWorkC) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamA, triggerA), _flaggedCursor(streamC, triggerC)] };
    coordinator.EnqueueStreamEvents([_raw(streamA, triggerA, workA, commitSequence: 50)]);
    // C's queued rewind (its trigger below the cursor) and a live event past the cursor: live work waits on the rewind.
    coordinator.EnqueueStreamEvents([_raw(streamC, triggerC, triggerWorkC, commitSequence: 50), _raw(streamC, liveC, liveWorkC, commitSequence: 150)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(triggerA, new DrainDeepEvent("a"))]);
    eventStore.EnqueueDeserialized([_envelope(triggerC, new DrainDeepEvent("c")), _envelope(liveC, new DrainDeepEvent("live"))]);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var runner = new DrainRunner { BlockRewindsOf = [triggerA], RewindGate = gate.Task };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: o => o.MaxConcurrentDrainConsumers = 2);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await harness.EnqueueDrainStreamAsync(streamA, cts.Token);
      await runner.RewindStartedFor(triggerA).WaitAsync(cancellationToken);

      await harness.EnqueueDrainStreamAsync(streamC, cts.Token);
      await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, liveWorkC).WaitAsync(cancellationToken);

      await Assert.That(runner.RewindCalls.Select(c => c.TriggerEventId)).Contains(triggerC)
        .Because("the rewind a live event waits on is the live event's work, done at once and not deferred");
      await Assert.That(gate.Task.IsCompleted).IsFalse().Because("it ran while the repair budget was taken");
      await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0).Because("a flagged cursor is resolved by its rewind (#2366)");
    } finally {
      gate.TrySetResult();
      await cts.CancelAsync();
      await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_WithNoBoundOnRepairRewinds_RunsEveryRepairAtOnce_AsBeforeAsync(CancellationToken cancellationToken) {
    var (streamA, triggerA, workA) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (streamB, triggerB, workB) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamA, triggerA), _flaggedCursor(streamB, triggerB)] };
    coordinator.EnqueueStreamEvents([_raw(streamA, triggerA, workA, commitSequence: 50)]);
    coordinator.EnqueueStreamEvents([_raw(streamB, triggerB, workB, commitSequence: 50)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(triggerA, new DrainDeepEvent("a"))]);
    eventStore.EnqueueDeserialized([_envelope(triggerB, new DrainDeepEvent("b"))]);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var runner = new DrainRunner { BlockRewindsOf = [triggerA, triggerB], RewindGate = gate.Task };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: o => o.MaxConcurrentDrainConsumers = 2,
      rewindOptions: new PerspectiveRewindOptions { MaxConcurrentRepairRewinds = 0 });

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await harness.EnqueueDrainStreamAsync(streamA, cts.Token);
      await runner.RewindStartedFor(triggerA).WaitAsync(cancellationToken);
      await harness.EnqueueDrainStreamAsync(streamB, cts.Token);
      await runner.RewindStartedFor(triggerB).WaitAsync(cancellationToken);
      await Assert.That(gate.Task.IsCompleted).IsFalse().Because("zero puts no bound on repair rewinds: both run together");
    } finally {
      gate.TrySetResult();
      await cts.CancelAsync();
      await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFlaggedPairWithNothingToApply_IsARepair_LeftPendingWhileTheBudgetIsTaken_AndCountedAsync(
      CancellationToken cancellationToken) {
    var (streamA, triggerA, workA) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (streamB, triggerB, workB) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamA, triggerA), _flaggedCursor(streamB, triggerB)] };
    // B's trigger is a type the perspective does not read: its rewind runs from the stored trigger (#2601). Fetched first,
    // with a healthy companion stream whose completion says the batch was handled; A's rows are the second fetch.
    var (eventStore, companionWork) = _withACompanionStream(coordinator, _raw(streamB, triggerB, workB) with { EventType = UNREAD_EVENT_TYPE });
    coordinator.EnqueueStreamEvents([_raw(streamA, triggerA, workA, commitSequence: 50)]);
    eventStore.EnqueueDeserialized([_envelope(triggerA, new DrainDeepEvent("a"))]);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var runner = new DrainRunner { BlockRewindsOf = [triggerA], RewindGate = gate.Task };
    using var meterFactory = new TestMeterFactory();
    var metrics = _metricsOf(meterFactory);
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: o => o.MaxConcurrentDrainConsumers = 2,
      metrics: metrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      await harness.EnqueueDrainStreamAsync(streamB, cts.Token);
      await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, companionWork).WaitAsync(cancellationToken);
      await Assert.That(runner.RewindCalls.Select(c => c.TriggerEventId)).IsEquivalentTo([triggerB])
        .Because("with the budget free, the flagged pair with nothing to apply is rewound");

      coordinator.EnqueueStreamEvents([_raw(streamB, triggerB, workB) with { EventType = UNREAD_EVENT_TYPE }]);
      await harness.EnqueueDrainStreamAsync(streamA, cts.Token);
      await runner.RewindStartedFor(triggerA).WaitAsync(cancellationToken);
      var batchEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      worker.OnBatchCycleComplete += () => batchEnded.TrySetResult();
      await harness.EnqueueDrainStreamAsync(streamB, cts.Token);
      await batchEnded.Task.WaitAsync(cancellationToken);

      await Assert.That(runner.RewindCalls.Count(c => c.TriggerEventId == triggerB)).IsEqualTo(1)
        .Because("while A's repair runs, B's second repair is left pending");
      await Assert.That(_sum(meters, "whizbang.perspective.repair_rewinds_deferred")).IsEqualTo(1d);
    } finally {
      gate.TrySetResult();
      await cts.CancelAsync();
      await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }
}
