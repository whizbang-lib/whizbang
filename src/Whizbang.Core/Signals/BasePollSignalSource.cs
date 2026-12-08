// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Workers;

namespace Whizbang.Core.Signals;

/// <summary>
/// Abstract base for concrete pull signal sources: schedules a periodic tick against an injected
/// <see cref="TimeProvider"/>, calls <see cref="DetectAsync"/> each tick, and raises a default
/// (<em>doorbell</em>) <typeparamref name="TSignal"/> on the sink whenever detection returns true.
/// Deterministic tests use <c>Microsoft.Extensions.Time.Testing.FakeTimeProvider</c> and drive the
/// tick via <see cref="TickForTestsAsync"/> — no <c>Task.Delay</c>, no timing races.
/// </summary>
/// <remarks>
/// <para>
/// With an idle backoff (<see cref="PollIdleBackoff"/>), a source whose ticks keep finding nothing stretches its
/// interval toward a ceiling and returns to the base interval on the first hit or on any
/// <see cref="Reschedule"/>. Without one the interval is fixed, as it always was.
/// </para>
/// <para>
/// <strong>One tick at a time (#2909).</strong> A timer tick that arrives while the previous tick is still running is
/// skipped, not queued: a detection that stalls (a connection attempt to a server that is not answering) never stacks a
/// second attempt behind it, so a source holds at most one connection attempt at any moment.
/// </para>
/// <para>
/// <strong>Backoff on failure (#2909).</strong> A tick that throws stretches the interval with full jitter: each wait is
/// drawn between the base interval (or the longer floor <see cref="OnTickFailed"/> asks for) and a bound that doubles
/// from the constructor interval up to <see cref="PollFailureBackoff.DEFAULT_CEILING"/>, so a failing source never polls faster than
/// it did before it failed, and a fleet of sources failing together spreads its retries. The first tick that succeeds
/// returns to the base cadence and calls <see cref="OnTickRecovered"/>.
/// </para>
/// </remarks>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/PollSignalSourceIdleBackoffTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/PollSignalSourceFailureBackoffTests.cs</tests>
public abstract class BasePollSignalSource<TSignal> : IPollSignalSource<TSignal> where TSignal : ISignal, new() {
  private readonly TimeProvider _clock;
  private readonly PollIdleBackoff? _idleBackoff;
  private readonly FullJitterBackoff _failureBackoff;
  private TimeSpan _baseInterval;
  private TimeSpan _interval;
  private int _emptyStreak;
  private int _failureStreak;
  private int _inFlight;
  private long _skippedTicks;
  private ISignalSink? _sink;
  private ITimer? _timer;
  private readonly Lock _timerGate = new();

  /// <summary>Creates the source.</summary>
  /// <param name="clock">The clock the timer runs on.</param>
  /// <param name="interval">The base polling interval; positive.</param>
  /// <param name="idleBackoff">How empty ticks stretch the interval; null keeps it fixed.</param>
  protected BasePollSignalSource(TimeProvider clock, TimeSpan interval, PollIdleBackoff? idleBackoff = null) {
    _clock = ArgumentGuard.NotNull(clock);
    _baseInterval = interval > TimeSpan.Zero
      ? interval
      : throw new ArgumentOutOfRangeException(nameof(interval), "Poll interval must be positive.");
    _interval = interval;
    _idleBackoff = idleBackoff;
    var ceiling = interval > PollFailureBackoff.DEFAULT_CEILING ? interval : PollFailureBackoff.DEFAULT_CEILING;
    _failureBackoff = new FullJitterBackoff(interval, ceiling, () => (FailureJitter ?? _randomDraw)());
  }

  /// <summary>
  /// The random draw a failed tick's wait is taken with, in [0, 1); null (the default) draws at random. A test or a
  /// simulation fixes it to assert exact intervals.
  /// </summary>
  public Func<double>? FailureJitter { get; init; }

  /// <inheritdoc />
  public TimeSpan Interval {
    get { lock (_timerGate) { return _interval; } }
  }

