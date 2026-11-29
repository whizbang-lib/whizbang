// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Adaptive session-acceptor policy for one session-enabled subscription: concurrency starts at
/// a small floor and scales with OBSERVED active-session demand instead of standing up
/// <see cref="AzureServiceBusOptions.MaxConcurrentSessions"/> acceptors permanently. Every idle
/// acceptor slot re-polls the broker each <see cref="AzureServiceBusOptions.SessionIdleTimeout"/>
/// — a billable namespace request — so a standing army's idle cost scales with the CEILING while
/// an adaptive pool's idle cost trends to the floor by construction.
/// </summary>
/// <remarks>
/// <para>
/// Policy: GROW (double, capped at the ceiling) at once when active sessions have FILLED the
/// current pool (the next session is already queueing behind the cap), or when they have held at
/// or above 80% of current concurrency for one full evaluation window; DECAY (a quarter of the
/// pool per step, floored) once active sessions have stayed below 25% of current for the shrink
/// hold time, applied at the first evaluation with no session held (a scale-down cancels
/// acceptors the SDK picks, and a held session may be draining its receive link after an idle
/// timeout), and at most one step per evaluation window. Between those bands the pool holds. A
/// growth step restarts both windows; a decay step restarts the pressure window only, so a quiet
/// pool keeps stepping down without waiting out the hold time again.
/// </para>
/// <para>
/// Only <see cref="Evaluate"/> decays; <see cref="EvaluateGrowth"/>, which the transport calls from
/// session events, never does (issue #2654). Every decrease applied to a running processor leaves
/// the SDK holding the surplus receivers until the processor closes, so shrinks are kept to the
/// periodic sweep, behind a hold time, in small steps.
/// </para>
/// <para>
/// The governor is deterministic and owns no threads: time flows through the injected
/// <see cref="TimeProvider"/>, session demand arrives via
/// <see cref="OnSessionInitializing"/>/<see cref="OnSessionClosing"/> (the transport's session
/// lifecycle hooks), and <see cref="Evaluate"/> is called by the transport on those same events
/// plus a cheap periodic tick. Sustain is measured across evaluation points — a dip between two
/// evaluations is invisible, which is deliberate: the evaluation cadence IS the sample rate.
/// </para>
/// </remarks>
/// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorGovernorTests.cs</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorAdaptiveWiringTests.cs</tests>
public sealed class AsbAcceptorGovernor : Whizbang.Core.Execution.IConcurrencyGovernor {
  // Window-gated growth fires when active sessions occupy ≥ 80% of the current pool —
  // near-saturation means pending sessions are probably queueing behind the acceptor cap. A pool
  // with no free slot at all grows without the window (see Evaluate).
  private const double GROWTH_PRESSURE_RATIO = 0.8;
  // Decay fires when active sessions fall below 25% of the current pool — most slots are pure
  // idle accept churn.
  private const double DECAY_IDLE_RATIO = 0.25;
  // Doubling reaches any ceiling in O(log n) windows without per-step tuning knobs.
  private const int SCALE_FACTOR = 2;
  // Decay steps a quarter of the pool (issue #2654). After a step, the same sessions occupy at
  // most a third of the smaller pool, well clear of the 80% growth band, and a burst that comes
  // back finds most of the pool still there instead of regrowing it (and orphaning the next
  // shrink's receivers) from half.
  private const int SHRINK_STEP_DIVISOR = 4;

  private readonly TimeProvider _timeProvider;
  private readonly TimeSpan _evaluationWindow;
  private readonly TimeSpan _shrinkHoldTime;
  private readonly Lock _sync = new();
  private int _activeSessions;
  private int _currentConcurrency;
  private DateTimeOffset? _pressureSince;
  private DateTimeOffset? _quietSince;
  private DateTimeOffset? _lastShrinkAt;

  /// <summary>
  /// Creates a governor scaling between <paramref name="floor"/> and <paramref name="ceiling"/>.
  /// The floor is clamped into <c>[1, ceiling]</c>; concurrency starts at the (clamped) floor.
  /// </summary>
  /// <param name="floor">Minimum acceptor slots (<see cref="AzureServiceBusOptions.AcceptorFloor"/>).</param>
  /// <param name="ceiling">Maximum acceptor slots (<see cref="AzureServiceBusOptions.MaxConcurrentSessions"/>).</param>
  /// <param name="evaluationWindow">How long a pressure/quiet condition must hold before the pool scales.</param>
  /// <param name="timeProvider">Time source — injected so tests control the clock.</param>
  public AsbAcceptorGovernor(int floor, int ceiling, TimeSpan evaluationWindow, TimeProvider timeProvider)
    : this(floor, ceiling, evaluationWindow, evaluationWindow, timeProvider) {
  }

