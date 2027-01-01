// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3149: a stopping worker waits for every batch's terminal stages it started, before the host disposes the service
/// provider they resolve from. The worker kept one task for them, and its drain consumers start them concurrently: a
/// batch that had waited for the one before it replaced the task of a batch that had started meanwhile, and the stop
/// waited only for the last. A stage still open then ran on into a disposed provider.
/// </summary>
public partial class PerspectiveWorkerDrainModeLifecycleTests {
  /// <summary>Holds PostLifecycleInline of the events it is told to hold until each is released, and says which finished.</summary>
  private sealed class HoldingByEventInvoker(params Guid[] held) : IReceptorInvoker {
    private readonly Dictionary<Guid, (TaskCompletionSource Entered, TaskCompletionSource Release)> _held = held.ToDictionary(
      id => id, _ => (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));

    public ConcurrentBag<Guid> Finished { get; } = [];
    public Task EnteredAsync(Guid id) => _held[id].Entered.Task;
    public void Release(Guid id) => _held[id].Release.SetResult();

    public async ValueTask InvokeAsync(
        IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
        CancellationToken cancellationToken = default) {
      if (stage != LifecycleStage.PostLifecycleInline) {
        return;
      }
      var id = envelope.MessageId.Value;
      if (_held.TryGetValue(id, out var hold)) {
        hold.Entered.TrySetResult();
        await hold.Release.Task;   // a receptor that does not watch its token
      }
      Finished.Add(id);
    }
  }

  /// <summary>Starts the terminal stages of a batch of one event whose perspectives have all reported.</summary>
  private static Task _startStagesAsync(
      PerspectiveWorker worker, ILifecycleCoordinator lc, MessageEnvelope<IEvent> envelope, Guid streamId, CancellationToken cancellationToken) {
    var id = envelope.MessageId.Value;
    lc.BeginTracking(LifecycleTrackingPath.Perspective, id, envelope, LifecycleStage.PrePerspectiveDetached, MessageSource.Local, streamId);
    lc.ExpectPerspectiveCompletions(id, [FIRST_PERSPECTIVE]);
    lc.SignalPerspectiveComplete(id, FIRST_PERSPECTIVE);
    return worker.StartBatchPostLifecycleAsync(
      new ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> { [id] = (envelope, streamId) },
      [], new ConcurrentDictionary<Guid, bool>(), lc, cancellationToken);
  }

  /// <summary>Completes when a drain of the worker's background work begins to wait.</summary>
  private static Task _whenTheStopWaits(PerspectiveWorker worker) {
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.DetachedWork.Waiting += _ => waiting.TrySetResult();
    return waiting.Task;
  }

  [Test]
  public async Task Stop_WaitsForTheTerminalStagesOfEveryBatch_NotOnlyTheLastStartedAsync(CancellationToken cancellationToken) {
    Guid streamId = TrackedGuid.New();
    var (raw, typed, ids) = _alphaEvents(streamId, 3);
    var invoker = new HoldingByEventInvoker(ids[0], ids[1]);
    var (worker, _, _, _, _, lc, _) = _createWorkerWithLifecycle(_twoAlphaPerspectives(), raw, typed, [streamId], customInvoker: invoker);
    await worker.StartAsync(cancellationToken);

    // Three batches, as concurrent drain consumers start them. The first is inside its stage; the third waits for it,
    // so it holds no task of its own yet; the second starts meanwhile and stays open.
    await _startStagesAsync(worker, lc, typed[0], streamId, cancellationToken);
    await invoker.EnteredAsync(ids[0]).WaitAsync(cancellationToken);
    var last = _startStagesAsync(worker, lc, typed[2], streamId, cancellationToken);
    await _startStagesAsync(worker, lc, typed[1], streamId, cancellationToken);
    await invoker.EnteredAsync(ids[1]).WaitAsync(cancellationToken);
    invoker.Release(ids[0]);
    await last;

    var waits = _whenTheStopWaits(worker);
    var stop = worker.StopAsync(CancellationToken.None);
    await Task.WhenAny(stop, waits).WaitAsync(cancellationToken);
    var stoppedWithAStageOpen = stop.IsCompleted;
    invoker.Release(ids[1]);
    await stop.WaitAsync(cancellationToken);

    await Assert.That(stoppedWithAStageOpen).IsFalse()
      .Because("the host disposes the service provider once the worker has stopped, and the open stage still resolves from it");
    await Assert.That(invoker.Finished).IsEquivalentTo(ids)
      .Because("every batch's terminal stages finished before the stop returned");
  }

  /// <summary>The stop's own write-behind flush starts terminal stages after the consumer loops have ended.</summary>
  [Test]
  public async Task Stop_WaitsForTerminalStagesStartedOutsideTheConsumerLoopsAsync(CancellationToken cancellationToken) {
    Guid streamId = TrackedGuid.New();
    var (raw, typed, ids) = _alphaEvents(streamId, 1);
    var invoker = new HoldingByEventInvoker(ids[0]);
    var (worker, _, _, _, _, lc, _) = _createWorkerWithLifecycle(_twoAlphaPerspectives(), raw, typed, [streamId], customInvoker: invoker);
    await _startStagesAsync(worker, lc, typed[0], streamId, cancellationToken);
    await invoker.EnteredAsync(ids[0]).WaitAsync(cancellationToken);

    var waits = _whenTheStopWaits(worker);
    var stop = worker.StopAsync(CancellationToken.None);
    await Task.WhenAny(stop, waits).WaitAsync(cancellationToken);
    var stoppedWithAStageOpen = stop.IsCompleted;
    invoker.Release(ids[0]);
    await stop.WaitAsync(cancellationToken);

    await Assert.That(stoppedWithAStageOpen).IsFalse();
    await Assert.That(invoker.Finished).IsEquivalentTo(ids);
  }

  /// <summary>The wait is the host's to bound: a stage that never ends holds the stop until the shutdown timeout, no longer.</summary>
  [Test]
  public async Task Stop_WithATerminalStageThatOutlastsTheShutdownLimit_EndsAtTheLimitAsync(CancellationToken cancellationToken) {
    Guid streamId = TrackedGuid.New();
    var (raw, typed, ids) = _alphaEvents(streamId, 1);
    var invoker = new HoldingByEventInvoker(ids[0]);
    var (worker, _, _, _, _, lc, _) = _createWorkerWithLifecycle(_twoAlphaPerspectives(), raw, typed, [streamId], customInvoker: invoker);
    await _startStagesAsync(worker, lc, typed[0], streamId, cancellationToken);
    await invoker.EnteredAsync(ids[0]).WaitAsync(cancellationToken);
    using var shutdownLimit = new CancellationTokenSource();

    var waits = _whenTheStopWaits(worker);
    var stop = worker.StopAsync(shutdownLimit.Token);
    await Task.WhenAny(stop, waits).WaitAsync(cancellationToken);
    await shutdownLimit.CancelAsync();

    await Assert.That(async () => await stop.WaitAsync(cancellationToken)).Throws<OperationCanceledException>();
    invoker.Release(ids[0]);
  }
}
