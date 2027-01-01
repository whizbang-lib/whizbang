// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives.Sync;

namespace Whizbang.Core.Tests.Perspectives.Sync;

/// <summary>
/// <para>Drives "the perspective processes the event while the caller is waiting" by signal, never by delay (#2681).</para>
///
/// <para>A stream sync wait reads the tracker once to learn which events to wait on. When nothing is pending for the
/// perspective it returns <see cref="SyncOutcome.NoPendingEvents"/> at once, which is correct: there is nothing to
/// wait for. A test that marks the event processed from a background task after a fixed delay therefore races the
/// wait's read: on a loaded machine the mark lands first and the wait reports NoPendingEvents instead of Synced.</para>
///
/// <para>These helpers start the wait, hold the mark until the tracker announces the wait through
/// <see cref="ISyncWaitAnnouncer.WaitStarted"/> (raised only after the wait has found the event pending), and only
/// then mark it processed. The outcome no longer depends on scheduling.</para>
///
/// <para>The helper also supplies the wait's timeout. A wait that is expected to succeed must not carry a short real-time
/// limit: a loaded machine can take longer than that to run the mark, and the wait then reports TimedOut.</para>
/// </summary>
internal static class SyncWaitSignals {
  /// <summary>
  /// The timeout for a wait that is expected to end by signal: it only stops a hung test, and is never part of the scenario.
  /// </summary>
  public static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(5);

  /// <summary>
  /// Starts <paramref name="startWait"/> with <see cref="HangGuard"/> as its timeout, waits for the tracker to
  /// announce a wait that includes <paramref name="announcedEventId"/>, runs <paramref name="markProcessed"/>, and
  /// returns the wait's result.
  /// </summary>
  /// <exception cref="InvalidOperationException">
  /// The wait finished without ever announcing <paramref name="announcedEventId"/>: it never found the event pending.
  /// </exception>
  public static async Task<SyncResult> MarkProcessedOnceWaitingAsync(
      ISyncEventTracker tracker,
      Guid announcedEventId,
      Func<TimeSpan, Task<SyncResult>> startWait,
      Action markProcessed) {
    var waitStarted = WhenWaitStartsAsync(tracker, announcedEventId);
    var waitTask = startWait(HangGuard);

    var first = await Task.WhenAny(waitStarted, waitTask);
    if (first != waitStarted) {
      var early = await waitTask;
      throw new InvalidOperationException(
          $"The sync wait finished with {early.Outcome} before it announced a wait for event {announcedEventId}.");
    }

    markProcessed();
    return await waitTask;
  }

  /// <summary>
  /// Completes when <paramref name="tracker"/> announces a wait whose events include <paramref name="eventId"/>.
  /// </summary>
  public static Task WhenWaitStartsAsync(ISyncEventTracker tracker, Guid eventId) {
    var announcer = (ISyncWaitAnnouncer)tracker;
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    void onWaitStarted(IReadOnlyList<Guid> eventIds) {
      if (eventIds.Contains(eventId)) {
        announcer.WaitStarted -= onWaitStarted;
        started.TrySetResult();
      }
    }

    announcer.WaitStarted += onWaitStarted;
    return started.Task;
  }
}
