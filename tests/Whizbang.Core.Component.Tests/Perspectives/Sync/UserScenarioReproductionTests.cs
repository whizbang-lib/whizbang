// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Core;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives.Sync;

namespace Whizbang.Core.Tests.Perspectives.Sync;

/// <summary>
/// <para>REPRODUCTION TESTS: These tests replicate the user's exact scenario.</para>
///
/// <para>User's scenario:
/// - Request 1: Command A → Receptor A → Returns Event B → Event B should be tracked
/// - Request 2: Command E with [AwaitPerspectiveSync(typeof(C), EventTypes=[typeof(EventB)])]
///              → Should wait for Perspective C to process Event B BEFORE firing</para>
///
/// <para>ACTUAL BUG: Command E's receptor fires BEFORE Perspective C processes Event B</para>
/// </summary>
/// <remarks>
/// These tests use the shared static SyncEventTypeRegistrations, so they must run
/// sequentially to avoid interference.
/// </remarks>
[NotInParallel("SyncTests")]
public class UserScenarioReproductionTests {

  /// <summary>
  /// <para>CRITICAL: Test that demonstrates the complete cross-scope tracking flow.</para>
  ///
  /// <para>This simulates:
  /// 1. Scope 1: Event B is emitted and tracked in singleton tracker
  /// 2. Scope 2: Command E waits for sync
  /// 3. Perspective: Processes Event B and calls MarkProcessed
  /// 4. Result: Command E's await completes AFTER MarkProcessed</para>
  ///
  /// <para>Uses TaskCompletionSource signals for deterministic coordination instead of Task.Delay.</para>
  /// </summary>
  [Test]
  public async Task CrossScope_EventEmittedInScope1_AwaitedInScope2_WaitsForPerspectiveAsync() {
    // Arrange
    SyncEventTypeRegistrations.Clear();

    var streamId = Guid.NewGuid();
    var eventBId = Guid.NewGuid();
    var perspectiveName = typeof(UserScenarioPerspectiveC).FullName!;

    // Setup registry: EventB → PerspectiveC (simulates module initializer)
    SyncEventTypeRegistrations.Register(typeof(UserScenarioEventB), perspectiveName);

    // Create singleton tracker (shared across scopes)
    var singletonTracker = new SyncEventTracker();

    // Create registry that reads from SyncEventTypeRegistrations
    var typeRegistry = new TrackedEventTypeRegistry();

    // The perspective marks the event processed only once the awaiter is actually waiting on it. Signaling before
    // WaitForStreamAsync let a slow runner mark it first, so the awaiter correctly found nothing pending.
    var waitingTracker = new WaitRegisteredSyncEventTracker(singletonTracker);
    var markProcessedCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var syncCompleted = new TaskCompletionSource<SyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);

    // Track timing for verification (timestamps, not execution order counters)
    var markProcessedTime = DateTime.MinValue;
    var syncCompletedTime = DateTime.MinValue;

    // === SCOPE 1: Command A emits Event B ===
    // This simulates what happens in Dispatcher._cascadeEventsFromResultAsync
    var perspectiveNames = typeRegistry.GetPerspectiveNames(typeof(UserScenarioEventB));

    // CRITICAL ASSERTION: Registry MUST return the perspective name
    await Assert.That(perspectiveNames.Count).IsGreaterThan(0)
      .Because("Registry MUST have mapping for EventB → PerspectiveC. " +
               "If this fails, the module initializer (source generator) isn't working.");

    // Track the event (simulates Dispatcher line 1889)
    foreach (var name in perspectiveNames) {
      singletonTracker.TrackEvent(typeof(UserScenarioEventB), eventBId, streamId, name);
    }

