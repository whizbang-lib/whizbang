// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// A fake clock that reports each timer armed on it, so a test can wait for a worker to start waiting and then advance
/// the clock past the wait, instead of sleeping.
/// </summary>
internal sealed class ArmedTimerClock() : FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) {
  private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
    var timer = base.CreateTimer(callback, state, dueTime, period);
    _armed.Writer.TryWrite(dueTime);
    return timer;
  }

  /// <summary>Completes once a timer with <paramref name="due"/> has been armed.</summary>
  public async Task WaitForArmedAsync(TimeSpan due, TimeSpan timeout) {
    using var cts = new CancellationTokenSource(timeout);
    await WaitForArmedAsync(due, cts.Token);
  }

  /// <summary>
  /// Completes once a timer with <paramref name="due"/> has been armed, bounded only by <paramref name="cancellationToken"/>
  /// (the test's own timeout), never by a wall-clock budget of its own.
  /// </summary>
  public async Task WaitForArmedAsync(TimeSpan due, CancellationToken cancellationToken) {
    TimeSpan armed;
    do {
      armed = await _armed.Reader.ReadAsync(cancellationToken);
    } while (armed != due);
  }

  /// <summary>
  /// Advances the clock past each timer as it is armed, in the order they are armed, until <paramref name="done"/>
  /// completes: a worker that waits on this clock runs wait after wait as if each had run out, and the caller waits on
  /// the worker's own signal instead of on time. A timer armed with no due time, or an infinite one, is left alone.
  /// </summary>
  public async Task AdvancePastEachTimerUntilAsync(Task done, CancellationToken cancellationToken) {
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    try {
      while (!done.IsCompleted) {
        var armed = _armed.Reader.ReadAsync(stop.Token).AsTask();
        if (await Task.WhenAny(armed, done) == done) {
          break;
        }
        var due = await armed;
        if (due > TimeSpan.Zero && due != Timeout.InfiniteTimeSpan) {
          Advance(due);
        }
      }
    } finally {
      await stop.CancelAsync();
    }
    await done;
  }
}
