// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3464: a flagged rewind whose replay finds nothing to apply is finished. The runner reported no event applied, which
/// left the flag set and the rows queued, so the stream was leased and replayed again without end, with no failure to
/// bound it. The store now settles it: the flag cleared and the rows completed together, unless the store holds an event
/// the perspective reads after all or a newer rewind was asked for.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.FlaggedRewinds.cs</code-under-test>
public partial class PerspectiveWorkerDeepPathDrainTests {
  private const int REWIND_COMPLETED_NOTHING_EVENT_ID = 104;
  private const int REWIND_NOT_SETTLED_EVENT_ID = 105;

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFlaggedRewindThatReplaysNothing_IsSettledAtTheStore_AndLoggedOnceAsync(CancellationToken cancellationToken) {
    var (streamId, trigger, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamId, trigger) with { Generation = 7 }] };
    var (eventStore, companionWork) = _withACompanionStream(coordinator, _raw(streamId, trigger, work) with { EventType = UNREAD_EVENT_TYPE });
    var runner = new DrainRunner { RewindsThatReplayNothing = [trigger] };
    var logger = new FakeLogger<PerspectiveWorker>();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner), logger: logger);

    await _drainOnceAsync(worker, harness, streamId, harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, companionWork), cancellationToken);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    var settled = coordinator.EmptyRewinds.Single();
    await Assert.That((settled.StreamId, settled.PerspectiveName, settled.TriggerEventId, settled.Generation))
      .IsEqualTo((streamId, PERSPECTIVE, trigger, (long?)7))
      .Because("only the flag this replay was read under is cleared, so the store is told the generation it was read at");
    await Assert.That(settled.EventWorkIds).IsEquivalentTo([work]);
    await Assert.That(harness.CompletionCapture.EventWorkIds).IsEquivalentTo([companionWork])
      .Because("the store completes the rows with the flag; completed on their own later, they would take a newer flag with them");
    await Assert.That(coordinator.Completions.Any(c => c.StreamId == streamId)).IsFalse()
      .Because("nothing was applied, so the cursor's position is not reported");
    await Assert.That(harness.FailureCapture.Items).IsEmpty();
    var lines = logger.Collector.GetSnapshot().Where(r => r.Id.Id == REWIND_COMPLETED_NOTHING_EVENT_ID).ToList();
    await Assert.That(lines).Count().IsEqualTo(1);
    await Assert.That(lines[0].Level).IsEqualTo(LogLevel.Information);
    await Assert.That(lines[0].Message).Contains(streamId.ToString(), StringComparison.Ordinal);
    await Assert.That(lines[0].Message).Contains(PERSPECTIVE, StringComparison.Ordinal);
  }

  /// <summary>
  /// #2837: the store is told which types are read here as another, and how far the replay read, so events a converter
  /// declined don't hold the rewind open. Not when one of them could not be read: completed with the rest, it would be lost.
  /// </summary>
  [Test]
  [Timeout(30000)]
  [Arguments(true)]
  [Arguments(false)]
  public async Task DrainMode_AFlaggedRewindOverDeclinedEvents_TellsTheStoreWhatItJudgedAsync(bool isReadable, CancellationToken cancellationToken) {
    var (streamId, trigger, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var replaced = TypeNameFormatter.Format(typeof(ReplacedByDeepEvent));
    var coordinator = new DrainWorkCoordinator { CursorsBatchToReturn = [_flaggedCursor(streamId, trigger)] };
    coordinator.EnqueueStreamEvents([_raw(streamId, trigger, work) with { EventType = replaced }]);
    var eventStore = new DrainEventStore { LastSequence = 4 };
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized(isReadable ? [_envelope(trigger, new ReplacedByDeepEvent())] : []);
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(new DrainRunner { RewindsThatReplayNothing = [trigger] }),
      upcasters: new MessageUpcasterPipeline([new DecliningConverter()]));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.EmptyRewindAsked.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    var asked = coordinator.EmptyRewinds.Single();
    await Assert.That(asked.EventWorkIds).IsEquivalentTo([work]);
    await Assert.That(asked.ReadAsAnother.Contains(replaced)).IsEqualTo(isReadable);
    await Assert.That(asked.ReadThroughVersion).IsEqualTo(isReadable ? 4L : null);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AnEmptyRewindTheStoreDoesNotSettle_KeepsItsRows_AndIsAskedAgainWithoutReplayingAsync(
      CancellationToken cancellationToken) {
    // The first lease finds an event only a newer instance reads (or a newer flag); by the second it is settled.
    var (streamId, trigger, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [_flaggedCursor(streamId, trigger)],
      SettleAnswers = new([false, true]),
    };
    var row = _raw(streamId, trigger, work) with { EventType = UNREAD_EVENT_TYPE };
    var (companionStream, companionEvent, companionWork) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    coordinator.EnqueueStreamEvents([row]);
    coordinator.EnqueueStreamEvents([row, _raw(companionStream, companionEvent, companionWork)]);
    var eventStore = new DrainEventStore { LastSequence = 4 };
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized([_envelope(companionEvent, new DrainDeepEvent("healthy"))]);
    var runner = new DrainRunner { RewindsThatReplayNothing = [trigger] };
    var logger = new FakeLogger<PerspectiveWorker>();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner),
      // One consumer, so the second lease is handled after the first.
      configure: o => o.MaxConcurrentDrainConsumers = 1,
      logger: logger);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForStreamEventsCallsAsync(1, cancellationToken);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await harness.CompletionCapture.WaitForEventWorkIdsAsync(_signalWait, companionWork).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.EmptyRewinds.Count).IsEqualTo(2).Because("the store is asked again on the next lease");
    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1)
      .Because("the same trigger on a stream with nothing stored since reads the same nothing, so it is not replayed again");
    await Assert.That(harness.CompletionCapture.EventWorkIds).DoesNotContain(work);
    await Assert.That(harness.FailureCapture.Items).IsEmpty().Because("the rows are work a newer instance may still do");
    var records = logger.Collector.GetSnapshot();
    await Assert.That(records.Count(r => r.Id.Id == REWIND_NOT_SETTLED_EVENT_ID && r.Level == LogLevel.Debug)).IsEqualTo(1);
    await Assert.That(records.Count(r => r.Id.Id == REWIND_COMPLETED_NOTHING_EVENT_ID)).IsEqualTo(1);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_APairWithAnEventItApplies_IsRewound_WhateverAnEmptyReplayOfTheStreamFoundBeforeAsync(
      CancellationToken cancellationToken) {
    var (streamId, trigger, work) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (readEvent, readWork) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [_flaggedCursor(streamId, trigger)],
      SettleAnswers = new([false]),
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, trigger, work) with { EventType = UNREAD_EVENT_TYPE }]);
    coordinator.EnqueueStreamEvents([_raw(streamId, readEvent, readWork)]);
    var eventStore = new DrainEventStore { LastSequence = 4 };
    eventStore.EnqueueDeserialized([]);
    eventStore.EnqueueDeserialized([_envelope(readEvent, new DrainDeepEvent("restored"))]);
    var runner = new DrainRunner { RewindsThatReplayNothing = [trigger] };
    var (worker, harness, _) = _createWorker(coordinator, eventStore, _registry(runner),
      configure: o => o.MaxConcurrentDrainConsumers = 1);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForStreamEventsCallsAsync(1, cancellationToken);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(2)
      .Because("a remembered empty replay answers only a rewind whose rows hold nothing the perspective applies");
  }
}