    // Verify event is now in tracker
    var trackedEvents = singletonTracker.GetPendingEvents(streamId, perspectiveName, [typeof(UserScenarioEventB)]);
    await Assert.That(trackedEvents.Count).IsEqualTo(1)
      .Because("Event B MUST be in singleton tracker after emit");
    await Assert.That(trackedEvents[0].EventId).IsEqualTo(eventBId)
      .Because("Tracked eventId MUST match what we tracked");

    // === SCOPE 2: Command E waits for sync ===
    var syncTask = Task.Run(async () => {
      // Create mock coordinator that checks singleton tracker
      var mockCoordinator = new MockWorkCoordinatorWithTracker(singletonTracker, perspectiveName);

      var awaiter = new PerspectiveSyncAwaiter(
        coordinator: mockCoordinator,
        clock: new DebuggerAwareClock(new() { Mode = DebuggerDetectionMode.Disabled }),
        logger: NullLogger<PerspectiveSyncAwaiter>.Instance,
        syncEventTracker: waitingTracker,
        tracker: NullScopedEventTracker.Instance,
        lifecycleContextAccessor: new AsyncLocalLifecycleContextAccessor());

      var result = await awaiter.WaitForStreamAsync(
        typeof(UserScenarioPerspectiveC),
        streamId,
        eventTypes: [typeof(UserScenarioEventB)],
        timeout: SyncWaitSignals.HangGuard);

      syncCompletedTime = DateTime.UtcNow;
      syncCompleted.SetResult(result);
      return result;
    });

    // === PERSPECTIVE: Process Event B and call MarkProcessed ===
    var perspectiveTask = Task.Run(async () => {
      // Wait until the awaiter has registered its wait on the tracker
      await waitingTracker.WaitRegistered;

      // Simulate what PerspectiveWorker does - call MarkProcessedByPerspective with the event ID
      // CRITICAL: This must use the SAME eventId that was tracked
      // Record timestamp BEFORE marking to avoid race with fast awaiter detection
      markProcessedTime = DateTime.UtcNow;
      singletonTracker.MarkProcessedByPerspective([eventBId], typeof(UserScenarioPerspectiveC).FullName!);
      markProcessedCompleted.SetResult();
    });

    // Wait for both tasks
    await Task.WhenAll(syncTask, perspectiveTask);
    var syncResult = await syncCompleted.Task;

    // === ASSERTIONS ===

    // 1. Sync should succeed (not timeout)
    await Assert.That(syncResult.Outcome).IsEqualTo(SyncOutcome.Synced)
      .Because("Sync MUST succeed after perspective processes event and calls MarkProcessed");

    // 2. Verify timing: MarkProcessed completed BEFORE or at the same time as sync completed
    // This is the key invariant - the awaiter detects the MarkProcessed and then completes
    await Assert.That(markProcessedTime).IsLessThanOrEqualTo(syncCompletedTime)
      .Because("Perspective MUST call MarkProcessed BEFORE sync can complete");

