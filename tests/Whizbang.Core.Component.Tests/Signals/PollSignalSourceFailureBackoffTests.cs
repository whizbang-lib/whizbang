// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Tests.Signals;

/// <summary>
/// A pull source whose backend is down (#2909): at most one tick runs at a time, a failed tick backs the interval off
/// with full jitter (never faster than the base cadence), the floor a failure asks for is honored, and the first good
/// tick restores the cadence and tells the subclass it recovered. The draw is fixed and the clock is fake, so every
/// interval is asserted exactly; the overlapping tick is driven by a detection the test holds open.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Signals/BasePollSignalSource.cs</code-under-test>
public class PollSignalSourceFailureBackoffTests {
  private readonly record struct Probe(int V) : ISignal {
    public static SignalDeliveryClass DeliveryClass => SignalDeliveryClass.BestEffort;
    public static SignalTargeting Targeting => SignalTargeting.Broadcast;
  }

  private sealed class Sink : ISignalSink {
    public int Received { get; private set; }
    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
      Received++;
      return ValueTask.CompletedTask;
    }
  }

  private sealed class Source(FakeTimeProvider clock, TimeSpan interval, PollIdleBackoff? idle = null)
    : BasePollSignalSource<Probe>(clock, interval, idle) {
    public Exception? Fail { get; set; }
    public TaskCompletionSource<bool>? Hold { get; set; }
    public int Detects { get; private set; }
    public TimeSpan AskedFloor { get; set; }
    public int Recoveries { get; private set; }
    public List<Exception> Errors { get; } = [];
    public bool BackingOff => IsBackingOff;
    public void SetBase(TimeSpan interval) => Reschedule(interval);

    protected override async ValueTask<bool> DetectAsync(CancellationToken cancellationToken) {
      Detects++;
      if (Hold is { } hold) {
        return await hold.Task;
      }
      return Fail is { } fail ? throw fail : true;
    }

    protected override TimeSpan OnTickFailed(Exception exception) => AskedFloor;
    protected override void OnTickRecovered() => Recoveries++;
    protected override void OnTickError(Exception ex) => Errors.Add(ex);
  }

  private static async Task<Source> _startedAsync(TimeSpan interval, double draw = 1d, PollIdleBackoff? idle = null) {
    var source = new Source(new FakeTimeProvider(), interval, idle) { FailureJitter = () => draw };
    await source.StartAsync(new Sink());
    return source;
  }

  [Test]
  public async Task AFailedTick_GrowsTheIntervalAndARunOfFailuresKeepsGrowingItToTheCeilingAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5));
    source.Fail = new InvalidOperationException("the database refused the connection");

    var intervals = new List<TimeSpan>();
    for (var i = 0; i < 6; i++) {
      await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();
      intervals.Add(source.Interval);
    }

    await Assert.That(intervals).IsEquivalentTo([
      TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20),
      TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60),
    ]).Because("a failing source waits between its base interval and a bound doubling from 5 s to the one-minute ceiling");
    await Assert.That(source.BackingOff).IsTrue();
  }

  [Test]
  public async Task AFailedTick_NeverPollsFasterThanTheBaseIntervalAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5), draw: 0d);
    source.Fail = new InvalidOperationException("down");

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5))
      .Because("full jitter spreads the retries but a failure must never tighten the cadence");
  }

  [Test]
  public async Task AFailureAskingForALongerFloor_WaitsAtLeastThatAsync() {
    var source = await _startedAsync(TimeSpan.FromMilliseconds(500), draw: 0d);
    source.Fail = new InvalidOperationException("too many connections");
    source.AskedFloor = TimeSpan.FromSeconds(5);

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task ATickThatSucceedsAfterFailures_RestoresTheBaseAndReportsRecoveryAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5));
    source.Fail = new InvalidOperationException("down");
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    source.Fail = null;
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(source.Recoveries).IsEqualTo(1);
    await Assert.That(source.BackingOff).IsFalse();

    await source.TickForTestsAsync(CancellationToken.None);
    await Assert.That(source.Recoveries).IsEqualTo(1)
      .Because("only the first good tick after a failure is a recovery");
  }

  [Test]
  public async Task ARecovery_StartsTheNextRunOfFailuresFromTheFirstBoundAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5));
    source.Fail = new InvalidOperationException("down");
    for (var i = 0; i < 4; i++) {
      await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();
    }
    source.Fail = null;
    await source.TickForTestsAsync(CancellationToken.None);

    source.Fail = new InvalidOperationException("down again");
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(10));
  }

  [Test]
  public async Task ARescheduleWhileBackingOff_IsKeptUntilATickSucceedsAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5));
    source.Fail = new InvalidOperationException("down");
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    source.SetBase(TimeSpan.FromMilliseconds(500));
    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(10))
      .Because("a tighter cadence asked for while the backend is failing must not undo the backoff");

    source.Fail = null;
    await source.TickForTestsAsync(CancellationToken.None);
    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromMilliseconds(500));
  }

  [Test]
  public async Task ARecoveryWithAnIdleBackoff_ReturnsToTheIdleCadenceAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5), idle: new PollIdleBackoff(1, TimeSpan.FromSeconds(60)));
    source.Fail = new InvalidOperationException("down");
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    source.Fail = null;
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task ATimerTickWhileOneIsRunning_IsSkippedNotStackedAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5));
    var hold = new TaskCompletionSource<bool>();
    source.Hold = hold;

    source.OnTimerTick(null);
    var first = source.CurrentTick;
    source.OnTimerTick(null);
    source.OnTimerTick(null);

    await Assert.That(source.Detects).IsEqualTo(1)
      .Because("a stalled connection attempt must never have a second attempt queued behind it");
    await Assert.That(source.SkippedOverlappingTicks).IsEqualTo(2);

    hold.SetResult(false);
    await first;
    source.Hold = null;
    source.OnTimerTick(null);
    await source.CurrentTick;

    await Assert.That(source.Detects).IsEqualTo(2)
      .Because("once the running tick finishes, the next timer tick runs");
  }

  [Test]
  public async Task ATimerTickThatFails_IsReportedBacksOffAndFreesTheNextTickAsync() {
    var source = await _startedAsync(TimeSpan.FromSeconds(5));
    source.Fail = new InvalidOperationException("down");

    source.OnTimerTick(null);
    await source.CurrentTick;

    await Assert.That(source.Errors).Count().IsEqualTo(1);
    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(10));

    source.OnTimerTick(null);
    await source.CurrentTick;
    await Assert.That(source.Detects).IsEqualTo(2);
  }

  [Test]
  public async Task TheDefaultDraw_StaysBetweenTheBaseAndTheBoundAsync() {
    var source = new Source(new FakeTimeProvider(), TimeSpan.FromSeconds(5));
    await source.StartAsync(new Sink());
    source.Fail = new InvalidOperationException("down");

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(source.Interval).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(source.Interval).IsLessThanOrEqualTo(TimeSpan.FromSeconds(10));
  }

  [Test]
  public async Task AnIntervalLongerThanTheCeiling_IsItsOwnCeilingAsync() {
    var source = await _startedAsync(TimeSpan.FromMinutes(5));
    source.Fail = new InvalidOperationException("down");

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(PollFailureBackoff.DEFAULT_CEILING).IsEqualTo(TimeSpan.FromMinutes(1));
  }

  [Test]
  public async Task ABackoffBelowAMillisecond_IsRaisedToOneSoTheTimerNeverGetsAZeroPeriodAsync() {
    var source = await _startedAsync(TimeSpan.FromTicks(1), draw: 0d);
    source.Fail = new InvalidOperationException("down");

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromMilliseconds(1))
      .Because("a zero period would disable the timer, and a source that stops polling never recovers");
  }
}
