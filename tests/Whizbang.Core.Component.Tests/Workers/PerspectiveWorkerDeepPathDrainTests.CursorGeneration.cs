// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2788: the drain sees the cursor's generation on every row it fetches. A worker keeps a stream's cursor in memory once
/// it has read it, so a rewind another writer asks for afterwards (the receive chain's declaration, the position fill)
/// never reached it: it applied the stream live and its completion cleared the flag. When a fetched row names a newer
/// generation than the cached cursor, the worker reads the cursor again, once, and a flagged one is rewound. The
/// completion carries the generation the worker read, so a stale one leaves a newer rewind in place (the SQL side).
/// </summary>
/// <docs>fundamentals/perspectives/rewind#cursor-generation</docs>
public partial class PerspectiveWorkerDeepPathDrainTests {
  private const string GENERATION_MISMATCHES = "whizbang.perspective.cursor_generation_mismatches";

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ARewindAskedForAfterTheCursorWasCached_IsSeenOnTheFetchedRow_AndRewoundAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (first, second, trigger) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 0);
    coordinator.EnqueueStreamEvents([_raw(streamId, first, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 0 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(first, new DrainDeepEvent("first"))]);
    eventStore.EnqueueDeserialized([_envelope(second, new DrainDeepEvent("second"))]);
    var runner = new DrainRunner();
    using var meterFactory = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterFactory));
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopMaxIterations = 1, metrics: metrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    // Another writer asks for a rewind: the stored cursor is flagged and its generation raised.
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 1) with {
      Status = PerspectiveProcessingStatus.Completed | PerspectiveProcessingStatus.RewindRequired,
      RewindTriggerEventId = trigger,
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, second, Guid.CreateVersion7(), commitSequence: 160) with { CursorGeneration = 1 }]);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(2).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.Completions.First().Generation).IsEqualTo(0L)
      .Because("the live completion carries the generation the worker read");
    await Assert.That(runner.RewindCalls.Select(c => c.TriggerEventId).ToList()).IsEquivalentTo([trigger])
      .Because("the fetched row names a newer generation: the cursor is read again, and its flag asks for this rewind");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1).Because("the second event is never applied live");
    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsEqualTo(2).Because("one cold read, one re-read");
    await Assert.That(coordinator.Completions.Last().Generation).IsEqualTo(1L);
    await Assert.That(meters.GetByName(GENERATION_MISMATCHES).Sum(m => m.Value)).IsEqualTo(1d);
  }

  /// <summary>Lock-in: a fetched generation equal to the cached one reads no cursor again, and applies live.</summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AFetchedGenerationEqualToTheCachedOne_ReadsNoCursorAgainAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 3);
    coordinator.EnqueueStreamEvents([_raw(streamId, first, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 3 }]);
    coordinator.EnqueueStreamEvents([_raw(streamId, second, Guid.CreateVersion7(), commitSequence: 160) with { CursorGeneration = 3 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(first, new DrainDeepEvent("first"))]);
    eventStore.EnqueueDeserialized([_envelope(second, new DrainDeepEvent("second"))]);
    var runner = new DrainRunner();
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopMaxIterations = 1);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(2).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsEqualTo(1);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(2);
    await Assert.That(runner.RewindCalls).IsEmpty();
  }

  /// <summary>
  /// The bound: a row that names a generation the cursor read does not reach (a writer raced the read) makes the worker
  /// read the cursor once for the pair in that batch, then go on with what it read. It never reads in a loop.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AGenerationTheReReadDoesNotReach_IsReadOnceForThePair_AndTheDrainCompletesAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 1);
    coordinator.EnqueueStreamEvents([_raw(streamId, first, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 1 }]);
    coordinator.EnqueueStreamEvents([
      _raw(streamId, second, Guid.CreateVersion7(), commitSequence: 160) with { CursorGeneration = 5 },
    ]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(first, new DrainDeepEvent("first"))]);
    eventStore.EnqueueDeserialized([_envelope(second, new DrainDeepEvent("second"))]);
    var runner = new DrainRunner();
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopMaxIterations = 1);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(2).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsEqualTo(2).Because("one cold read and exactly one re-read");
    await Assert.That(coordinator.Completions.Last().Generation).IsEqualTo(1L)
      .Because("the completion names what the worker read; the stored generation's fence decides whether it lands");
  }

  /// <summary>
  /// A cursor that is gone when it is read again (the stream was purged between the fetch and the re-read) leaves the
  /// pair as a stream with no cursor: no position, generation 0. The fetched event is applied from the start, nothing
  /// is rewound, and the completion names generation 0.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ACursorGoneWhenReadAgain_LeavesThePairWithNoPosition_AtGenerationZeroAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = _cursor(streamId, generation: 2);
    coordinator.EnqueueStreamEvents([_raw(streamId, first, Guid.CreateVersion7(), commitSequence: 150) with { CursorGeneration = 2 }]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(first, new DrainDeepEvent("first"))]);
    eventStore.EnqueueDeserialized([_envelope(second, new DrainDeepEvent("second"))]);
    var runner = new DrainRunner();
    using var meterFactory = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meterFactory));
    using var meters = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopMaxIterations = 1, metrics: metrics);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(1).WaitAsync(cancellationToken);
    // The row was fetched naming a newer generation, and the cursor is purged before the worker reads it again.
    coordinator.CursorOverrides.Remove((PERSPECTIVE, streamId));
    coordinator.EnqueueStreamEvents([_raw(streamId, second, Guid.CreateVersion7(), commitSequence: 160) with { CursorGeneration = 3 }]);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.CompletionsReached(2).WaitAsync(cancellationToken);
    await cts.CancelAsync();
    await worker.ExecuteTask!.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsEqualTo(2).Because("one cold read, one re-read that finds nothing");
    await Assert.That(meters.GetByName(GENERATION_MISMATCHES).Sum(m => m.Value)).IsEqualTo(1d);
    await Assert.That(runner.ObservedCursors.Last()).IsNull().Because("a cursor that is gone leaves the pair with no position");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(2).Because("the fetched event is applied from the start");
    await Assert.That(runner.RewindCalls).IsEmpty().Because("there is no flag to rewind for");
    await Assert.That(coordinator.Completions.Last().Generation).IsEqualTo(0L).Because("a pair with no cursor is at generation 0");
  }

  private static PerspectiveCursorInfo _cursor(Guid streamId, long generation) => new() {
    StreamId = streamId,
    PerspectiveName = PERSPECTIVE,
    LastEventId = Guid.CreateVersion7(),
    LastCommitSequence = 100,
    Status = PerspectiveProcessingStatus.Completed,
    Generation = generation,
  };
}
