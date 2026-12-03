// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Tests.Resilience;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// Slice 4 of zero-idle-polling — exercises the
/// <see cref="BackupTickCoordinator"/>'s ASLEEP/POLLING state machine end-to-end
/// using <see cref="FakeTimeProvider"/> and <see cref="TaskCompletionSource"/>
/// signals so tests are fully deterministic per
/// <c>feedback_no_timing_tests</c> — no wall-clock <see cref="Task.Delay"/>,
/// no polling loops, no flaky timing.
///
/// <para>Locked invariants:</para>
/// <list type="bullet">
/// <item><description>Below idle threshold → coordinator stays ASLEEP, no ticks fire.</description></item>
/// <item><description>Crossing idle threshold → coordinator transitions to POLLING and fires one cycle.</description></item>
/// <item><description>Touch during POLLING → next iteration transitions back to ASLEEP.</description></item>
/// <item><description>Disabled coordinator returns immediately from ExecuteAsync.</description></item>
/// </list>
/// <para>
/// StartAsync only schedules the loop, so a test never advances the clock until the timer it means to fire is armed
/// (<see cref="TimerRecordingClock"/>). An advance that lands first moves the clock under a timer that does not exist
/// yet; the loop then arms its full idle wait from the advanced time and never wakes.
/// </para>
/// </summary>
/// <docs>fundamentals/work-coordinator/backup-tick-coordinator</docs>
public class BackupTickCoordinatorStateMachineTests {
  private static readonly TimeSpan _safetyNet = TimeSpan.FromSeconds(30);

  /// <summary>Completes once the loop has armed a timer for exactly <paramref name="due"/>.</summary>
  private static Task<TimeSpan> _armedAsync(TimerRecordingClock time, TimeSpan due) =>
    time.NextTimerAsync(d => d == due).WaitAsync(_safetyNet);

  private static BackupTickCoordinator _build(
      IBackupTickRegistry registry,
      IIdleActivityTracker tracker,
      BackupTickCoordinatorOptions options,
      TimeProvider timeProvider) =>
    new(
      tracker,
      registry,
      Options.Create(options),
      NullLogger<BackupTickCoordinator>.Instance,
      gate: NullNotifySignalingGate.Instance,
      timeProvider: timeProvider);

