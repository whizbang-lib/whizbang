// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Execution;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Deep-path coverage for PerspectiveWorker drain mode:
/// - Deserialization failure / empty-deserialization short-circuits
/// - Batch cursor prefetch hydration (event_id + commit_sequence halves)
/// - Cold-cache per-perspective cursor fallback
/// - Cooldown partition (all-cooled short-circuit + mixed cooled/fresh)
/// - Commit-sequence inversion detection routing to the 5-arg RewindAndRunAsync
/// - Slice-30 refetch loop (empty refetch, throwing refetch, foreign-stream refetch, min-batch gate)
/// - Unhandled OperationCanceledException isolation between sibling perspectives
/// - PERF debug logging branch for large drains
/// - Lease-deadline cancellation routed to the failure path (FakeTimeProvider driven)
/// - Runner and PostPerspective receptor failures routed to the failure path
/// - Buffered (BatchedCompletionStrategy) completions/failures flushed onto the Phase C channels
/// </summary>
public partial class PerspectiveWorkerDeepPathDrainTests {

  private const string PERSPECTIVE = "Drain.DeepPerspective";

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_DeserializeThrows_SkipsBatchWithoutRunningPerspectivesAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore { ThrowOnDeserialize = true };
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);
    var cycleComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycleComplete.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await cycleComplete.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(eventStore.DeserializeCallCount).IsGreaterThanOrEqualTo(1);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0)
      .Because("A deserialization failure must skip the drain batch without invoking any runner");
    await Assert.That(coordinator.Completions.Count).IsEqualTo(0);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_DeserializeReturnsEmpty_SkipsBatchWithoutRunningPerspectivesAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([]); // zero typed events from non-zero raw rows
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);
    var cycleComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycleComplete.TrySetResult();

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await cycleComplete.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(eventStore.DeserializeCallCount).IsGreaterThanOrEqualTo(1);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0)
      .Because("Zero typed events means there is nothing to apply");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_BatchCursorPrefetch_HydratesCacheAndDetectsCommitSequenceInversionAsync(CancellationToken cancellationToken) {
    // Arrange — persisted cursor at commit_sequence 100; the pending event is stamped 50,
    // i.e. strictly behind the cursor → commit-sequence inversion → 5-arg RewindAndRunAsync.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var workId = Guid.CreateVersion7();
    var cursorEventId = Guid.CreateVersion7(); // newer than eventId

    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [
        new PerspectiveCursorInfo {
          StreamId = streamId,
          PerspectiveName = PERSPECTIVE,
          LastEventId = cursorEventId,
          LastCommitSequence = 100,
          Status = PerspectiveProcessingStatus.None
        }
      ]
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, workId, commitSequence: 50)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("inverted"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — prefetch hydrated the cache (single batch call, no per-perspective fallback)
    await Assert.That(coordinator.GetCursorsBatchCallCount).IsEqualTo(1);
    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsEqualTo(0)
      .Because("A hydrated cursor cache must not trigger the cold-cache per-perspective fallback");

    // Assert — the inversion was detected against the commit-sequence cursor and routed to
    // the commit-sequence-anchored rewind overload with the violator's stamp.
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0);
    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1);
    runner.RewindCalls.TryPeek(out var rewind);
    await Assert.That(rewind.TriggerEventId).IsEqualTo(eventId);
    await Assert.That(rewind.CommitSequence).IsEqualTo(50L);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ColdCursorCache_FallsBackToPersistedCursorAsync(CancellationToken cancellationToken) {
    // Arrange — batch prefetch returns nothing; the per-perspective fallback reads the
    // persisted cursor and forwards it to the runner as lastProcessedEventId.
    var persistedCursorEventId = Guid.CreateVersion7();
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7(); // newer than the persisted cursor → forward apply
    var coordinator = new DrainWorkCoordinator();
    coordinator.CursorOverrides[(PERSPECTIVE, streamId)] = new PerspectiveCursorInfo {
      StreamId = streamId,
      PerspectiveName = PERSPECTIVE,
      LastEventId = persistedCursorEventId,
      LastCommitSequence = 10,
      Status = PerspectiveProcessingStatus.None
    };
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 20)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("cold-cache"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the fallback read the persisted cursor and the runner saw it
    await Assert.That(coordinator.GetPerspectiveCursorCallCount).IsGreaterThanOrEqualTo(1)
      .Because("A cold cursor cache must fall back to the persisted wh_perspective_cursors row");
    await Assert.That(runner.ObservedCursors).Contains(persistedCursorEventId);
    await Assert.That(runner.RewindCalls.Count).IsEqualTo(0)
      .Because("commit_sequence 20 is ahead of cursor 10 — no inversion");
  }

  /// <summary>
  /// Production-cadence apply-latency lock. Every other test in this file zeroes the drain
  /// batching window; this one runs the REAL defaults (300 ms sliding / 3 s cap) plus
  /// ClaimWorker-style re-emission of the same leased stream — claim_work re-offers every
  /// leased stream on every poll, so in production the drain channel receives the same
  /// stream_id continuously while its events are pending. Re-emitted doorbells carry no new
  /// information (the flush fetches everything pending), so they must not hold the batch
  /// open: the apply must land within the sliding window of the FIRST signal, not ride to
  /// MaxWait. Live measurement before this lock: a constant 3–4 s post-lease apply tax on
  /// every perspective hop, stacking to 5–10 s of read-model staleness per exchange.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ProductionWindow_ReemittedStream_AppliesWithinSlidingWindowAsync(CancellationToken cancellationToken) {
    // Arrange — one real pending event; production batching window.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7(), commitSequence: 20)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("prod-window"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry, configure: o => o.DrainBatcher = new SlidingWindowBatcherOptions {
      SlidingWindow = TimeSpan.FromMilliseconds(300),
      // Deliberately far from SlidingWindow. The two outcomes this test separates are "flushed at
      // the sliding window" and "flushed at MaxWait", so the assertion is only as reliable as the
      // gap between them: with MaxWait at 3s the midpoint budget was 1.5s, which a loaded runner
      // beats on startup overhead alone even when the batcher is correct. Widening the gap makes
      // the two outcomes tens of seconds apart instead of hundreds of milliseconds.
      MaxWait = TimeSpan.FromSeconds(30),
      MaxSize = 1000
    });

    // Act — first drain signal starts the clock; a feeder re-rings the same doorbell every
    // ~100 ms (< SlidingWindow) until the apply completes, mirroring claim re-offers.
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    var feeder = Task.Run(async () => {
      while (!coordinator.FirstCompletion.IsCompleted && !cts.IsCancellationRequested) {
        await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
        await Task.Delay(100, cts.Token);
      }
    }, CancellationToken.None);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    sw.Stop();
    await cts.CancelAsync();
    try { await feeder; } catch (OperationCanceledException) { /* cancellation is the expected way out */ }
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — bounded by the sliding window from the first signal, not MaxWait.
    await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(5))
      .Because("claim re-offers of an already-leased stream must not extend the apply batching "
             + "window; the flush deadline is SlidingWindow from the first drain signal, not "
             + "MaxWait — a deadline reset on every re-ring would not flush until MaxWait, which "
             + "is now 30s away rather than a second and a half");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_AllEventsCooled_SkipsApplyButSignalsLifecycleCompletionAsync(CancellationToken cancellationToken) {
    // Arrange — the event's work_id is already in the cooldown cache (prior drain applied it).
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var workId = Guid.CreateVersion7();
    var cooldownCache = new RecentlyProcessedEventCache(new SystemTimeProvider());
    cooldownCache.MarkProcessed(workId);

    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, workId)]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("cooled"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);
    var lifecycle = new RecordingLifecycleCoordinator();

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, registry,
      lifecycleCoordinator: lifecycle,
      cooldownCache: cooldownCache,
      logger: new AlwaysEnabledLogger());

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await lifecycle.FirstPerspectiveSignal.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — apply was skipped but the WhenAll bookkeeping was still satisfied
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0)
      .Because("Fully-cooled batches must short-circuit before RunWithEventsAsync");
    await Assert.That(lifecycle.PerspectiveSignals).Contains((eventId, PERSPECTIVE))
      .Because("Cooldown-skipped events must still signal perspective completion or PostAllPerspectives never fires");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_MixedCooledAndFresh_AppliesOnlyFreshEventsAsync(CancellationToken cancellationToken) {
    // Arrange — two events: e1's work row is cooled, e2 is fresh. Only e2 reaches the runner.
    var streamId = Guid.CreateVersion7();
    var eventId1 = Guid.CreateVersion7();
    var eventId2 = Guid.CreateVersion7();
    var workId1 = Guid.CreateVersion7();
    var workId2 = Guid.CreateVersion7();
    var cooldownCache = new RecentlyProcessedEventCache(new SystemTimeProvider());
    cooldownCache.MarkProcessed(workId1);

    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, eventId1, workId1),
      _raw(streamId, eventId2, workId2)
    ]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([
      _envelope(eventId1, new DrainDeepEvent("cooled")),
      _envelope(eventId2, new DrainDeepEvent("fresh"))
    ]);
    var runner = new DrainRunner();
    var registry = _registry(runner);
    var lifecycle = new RecordingLifecycleCoordinator();

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, registry,
      lifecycleCoordinator: lifecycle,
      cooldownCache: cooldownCache);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the runner saw exactly the fresh remainder
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1);
    runner.ReceivedBatches.TryPeek(out var batch);
    await Assert.That(batch).IsNotNull();
    await Assert.That(batch ?? []).Count().IsEqualTo(1);
    await Assert.That((batch ?? [])[0]).IsEqualTo(eventId2);

    // Assert — the cooled event still got its completion signal
    await Assert.That(lifecycle.PerspectiveSignals).Contains((eventId1, PERSPECTIVE));
  }

  [Test]
  [Timeout(30000)]
  [Arguments(false)]
  [Arguments(true)]
  public async Task DrainMode_EventsTheRewindAlreadyReplayed_DoNotRewindAgainAsync(bool redeliveredAsNewRows, CancellationToken cancellationToken) {
    // #1361: two events land behind the cursor, so the drain rewinds, replaying the stream to its frontier. The
    // drain loop then refetches: either the same rows, still pending until the completion flush deletes them,
    // or the same events delivered again under new work rows. Either way the rewind already replayed them, so
    // no later lap may rewind again. Observed: one instance rewound the same stream a dozen times in a second.
    var streamId = Guid.CreateVersion7();
    var eventA = Guid.CreateVersion7();
    var eventB = Guid.CreateVersion7();
    var frontier = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator {
      CursorsBatchToReturn = [
        new PerspectiveCursorInfo {
          StreamId = streamId,
          PerspectiveName = PERSPECTIVE,
          LastEventId = frontier,
          LastCommitSequence = 100,
          Status = PerspectiveProcessingStatus.None
        }
      ]
    };
    var eventStore = new DrainEventStore();
    const int laps = 3;
    var workA = Guid.CreateVersion7();
    var workB = Guid.CreateVersion7();
    for (var lap = 0; lap < laps; lap++) {
      if (redeliveredAsNewRows) {
        workA = Guid.CreateVersion7();
        workB = Guid.CreateVersion7();
      }
      coordinator.EnqueueStreamEvents([
        _raw(streamId, eventA, workA, commitSequence: 50),
        _raw(streamId, eventB, workB, commitSequence: 51),
      ]);
      eventStore.EnqueueDeserialized([
        _envelope(eventA, new DrainDeepEvent("a")),
        _envelope(eventB, new DrainDeepEvent("b")),
      ]);
    }
    var runner = new DrainRunner { Frontier = (frontier, 100) };
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner),
      configure: opts => opts.DrainLoopMaxIterations = laps,
      cooldownCache: new RecentlyProcessedEventCache(new SystemTimeProvider()));

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    // Rows redelivered under new work ids are fetched and parsed on every lap. The same rows again are in the
    // cooldown cache after the rewind, so the second lap parses nothing and ends the drain loop (#1759).
    await coordinator.WaitForStreamEventsCallsAsync(redeliveredAsNewRows ? laps : 2, cancellationToken);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(runner.RewindCalls.Count).IsEqualTo(1)
      .Because("the rewind replayed both events to the frontier; seeing them again is not a new inversion");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(0)
      .Because("nothing new arrived after the rewind");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RefetchReturnsEmpty_ExitsLoopAfterSecondFetchAsync(CancellationToken cancellationToken) {
    // Arrange — 2 fresh events (>= DrainLoopRefetchMinBatch default 2) → refetch fires; the
    // refetch returns no rows → loop exits.
    var streamId = Guid.CreateVersion7();
    var eventId1 = Guid.CreateVersion7();
    var eventId2 = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, eventId1, Guid.CreateVersion7()),
      _raw(streamId, eventId2, Guid.CreateVersion7())
    ]);
    // no second response enqueued → refetch returns empty
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([
      _envelope(eventId1, new DrainDeepEvent("one")),
      _envelope(eventId2, new DrainDeepEvent("two"))
    ]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForStreamEventsCallsAsync(2, cancellationToken);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — exactly one refetch happened, and the first iteration applied both events
    await Assert.That(coordinator.GetStreamEventsCallCount).IsEqualTo(2);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1);
    runner.ReceivedBatches.TryPeek(out var batch);
    await Assert.That(batch ?? []).Count().IsEqualTo(2);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RefetchThrows_ExitsLoopWithoutFailingCompletedWorkAsync(CancellationToken cancellationToken) {
    // Arrange — first fetch succeeds (2 events applied), refetch throws; the already-completed
    // first iteration must survive.
    var streamId = Guid.CreateVersion7();
    var eventId1 = Guid.CreateVersion7();
    var eventId2 = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, eventId1, Guid.CreateVersion7()),
      _raw(streamId, eventId2, Guid.CreateVersion7())
    ]);
    coordinator.EnqueueStreamEventsError(new InvalidOperationException("refetch blew up"));
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([
      _envelope(eventId1, new DrainDeepEvent("one")),
      _envelope(eventId2, new DrainDeepEvent("two"))
    ]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);
    var cycleComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycleComplete.TrySetResult();

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cycleComplete.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — refetch was attempted, its failure did not undo the completed apply
    await Assert.That(coordinator.GetStreamEventsCallCount).IsEqualTo(2);
    await Assert.That(coordinator.Completions.Count).IsGreaterThanOrEqualTo(1)
      .Because("A refetch failure must not abort the already-completed first iteration");
    await Assert.That(coordinator.Failures.Count).IsEqualTo(0);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RefetchReturnsForeignStream_ExitsLoopAsync(CancellationToken cancellationToken) {
    // Arrange — the refetch returns rows for a DIFFERENT stream; the loop must exit because
    // the refetched group has no entry for the stream being drained.
    var streamId = Guid.CreateVersion7();
    var foreignStreamId = Guid.CreateVersion7();
    var eventId1 = Guid.CreateVersion7();
    var eventId2 = Guid.CreateVersion7();
    var foreignEventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, eventId1, Guid.CreateVersion7()),
      _raw(streamId, eventId2, Guid.CreateVersion7())
    ]);
    coordinator.EnqueueStreamEvents([_raw(foreignStreamId, foreignEventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([
      _envelope(eventId1, new DrainDeepEvent("one")),
      _envelope(eventId2, new DrainDeepEvent("two"))
    ]);
    eventStore.EnqueueDeserialized([_envelope(foreignEventId, new DrainDeepEvent("foreign"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);
    var cycleComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycleComplete.TrySetResult();

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.WaitForStreamEventsCallsAsync(2, cancellationToken);
    await cycleComplete.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — only the first iteration ran the runner (foreign rows never applied here)
    await Assert.That(coordinator.GetStreamEventsCallCount).IsEqualTo(2);
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1)
      .Because("Refetched rows for another stream must not be applied by this stream's drain loop");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_SingleEventBelowMinBatch_SkipsRefetchAsync(CancellationToken cancellationToken) {
    // Arrange — one event < DrainLoopRefetchMinBatch (2) → the loop must exit without refetching.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("solo"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);
    var cycleComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycleComplete.TrySetResult();

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cycleComplete.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert
    await Assert.That(coordinator.GetStreamEventsCallCount).IsEqualTo(1)
      .Because("Single-event drains skip the refetch SQL round-trip");
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_UnhandledOceFromOnePerspective_DoesNotPoisonSiblingPerspectiveAsync(CancellationToken cancellationToken) {
    // Arrange — two perspectives handle the same event type. One throws a bare OCE (no
    // cancellation requested anywhere); the sibling must still be processed.
    const string throwingPerspective = "Drain.OceThrower";
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, eventId, Guid.CreateVersion7(), perspectiveName: PERSPECTIVE),
      _raw(streamId, eventId, Guid.CreateVersion7(), perspectiveName: throwingPerspective)
    ]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("oce"))]);
    var healthyRunner = new DrainRunner();
    var oceRunner = new DrainRunner { RunWithEventsException = new OperationCanceledException("bare OCE from runner") };
    var registry = new MultiRunnerRegistry([typeof(DrainDeepEvent)]);
    registry.Add(PERSPECTIVE, healthyRunner);
    registry.Add(throwingPerspective, oceRunner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);
    var cycleComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnBatchCycleComplete += () => cycleComplete.TrySetResult();

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await healthyRunner.FirstRunWithEvents.WaitAsync(cancellationToken);
    await cycleComplete.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the healthy sibling applied despite the OCE from the other perspective
    await Assert.That(healthyRunner.RunWithEventsCallCount).IsEqualTo(1)
      .Because("An unhandled OCE from one perspective must not abort sibling perspectives on the stream");
    await Assert.That(oceRunner.RunWithEventsCallCount).IsEqualTo(1);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_OceDuringShutdown_StopsTheStreamInsteadOfLoggingPerPerspectiveAsync(CancellationToken cancellationToken) {
    // The other side of the filter above. The same exception type means opposite things depending
    // on whether a shutdown is in flight, and only the token separates them.
    //
    // A bare OCE is one perspective misbehaving: log it, move to the sibling, let the lease expire
    // so claim_orphaned re-issues the row. A shutdown is every perspective on the stream at once —
    // continuing would work the remaining ones against a host that is tearing down their
    // dependencies, and it would file a warning per perspective per stream on every single deploy,
    // burying the misbehaving-perspective warnings this log exists to surface.
    //
    // Cancellation is requested from INSIDE the runner rather than before the call. Cancelling up
    // front would be a weaker test: the drain loop checks the token on its way in, so it would exit
    // before ever reaching the perspective and the arm would go untouched.
    const string throwingPerspective = "Drain.ShutdownOceThrower";
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, eventId, Guid.CreateVersion7(), perspectiveName: throwingPerspective)
    ]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("shutdown"))]);

    using var cts = new CancellationTokenSource();
    var oceRunner = new DrainRunner {
      BeforeThrow = cts.Cancel,
      RunWithEventsException = new OperationCanceledException("shutdown reached the perspective"),
    };
    var registry = new MultiRunnerRegistry([typeof(DrainDeepEvent)]);
    registry.Add(throwingPerspective, oceRunner);

    var logger = new WarningCapturingLogger();
    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry, logger: logger);

    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, CancellationToken.None);
    await oceRunner.FirstRunWithEvents.WaitAsync(cancellationToken);
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(oceRunner.RunWithEventsCallCount).IsEqualTo(1)
      .Because("the perspective must actually have been reached, or this asserts nothing about "
             + "the arm it is here to cover");
    await Assert.That(logger.Warnings.Any(w => w.Contains("skipping to next perspective", StringComparison.Ordinal)))
      .IsFalse()
      .Because("a shutdown is not one perspective misbehaving, and logging it as one files a "
             + "warning per perspective per stream on every deploy");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ProcessedHook_NamesOnlyTheEventsTheBatchAppliedAsync(CancellationToken cancellationToken) {
    // #2237: the hook carries the ids of the events it reports, so a listener counts distinct applies instead of summing
    // batch sizes. A cooled event is not applied by this batch and is not named.
    var streamId = Guid.CreateVersion7();
    var cooledEventId = Guid.CreateVersion7();
    var freshEventId = Guid.CreateVersion7();
    var cooledWorkId = Guid.CreateVersion7();
    var cooldownCache = new RecentlyProcessedEventCache(new SystemTimeProvider());
    cooldownCache.MarkProcessed(cooledWorkId);
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([
      _raw(streamId, cooledEventId, cooledWorkId),
      _raw(streamId, freshEventId, Guid.CreateVersion7())
    ]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([
      _envelope(cooledEventId, new DrainDeepEvent("cooled")),
      _envelope(freshEventId, new DrainDeepEvent("fresh"))
    ]);
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(new DrainRunner()), configure: opts => opts.DrainLoopMaxIterations = 1,
      cooldownCache: cooldownCache);
    var processed = new TaskCompletionSource<PerspectiveEventProcessedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.OnPerspectiveEventProcessed += e => processed.TrySetResult(e);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    var reported = await processed.Task.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(reported.StreamId).IsEqualTo(streamId);
    await Assert.That(reported.EventIds).IsEquivalentTo([freshEventId]);
    await Assert.That(reported.EventCount).IsEqualTo(reported.EventIds.Count)
      .Because("the count and the ids describe the same events");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ACommittedApply_MarksItsEventsAppliedAsync(CancellationToken cancellationToken) {
    // #959: a waiter for an event that arrived from another service wakes on this mark, so it is made
    // for a committed apply and names the events the runner applied.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("applied"))]);
    var tracker = new SyncEventTracker();
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(new DrainRunner()), configure: opts => opts.DrainLoopMaxIterations = 1,
      syncEventTracker: tracker);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await tracker.WhenAppliedAsync(eventId, PERSPECTIVE, CancellationToken.None).WaitAsync(cancellationToken);
    await Assert.That(tracker.RecentlyAppliedCount).IsEqualTo(1);
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_ARunnerReportingFailure_MarksNothingAppliedAsync(CancellationToken cancellationToken) {
    // The event is released to sync waiters as before (MarkProcessedByPerspective), but nothing claims the
    // read model has it: an applied-event waiter keeps waiting.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("failed"))]);
    var tracker = new SyncEventTracker();
    tracker.TrackEvent(typeof(DrainDeepEvent), eventId, streamId, PERSPECTIVE);
    var runner = new DrainRunner { CompletionStatus = PerspectiveProcessingStatus.Failed };
    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, _registry(runner), configure: opts => opts.DrainLoopMaxIterations = 1,
      syncEventTracker: tracker);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    // The processed release follows the applied decision on the same path, so once it is observed the
    // decision has been made.
    var released = await tracker.WaitForPerspectiveEventsAsync([eventId], PERSPECTIVE, Timeout.InfiniteTimeSpan, cancellationToken: cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    await Assert.That(released).IsTrue();
    await Assert.That(tracker.RecentlyAppliedCount).IsEqualTo(0)
      .Because("a failed apply must never read as applied");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_FiveEventBatchWithDebugLogging_AppliesAllEventsAsync(CancellationToken cancellationToken) {
    // Arrange — >= 5 events with Debug logging enabled exercises the PERF breakdown branch.
    var streamId = Guid.CreateVersion7();
    var eventIds = new List<Guid>();
    var raws = new List<StreamEventData>();
    var envelopes = new List<MessageEnvelope<IEvent>>();
    for (var i = 0; i < 5; i++) {
      var id = Guid.CreateVersion7();
      eventIds.Add(id);
      raws.Add(_raw(streamId, id, Guid.CreateVersion7()));
      envelopes.Add(_envelope(id, new DrainDeepEvent($"evt-{i}")));
    }
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents(raws);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized(envelopes);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, registry,
      configure: opts => opts.DrainLoopMaxIterations = 1,
      logger: new AlwaysEnabledLogger());

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstCompletion.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — one apply pass covering all five events. The worker may hand the runner the
    // batch in id/commit-sorted order rather than seed order, so assert set membership (all
    // five applied) rather than positional equality.
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1);
    runner.ReceivedBatches.TryPeek(out var batch);
    var appliedIds = batch ?? [];
    await Assert.That(appliedIds).Count().IsEqualTo(5);
    foreach (var expectedId in eventIds) {
      await Assert.That(appliedIds).Contains(expectedId)
        .Because("Every seeded event must be applied in the single drain pass");
    }
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_LeaseDeadlineExceeded_RoutesToFailurePathAsync(CancellationToken cancellationToken) {
    // Arrange — a runner that never completes; the LeaseHandle deadline (FakeTimeProvider
    // driven) cancels the dispatch and the worker must report a lease-deadline failure.
    var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 7, 5, 12, 0, 0, TimeSpan.Zero));
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("hung"))]);
    var runner = new DrainRunner { BlockUntilCanceled = true };
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, registry,
      timeProvider: fakeTime,
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 4 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 5 }));

    // Act — wait for the hung apply to start, then advance past the 1-second lease deadline
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await runner.Started.WaitAsync(cancellationToken);
    fakeTime.Advance(TimeSpan.FromSeconds(10));
    await coordinator.FirstFailure.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the failure carries the lease-deadline error, not a generic exception
    coordinator.Failures.TryPeek(out var failure);
    await Assert.That(failure).IsNotNull();
    await Assert.That(failure?.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(failure?.Error ?? string.Empty).Contains("Lease deadline exceeded");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_RunnerThrows_ReportsFailureForPerspectiveAsync(CancellationToken cancellationToken) {
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("boom"))]);
    var runner = new DrainRunner { RunWithEventsException = new InvalidOperationException("drain apply failed") };
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstFailure.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    coordinator.Failures.TryPeek(out var failure);
    await Assert.That(failure).IsNotNull();
    await Assert.That(failure?.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(failure?.Error).IsEqualTo("drain apply failed");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_PostPerspectiveReceptorThrows_RoutesToFailurePathAsync(CancellationToken cancellationToken) {
    // Arrange — a receptor invoker that throws at PostPerspectiveInline. The lifecycle
    // invocation helper logs and rethrows; the drain catch converts it to a failure report.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("receptor"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, registry,
      receptorInvoker: new ThrowAtStageInvoker(LifecycleStage.PostPerspectiveInline, new InvalidOperationException("post-perspective receptor failed")));

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await coordinator.FirstFailure.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert
    await Assert.That(runner.RunWithEventsCallCount).IsEqualTo(1)
      .Because("The apply itself succeeded; the receptor threw afterwards");
    coordinator.Failures.TryPeek(out var failure);
    await Assert.That(failure?.Error).IsEqualTo("post-perspective receptor failed");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_BatchedStrategy_FlushesBufferedCompletionToCompletionChannelAsync(CancellationToken cancellationToken) {
    // Arrange — default BatchedCompletionStrategy buffers the cursor completion; the next
    // wake cycle must flush it onto the perspective completion channel.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("buffered"))]);
    var runner = new DrainRunner();
    var registry = _registry(runner);

    var (worker, harness, _) = _createWorker(coordinator, eventStore, registry, useBatchedStrategy: true);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    var cursor = await harness.WaitForCompletionAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the buffered completion reached the Phase C channel, not the coordinator
    await Assert.That(cursor.StreamId).IsEqualTo(streamId);
    await Assert.That(cursor.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(coordinator.Completions.Count).IsEqualTo(0)
      .Because("BatchedCompletionStrategy routes completions through the completion channel");
  }

  [Test]
  [Timeout(30000)]
  public async Task DrainMode_BatchedStrategy_FlushesBufferedFailureToFailureChannelAsync(CancellationToken cancellationToken) {
    // Arrange — a failing apply with the default BatchedCompletionStrategy: the failure is
    // buffered and the next flush writes a MessageFailure onto the failure channel.
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var coordinator = new DrainWorkCoordinator();
    coordinator.EnqueueStreamEvents([_raw(streamId, eventId, Guid.CreateVersion7())]);
    var eventStore = new DrainEventStore();
    eventStore.EnqueueDeserialized([_envelope(eventId, new DrainDeepEvent("buffered-failure"))]);
    var runner = new DrainRunner { RunWithEventsException = new InvalidOperationException("buffered drain failure") };
    var registry = _registry(runner);
    var failureChannel = new SignalingFailureChannel();

    var (worker, harness, _) = _createWorker(
      coordinator, eventStore, registry,
      useBatchedStrategy: true,
      failureChannelOverride: failureChannel);

    // Act
    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await harness.EnqueueDrainStreamAsync(streamId, cts.Token);
    await failureChannel.FirstFailure.WaitAsync(cancellationToken);
    await cts.CancelAsync();
    try { await worker.StopAsync(CancellationToken.None); } catch (OperationCanceledException) { /* stopping is teardown; its outcome is not what this test asserts */ }

    // Assert — the buffered failure surfaced on the failure channel with its category + error
    failureChannel.Items.TryPeek(out var item);
    await Assert.That(item.Category).IsEqualTo(WorkCategory.PerspectiveEvent);
    await Assert.That(item.Failure?.Error).IsEqualTo("buffered drain failure");
    await Assert.That(coordinator.Failures.Count).IsEqualTo(0)
      .Because("BatchedCompletionStrategy routes failures through the failure channel");
  }

  #region Test event + helpers

  private sealed record DrainDeepEvent(string Data) : IEvent;

  private static MultiRunnerRegistry _registry(DrainRunner runner) {
    var registry = new MultiRunnerRegistry([typeof(DrainDeepEvent)]);
    registry.Add(PERSPECTIVE, runner);
    return registry;
  }

  private static StreamEventData _raw(
      Guid streamId, Guid eventId, Guid workId, long? commitSequence = null, string perspectiveName = PERSPECTIVE) => new() {
        StreamId = streamId,
        EventId = eventId,
        EventType = TypeNameFormatter.Format(typeof(DrainDeepEvent)),
        EventData = "{}",
        Metadata = null,
        Scope = null,
        EventWorkId = workId,
        PerspectiveName = perspectiveName,
        CommitSequence = commitSequence
      };

  private static MessageEnvelope<IEvent> _envelope(Guid eventId, IEvent payload) => new() {
    MessageId = new MessageId(eventId),
    Payload = payload,
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        Timestamp = DateTimeOffset.UtcNow,
        CorrelationId = CorrelationId.New(),
        CausationId = MessageId.New(),
        ServiceInstance = new ServiceInstanceInfo {
          InstanceId = Guid.NewGuid(),
          ServiceName = "TestService",
          HostName = "test-host",
          ProcessId = 1234
        }
      }
    ],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
  };

  private static (PerspectiveWorker Worker, PerspectiveWorkerTestHarness Harness, ServiceProvider Provider) _createWorker(
      DrainWorkCoordinator coordinator,
      DrainEventStore eventStore,
      MultiRunnerRegistry registry,
      Action<PerspectiveWorkerOptions>? configure = null,
      ILifecycleCoordinator? lifecycleCoordinator = null,
      IReceptorInvoker? receptorInvoker = null,
      RecentlyProcessedEventCache? cooldownCache = null,
      bool useBatchedStrategy = false,
      IFailureChannel? failureChannelOverride = null,
      ILogger<PerspectiveWorker>? logger = null,
      TimeProvider? timeProvider = null,
      IOptions<LeaseHandleOptions>? leaseHandleOptions = null,
      IOptions<LeaseRenewalWorkerOptions>? leaseRenewalOptions = null,
      PerspectiveMetrics? metrics = null,
      StoredFormFailureRegistry? storedFormFailures = null,
      ISyncEventTracker? syncEventTracker = null,
      Func<IServiceProvider, IPerspectiveRunnerRegistry>? registryFactory = null,
      IPerspectiveDrainChannel? drainChannel = null,
      CompositeMetrics? compositeMetrics = null,
      bool withoutRegistry = false,
      bool withoutEventStore = false,
      IConsumerRegistry? consumerRegistry = null,
      IPerspectiveFanOutRegistry? fanOutRegistry = null,
      PerspectiveRewindOptions? rewindOptions = null,
      MessageUpcasterPipeline? upcasters = null,
      IDeadLetterStore? deadLetterStore = null) {
    var instanceProvider = new FakeInstanceProvider();
    var harness = new PerspectiveWorkerTestHarness();

    var services = new ServiceCollection();
    if (consumerRegistry is not null) {
      // Registered before the defaults, whose consumer registry is a TryAdd.
      services.AddSingleton(consumerRegistry);
    }
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    // withoutRegistry is a host with no perspectives: the generator emits no registry, so none is registered and
    // the event type provider is the defaults' null provider.
    if (registryFactory is not null) {
      services.AddTransient(registryFactory);
    } else if (!withoutRegistry) {
      services.AddSingleton<IPerspectiveRunnerRegistry>(registry);
    }
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    if (!withoutEventStore) {
      services.AddSingleton<IEventStore>(eventStore);
    }
    if (lifecycleCoordinator is not null) {
      services.AddSingleton(lifecycleCoordinator);
    }
    if (receptorInvoker is not null) {
      services.AddSingleton(receptorInvoker);
    }
    if (fanOutRegistry is not null) {
      services.AddSingleton(fanOutRegistry);
    }
    if (upcasters is not null) {
      services.AddSingleton(upcasters);
    }
    services.AddLogging();
    var provider = services.BuildServiceProvider();

    var options = new PerspectiveWorkerOptions {
      PollingIntervalMilliseconds = 50,
      DrainBatcher = new SlidingWindowBatcherOptions {
        SlidingWindow = TimeSpan.Zero,
        MaxWait = TimeSpan.Zero,
        MaxSize = 1000
      }
    };
    configure?.Invoke(options);

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(options),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: useBatchedStrategy
        ? new BatchedCompletionStrategy(
            retryTimeout: TimeSpan.FromSeconds(options.RetryOptions.RetryTimeoutSeconds),
            backoffMultiplier: options.RetryOptions switch { { EnableExponentialBackoff: true } r => r.BackoffMultiplier, _ => 1.0 },
            maxTimeout: TimeSpan.FromSeconds(options.RetryOptions.MaxBackoffSeconds))
        : new InstantCompletionStrategy(logger: NullLogger<InstantCompletionStrategy>.Instance),
      eventTypeProvider: withoutRegistry ? provider.GetRequiredService<IEventTypeProvider>() : registry,
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: syncEventTracker ?? new SyncEventTracker(),
      logger: logger ?? NullLogger<PerspectiveWorker>.Instance,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(rewindOptions ?? new PerspectiveRewindOptions()),
      perspectiveChannelWriter: harness.ChannelWriter,
      perspectiveCompletionChannel: harness.CompletionCapture,
      failureChannel: failureChannelOverride ?? harness.FailureCapture,
      leaseRenewalChannel: new CapturingLeaseRenewalChannel(),
      perspectiveDrainChannel: drainChannel ?? harness.DrainChannel,
      leaseHandleOptions: leaseHandleOptions ?? Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: leaseRenewalOptions ?? Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: deadLetterStore ?? NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor((Options.Create(options)).Value),
      metrics: metrics,
      timeProvider: timeProvider,
      recentlyProcessedEventCache: cooldownCache,
      compositeMetrics: compositeMetrics,
      storedFormFailures: storedFormFailures);
    return (worker, harness, provider);
  }

  #endregion

  #region Fakes

  private sealed class FakeInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.CreateVersion7();
    public string ServiceName => "DeepPathDrainTest";
    public string HostName => "test-host";
    public int ProcessId => 4243;
    public ServiceInstanceInfo ToInfo() => new() {
      ServiceName = ServiceName,
      InstanceId = InstanceId,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  private sealed class DrainWorkCoordinator : IWorkCoordinator {
    private readonly ConcurrentQueue<Func<List<StreamEventData>>> _streamEventsResponses = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _streamEventsWaiters = new();
    private readonly TaskCompletionSource _firstCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _streamEventsCallCount;
    private int _cursorsBatchCallCount;
    private int _cursorCallCount;

    public List<PerspectiveCursorInfo> CursorsBatchToReturn { get; init; } = [];
    public Dictionary<(string PerspectiveName, Guid StreamId), PerspectiveCursorInfo> CursorOverrides { get; } = [];
    public ConcurrentQueue<PerspectiveCursorCompletion> Completions { get; } = new();
    public ConcurrentQueue<PerspectiveCursorFailure> Failures { get; } = new();

    /// <summary>When set, the lease release fails with this — a store that cannot release, or one
    /// asked while the database that just failed is still failing.</summary>
    public Exception? ReleaseException { get; init; }

    /// <summary>The perspective streams each release named, in order.</summary>
    public ConcurrentQueue<List<Guid>> PerspectiveLeaseReleases { get; } = new();

    public int GetStreamEventsCallCount => Volatile.Read(ref _streamEventsCallCount);
    public int GetCursorsBatchCallCount => Volatile.Read(ref _cursorsBatchCallCount);
    public int GetPerspectiveCursorCallCount => Volatile.Read(ref _cursorCallCount);
    public Task FirstCompletion => _firstCompletion.Task;
    public Task FirstFailure => _firstFailure.Task;

    public void EnqueueStreamEvents(List<StreamEventData> rows) =>
      _streamEventsResponses.Enqueue(() => rows);

    public void EnqueueStreamEventsError(Exception exception) =>
      _streamEventsResponses.Enqueue(() => throw exception);

    public Task WaitForStreamEventsCallsAsync(int count, CancellationToken cancellationToken) {
      var tcs = _streamEventsWaiters.GetOrAdd(count, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
      if (Volatile.Read(ref _streamEventsCallCount) >= count) {
        tcs.TrySetResult();
      }
      return tcs.Task.WaitAsync(cancellationToken);
    }

    public Task<List<StreamEventData>> GetStreamEventsAsync(Guid instanceId, Guid[] streamIds, CancellationToken cancellationToken = default) {
      var count = Interlocked.Increment(ref _streamEventsCallCount);
      foreach (var waiter in _streamEventsWaiters) {
        if (count >= waiter.Key) {
          waiter.Value.TrySetResult();
        }
      }
      if (_streamEventsResponses.TryDequeue(out var response)) {
        return Task.FromResult(new List<StreamEventData>(response()));
      }
      return Task.FromResult(new List<StreamEventData>());
    }

    public Task<List<PerspectiveCursorInfo>> GetPerspectiveCursorsBatchAsync(Guid[] streamIds, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _cursorsBatchCallCount);
      return Task.FromResult(new List<PerspectiveCursorInfo>(CursorsBatchToReturn));
    }

    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _cursorCallCount);
      if (CursorOverrides.TryGetValue((perspectiveName, streamId), out var cursor)) {
        return Task.FromResult<PerspectiveCursorInfo?>(cursor);
      }
      return Task.FromResult<PerspectiveCursorInfo?>(null);
    }

    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) {
      Completions.Enqueue(completion);
      _firstCompletion.TrySetResult();
      foreach (var waiter in _completionWaiters.Where(w => Completions.Count >= w.Key)) {
        waiter.Value.TrySetResult();
      }
      return Task.CompletedTask;
    }

    /// <summary>#3464: what the store answers each empty rewind it is asked to settle, in order; true past the last.</summary>
    public ConcurrentQueue<bool> SettleAnswers { get; init; } = new();

    /// <summary>#3464: the empty rewinds the store was asked to settle.</summary>
    public ConcurrentQueue<EmptyRewind> EmptyRewinds { get; } = new();

    private readonly TaskCompletionSource _emptyRewindAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the store was asked to settle one.</summary>
    public Task EmptyRewindAsked => _emptyRewindAsked.Task;

    public Task<bool> SettleEmptyRewindAsync(EmptyRewind rewind, CancellationToken cancellationToken = default) {
      EmptyRewinds.Enqueue(rewind);
      _emptyRewindAsked.TrySetResult();
      return Task.FromResult(!SettleAnswers.TryDequeue(out var answer) || answer);
    }

    private readonly ConcurrentDictionary<int, TaskCompletionSource> _completionWaiters = new();

    /// <summary>Completes once <paramref name="count"/> completions have been reported.</summary>
    public Task CompletionsReached(int count) {
      var tcs = _completionWaiters.GetOrAdd(count, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
      if (Completions.Count >= count) {
        tcs.TrySetResult();
      }
      return tcs.Task;
    }

    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) {
      Failures.Enqueue(failure);
      _firstFailure.TrySetResult();
      return Task.CompletedTask;
    }

    public Task<UnstartedLeaseRelease> ReleaseUnstartedLeasesAsync(
        Guid instanceId, IReadOnlyList<Guid> inboxStreamIds, IReadOnlyList<Guid> perspectiveStreamIds,
        CancellationToken cancellationToken = default) {
      PerspectiveLeaseReleases.Enqueue([.. perspectiveStreamIds]);
      return ReleaseException is not null
        ? Task.FromException<UnstartedLeaseRelease>(ReleaseException)
        : Task.FromResult(new UnstartedLeaseRelease(0, perspectiveStreamIds.Count));
    }

    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
  }

  private sealed class DrainEventStore : IEventStore {
    private readonly ConcurrentQueue<List<MessageEnvelope<IEvent>>> _deserializedResponses = new();
    private int _deserializeCallCount;

    public bool ThrowOnDeserialize { get; init; }
    /// <summary>A call that is given any of these events throws, as a store or decorator does on one row it cannot read.</summary>
    public HashSet<Guid> ThrowForEventIds { get; init; } = [];
    /// <summary>What such a call throws.</summary>
    public Func<Exception> Failure { get; init; } = static () => new InvalidOperationException("simulated deserialization failure");
    public int DeserializeCallCount => Volatile.Read(ref _deserializeCallCount);

    public void EnqueueDeserialized(List<MessageEnvelope<IEvent>> envelopes) =>
      _deserializedResponses.Enqueue(envelopes);

    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) {
      Interlocked.Increment(ref _deserializeCallCount);
      if (ThrowOnDeserialize || streamEvents.Any(row => ThrowForEventIds.Contains(row.EventId))) {
        throw Failure();
      }
      if (_deserializedResponses.TryDequeue(out var next)) {
        return [.. next];
      }
      return [];
    }

    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<IEvent>>());
    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;
    public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await Task.CompletedTask;
      yield break;
    }
    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());
    /// <summary>The last version of every stream; -1 when the store does not say.</summary>
    public long LastSequence { get; init; } = -1;
    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(LastSequence);
  }

  /// <summary>A runner registry over the given runners, every one of them applying <paramref name="readTypes"/>.</summary>
  /// <param name="eventTypes">The event types the service registers.</param>
  /// <param name="readTypes">The event types each perspective applies; every registered type when null.</param>
  private sealed class MultiRunnerRegistry(IReadOnlyList<Type> eventTypes, IReadOnlyList<Type>? readTypes = null) : IPerspectiveRunnerRegistry {
    private readonly ConcurrentDictionary<string, IPerspectiveRunner> _runners = new(StringComparer.Ordinal);

    public void Add(string perspectiveName, IPerspectiveRunner runner) => _runners[perspectiveName] = runner;

    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) =>
      _runners.TryGetValue(perspectiveName, out var runner) ? runner : null;

    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [.. _runners.Keys.Select(name => new PerspectiveRegistrationInfo(
        name,
        $"global::{name}",
        "global::Test.DrainDeepModel",
        [.. (readTypes ?? eventTypes).Select(TypeNameFormatter.Format)]))];

    public IReadOnlyList<Type> GetEventTypes() => eventTypes;
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  private sealed class DrainRunner : IPerspectiveRunner {
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstRunWithEvents = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _runWithEventsCallCount;

    public Exception? RunWithEventsException { get; init; }

    /// <summary>#2788: the cursor fence in scope at each run and rewind, in order.</summary>
    public ConcurrentQueue<PerspectiveCursorFence?> ObservedFences { get; } = new();

    /// <summary>#2788: the first runs that end as a strict write whose cursor moved on.</summary>
    public int CursorMovedOnFirstRuns { get; init; }

    /// <summary>#2788: runs as a hit is reported, where a test raises the stored cursor's generation.</summary>
    public Action? BeforeCursorMoved { get; set; }

    /// <summary>#2788: every rewind ends as a strict write whose cursor moved on.</summary>
    public bool RewindCursorMoves { get; init; }
    /// <summary>Runs immediately before <see cref="RunWithEventsException"/> is thrown.</summary>
    public Action? BeforeThrow { get; init; }
    public bool BlockUntilCanceled { get; init; }
    /// <summary>When set, the first apply waits for this task and ignores its token, like a hung handler.</summary>
    public Task? FirstApplyHangsUntil { get; init; }
    /// <summary>The status every completion reports; a runner may report a failure without throwing.</summary>
    public PerspectiveProcessingStatus CompletionStatus { get; init; } = PerspectiveProcessingStatus.Completed;
    public ConcurrentQueue<List<Guid>> ReceivedBatches { get; } = new();
    public ConcurrentQueue<Guid?> ObservedCursors { get; } = new();
    public ConcurrentQueue<(Guid TriggerEventId, long? CommitSequence)> RewindCalls { get; } = new();
    public int RunWithEventsCallCount => Volatile.Read(ref _runWithEventsCallCount);
    public Task Started => _started.Task;
    public Task FirstRunWithEvents => _firstRunWithEvents.Task;
    public Type PerspectiveType => typeof(DrainRunner);

    public Task<PerspectiveCursorCompletion> RunAsync(Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(_completed(streamId, perspectiveName, lastProcessedEventId ?? Guid.Empty));

    public async Task<PerspectiveCursorCompletion> RunWithEventsAsync(
        Guid streamId, string perspectiveName, Guid? lastProcessedEventId,
        IReadOnlyList<MessageEnvelope<IEvent>> events, CancellationToken cancellationToken = default) {
      var call = Interlocked.Increment(ref _runWithEventsCallCount);
      ObservedFences.Enqueue(PerspectiveCursorFences.Current);
      if (call <= CursorMovedOnFirstRuns) {
        BeforeCursorMoved?.Invoke();
        throw new PerspectiveCursorMovedException(streamId, perspectiveName);
      }
      ReceivedBatches.Enqueue([.. events.Select(e => e.MessageId.Value)]);
      ObservedCursors.Enqueue(lastProcessedEventId);
      _started.TrySetResult();
      if (call == 1 && FirstApplyHangsUntil is not null) {
        await FirstApplyHangsUntil;
      }
      if (BlockUntilCanceled) {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => blocked.TrySetResult());
        await blocked.Task;
        cancellationToken.ThrowIfCancellationRequested();
      }
      if (RunWithEventsException is not null) {
        // BeforeThrow is where a test cancels, so signalling before it would release the waiter
        // one step ahead of the state it is waiting for: it would resume while this runner had
        // neither cancelled nor thrown. Signal once the runner is actually about to throw.
        BeforeThrow?.Invoke();

        // BeforeThrow cancels the token the worker was STARTED with. The worker's own token is
        // linked to that one, and this lease token is linked to the worker's in turn
        // (PerspectiveWorker passes linkedTokens: [ct] when it takes the lease). Linked
        // propagation runs as callbacks, so there is a window where the outer source is cancelled
        // and the token the worker's exception filter tests is not yet.
        //
        // That filter is the whole decision: the OCE handler means
        // shutdown and stops the stream; falling past it means "one perspective misbehaving" and
        // logs a warning per perspective per stream. Throwing inside the window sends a shutdown
        // down the misbehaving path -- which is exactly what this test asserts against, and why it
        // failed about one run in five under load.
        //
        // Waiting here closes it: this token is downstream of the one the filter tests, so once it
        // is cancelled the filter's token certainly is.
        if (BeforeThrow is not null) {
          await _whenCancelled(cancellationToken);
        }

        _firstRunWithEvents.TrySetResult();
        throw RunWithEventsException;
      }

      _firstRunWithEvents.TrySetResult();
      if (RunWithEventsReportsDropped is not null) {
        return _dropped(streamId, perspectiveName, RunWithEventsReportsDropped);
      }
      // An ephemeral runner meeting an event below its row's position rewinds for it, and with no snapshot floor
      // drops it instead: the earliest such event is the one it names (#1862).
      var straggler = events.FirstOrDefault(e => Stragglers.Contains(e.MessageId.Value));
      if (straggler is not null) {
        return _dropped(streamId, perspectiveName, [straggler.MessageId.Value]);
      }
      var lastEventId = events.Count > 0 ? events[^1].MessageId.Value : Guid.Empty;
      return _completed(streamId, perspectiveName, lastEventId) with { Status = CompletionStatus };
    }

    /// <summary>
    /// #1862: events an ephemeral runner with no snapshot floor drops instead of rewinding for them. A rewind triggered
    /// by one of these, or a run handed one, reports it dropped and applies nothing.
    /// </summary>
    public HashSet<Guid> Stragglers { get; init; } = [];

    /// <summary>When set, every run reports these dropped, whatever it was handed.</summary>
    public Guid[]? RunWithEventsReportsDropped { get; init; }

    private static PerspectiveCursorCompletion _dropped(Guid streamId, string perspectiveName, Guid[] dropped) => new() {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      LastEventId = Guid.Empty,
      Status = PerspectiveProcessingStatus.None,
      DroppedStragglers = dropped
    };


    /// <summary>Completes once the token is cancelled. Waits on the condition, never a duration.</summary>
    private static async Task _whenCancelled(CancellationToken token) {
      if (token.IsCancellationRequested) {
        return;
      }
      var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      await using var registration = token.Register(() => cancelled.TrySetResult());
      await cancelled.Task;
    }

    /// <summary>
    /// Where a rewind finishes: the stream's frontier, which is NOT one of the rows the batch claimed.
    /// A real rewind re-reads the stream from the snapshot forward and ends at its last event, so a
    /// fake that reported the trigger back would hide the very thing #1365 is about.
    /// </summary>
    public (Guid EventId, long CommitSequence)? Frontier { get; init; }

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) {
      RewindCalls.Enqueue((triggeringEventId, null));
      return Task.FromResult(_rewound(streamId, perspectiveName, triggeringEventId));
    }

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(Guid streamId, string perspectiveName, Guid triggeringEventId, long? triggeringCommitSequence, CancellationToken cancellationToken = default) {
      RewindCalls.Enqueue((triggeringEventId, triggeringCommitSequence));
      ObservedFences.Enqueue(PerspectiveCursorFences.Current);
      _rewindsStarted.GetOrAdd(triggeringEventId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
      if (BlockRewindsOf.Contains(triggeringEventId) && RewindGate is { } gate) {
        return _afterGateAsync(gate, streamId, perspectiveName, triggeringEventId);
      }
      return _rewindResult(streamId, perspectiveName, triggeringEventId);
    }

    /// <summary>#3256: the rewinds of these triggers wait for <see cref="RewindGate"/>, as a long replay does.</summary>
    public HashSet<Guid> BlockRewindsOf { get; init; } = [];

    /// <summary>#3256: what a blocked rewind waits for; set it to release every blocked rewind.</summary>
    public Task? RewindGate { get; init; }

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _rewindsStarted = new();

    /// <summary>#3256: completes once a rewind from <paramref name="trigger"/> has started.</summary>
    public Task RewindStartedFor(Guid trigger) {
      var started = _rewindsStarted.GetOrAdd(trigger, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
      return started.Task;
    }

    private async Task<PerspectiveCursorCompletion> _afterGateAsync(Task gate, Guid streamId, string perspectiveName, Guid trigger) {
      await gate;
      return await _rewindResult(streamId, perspectiveName, trigger);
    }

    private Task<PerspectiveCursorCompletion> _rewindResult(Guid streamId, string perspectiveName, Guid triggeringEventId) {
      if (RewindCursorMoves) {
        return Task.FromException<PerspectiveCursorCompletion>(new PerspectiveCursorMovedException(streamId, perspectiveName));
      }
      if (RewindException is not null) {
        return Task.FromException<PerspectiveCursorCompletion>(RewindException);
      }
      if (RewindsThatReplayNothing.Contains(triggeringEventId)) {
        return Task.FromResult(new PerspectiveCursorCompletion {
          StreamId = streamId,
          PerspectiveName = perspectiveName,
          LastEventId = Guid.Empty,
          Status = PerspectiveProcessingStatus.None,
          NothingToReplay = true,
        });
      }
      var rewound = _rewound(streamId, perspectiveName, triggeringEventId);
      return Task.FromResult(rewound.DroppedStragglers.Length > 0 ? rewound : rewound with { Status = RewindCompletionStatus });
    }

    /// <summary>#3464: a rewind from one of these reads the stream and finds no event to apply.</summary>
    public HashSet<Guid> RewindsThatReplayNothing { get; init; } = [];

    /// <summary>When set, every rewind throws it.</summary>
    public Exception? RewindException { get; init; }

    /// <summary>The status a rewind reports: one that does not complete is a lock held elsewhere, for instance.</summary>
    public PerspectiveProcessingStatus RewindCompletionStatus { get; init; } = PerspectiveProcessingStatus.Completed;

    private PerspectiveCursorCompletion _rewound(Guid streamId, string perspectiveName, Guid triggeringEventId) =>
      Stragglers.Contains(triggeringEventId)
        ? _dropped(streamId, perspectiveName, [triggeringEventId])
        : _replayed(streamId, perspectiveName, triggeringEventId);

    private PerspectiveCursorCompletion _replayed(Guid streamId, string perspectiveName, Guid triggeringEventId) =>
      Frontier is null
        ? _completed(streamId, perspectiveName, triggeringEventId)
        : _completed(streamId, perspectiveName, Frontier.Value.EventId) with {
          LastCommitSequence = Frontier.Value.CommitSequence,
          ReplayedThroughCommitSequence = ReplayedThrough
        };

    /// <summary>
    /// #2366: what a replay from the stream's start reports it read through. Null for a replay from a snapshot, which
    /// reads only the events after the snapshot's id.
    /// </summary>
    public long? ReplayedThrough { get; init; }

    public Task BootstrapSnapshotAsync(Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;

    private static PerspectiveCursorCompletion _completed(Guid streamId, string perspectiveName, Guid lastEventId) => new() {
      StreamId = streamId,
      PerspectiveName = perspectiveName,
      LastEventId = lastEventId,
      Status = PerspectiveProcessingStatus.Completed
    };
  }

  private sealed class RecordingLifecycleCoordinator : ILifecycleCoordinator {
    private readonly TaskCompletionSource _firstPerspectiveSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentQueue<(Guid EventId, string PerspectiveName)> PerspectiveSignals { get; } = new();
    public Task FirstPerspectiveSignal => _firstPerspectiveSignal.Task;

    /// <summary>The events the drain began tracking, in order.</summary>
    public ConcurrentQueue<Guid> Tracked { get; } = new();

    public ILifecycleTracking BeginTracking(LifecycleTrackingPath path, Guid eventId, IMessageEnvelope envelope, LifecycleStage entryStage, MessageSource source, Guid? streamId = null, Type? perspectiveType = null) {
      Tracked.Enqueue(eventId);
      return new NoOpTracking(eventId);
    }

    public ILifecycleTracking? GetTracking(LifecycleTrackingPath path, Guid eventId) => null;
    public void ExpectCompletionsFrom(LifecycleTrackingPath path, Guid eventId, params PostLifecycleCompletionSource[] sources) { }
    public ValueTask SignalSegmentCompleteAsync(LifecycleTrackingPath path, Guid eventId, PostLifecycleCompletionSource source, IServiceProvider scopedProvider, CancellationToken ct) =>
      ValueTask.CompletedTask;
    public void AbandonTracking(LifecycleTrackingPath path, Guid eventId) { }
    public void ExpectPerspectiveCompletions(Guid eventId, IReadOnlyList<string> perspectiveNames) { }

    public bool SignalPerspectiveComplete(Guid eventId, string perspectiveName) {
      PerspectiveSignals.Enqueue((eventId, perspectiveName));
      _firstPerspectiveSignal.TrySetResult();
      return false;
    }

    public bool AreAllPerspectivesComplete(Guid eventId) => false;
    public int CleanupStaleTracking(TimeSpan inactivityThreshold) => 0;

    private sealed class NoOpTracking(Guid eventId) : ILifecycleTracking {
      public Guid EventId => eventId;
      public LifecycleStage CurrentStage => LifecycleStage.PrePerspectiveDetached;
      public bool IsComplete => false;
      public ValueTask AdvanceToAsync(LifecycleStage stage, IServiceProvider scopedProvider, CancellationToken ct) => ValueTask.CompletedTask;
      public ValueTask DrainDetachedAsync() => ValueTask.CompletedTask;
    }
  }

  private sealed class ThrowAtStageInvoker(LifecycleStage throwAtStage, Exception exception) : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage == throwAtStage) {
        throw exception;
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class SignalingFailureChannel : IFailureChannel {
    private readonly TaskCompletionSource _firstFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentQueue<(WorkCategory Category, MessageFailure Failure)> Items { get; } = new();
    public Task FirstFailure => _firstFailure.Task;

    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      Items.Enqueue((category, failure));
      _firstFailure.TrySetResult();
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>Records warnings so the two cancellation arms can be told apart by their logging.</summary>
  private sealed class WarningCapturingLogger : ILogger<PerspectiveWorker> {
    private readonly List<string> _warnings = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel >= LogLevel.Warning) {
        lock (_warnings) { _warnings.Add(formatter(state, exception)); }
      }
    }
    public List<string> Warnings { get { lock (_warnings) { return [.. _warnings]; } } }
  }

  private sealed class AlwaysEnabledLogger : ILogger<PerspectiveWorker> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      _ = formatter(state, exception);
    }
  }

  #endregion
}
