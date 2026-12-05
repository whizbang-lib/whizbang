// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2788, strict order: the worker puts the cursor fence (the generation it read) in scope around a strict pair's apply
/// and rewind, so every row write the runner makes carries it; a pair under RepairsAfter puts none, and its writes read
/// nothing extra. A write that lands nowhere because the cursor moved on is not a failure: the worker reads the cursor
/// again and redoes the pair through the rewind it now asks for, once; a second such hit takes the failure path.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
public partial class PerspectiveWorkerDeepPathDrainTests {
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AStrictPair_AppliesWithItsCursorFenceInScope_ARelaxedOneWithNoneAsync(CancellationToken cancellationToken) {
    var strictFences = await _fencesOfOneDrainAsync(PerspectiveOrderGuarantee.NeverShowsStaleOrder, cancellationToken);
    var relaxedFences = await _fencesOfOneDrainAsync(PerspectiveOrderGuarantee.RepairsAfter, cancellationToken);

    await Assert.That(strictFences.Fences).IsEquivalentTo(
      [(PerspectiveCursorFence?)new PerspectiveCursorFence(strictFences.Stream, PERSPECTIVE, 4)]);
    await Assert.That(relaxedFences.Fences).IsEquivalentTo([(PerspectiveCursorFence?)null])
      .Because("RepairsAfter, the default, fences nothing and its writes read nothing extra");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AStrictWriteWhoseCursorMoved_IsRedoneThroughTheRewind_NotFailedAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (eventId, trigger) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 4);
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 4 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("e"))]);
    var runner = new DrainRunner {
      CursorMovedOnFirstRuns = 1,
      // While the worker applied the stream, the receive chain declared a straggler: the cursor is flagged, generation 5.
      BeforeCursorMoved = () => coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 5) with {
        Status = PerspectiveProcessingStatus.Completed | PerspectiveProcessingStatus.RewindRequired,
        RewindTriggerEventId = trigger,
      },
    };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: opts => {
      opts.DrainLoopMaxIterations = 1;
      opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder;
    });

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runner.RewindCalls.Select(c => c.TriggerEventId).ToList()).IsEquivalentTo([trigger]);
    await Assert.That(runner.ObservedFences.ToList()).IsEquivalentTo([
      (PerspectiveCursorFence?)new PerspectiveCursorFence(streamId, PERSPECTIVE, 4),
      new PerspectiveCursorFence(streamId, PERSPECTIVE, 5)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("the rewind is fenced by the generation read again");
    await Assert.That(coordinator.Failures).IsEmpty().Because("a write the fence stopped is redone, not failed");
    await Assert.That(coordinator.Completions.Single().Generation).IsEqualTo(5L);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AStrictPairWhoseRedoIsStoppedToo_TakesTheFailurePath_OnceAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (eventId, trigger) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 4) with {
      Status = PerspectiveProcessingStatus.Completed | PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = trigger,
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 4 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("e"))]);
    var runner = new DrainRunner { RewindCursorMoves = true };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: opts => {
      opts.DrainLoopMaxIterations = 1;
      opts.OrderGuarantee = PerspectiveOrderGuarantee.NeverShowsStaleOrder;
    });

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstFailure.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(2).Because("the rewind, then one redo of it, then the failure path");
    await Assert.That(coordinator.Failures.Count).IsEqualTo(1);
  }

  private static async Task<(Guid Stream, List<PerspectiveCursorFence?> Fences)> _fencesOfOneDrainAsync(
      PerspectiveOrderGuarantee guarantee, CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 4);
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 4 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("e"))]);
    var runner = new DrainRunner();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), configure: opts => {
      opts.DrainLoopMaxIterations = 1;
      opts.OrderGuarantee = guarantee;
    });

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    return (streamId, [.. runner.ObservedFences]);
  }
}