  /// <summary>Whether the last tick failed, so the interval is the failure backoff rather than the base cadence.</summary>
  protected bool IsBackingOff {
    get { lock (_timerGate) { return _failureStreak > 0; } }
  }

  /// <summary>
  /// How many timer ticks were skipped because the previous tick was still running. For monitoring: a count that keeps
  /// growing says detection takes longer than the interval.
  /// </summary>
  public long SkippedOverlappingTicks => Interlocked.Read(ref _skippedTicks);

  /// <inheritdoc />
  public Task StartAsync(ISignalSink sink, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(sink);
    _sink = sink;
    lock (_timerGate) {
      _timer = _clock.CreateTimer(OnTimerTick, state: null, _interval, _interval);
    }
    return Task.CompletedTask;
  }

  /// <summary>
  /// Change the polling interval at runtime. Used by concrete sources that adapt their cadence
  /// to external state (e.g., tightening when a push transport reports unavailable). A no-op
  /// before <see cref="StartAsync"/> — reschedules the running timer otherwise. The new interval
  /// is the base the idle backoff stretches from, and the empty streak restarts. While the source is backing off
  /// after a failed tick the new base is kept and applied once a tick succeeds.
  /// </summary>
  protected void Reschedule(TimeSpan newInterval) {
    if (newInterval <= TimeSpan.Zero) {
      throw new ArgumentOutOfRangeException(nameof(newInterval), "Poll interval must be positive.");
    }
    lock (_timerGate) {
      _baseInterval = newInterval;
      _emptyStreak = 0;
      if (_failureStreak == 0) {
        _applyInterval(newInterval);
      }
    }
  }

  /// <summary>
  /// Run one detection cycle synchronously (test hook). Production callers rely on the timer
  /// scheduled by <see cref="StartAsync"/>; this method exists so unit tests can advance a fake
  /// clock and observe the exact effect without racing a background timer. A failure is recorded (the interval backs
  /// off) and then thrown to the caller.
  /// </summary>
  public ValueTask TickForTestsAsync(CancellationToken cancellationToken) {
    if (_sink is null) {
      throw new InvalidOperationException("Poll source not started — call StartAsync before ticking.");
    }
    return _tickAsync(_sink, cancellationToken);
  }

  /// <summary>
  /// Detect whether the target condition currently holds. Returning true raises the doorbell
  /// signal; false is a no-op. Implementations must be non-blocking and fast (poll sources run
  /// on the bus's tick schedule).
  /// </summary>
  protected abstract ValueTask<bool> DetectAsync(CancellationToken cancellationToken);

