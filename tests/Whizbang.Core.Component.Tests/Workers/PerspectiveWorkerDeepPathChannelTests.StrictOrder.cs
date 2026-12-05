// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2788, strict order on the claimed path: a strict group applies with the cursor fence of the generation its cursor
/// read in scope, as a drained pair does. A group whose cursor a rebuild holds is left for the next claim, and so is one
/// whose write the fence stopped: neither is applied over the change, completed or failed toward the dead-letter bound.
/// A group under RepairsAfter applies with no fence.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
public partial class PerspectiveWorkerDeepPathChannelTests {
  [Test]
  public async Task Claimed_AStrictGroup_AppliesWithTheFenceOfTheGenerationItRead_ARelaxedOneWithNoneAsync() {
    var (strictStream, relaxedStream) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var (strictRunner, _, _) = await _claimedOnceAsync(strictStream, "Deep.StrictClaimed", PerspectiveOrderGuarantee.NeverShowsStaleOrder, held: false);
    var (relaxedRunner, _, _) = await _claimedOnceAsync(relaxedStream, "Deep.RelaxedClaimed", PerspectiveOrderGuarantee.RepairsAfter, held: false);

    await Assert.That(strictRunner.ObservedFences.ToList()).IsEquivalentTo(
      [(PerspectiveCursorFence?)new PerspectiveCursorFence(strictStream, "Deep.StrictClaimed", 6)]);
    await Assert.That(relaxedRunner.ObservedFences.ToList()).IsEquivalentTo([(PerspectiveCursorFence?)null]);
  }

  [Test]
  public async Task Claimed_AStrictGroupWithNoCursorYet_AppliesWithTheFenceOfGenerationZeroAsync() {
    var streamId = Guid.CreateVersion7();
    var (claimedRunner, _, _) = await _claimedOnceAsync(streamId, "Deep.StrictClaimedNew", PerspectiveOrderGuarantee.NeverShowsStaleOrder,
      held: false, cursor: false);

    await Assert.That(claimedRunner.ObservedFences.ToList()).IsEquivalentTo(
      [(PerspectiveCursorFence?)new PerspectiveCursorFence(streamId, "Deep.StrictClaimedNew", 0)]);
  }

  [Test]
  public async Task Claimed_AStrictGroupARebuildHolds_IsLeftForTheNextClaim_NotAppliedCompletedOrFailedAsync() {
    var streamId = Guid.CreateVersion7();
    var (claimedRunner, claimedHarness, claimedWork) = await _claimedOnceAsync(streamId, "Deep.StrictClaimedHeld", PerspectiveOrderGuarantee.NeverShowsStaleOrder, held: true);

    await Assert.That(claimedRunner.RunCallCount).IsEqualTo(0);
    await Assert.That(claimedHarness.FailureCapture.Items).IsEmpty();
    await Assert.That(claimedHarness.CompletionCapture.EventWorkIds).DoesNotContain(claimedWork.WorkId);
  }

  [Test]
  public async Task Claimed_AStrictGroupWhoseWriteTheFenceStopped_IsLeftForTheNextClaim_NotFailedAsync() {
    var streamId = Guid.CreateVersion7();
    var (claimedRunner, claimedHarness, claimedWork) = await _claimedOnceAsync(streamId, "Deep.StrictClaimedMoved", PerspectiveOrderGuarantee.NeverShowsStaleOrder,
      held: false, runner: new RecordingRunner { RunCursorMoves = true });

    await Assert.That(claimedRunner.RunCallCount).IsEqualTo(1);
    await Assert.That(claimedHarness.FailureCapture.Items).IsEmpty()
      .Because("the next claim reads the cursor again and takes the rewind it now asks for");
    await Assert.That(claimedHarness.CompletionCapture.EventWorkIds).DoesNotContain(claimedWork.WorkId);
  }

  private static async Task<(RecordingRunner Runner, PerspectiveWorkerTestHarness Harness, PerspectiveWork Work)> _claimedOnceAsync(
      Guid streamId, string perspectiveName, PerspectiveOrderGuarantee guarantee, bool held, RecordingRunner? runner = null,
      bool cursor = true) {
    runner ??= new RecordingRunner();
    var coordinator = new RecordingWorkCoordinator();
    if (cursor) {
      coordinator.CursorOverrides[(perspectiveName, streamId)] = new PerspectiveCursorInfo {
        StreamId = streamId,
        PerspectiveName = perspectiveName,
        LastEventId = Guid.CreateVersion7(),
        Status = PerspectiveProcessingStatus.Completed,
        Generation = 6,
        HeldByRebuild = held,
      };
    }
    var eventStore = new SequencedEventStore();
    eventStore.EnqueueResponse([_envelope(Guid.CreateVersion7(), new DeepChannelEvent("claimed"))]);
    var registry = new SingleRunnerRegistry(perspectiveName, runner, [typeof(DeepChannelEvent)]);
    var (worker, harness, _) = _buildBranchWorker(coordinator, registry, new BranchSetup {
      EventStore = eventStore,
      ReceptorInvoker = new NoOpInvoker(),
      WorkerOptions = new PerspectiveWorkerOptions { OrderGuarantee = guarantee },
    });
    var work = _branchWork(streamId, perspectiveName);

    await worker.ProcessChannelBatchAsync([work], CancellationToken.None);
    // Completions buffered by a batch are sent at the start of the next one; an empty batch sends them.
    await worker.ProcessChannelBatchAsync([], CancellationToken.None);
    return (runner, harness, work);
  }
}
