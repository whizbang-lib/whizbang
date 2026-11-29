// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707 // Test method names can contain underscores

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// The adaptive session-acceptor policy: concurrency starts at the floor, DOUBLES (capped at
/// the ceiling) when active sessions hold at or above 80% of current concurrency for one full
/// evaluation window, and HALVES (floored) after a full window with active sessions below 25%
/// of current. All time flows through FakeTimeProvider — the governor owns no threads and every
/// test is deterministic.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AsbAcceptorGovernor.cs</code-under-test>
public class AsbAcceptorGovernorTests {
  private static readonly TimeSpan _window = TimeSpan.FromSeconds(30);

  private static AsbAcceptorGovernor _governor(FakeTimeProvider time, int floor = 4, int ceiling = 200) =>
    new(floor, ceiling, _window, time);

  private static void _openSessions(AsbAcceptorGovernor governor, int count) {
    for (var i = 0; i < count; i++) {
      governor.OnSessionInitializing();
    }
  }

  private static void _closeSessions(AsbAcceptorGovernor governor, int count) {
    for (var i = 0; i < count; i++) {
      governor.OnSessionClosing();
    }
  }

  /// <summary>Drives the governor from the floor to 8 slots by filling the floor pool.</summary>
  private static void _growToEight(AsbAcceptorGovernor governor, FakeTimeProvider time) {
    _openSessions(governor, 4);
    _ = governor.Evaluate();
    time.Advance(_window);
    _ = governor.Evaluate();
  }

  [Test]
  public async Task CurrentConcurrency_StartsAtTheFloorAsync() {
    var governor = _governor(new FakeTimeProvider());

    await Assert.That(governor.CurrentConcurrency).IsEqualTo(4)
      .Because("the whole point of adaptive acceptors is that the idle machinery starts small — the floor, not a standing army");
  }

  [Test]
  public async Task Floor_AboveTheCeiling_ClampsToTheCeilingAsync() {
    var governor = _governor(new FakeTimeProvider(), floor: 8, ceiling: 2);

    await Assert.That(governor.CurrentConcurrency).IsEqualTo(2)
      .Because("MaxConcurrentSessions is the hard ceiling — a floor above it can never be honored");
    await Assert.That(governor.Floor).IsEqualTo(2);
  }