    // Cleanup
    SyncEventTypeRegistrations.Clear();
  }

  /// <summary>
  /// Test that verifies timeout behavior when perspective doesn't process in time.
  /// </summary>
  [Test]
  public async Task CrossScope_PerspectiveNeverProcesses_SyncTimesOutAsync() {
    // Arrange
    SyncEventTypeRegistrations.Clear();

    var streamId = Guid.NewGuid();
    var eventBId = Guid.NewGuid();
    var perspectiveName = typeof(UserScenarioPerspectiveC).FullName!;

    // Setup registry
    SyncEventTypeRegistrations.Register(typeof(UserScenarioEventB), perspectiveName);

    var singletonTracker = new SyncEventTracker();
    var typeRegistry = new TrackedEventTypeRegistry();

    // Track event
    var perspectiveNames = typeRegistry.GetPerspectiveNames(typeof(UserScenarioEventB));
    foreach (var name in perspectiveNames) {
      singletonTracker.TrackEvent(typeof(UserScenarioEventB), eventBId, streamId, name);
    }

    // Create mock coordinator that always returns pending
    var mockCoordinator = MockWorkCoordinator.WithSyncResults(pendingCount: 1);

    var awaiter = new PerspectiveSyncAwaiter(
      coordinator: mockCoordinator,
      clock: new DebuggerAwareClock(new() { Mode = DebuggerDetectionMode.Disabled }),
      logger: NullLogger<PerspectiveSyncAwaiter>.Instance,
      syncEventTracker: singletonTracker,
      tracker: NullScopedEventTracker.Instance,
      lifecycleContextAccessor: new AsyncLocalLifecycleContextAccessor());

    // Act - wait with short timeout (perspective never calls MarkProcessed)
    var result = await awaiter.WaitForStreamAsync(
      typeof(UserScenarioPerspectiveC),
      streamId,
      eventTypes: [typeof(UserScenarioEventB)],
      timeout: TimeSpan.FromMilliseconds(100));

    // Assert - should timeout
    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.TimedOut)
      .Because("Sync should timeout when perspective never processes the event");

    // Cleanup
    SyncEventTypeRegistrations.Clear();
  }

  /// <summary>
  /// Test that verifies immediate sync when no events are pending.
  /// </summary>
  [Test]
  public async Task CrossScope_NoEventsPending_SyncsImmediatelyAsync() {
    // Arrange
    SyncEventTypeRegistrations.Clear();

    var streamId = Guid.NewGuid();
    var perspectiveName = typeof(UserScenarioPerspectiveC).FullName!;

    // Setup registry but DON'T track any events
    SyncEventTypeRegistrations.Register(typeof(UserScenarioEventB), perspectiveName);

    var singletonTracker = new SyncEventTracker();

    // Create mock coordinator
    var mockCoordinator = MockWorkCoordinator.WithSyncResults(pendingCount: 0);

    var awaiter = new PerspectiveSyncAwaiter(
      coordinator: mockCoordinator,
      clock: new DebuggerAwareClock(new() { Mode = DebuggerDetectionMode.Disabled }),
      logger: NullLogger<PerspectiveSyncAwaiter>.Instance,
      syncEventTracker: singletonTracker,
      tracker: NullScopedEventTracker.Instance,
      lifecycleContextAccessor: new AsyncLocalLifecycleContextAccessor());

    // Act - no events tracked, should sync immediately
    var result = await awaiter.WaitForStreamAsync(
      typeof(UserScenarioPerspectiveC),
      streamId,
      eventTypes: [typeof(UserScenarioEventB)],
      timeout: SyncWaitSignals.HangGuard);

    // Assert - with empty tracker and no tracked events, returns NoPendingEvents
    await Assert.That(result.Outcome).IsEqualTo(SyncOutcome.NoPendingEvents)
      .Because("No events tracked in SyncEventTracker - nothing to wait for");

    // Cleanup
    SyncEventTypeRegistrations.Clear();
  }
}

// Test types for user scenario
internal sealed class UserScenarioEventB;

internal sealed class UserScenarioPerspectiveC;

/// <summary>
/// Mock work coordinator that integrates with the singleton tracker.
/// Returns synced when all tracked events have been marked as processed.
/// </summary>
internal sealed class MockWorkCoordinatorWithTracker(ISyncEventTracker tracker, string perspectiveName) : IWorkCoordinator {
  private readonly ISyncEventTracker _tracker = tracker;
  private readonly string _perspectiveName = perspectiveName;

  public Task<IReadOnlyList<SyncInquiryResult>> ResolveSyncInquiriesAsync(
    IReadOnlyList<SyncInquiry> inquiries,
    CancellationToken cancellationToken = default) {
    // Check if there are any pending events for any of the sync inquiries.
    var results = new List<SyncInquiryResult>();

    foreach (var inquiry in inquiries) {
      var pendingEvents = _tracker.GetPendingEvents(
        inquiry.StreamId,
        inquiry.PerspectiveName ?? _perspectiveName,
        null); // EventTypes filtering done by tracker

      // If no pending events, we're synced
      var pendingCount = pendingEvents.Count;

      results.Add(new SyncInquiryResult {
        InquiryId = inquiry.InquiryId,
        StreamId = inquiry.StreamId,
        PendingCount = pendingCount,
        ProcessedCount = pendingCount == 0 ? 1 : 0,
        ProcessedEventIds = pendingCount == 0 ? inquiry.EventIds : []
      });
    }

    return Task.FromResult<IReadOnlyList<SyncInquiryResult>>(results);
  }