  [Test]
  public async Task BelowIdleThreshold_StaysAsleepAsync() {
    var time = new TimerRecordingClock();
    var tracker = new IdleActivityTracker(time);
    var registry = new BackupTickRegistry();
    var tickRan = false;
    registry.Register("never", _ => { tickRan = true; return Task.CompletedTask; }, () => true);
    var options = new BackupTickCoordinatorOptions {
      IdleThreshold = TimeSpan.FromSeconds(30),
      PollingInterval = TimeSpan.FromSeconds(30),
    };
    var coordinator = _build(registry, tracker, options, time);

    using var cts = new CancellationTokenSource();
    await coordinator.StartAsync(cts.Token);
    // The loop is running and asleep for the whole idle threshold.
    await _armedAsync(time, TimeSpan.FromSeconds(30));
    // Advance only 10 s: below the 30 s idle threshold, so the armed sleep cannot have ended.
    time.Advance(TimeSpan.FromSeconds(10));

    await Assert.That(tickRan).IsFalse()
      .Because("Coordinator must not engage POLLING while TimeSinceLastActivity is below IdleThreshold.");
    await Assert.That(coordinator.TotalTickCycles).IsEqualTo(0L);

    await coordinator.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task CrossingIdleThreshold_TransitionsToPollingAsync() {
    var time = new TimerRecordingClock();
    var tracker = new IdleActivityTracker(time);
    var registry = new BackupTickRegistry();
    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    registry.Register("signaller", _ => { tcs.TrySetResult(); return Task.CompletedTask; }, () => true);
    var options = new BackupTickCoordinatorOptions {
      IdleThreshold = TimeSpan.FromSeconds(30),
      PollingInterval = TimeSpan.FromMinutes(5),  // Long enough we'd never naturally re-tick during the test
    };
    var coordinator = _build(registry, tracker, options, time);

    using var cts = new CancellationTokenSource();
    await coordinator.StartAsync(cts.Token);
    await _armedAsync(time, TimeSpan.FromSeconds(30));
    // Cross the idle threshold.
    time.Advance(TimeSpan.FromSeconds(31));

    // Crossing IdleThreshold must fire one cycle of registered ticks; the safety net only bounds a broken run.
    await tcs.Task.WaitAsync(_safetyNet);
    // The loop arms its polling wait only after the cycle completes and is counted.
    await _armedAsync(time, TimeSpan.FromMinutes(5));
    await Assert.That(coordinator.TotalTickCycles).IsEqualTo(1L)
      .Because("Crossing IdleThreshold must fire exactly one cycle of registered ticks.");

    await coordinator.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task TouchDuringPolling_TransitionsBackToAsleepAsync() {
    var time = new TimerRecordingClock();
    var tracker = new IdleActivityTracker(time);
    var registry = new BackupTickRegistry();
    var firstCycleSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var totalCycles = 0;
    registry.Register("counter", _ => {
      var c = Interlocked.Increment(ref totalCycles);
      if (c == 1) {
        firstCycleSeen.TrySetResult();
      }
      return Task.CompletedTask;
    }, () => true);
    var options = new BackupTickCoordinatorOptions {
      IdleThreshold = TimeSpan.FromSeconds(30),
      PollingInterval = TimeSpan.FromSeconds(1),
    };
    var coordinator = _build(registry, tracker, options, time);

    using var cts = new CancellationTokenSource();
    await coordinator.StartAsync(cts.Token);
    await _armedAsync(time, TimeSpan.FromSeconds(30));
    time.Advance(TimeSpan.FromSeconds(31));
    await firstCycleSeen.Task.WaitAsync(_safetyNet);
    // The cycle is done and the loop waits out its 1 s polling interval.
    await _armedAsync(time, TimeSpan.FromSeconds(1));
    // Touch: should bring the coordinator back to ASLEEP.
    tracker.Touch("test");
    // The polling wait ends; the next iteration sees the freshly touched tracker and goes back to sleep for the rest
    // of the idle threshold instead of firing another cycle. Polling would arm 1 s; a sleep arms longer. That sleep
    // is the transition's signal.
    time.Advance(TimeSpan.FromSeconds(2));
    await time.NextTimerAsync(d => d > TimeSpan.FromSeconds(1) && d <= TimeSpan.FromSeconds(30)).WaitAsync(_safetyNet);
    var cyclesBefore = totalCycles;
    time.Advance(TimeSpan.FromSeconds(5));  // still under IdleThreshold from the Touch

    await Assert.That(totalCycles).IsEqualTo(cyclesBefore)
      .Because("Touch must transition the coordinator back to ASLEEP — no more ticks should fire until the new IdleThreshold elapses from the touch timestamp.");

    await coordinator.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task DisabledOptions_SkipsExecuteLoopAsync() {
    var time = new FakeTimeProvider();
    var tracker = new IdleActivityTracker(time);
    var registry = new BackupTickRegistry();
    var tickRan = false;
    registry.Register("never", _ => { tickRan = true; return Task.CompletedTask; }, () => true);
    var options = new BackupTickCoordinatorOptions { Enabled = false };
    var coordinator = _build(registry, tracker, options, time);

    using var cts = new CancellationTokenSource();
    await coordinator.StartAsync(cts.Token);
    time.Advance(TimeSpan.FromMinutes(10));

    // Wait for ExecuteAsync itself, not for a scheduling opportunity. StartAsync only schedules a
    // BackgroundService, so the yield this replaced gave the method a chance to run and no more:
    // the assertion below read false whether the killswitch had returned or the method had never
    // begun, which is the same answer for opposite reasons. Awaiting the task the service exposes
    // is the signal that it ran AND returned, which is what the killswitch is supposed to do, and
    // it makes the branch's coverage deterministic rather than a race the whole-library gate sees
    // flap between runs.
    await coordinator.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

    await Assert.That(coordinator.ExecuteTask.IsCompletedSuccessfully).IsTrue()
      .Because("the killswitch returns rather than throwing or hanging, and a test that never waited "
             + "for the method could not tell those apart");
    await Assert.That(tickRan).IsFalse()
      .Because("Enabled=false is the killswitch — ExecuteAsync must return immediately without engaging the loop.");

    await coordinator.StopAsync(CancellationToken.None);
  }
}