  [Test]
  public async Task Evaluate_PressureBelowFull_SustainedForOneWindow_DoublesConcurrencyAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time, floor: 8);
    _openSessions(governor, 7); // 7 ≥ 80% of 8 — pressure, but a slot is still free

    var atStamp = governor.Evaluate();
    time.Advance(_window);
    var afterWindow = governor.Evaluate();

    await Assert.That(atStamp).IsFalse()
      .Because("near-saturation must be SUSTAINED for a full window — a momentary spike is not demand");
    await Assert.That(afterWindow).IsTrue();
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(16)
      .Because("sustained pressure doubles the acceptor pool so waiting sessions get slots");
  }

  [Test]
  public async Task Evaluate_PoolFullyOccupied_GrowsWithoutWaitingTheWindowAsync() {
    // A FULL pool is not a spike (issue #710): the next session is already queueing behind the
    // acceptor cap, and every queued session is a stream whose first message waits. The window
    // filters the near-saturation band; it must not gate a pool that has no free slot at all.
    var time = new FakeTimeProvider();
    var governor = _governor(time);
    _openSessions(governor, 4); // 4 of 4 — no free slot

    var grew = governor.Evaluate();

    await Assert.That(grew).IsTrue()
      .Because("the accept that fills the last slot is the moment the next session starts waiting");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(8);
  }

  [Test]
  public async Task Evaluate_PoolFullyOccupied_AtTheCeiling_HoldsAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time, floor: 4, ceiling: 4);
    _openSessions(governor, 4);

    var grew = governor.Evaluate();

    await Assert.That(grew).IsFalse()
      .Because("MaxConcurrentSessions is the hard ceiling even for a full pool");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(4);
  }

  [Test]
  public async Task Evaluate_PressureBrokenMidWindow_RestartsTheWindowAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time, floor: 8);
    _openSessions(governor, 7);
    _ = governor.Evaluate();

    time.Advance(TimeSpan.FromSeconds(15));
    _closeSessions(governor, 6); // 1 active < 80% of 8 — pressure broken
    _ = governor.Evaluate();
    _openSessions(governor, 6); // back to 7 active
    _ = governor.Evaluate();

    time.Advance(TimeSpan.FromSeconds(15));
    var grew = governor.Evaluate();

    await Assert.That(grew).IsFalse()
      .Because("the pressure clock restarted when occupancy dipped — only 15s of the fresh window has elapsed");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(8);
  }

  [Test]
  public async Task Evaluate_Growth_CapsAtTheCeilingAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time, floor: 5, ceiling: 6);
    _openSessions(governor, 4); // 4 of 5 = 80% — the band, one slot free
    _ = governor.Evaluate();
    time.Advance(_window);

    _ = governor.Evaluate();

    await Assert.That(governor.CurrentConcurrency).IsEqualTo(6)
      .Because("doubling would give 10, but MaxConcurrentSessions stays the hard ceiling");
  }

  [Test]
  public async Task Evaluate_QuietForAFullWindow_StepsDownByAQuarterAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time);
    _growToEight(governor, time);

    _closeSessions(governor, 4); // 0 active < 25% of 8 — quiet
    _ = governor.Evaluate();
    time.Advance(_window);
    var decayed = governor.Evaluate();

    await Assert.That(decayed).IsTrue();
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(6)
      .Because("issue #2654: every shrink orphans receivers in the SDK until the processor closes, so the pool steps "
        + "down by a quarter instead of halving; a burst that returns finds most of the pool still there");
  }

  [Test]
  public async Task Evaluate_QuietWindowElapsed_WhileASessionIsHeld_HoldsConcurrencyAsync() {
    // Issue #937: shrinking the running processor cancels acceptors the SDK picks, and a held
    // session that has just idled out is mid-drain. A canceled drain surfaces as an Error-level
    // SDK event on a subscription with nothing wrong, so decay waits until no session is held.
    var time = new FakeTimeProvider();
    var governor = _governor(time);
    _growToEight(governor, time);

    _closeSessions(governor, 3); // 1 active < 25% of 8 — quiet, but a session is still held
    _ = governor.Evaluate();
    time.Advance(_window);
    var changed = governor.Evaluate();

    await Assert.That(changed).IsFalse()
      .Because("a held session can be draining its receive link after an idle timeout — shrinking now would cancel that drain");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(8);
  }

  [Test]
  public async Task Evaluate_QuietWindowElapsed_DecaysOnceTheLastHeldSessionClosesAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time);
    _growToEight(governor, time);
    _closeSessions(governor, 3);
    _ = governor.Evaluate();
    time.Advance(_window);
    _ = governor.Evaluate();

    _closeSessions(governor, 1); // the last held session closes — its drain has finished
    var decayed = governor.Evaluate();

    await Assert.That(decayed).IsTrue()
      .Because("the quiet window already elapsed; the deferred decay applies at the first evaluation with no session held");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(6)
      .Because("the deferred step is a quarter of the pool, not half (issue #2654)");
  }

  [Test]
  public async Task Evaluate_Decay_NeverGoesBelowTheFloorAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time); // at the floor, zero active
    _ = governor.Evaluate();
    time.Advance(_window);

    var changed = governor.Evaluate();

    await Assert.That(changed).IsFalse();
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(4)
      .Because("the floor guarantees a quiet service can still accept work the instant it arrives");
  }

  [Test]
  public async Task Evaluate_MidBandOccupancy_HoldsCurrentConcurrencyAsync() {
    var time = new FakeTimeProvider();
    var governor = _governor(time);
    _growToEight(governor, time);

    // 4 active on 8 slots: 50% — neither ≥ 80% (pressure) nor < 25% (quiet).
    time.Advance(_window);
    var changed = governor.Evaluate();

    await Assert.That(changed).IsFalse()
      .Because("mid-band occupancy is a correctly-sized pool — neither growth nor decay applies");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(8);
  }

  [Test]
  public async Task ActiveSessions_TracksInitializingAndClosingAsync() {
    var governor = _governor(new FakeTimeProvider());

    _openSessions(governor, 3);
    _closeSessions(governor, 1);

    await Assert.That(governor.ActiveSessions).IsEqualTo(2);
  }

  [Test]
  public async Task Constructor_NonPositiveCeiling_ThrowsAsync() {
    await Assert.That(() => new AsbAcceptorGovernor(4, 0, _window, new FakeTimeProvider()))
      .Throws<ArgumentOutOfRangeException>()
      .Because("a zero-session processor can never accept anything — fail fast at subscribe, matching the SDK's own option validation");
  }

  [Test]
  public async Task Constructor_NonPositiveWindow_ThrowsAsync() {
    await Assert.That(() => new AsbAcceptorGovernor(4, 200, TimeSpan.Zero, new FakeTimeProvider()))
      .Throws<ArgumentOutOfRangeException>()
      .Because("a zero window would grow/decay on every evaluation — thrash, not adaptation");
  }

  // ===== Shrink hold time, step pacing, growth-only evaluation (issue #2654) =====

  private static readonly TimeSpan _hold = TimeSpan.FromMinutes(5);

  [Test]
  public async Task Evaluate_QuietShorterThanTheHoldTime_HoldsAsync() {
    var time = new FakeTimeProvider();
    var governor = new AsbAcceptorGovernor(4, 200, _window, _hold, time);
    _growToEight(governor, time);
    _closeSessions(governor, 4);
    _ = governor.Evaluate(); // quiet stamped

    time.Advance(_hold - TimeSpan.FromSeconds(1));
    var early = governor.Evaluate();
    time.Advance(TimeSpan.FromSeconds(1));
    var atHold = governor.Evaluate();

    await Assert.That(early).IsFalse()
      .Because("a lull shorter than the hold time keeps the pool, so a returning burst orphans nothing");
    await Assert.That(atHold).IsTrue();
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(6);
  }

  [Test]
  public async Task Evaluate_AfterAStep_TheNextStepWaitsAWindowAndNotTheHoldTimeAsync() {
    var time = new FakeTimeProvider();
    var governor = new AsbAcceptorGovernor(4, 200, _window, _hold, time);
    _growToEight(governor, time);
    _closeSessions(governor, 4);
    _ = governor.Evaluate();
    time.Advance(_hold);
    _ = governor.Evaluate(); // 8 -> 6

    var immediately = governor.Evaluate();
    time.Advance(_window);
    var aWindowLater = governor.Evaluate();

    await Assert.That(immediately).IsFalse()
      .Because("one step per evaluation window: a burst of sweeps must not walk the pool straight to the floor");
    await Assert.That(aWindowLater).IsTrue()
      .Because("a pool that is still quiet keeps stepping down without waiting out the hold time again");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(5);
  }

  [Test]
  public async Task EvaluateGrowth_QuietHoldElapsed_NeverShrinksAsync() {
    var time = new FakeTimeProvider();
    var governor = new AsbAcceptorGovernor(4, 200, _window, _hold, time);
    _growToEight(governor, time);
    _closeSessions(governor, 4);
    _ = governor.EvaluateGrowth(); // the quiet clock still runs on growth-only evaluations
    time.Advance(_hold);

    var fromEvent = governor.EvaluateGrowth();
    var fromSweep = governor.Evaluate();

    await Assert.That(fromEvent).IsFalse()
      .Because("session events may grow the pool but never shrink it: each shrink orphans receivers in the SDK");
    await Assert.That(fromSweep).IsTrue()
      .Because("the quiet stamped by the growth-only evaluation counts toward the sweep's hold time");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(6);
  }

  [Test]
  public async Task EvaluateGrowth_PoolFull_GrowsAsync() {
    var governor = _governor(new FakeTimeProvider());
    _openSessions(governor, 4);

    var grew = governor.EvaluateGrowth();

    await Assert.That(grew).IsTrue();
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(8);
  }

  [Test]
  public async Task Constructor_NegativeHoldTime_ShrinksOnTheFirstQuietSweepAsync() {
    var time = new FakeTimeProvider();
    var governor = new AsbAcceptorGovernor(4, 200, _window, TimeSpan.FromSeconds(-5), time);
    _growToEight(governor, time);
    _closeSessions(governor, 4);

    var shrank = governor.Evaluate();

    await Assert.That(shrank).IsTrue()
      .Because("a negative hold time is treated as zero, not as a hold that has always elapsed in the past");
    await Assert.That(governor.CurrentConcurrency).IsEqualTo(6);
  }
}