  public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) {
    return Task.CompletedTask;
  }

  public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) {
    return Task.CompletedTask;
  }

  public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;

  public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());

  public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;

  public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) {
    return Task.FromResult<PerspectiveCursorInfo?>(null);
  }
}

/// <summary>
/// Forwards to a real tracker and signals once an awaiter has registered a wait for a perspective's events, so a
/// test can mark them processed only while someone is actually waiting.
/// </summary>
internal sealed class WaitRegisteredSyncEventTracker(ISyncEventTracker inner) : ISyncEventTracker {
  private readonly TaskCompletionSource _waitRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public Task WaitRegistered => _waitRegistered.Task;

  public void TrackEvent(Type eventType, Guid eventId, Guid streamId, string perspectiveName) =>
    inner.TrackEvent(eventType, eventId, streamId, perspectiveName);

  public IReadOnlyList<TrackedSyncEvent> GetPendingEvents(Guid streamId, string perspectiveName, Type[]? eventTypes = null) =>
    inner.GetPendingEvents(streamId, perspectiveName, eventTypes);

  public void MarkProcessed(IEnumerable<Guid> eventIds) => inner.MarkProcessed(eventIds);

  public IReadOnlyList<Guid> GetAllTrackedEventIds() => inner.GetAllTrackedEventIds();

  public Task<bool> WaitForEventsAsync(IReadOnlyList<Guid> eventIds, TimeSpan timeout, Guid? awaiterId = null,
      CancellationToken cancellationToken = default) =>
    inner.WaitForEventsAsync(eventIds, timeout, awaiterId, cancellationToken);

  public void MarkProcessedByPerspective(IEnumerable<Guid> eventIds, string perspectiveName) =>
    inner.MarkProcessedByPerspective(eventIds, perspectiveName);

  public Task<bool> WaitForPerspectiveEventsAsync(IReadOnlyList<Guid> eventIds, string perspectiveName, TimeSpan timeout,
      Guid? awaiterId = null, CancellationToken cancellationToken = default) {
    // The inner tracker registers the wait before returning its task, so the signal follows the registration.
    var wait = inner.WaitForPerspectiveEventsAsync(eventIds, perspectiveName, timeout, awaiterId, cancellationToken);
    _waitRegistered.TrySetResult();
    return wait;
  }

  public Task<bool> WaitForAllPerspectivesAsync(IReadOnlyList<Guid> eventIds, TimeSpan timeout, Guid? awaiterId = null,
      CancellationToken cancellationToken = default) =>
    inner.WaitForAllPerspectivesAsync(eventIds, timeout, awaiterId, cancellationToken);

  public void UnregisterAwaiter(Guid awaiterId) => inner.UnregisterAwaiter(awaiterId);

  public int CleanupStaleEntries(TimeSpan maxAge) => inner.CleanupStaleEntries(maxAge);

  public void MarkPerspectiveStreamProcessed(string perspectiveName, Guid streamId) =>
    inner.MarkPerspectiveStreamProcessed(perspectiveName, streamId);

  public void MarkApplied(IEnumerable<Guid> eventIds, string perspectiveName) => inner.MarkApplied(eventIds, perspectiveName);

  public Task WhenAppliedAsync(Guid eventId, string perspectiveName, CancellationToken cancellationToken) =>
    inner.WhenAppliedAsync(eventId, perspectiveName, cancellationToken);
}