  /// <summary>
  /// One timer tick. Internal rather than private so the not-yet-started answer can be asserted:
  /// the timer is created inside <see cref="StartAsync"/> after the sink is assigned, so a tick
  /// can never see a null sink through the production path, and the guard is what keeps a tick
  /// that somehow arrives first from dereferencing nothing. A tick that arrives while the previous one is still running
  /// is skipped and counted.
  /// </summary>
  internal void OnTimerTick(object? state) {
    var sink = _sink;
    if (sink is null) {
      return;
    }
    if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0) {
      Interlocked.Increment(ref _skippedTicks);
      return;
    }
    // Fire-and-forget — the timer callback does not await; we observe exceptions to keep the loop.
    _ = _tickObserveAsync(sink);
  }

  /// <summary>
  /// The running timer tick's task, or a completed task when none is running. Lets a test wait on the exact tick it
  /// started rather than on time.
  /// </summary>
  internal Task CurrentTick { get; private set; } = Task.CompletedTask;

  private Task _tickObserveAsync(ISignalSink sink) {
    var tick = _runObservedAsync(sink);
    CurrentTick = tick;
    return tick;
  }

  private async Task _runObservedAsync(ISignalSink sink) {
    try {
      await _tickAsync(sink, CancellationToken.None).ConfigureAwait(false);
    } catch (Exception ex) {
      // Poll-source ticks must never crash the timer thread. Delegate to the subclass so
      // concrete sources can log via their injected ILogger; the default is a no-op so a
      // custom source that forgets to override still gets crash-free semantics.
      OnTickError(ex);
    } finally {
      Volatile.Write(ref _inFlight, 0);
    }
  }

  /// <summary>
  /// Called when a tick raises an exception (from <see cref="DetectAsync"/> or from the sink's
  /// receive). Default is a no-op — concrete sources should override to log via their injected
  /// <see cref="Microsoft.Extensions.Logging.ILogger"/>. The exception is swallowed after this
  /// callback so the timer thread stays alive.
  /// </summary>
  protected virtual void OnTickError(Exception ex) { }

  /// <summary>
  /// Called when a tick fails, before the interval backs off. Returns the shortest wait the failure asks for before
  /// the next tick, on top of the current interval; the default asks for none. A database-backed source returns the
  /// longer floor a refused connection asks for, or what is left of the instance's shared unavailability window.
  /// </summary>
  /// <param name="exception">What the tick threw.</param>
  /// <returns>The shortest wait before the next tick.</returns>
  protected virtual TimeSpan OnTickFailed(Exception exception) => TimeSpan.Zero;

  /// <summary>
  /// Called when a tick succeeds after one or more failed ticks, before the interval returns to its base. A source that
  /// adapts its cadence to whether its backend answers (tightening only while it does) reschedules here.
  /// </summary>
  protected virtual void OnTickRecovered() { }

  private async ValueTask _tickAsync(ISignalSink sink, CancellationToken cancellationToken) {
    bool detected;
    try {
      detected = await DetectAsync(cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) {
      _recordFailure(ex);
      throw;
    }
    _recordSuccess(detected);
    if (detected) {
      await sink.ReceiveAsync(new TSignal(), cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>Backs the interval off with full jitter: at least the base interval and any floor the failure asks for.</summary>
  private void _recordFailure(Exception exception) {
    var asked = OnTickFailed(exception);
    lock (_timerGate) {
      _failureStreak++;
      var floor = asked > _baseInterval ? asked : _baseInterval;
      var wait = _failureBackoff.Next(floor);
      _applyInterval(wait > PollFailureBackoff.ShortestInterval ? wait : PollFailureBackoff.ShortestInterval);
    }
  }

  /// <summary>Ends a failure run, then stretches or restores the interval from what the tick found.</summary>
  private void _recordSuccess(bool detected) {
    bool recovered;
    lock (_timerGate) {
      recovered = _failureStreak > 0;
      _failureStreak = 0;
      _failureBackoff.Reset();
    }
    if (recovered) {
      OnTickRecovered();
    }
    lock (_timerGate) {
      if (_idleBackoff is null) {
        _applyInterval(_baseInterval);
        return;
      }
      _emptyStreak = detected ? 0 : _emptyStreak + 1;
      _applyInterval(_idleBackoff.IntervalAfter(_baseInterval, _emptyStreak));
    }
  }

  /// <summary>Sets the effective interval, moving the timer only when it changes. Caller holds the gate.</summary>
  private void _applyInterval(TimeSpan effective) {
    if (effective == _interval) {
      return;
    }
    _interval = effective;
    _timer?.Change(effective, effective);
  }

  private static double _randomDraw() => PollFailureBackoff.RandomDraw();
}

/// <summary>The bounds a pull source's failure backoff uses (#2909).</summary>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/PollSignalSourceFailureBackoffTests.cs</tests>
public static class PollFailureBackoff {
#pragma warning disable CA1707 // Repo style: public const/static-readonly fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The largest bound a run of failed ticks stretches the interval toward: one minute.</summary>
  public static readonly TimeSpan DEFAULT_CEILING = TimeSpan.FromMinutes(1);
#pragma warning restore CA1707

  /// <summary>The shortest interval a backoff sets, so a timer is never given a zero period.</summary>
  internal static readonly TimeSpan ShortestInterval = TimeSpan.FromMilliseconds(1);

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2245:Using pseudorandom number generators (PRNGs) is security-sensitive",
    Justification = "The draw spreads poll retries across a fleet; predictability carries no security impact.")]
  internal static double RandomDraw() => Random.Shared.NextDouble();
}
