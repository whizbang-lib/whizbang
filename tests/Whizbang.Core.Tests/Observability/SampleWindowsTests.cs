// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// The windows a fleet-wide reading is taken in (#2911): shifted per database by a stable hash, so the databases on one
/// server do not all read at the same instant, and the same for every instance of one database, so one of them claims
/// each window.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/SampleWindows.cs</code-under-test>
/// <docs>operations/observability/metrics#when-the-readings-run</docs>
[Category("Core")]
[Category("Observability")]
public class SampleWindowsTests {
  private static readonly TimeSpan _interval = TimeSpan.FromMinutes(30);
  private static readonly DateTimeOffset _midnight = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task TheSameDatabase_NamesTheSameWindows_OnEveryInstanceAsync() {
    var first = SampleWindows.For(_interval, "orders_db", 0.25);
    var second = SampleWindows.For(_interval, "orders_db", 0.25);

    await Assert.That(second.PhaseTicks).IsEqualTo(first.PhaseTicks);
    await Assert.That(second.WindowOf(_midnight.AddMinutes(17))).IsEqualTo(first.WindowOf(_midnight.AddMinutes(17)))
      .Because("every instance of one database must name a window alike, or more than one would claim it");
  }

  [Test]
  public async Task DatabasesOnOneServer_SpreadAcrossTheIntervalAsync() {
    var phases = Enumerable.Range(0, 40)
      .Select(i => SampleWindows.For(_interval, $"service_{i}_db", 0).PhaseTicks)
      .ToList();

    await Assert.That(phases.Distinct().Count()).IsEqualTo(40)
      .Because("windows aligned to multiples of the interval started every database's reading at the same instant");
    await Assert.That(phases.Count(p => p < _interval.Ticks / 4)).IsLessThan(20)
      .Because("the phases are spread over the interval, not bunched at its start");
    await Assert.That(phases.All(p => p >= 0 && p < _interval.Ticks)).IsTrue();
  }

  [Test]
  public async Task TheHash_IsStableAcrossProcessesAsync() {
    // FNV-1a 64 of "orders_db" over UTF-16 code units, fixed: string.GetHashCode differs per process.
    await Assert.That(SampleWindows.StableHash("")).IsEqualTo(14695981039346656037UL);
    await Assert.That(SampleWindows.StableHash("a")).IsEqualTo(unchecked((14695981039346656037UL ^ 'a') * 1099511628211UL));
  }

  [Test]
  public async Task AWindow_StartsAtThePhase_PastEachMultipleOfTheIntervalAsync() {
    var windows = new SampleWindows(_interval, TimeSpan.FromMinutes(7).Ticks, 0);

    await Assert.That(windows.WindowOf(_midnight.AddMinutes(7))).IsEqualTo(_midnight.AddMinutes(7).UtcTicks);
    await Assert.That(windows.WindowOf(_midnight.AddMinutes(36))).IsEqualTo(_midnight.AddMinutes(7).UtcTicks);
    await Assert.That(windows.WindowOf(_midnight.AddMinutes(37))).IsEqualTo(_midnight.AddMinutes(37).UtcTicks);
    await Assert.That(windows.WindowOf(_midnight.AddMinutes(6))).IsEqualTo(_midnight.AddMinutes(-23).UtcTicks)
      .Because("an instant before the phase belongs to the window that started an interval earlier");
  }

  [Test]
  public async Task TheNextRun_IsTheNextWindow_StartedAtTheDrawnShareOfItsJitteredHeadAsync() {
    var windows = new SampleWindows(_interval, TimeSpan.FromMinutes(7).Ticks, 0.25);

    var (window, wait) = windows.Next(_midnight.AddMinutes(10), draw: 0.5);

    await Assert.That(window).IsEqualTo(_midnight.AddMinutes(37).UtcTicks);
    await Assert.That(wait).IsEqualTo(TimeSpan.FromMinutes(27) + TimeSpan.FromMinutes(3.75))
      .Because("half of a quarter of thirty minutes into the window that starts at 00:37");
  }

  [Test]
  public async Task AWait_IsWholeMilliseconds_RoundedUp_SoATimerNeverFiresInsideTheWindowBeforeAsync() {
    var windows = new SampleWindows(_interval, TimeSpan.FromMinutes(7).Ticks, 0);

    var (window, wait) = windows.Next(_midnight.AddMinutes(10).AddTicks(1), draw: 0);

    await Assert.That(wait.Ticks % TimeSpan.TicksPerMillisecond).IsEqualTo(0L);
    await Assert.That(_midnight.AddMinutes(10).AddTicks(1) + wait).IsGreaterThanOrEqualTo(new DateTimeOffset(window, TimeSpan.Zero));
  }

  [Test]
  public async Task ATimerThatFiredEarly_NeverRunsTheSameWindowAgainAsync() {
    // A timer armed in whole milliseconds can fire a little before the window it was armed for. The next run is then
    // the window after the one just run, not that same window read back from the clock.
    var windows = new SampleWindows(_interval, TimeSpan.FromMinutes(7).Ticks, 0);
    var ran = _midnight.AddMinutes(37).UtcTicks;

    var (window, _) = windows.Next(_midnight.AddMinutes(37).AddTicks(-1), draw: 0, after: ran);

    await Assert.That(window).IsEqualTo(ran + _interval.Ticks);
  }

  [Test]
  public async Task AFirstRunAfterAStart_ComesAfterAFractionOfTheIntervalAsync() {
    var windows = SampleWindows.For(_interval, "orders_db", 0.25);

    var (_, wait) = windows.Next(_midnight.AddMinutes(1), draw: 1);

    await Assert.That(wait).IsGreaterThan(TimeSpan.Zero);
    await Assert.That(wait).IsLessThanOrEqualTo(_interval * 1.25)
      .Because("a start never runs a reading at once; it waits for its database's next window");
  }

  [Test]
  public async Task TheJitter_IsBounded_SoARunNeverLeavesItsWindowAsync() {
    var windows = SampleWindows.For(_interval, "orders_db", 3);
    var (window, wait) = windows.Next(_midnight, draw: 7);

    await Assert.That(windows.Jitter).IsEqualTo(SampleWindows.MAX_JITTER);
    await Assert.That(windows.WindowOf(_midnight + wait)).IsEqualTo(window)
      .Because("a draw past 1 and a jitter past the maximum are clamped, so the claim is still the window it ran in");
    await Assert.That(SampleWindows.For(_interval, "orders_db", -1).Jitter).IsEqualTo(0d);
    await Assert.That(windows.Next(_midnight, draw: -1).Wait.Ticks - (window - _midnight.UtcTicks)).IsGreaterThanOrEqualTo(0L).And.IsLessThan(TimeSpan.TicksPerMillisecond);
  }
}