  /// <summary>
  /// Creates a governor scaling between <paramref name="floor"/> and <paramref name="ceiling"/> whose
  /// first decay waits for quiet held for <paramref name="shrinkHoldTime"/>.
  /// </summary>
  /// <param name="floor">Minimum acceptor slots (<see cref="AzureServiceBusOptions.AcceptorFloor"/>).</param>
  /// <param name="ceiling">Maximum acceptor slots (<see cref="AzureServiceBusOptions.MaxConcurrentSessions"/>).</param>
  /// <param name="evaluationWindow">How long pressure must hold before the pool grows, and the minimum time between decay steps.</param>
  /// <param name="shrinkHoldTime">How long quiet must hold before the first decay step
  /// (<see cref="AzureServiceBusOptions.AcceptorShrinkHoldTime"/>). A negative value is treated as zero.</param>
  /// <param name="timeProvider">Time source, injected so tests control the clock.</param>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorGovernorTests.cs:Evaluate_QuietShorterThanTheHoldTime_HoldsAsync</tests>
  public AsbAcceptorGovernor(int floor, int ceiling, TimeSpan evaluationWindow, TimeSpan shrinkHoldTime, TimeProvider timeProvider) {
    ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, 1);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(evaluationWindow, TimeSpan.Zero);
    ArgumentNullException.ThrowIfNull(timeProvider);

