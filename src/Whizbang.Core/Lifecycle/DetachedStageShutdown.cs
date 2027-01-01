// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.Lifecycle;

/// <summary>
/// The token every detached lifecycle stage runs on (#2661, #2683): canceled once the host has been stopping for
/// <see cref="DetachedStageOptions.ShutdownGracePeriod"/>, never by the dispatch that started the stage.
/// </summary>
/// <remarks>
/// The host's stopping token itself would end a stage the moment the stop began, so a stage a rolling deploy caught in
/// flight never got to finish. The stop starts the grace period instead, and the owners of detached work (the workers'
/// own stops, and the host's stop-time flush) wait for the stages while it runs. With no host, nothing stops a stage.
/// One per container, registered by <c>TryAddWhizbangDefaults</c>.
/// </remarks>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-at-host-stop</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Shutdown/TrackedDetachedStageHostStopTests.cs</tests>
internal sealed class DetachedStageShutdown : IDisposable {
  private readonly CancellationTokenSource? _graceEnded;
  private readonly CancellationTokenRegistration _onStopping;
  private readonly TimeSpan _grace;

  internal DetachedStageShutdown(IOptions<DetachedStageOptions> options, IHostApplicationLifetime? lifetime, TimeProvider timeProvider) {
    if (lifetime is null) {
      return;
    }
    // A negative period is read as none
    _grace = TimeSpan.FromTicks(Math.Max(0, options.Value.ShutdownGracePeriod.Ticks));
    // On the given clock, so the grace period's end is a timer that clock fires
    _graceEnded = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
    Token = _graceEnded.Token;
    _onStopping = lifetime.ApplicationStopping.Register(static state => ((DetachedStageShutdown)state!)._beginGrace(), this);
  }

  /// <summary>The token a detached stage runs on; <see cref="CancellationToken.None"/> when there is no host.</summary>
  public CancellationToken Token { get; }

  private void _beginGrace() {
    // No grace period cancels at once, on the stop's own thread: a timer due now would still fire later, elsewhere
    if (_grace == TimeSpan.Zero) {
      _graceEnded!.Cancel();
    } else {
      _graceEnded!.CancelAfter(_grace);
    }
  }

  public void Dispose() {
    _onStopping.Dispose();
    _graceEnded?.Dispose();
  }
}
