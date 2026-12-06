// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// A fake clock that reports each timer armed on it, so a test can wait for a worker to start waiting and then advance
/// the clock past the wait, instead of sleeping.
/// </summary>
/// <param name="start">The clock's starting time; 2026-01-01 UTC when omitted.</param>
internal sealed class ArmedTimerClock(DateTimeOffset? start = null)
    : FakeTimeProvider(start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) {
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
}