    Ceiling = ceiling;
    Floor = Math.Clamp(floor, 1, ceiling);
    _evaluationWindow = evaluationWindow;
    _shrinkHoldTime = shrinkHoldTime < TimeSpan.Zero ? TimeSpan.Zero : shrinkHoldTime;
    _timeProvider = timeProvider;
    _currentConcurrency = Floor;
  }

  /// <summary>Minimum acceptor slots — the pool never decays below this.</summary>
  public int Floor { get; }

  /// <summary>Maximum acceptor slots — growth never exceeds this.</summary>
  public int Ceiling { get; }

  /// <summary>The pool size the governor currently prescribes.</summary>
  public int CurrentConcurrency {
    get {
      lock (_sync) {
        return _currentConcurrency;
      }
    }
  }

  /// <summary>
  /// The seam's name for <see cref="CurrentConcurrency"/>.
  /// </summary>
  /// <remarks>
  /// This type predates <see cref="Whizbang.Core.Execution.IConcurrencyGovernor"/> and already
  /// had the same shape — floor, ceiling, and a width it grows and decays. Implementing the
  /// interface makes the one proven adaptive policy in the framework reusable instead of private
  /// to this transport, without changing what it computes.
  /// </remarks>
  public int CurrentWidth => CurrentConcurrency;

  /// <summary>
  /// Seam entry point: folds an observation in and applies the policy.
  /// </summary>
  /// <remarks>
  /// This governor derives its own pressure from session accounting rather than from the caller,
  /// so the signal's queue depth is advisory here. What it does honor is
  /// <see cref="Whizbang.Core.Execution.GovernorSignal.Contended"/>: an explicit report of
  /// pushback decays immediately, without waiting out the evaluation window, because the window
  /// exists to avoid reacting to noise — and a caller reporting contention is not noise.
  /// </remarks>
  /// <param name="signal">The observed cycle.</param>
  public void Observe(Whizbang.Core.Execution.GovernorSignal signal) {
    if (signal.Contended) {
      lock (_sync) {
        _currentConcurrency = Math.Max(Floor, _currentConcurrency / SCALE_FACTOR);
        _restartWindows();
      }
      return;
    }
    _ = Evaluate();
  }

  /// <summary>Sessions currently held open (initialized and not yet closed).</summary>
  public int ActiveSessions {
    get {
      lock (_sync) {
        return _activeSessions;
      }
    }
  }

  /// <summary>Records a session accept (the processor's session-initializing hook).</summary>
  public void OnSessionInitializing() {
    lock (_sync) {
      _activeSessions++;
    }
  }

  /// <summary>Records a session close (the processor's session-closing hook).</summary>
  public void OnSessionClosing() {
    lock (_sync) {
      if (_activeSessions > 0) {
        _activeSessions--;
      }
    }
  }

  /// <summary>
  /// One policy evaluation against the injected clock. Returns true when
  /// <see cref="CurrentConcurrency"/> changed — the caller then applies the new value to the
  /// running processor (<c>ServiceBusSessionProcessor.UpdateConcurrency</c>). A decay is held
  /// back while any session is held and applies at the first evaluation after the last one closes.
  /// </summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorGovernorTests.cs:Evaluate_QuietWindowElapsed_WhileASessionIsHeld_HoldsConcurrencyAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorGovernorTests.cs:Evaluate_QuietWindowElapsed_DecaysOnceTheLastHeldSessionClosesAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorAdaptiveWiringTests.cs:SessionClosing_WithSiblingSessionsStillHeld_NeverShrinksTheRunningProcessorAsync</tests>
  public bool Evaluate() => _evaluate(allowShrink: true);

  /// <summary>
  /// A policy evaluation that may grow the pool but never shrinks it: the one the transport runs on
  /// session initialize and close events (issue #2654). It records occupancy exactly like
  /// <see cref="Evaluate"/>, so the quiet and pressure clocks see every event, but only the periodic
  /// sweep's <see cref="Evaluate"/> may hand acceptors back.
  /// </summary>
  /// <returns>True when <see cref="CurrentConcurrency"/> grew.</returns>
  /// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorGovernorTests.cs:EvaluateGrowth_QuietHoldElapsed_NeverShrinksAsync</tests>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs:RepeatedGrowShrinkCycles_SessionEventsNeverShrinkThePoolAsync</tests>
  public bool EvaluateGrowth() => _evaluate(allowShrink: false);

  private bool _evaluate(bool allowShrink) {
    var now = _timeProvider.GetUtcNow();
    lock (_sync) {
      var full = _activeSessions >= _currentConcurrency;
      var pressure = _activeSessions >= _currentConcurrency * GROWTH_PRESSURE_RATIO;
      var quiet = _activeSessions < _currentConcurrency * DECAY_IDLE_RATIO;
      _pressureSince = pressure ? _pressureSince ?? now : null;
      _quietSince = quiet ? _quietSince ?? now : null;

      // A FULL pool is not a spike (issue #710): the next session is already queueing behind the
      // acceptor cap, and every queued session is a stream whose first message waits until a slot
      // frees or the pool grows. The window filters the near-saturation band below; it must not
      // gate a pool with no free slot at all, so growth is immediate here.
      if (full && _currentConcurrency < Ceiling) {
        _currentConcurrency = Math.Min(_currentConcurrency * SCALE_FACTOR, Ceiling);
        _restartWindows();
        return true;
      }

      if (_pressureSince is { } pressureStart
          && now - pressureStart >= _evaluationWindow
          && _currentConcurrency < Ceiling) {
        _currentConcurrency = Math.Min(_currentConcurrency * SCALE_FACTOR, Ceiling);
        _restartWindows();
        return true;
      }

      // Decay waits until no session is held (issue #937). Shrinking the running processor makes
      // the SDK cancel acceptors of its own choosing, and a held session that has just idled out
      // is draining its receive link; a canceled drain is reported as an Error-level SDK event on
      // a healthy subscription. A session is only held between its initialize and close hooks,
      // and its drain finishes before the close hook, so with none held no drain is in flight.
      if (allowShrink
          && _quietSince is { } quietStart
          && now - quietStart >= _shrinkHoldTime
          && (_lastShrinkAt is not { } lastShrink || now - lastShrink >= _evaluationWindow)
          && _activeSessions == 0
          && _currentConcurrency > Floor) {
        var step = Math.Max(1, _currentConcurrency / SHRINK_STEP_DIVISOR);
        _currentConcurrency = Math.Max(_currentConcurrency - step, Floor);
        _pressureSince = null;
        _lastShrinkAt = now;
        return true;
      }

      return false;
    }
  }

  /// <summary>A growth or contention step resizes the pool, so both conditions re-measure against the new size.</summary>
  private void _restartWindows() {
    _pressureSince = null;
    _quietSince = null;
    _lastShrinkAt = null;
  }
}
