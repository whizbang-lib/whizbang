// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3478: a flagged rewind that is refused, whose rows hold nothing the perspective applies, is finished. The runner drops
/// the late event and applies nothing, and nothing retired it on this path, so the flag and the rows stayed and every lease
/// asked for the same refused rewind again. The store now settles it, and the event is retired as one the perspective reads.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-refused-rewind</docs>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.FlaggedRewinds.cs</code-under-test>
public partial class PerspectiveWorkerDeepPathDrainTests {
  private const int REFUSED_REWIND_SETTLED_EVENT_ID = 106;
  private const int REFUSED_REWIND_NOT_SETTLED_EVENT_ID = 107;

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFlaggedRewindThatIsRefused_IsSettledAtTheStore_AndItsLateEventRetiredOnceAsync(CancellationToken cancellationToken) {
    var (streamId, late, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamId, late) with { Generation = 7 }] };
    var (eventStore, companionWork) = _withACompanionStream(coordinator, _raw(streamId, late, work) with { EventType = UNREAD_EVENT_TYPE });
    var runner = new DrainRunner { Stragglers = [late] };
    var logger = new FakeLogger<PerspectiveWorker>();
    var tracker = new SyncEventTracker();
    tracker.TrackEvent(typeof(DrainDeepEvent), late, streamId, PERSPECTIVE);
    using var meterFactory = new TestMeterFactory();
    var metrics = _metricsOf(meterFactory);
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), logger: logger, metrics: metrics, syncEventTracker: tracker);
    var released = tracker.WaitForPerspectiveEventsAsync([late], PERSPECTIVE, _signalWait, Guid.CreateVersion7(), cancellationToken);

    await _drainOnceAsync(worker, harness, streamId, harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, companionWork), cancellationToken);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    await Assert.That(coordinator.EmptyRewinds).IsEmpty().Because("a refused rewind did not read the stream, so it is not an empty one");
    var settled = coordinator.RefusedRewinds.Single();
    await Assert.That((settled.StreamId, settled.PerspectiveName, settled.DroppedEventId, settled.Generation))
      .IsEqualTo((streamId, PERSPECTIVE, late, (long?)7))
      .Because("only the flag this rewind was read under is cleared, so the store is told the generation it was read at");
    await Assert.That(settled.EventWorkIds).IsEquivalentTo([work]);
    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([companionWork])
      .Because("the store completes the rows with the flag; completed on their own later, they would take a newer flag with them");
    await Assert.That(coordinator.Completions.Any(c => c.StreamId == streamId)).IsFalse().Because("no position was reached");
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    await Assert.That(await released).IsTrue().Because("a waiter on the dropped event is released, as for a row the perspective reads");
    await Assert.That(_sum(meters, STRAGGLERS_DROPPED)).IsEqualTo(1d).Because("the dropped event is counted, once");
    var lines = logger.Collector.GetSnapshot().Where(r => r.Id.Id == REFUSED_REWIND_SETTLED_EVENT_ID).ToList();
    await Assert.That(lines).Count().IsEqualTo(1);
    await Assert.That(lines[0].Level).IsEqualTo(LogLevel.Information);
    await Assert.That(lines[0].Message).Contains(streamId.ToString(), StringComparison.Ordinal);
    await Assert.That(lines[0].Message).Contains(late.ToString(), StringComparison.Ordinal);
    await Assert.That(lines[0].Message).Contains(PERSPECTIVE, StringComparison.Ordinal);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ARefusedRewindAskedForAgainMeanwhile_RetiresNothing_AndIsAskedForOnTheNextLeaseAsync(
      CancellationToken cancellationToken) {
    var (streamId, late, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [_flaggedCursor(streamId, late)],
      SettleAnswers = new([false, true]),
    };
    var row = _raw(streamId, late, work) with { EventType = UNREAD_EVENT_TYPE };
    var (companionStream, companionEvent, companionWork) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    coordinator.EnqueueStreamEvents([row]);
    coordinator.EnqueueStreamEvents([row, _raw(companionStream, companionEvent, companionWork)]);
    var eventStore = new DrainEventStore { LastSequence = 4 };
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized([_envelope(companionEvent, new DrainDeepEvent("healthy"))]);
    var runner = new DrainRunner { Stragglers = [late] };
    var logger = new FakeLogger<PerspectiveWorker>();
    using var meterFactory = new TestMeterFactory();
    var metrics = _metricsOf(meterFactory);
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner),
      // One consumer, so the second lease is handled after the first.
      configure: o => o.MaxConcurrentDrainConsumers = 1,
      logger: logger, metrics: metrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForStreamEventsCallsAsync(1, cancellationToken);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, companionWork).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.RefusedRewinds.Count).IsEqualTo(2);
    await Assert.That(runner.RewindCalls.Count).IsEqualTo(2)
      .Because("a refusal is not remembered: the rewind asked for meanwhile is its own request");
    await Assert.That(harness.CompletionCapture.EventWorkIds).DoesNotContain(work);
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    await Assert.That(_sum(meters, STRAGGLERS_DROPPED)).IsEqualTo(1d).Because("the event is retired only when the store settles it");
    var records = logger.Collector.GetSnapshot();
    await Assert.That(records.Count(r => r.Id.Id == REFUSED_REWIND_NOT_SETTLED_EVENT_ID && r.Level == LogLevel.Debug)).IsEqualTo(1);
    await Assert.That(records.Count(r => r.Id.Id == REFUSED_REWIND_SETTLED_EVENT_ID)).IsEqualTo(1);
  }
}
